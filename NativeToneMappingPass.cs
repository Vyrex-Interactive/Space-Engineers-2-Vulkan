using System;
using System.Collections.Generic;
using System.IO;
using Keen.VRage.Render12.Core;
using Keen.VRage.Render12.Resources.BindableBuffers;
using Keen.VRage.Render12.Resources.Views;
using Keen.VRage.Render12.Utils;
using SE2VK.Shaders;
using Vortice.Direct3D12;
using Vortice.DXGI;
using Vortice.Vulkan;

namespace SE2VK;

internal sealed unsafe class NativeToneMappingPass : IDisposable
{
    private static readonly VkDescriptorType[] Bindings =
    {
        VkDescriptorType.UniformBuffer, VkDescriptorType.SampledImage, VkDescriptorType.SampledImage,
        VkDescriptorType.SampledImage, VkDescriptorType.SampledImage, VkDescriptorType.StorageImage, VkDescriptorType.Sampler,
    };
    private readonly Vkd3dInterop _interop;
    private readonly VkDevice _device;
    private readonly VkDeviceApi _api;
    private readonly VkInstanceApi _instanceApi;
    private readonly VkPhysicalDevice _physical;
    private readonly bool _descriptorBuffer;
    private readonly VulkanResourceBindings _resources;
    private readonly delegate* unmanaged<VkCommandBuffer, VkPipelineBindPoint, VkPipelineLayout, uint, uint,
        VkWriteDescriptorSet*, void> _pushDescriptors;
    private readonly VkPipeline[] _pipelines = new VkPipeline[3];
    private readonly bool[] _reported = new bool[3];
    private readonly bool[] _compared = new bool[3];
    private readonly bool _compare = Environment.GetEnvironmentVariable("SE2VK_TONE_MAPPING_COMPARE") == "1";
    private VkDescriptorSetLayout _descriptors;
    private VkPipelineLayout _layout;
    private VkSampler _sampler;

    internal bool HasCompared(LiveToneMappingPatch.Variant variant) => _compared[(int)variant];

    internal NativeToneMappingPass(ID3D12Device device)
    {
        Check(Vulkan.vkInitialize(), "initialize Vulkan");
        _interop = new Vkd3dInterop(device);
        try
        {
            var (instance, physical, nativeDevice) = _interop.GetHandles();
            _device = nativeDevice;
            var instanceApi = new VkInstanceApi(instance);
            _instanceApi = instanceApi;
            _physical = physical;
            _api = new VkDeviceApi(instanceApi, _device);
            fixed (byte* name = "vkCmdPushDescriptorSetKHR\0"u8)
                _pushDescriptors = (delegate* unmanaged<VkCommandBuffer, VkPipelineBindPoint, VkPipelineLayout, uint,
                    uint, VkWriteDescriptorSet*, void>)instanceApi.vkGetDeviceProcAddr(_device, name).Value;
            var (descriptors, push) = _interop.GetDescriptorBufferMode();
            _descriptorBuffer = descriptors;
            var descriptorProperties = new VkPhysicalDeviceDescriptorBufferPropertiesEXT();
            var props = new VkPhysicalDeviceProperties2 { pNext = descriptors ? &descriptorProperties : null };
            instanceApi.vkGetPhysicalDeviceProperties2(physical, &props);
            if (_pushDescriptors == null || (descriptors && (!push || !descriptorProperties.bufferlessPushDescriptors)))
                throw new NotSupportedException("Tone mapping requires bufferless Vulkan push descriptors.");
            _resources = new VulkanResourceBindings(_interop, _api, _device, props.properties.limits);
            CreateLayout();
            CreatePipelines();
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    internal bool TryRecord(ID3D12GraphicsCommandList list, LiveToneMappingPatch.Variant variant,
        TransientUploadMemory upload, TransientConstantBuffer frame, ITexture2DView source, ITexture2DView exposure,
        ITexture2DView bloom, ManagedVulkanTextures.Texture dirt, IRWTexture2DView destination, uint x, uint y, uint z)
    {
        if (x == 0 || y == 0 || z != 1 || !_resources.TryUniform(upload, frame, out var constants))
            return false;
        var images = stackalloc VkDescriptorImageInfo[6];
        var views = new VulkanResourceBindings.ViewLifetime(_api, _device);
        bool handedOff = false;
        try
        {
            var target = destination.D3DUAVDescription;
            if (target.ViewDimension != UnorderedAccessViewDimension.Texture2D || target.Texture2D.PlaneSlice != 0 ||
                target.Format != Format.R8G8B8A8_UNorm ||
                !_resources.TrySample(views, source.D3DResource, source.D3DSRVDescription, ResourceStates.NonPixelShaderResource, out images[0]) ||
                !_resources.TrySample(views, exposure.D3DResource, exposure.D3DSRVDescription, ResourceStates.NonPixelShaderResource, out images[1]) ||
                !_resources.TrySample(views, bloom.D3DResource, bloom.D3DSRVDescription, ResourceStates.NonPixelShaderResource, out images[2]) ||
                !_resources.TrySample(views, dirt.Resource, dirt.Description, ResourceStates.Common, out images[3]) ||
                !_resources.TryImage(views, destination.D3DResource, target.Format, ResourceStates.UnorderedAccess,
                    target.Texture2D.MipSlice, 1, VkImageUsageFlags.Storage, out images[4]))
                return false;

            images[5] = new VkDescriptorImageInfo { sampler = _sampler };
            var writes = stackalloc VkWriteDescriptorSet[Bindings.Length];
            for (int i = 0; i < Bindings.Length; i++)
                writes[i] = new VkWriteDescriptorSet
                {
                    dstBinding = (uint)i, descriptorCount = 1, descriptorType = Bindings[i],
                    pBufferInfo = i == 0 ? &constants : null, pImageInfo = i > 0 ? &images[i - 1] : null,
                };
            CoreSystems.GPUResourcePool.DelayedDisposeNonpooled(views);
            handedOff = true;

            int index = (int)variant;
            VulkanOutputComparison readback = null;
            if (_compare && !_compared[index] && LiveToneMappingPatch.ReadyForComparison)
            {
                var image = _interop.GetImage(destination.D3DResource, ResourceStates.UnorderedAccess, out _, out _);
                readback = new VulkanOutputComparison(_api, _device, _instanceApi, _physical, $"Tone mapping ({variant})", image,
                    target.Texture2D.MipSlice, (uint)destination.Resolution.X, (uint)destination.Resolution.Y,
                    VkImageLayout.General, VkPipelineStageFlags2.ComputeShader, VkAccessFlags2.ShaderStorageWrite);
                list.Dispatch(x, y, z);
            }
            VkCommandBuffer commands = _interop.Begin(list);
            readback?.Copy(commands, afterNative: false);
            ComputeBarrier(commands, before: true);
            _api.vkCmdBindPipeline(commands, VkPipelineBindPoint.Compute, _pipelines[index]);
            _pushDescriptors(commands, VkPipelineBindPoint.Compute, _layout, 0, (uint)Bindings.Length, writes);
            _api.vkCmdDispatch(commands, x, y, z);
            readback?.Copy(commands, afterNative: true);
            if (readback != null)
                _compared[index] = true;
            ComputeBarrier(commands, before: false);
            int end = _interop.End(list);
            if (end < 0)
                Plugin.Log($"Ending Vulkan tone-mapping interop returned 0x{end:X8} after dispatch.");
            if (!_reported[index])
            {
                _reported[index] = true;
                Plugin.Log($"Live tone mapping dispatched via Vulkan ({variant}, {x}×{y} workgroups, " +
                    $"dirt format {dirt.Description.Format}, {destination.Resolution}).");
            }
            return true;
        }
        finally
        {
            if (!handedOff)
                views.GPUDispose();
        }
    }

    private void ComputeBarrier(VkCommandBuffer commands, bool before)
    {
        const VkPipelineStageFlags2 compute = VkPipelineStageFlags2.ComputeShader;
        const VkPipelineStageFlags2 all = VkPipelineStageFlags2.AllCommands;
        const VkAccessFlags2 memory = VkAccessFlags2.MemoryRead | VkAccessFlags2.MemoryWrite;
        var barrier = new VkMemoryBarrier2
        {
            srcStageMask = before ? all : compute, dstStageMask = before ? compute : all,
            srcAccessMask = before ? memory : VkAccessFlags2.ShaderStorageWrite,
            dstAccessMask = before ? VkAccessFlags2.UniformRead | VkAccessFlags2.ShaderSampledRead |
                VkAccessFlags2.ShaderStorageWrite : memory,
        };
        var dependency = new VkDependencyInfo { memoryBarrierCount = 1, pMemoryBarriers = &barrier };
        _api.vkCmdPipelineBarrier2(commands, &dependency);
    }

    private void CreateLayout()
    {
        var slots = stackalloc VkDescriptorSetLayoutBinding[Bindings.Length];
        for (int i = 0; i < Bindings.Length; i++)
            slots[i] = new VkDescriptorSetLayoutBinding
            {
                binding = (uint)i, descriptorType = Bindings[i], descriptorCount = 1, stageFlags = VkShaderStageFlags.Compute,
            };
        var descriptorInfo = new VkDescriptorSetLayoutCreateInfo
        {
            flags = VkDescriptorSetLayoutCreateFlags.PushDescriptor |
                (_descriptorBuffer ? VkDescriptorSetLayoutCreateFlags.DescriptorBufferEXT : 0),
            bindingCount = (uint)Bindings.Length, pBindings = slots,
        };
        Check(_api.vkCreateDescriptorSetLayout(_device, &descriptorInfo, null, out _descriptors), "create tone-mapping descriptor layout");
        VkDescriptorSetLayout descriptors = _descriptors;
        var pipeline = new VkPipelineLayoutCreateInfo { setLayoutCount = 1, pSetLayouts = &descriptors };
        Check(_api.vkCreatePipelineLayout(_device, &pipeline, null, out _layout), "create tone-mapping pipeline layout");
        var sampler = new VkSamplerCreateInfo
        {
            magFilter = VkFilter.Linear, minFilter = VkFilter.Linear, mipmapMode = VkSamplerMipmapMode.Linear,
            addressModeU = VkSamplerAddressMode.ClampToEdge, addressModeV = VkSamplerAddressMode.ClampToEdge,
            addressModeW = VkSamplerAddressMode.ClampToEdge, maxLod = Vulkan.VK_LOD_CLAMP_NONE,
        };
        Check(_api.vkCreateSampler(_device, &sampler, null, out _sampler), "create the tone-mapping linear sampler");
    }

    private void CreatePipelines()
    {
        string root = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../VRage/GameData/Engine/Shaders"));
        string original = Path.Combine(root, "PostProcess/ToneMapping/ToneMapping.hlsl");
        string scratch = Directory.CreateTempSubdirectory("se2vk-tone-mapping-").FullName;
        try
        {
            // Select the same managed dirt texture on the CPU and bind it directly in this pass's descriptor set.
            string source = File.ReadAllText(original);
            const string lookup = "    Texture2D<float4> Dirt = GetTexture(Post_.DirtTextureId);";
            const string output = "RWTexture2D<unorm float4> Destination";
            const string dimensions = "    Destination.GetDimensions(size.x, size.y);";
            if (!source.Contains(lookup, StringComparison.Ordinal) || !source.Contains(output, StringComparison.Ordinal) ||
                !source.Contains(dimensions, StringComparison.Ordinal))
                throw new NotSupportedException("The game's tone-mapping shader source changed.");

            string shader = Path.Combine(scratch, "ToneMapping.hlsl");
            File.WriteAllText(shader, source.Replace(lookup, "", StringComparison.Ordinal)
                .Replace(output, "Texture2D<float4> Dirt : register(t3);\n" + output, StringComparison.Ordinal)
                .Replace(dimensions, dimensions + "\n    if (any(texel >= (uint2)size)) return;", StringComparison.Ordinal));
            string common = Path.Combine(scratch, "Common");
            Directory.CreateDirectory(common);
            string spaces = File.ReadAllText(Path.Combine(root, "Common/ResourceSpaces.hlsli"));
            const string globals = "#define CBV_SPACE_GLOBALS space1";
            if (!spaces.Contains(globals, StringComparison.Ordinal))
                throw new NotSupportedException("The game's global constant register space changed.");
            File.WriteAllText(Path.Combine(common, "ResourceSpaces.hlsli"),
                spaces.Replace(globals, "#define CBV_SPACE_GLOBALS space0", StringComparison.Ordinal));
            string[] options =
            {
                "-spirv", "-fspv-target-env=vulkan1.3", "-fvk-use-dx-layout",
                "-I", Path.GetDirectoryName(original), "-fvk-t-shift", "1", "0", "-fvk-u-shift", "5", "0",
                "-fvk-s-shift", "4", "0",
            };
            var compiler = new SpirvCompiler(root, scratch);
            foreach (var variant in Enum.GetValues<LiveToneMappingPatch.Variant>())
            {
                var defines = new List<(string, string)> { ("THREAD_BLOCK_SIZE", "8") };
                if (variant != LiveToneMappingPatch.Variant.Disabled)
                    defines.Add(("ENABLE_TONE_MAPPING", null));
                if (variant == LiveToneMappingPatch.Variant.AlphaLuminance)
                    defines.Add(("FILL_ALPHA_LUMINANCE", null));
                var (spirv, errors) = compiler.Compile(shader, "__ComputeShader", ShaderStage.Compute, defines, "6_1", options);
                if (spirv == null)
                    throw new InvalidOperationException(errors);
                _pipelines[(int)variant] = CreatePipeline(spirv);
            }
        }
        finally
        {
            Directory.Delete(scratch, recursive: true);
        }
    }

    private VkPipeline CreatePipeline(byte[] spirv)
    {
        VkShaderModule module;
        fixed (byte* code = spirv)
        {
            var info = new VkShaderModuleCreateInfo { pCode = (uint*)code, codeSize = (nuint)spirv.Length };
            Check(_api.vkCreateShaderModule(_device, &info, null, out module), "create tone-mapping shader module");
        }
        try
        {
            fixed (byte* entry = "__ComputeShader\0"u8)
            {
                var info = new VkComputePipelineCreateInfo
                {
                    flags = _descriptorBuffer ? VkPipelineCreateFlags.DescriptorBufferEXT : 0,
                    layout = _layout,
                    stage = new VkPipelineShaderStageCreateInfo { module = module, pName = entry, stage = VkShaderStageFlags.Compute },
                };
                VkPipeline pipeline;
                Check(_api.vkCreateComputePipelines(_device, default, 1, &info, null, &pipeline), "create tone-mapping pipeline");
                return pipeline;
            }
        }
        finally
        {
            _api.vkDestroyShaderModule(_device, module, null);
        }
    }

    public void Dispose()
    {
        if (_api != null)
        {
            foreach (var pipeline in _pipelines)
                _api.vkDestroyPipeline(_device, pipeline, null);
            _api.vkDestroySampler(_device, _sampler, null);
            _api.vkDestroyPipelineLayout(_device, _layout, null);
            _api.vkDestroyDescriptorSetLayout(_device, _descriptors, null);
        }
        _interop.Dispose();
    }

    private static void Check(VkResult status, string operation)
    {
        if (status != VkResult.Success)
            throw new InvalidOperationException($"Could not {operation}: {status}.");
    }


}
