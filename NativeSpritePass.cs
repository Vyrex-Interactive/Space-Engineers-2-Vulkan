using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Runtime.CompilerServices;
using Keen.VRage.Render12.Core;
using Keen.VRage.Render12.Primitives.Vertex;
using Keen.VRage.Render12.Resources.BindableBuffers;
using Keen.VRage.Render12.Resources.PipelineStates;
using Keen.VRage.Render12.UIStage.Buffers;
using Keen.VRage.Render12.Utils;
using SE2VK.Shaders;
using Vortice.Direct3D12;
using Vortice.DXGI;
using Vortice.Mathematics;
using Vortice.Vulkan;

namespace SE2VK;

internal sealed unsafe class NativeSpritePass : IDisposable
{
    private static readonly uint SpriteStride = (uint)Unsafe.SizeOf<VertexFormatSprite>();
    private static readonly VkDescriptorType[] Descriptors =
        { VkDescriptorType.UniformBuffer, VkDescriptorType.SampledImage, VkDescriptorType.SampledImage, VkDescriptorType.Sampler };
    private readonly Vkd3dInterop _interop;
    private readonly VkDevice _device;
    private readonly VkDeviceApi _api;
    private readonly VkInstanceApi _instanceApi;
    private readonly VkPhysicalDevice _physical;
    private readonly VulkanResourceBindings _resources;
    private readonly bool _descriptorBuffer;
    private readonly delegate* unmanaged<VkCommandBuffer, VkPipelineBindPoint, VkPipelineLayout, uint, uint,
        VkWriteDescriptorSet*, void> _push;
    private readonly VkPipeline[] _pipelines = new VkPipeline[2];
    private readonly ulong[] _recorded = new ulong[2];
    private readonly bool[] _compared = new bool[2];
    private readonly bool _compare = Environment.GetEnvironmentVariable("SE2VK_SPRITE_COMPARE") == "1";
    private bool _reportedUnsupported;
    private VkDescriptorSetLayout _descriptors;
    private VkPipelineLayout _layout;
    private VkSampler _sampler;
    private int _frame = int.MinValue;
    private VulkanResourceBindings.ViewLifetime _views;
    private readonly Dictionary<(nint, Format, uint, uint), VkDescriptorImageInfo> _sampled = new();
    private readonly Dictionary<nint, VkDescriptorImageInfo> _attachments = new();

    internal bool HasCompared(bool premultiply) => _compared[premultiply ? 1 : 0];

    internal NativeSpritePass(ID3D12Device device)
    {
        Check(Vulkan.vkInitialize(), "initialize Vulkan");
        _interop = new Vkd3dInterop(device);
        try
        {
            var (instance, physical, native) = _interop.GetHandles();
            _device = native;
            var instanceApi = new VkInstanceApi(instance);
            _instanceApi = instanceApi;
            _physical = physical;
            _api = new VkDeviceApi(instanceApi, native);
            fixed (byte* name = "vkCmdPushDescriptorSetKHR\0"u8)
                _push = (delegate* unmanaged<VkCommandBuffer, VkPipelineBindPoint, VkPipelineLayout, uint, uint,
                    VkWriteDescriptorSet*, void>)instanceApi.vkGetDeviceProcAddr(native, name).Value;
            var (buffers, push) = _interop.GetDescriptorBufferMode();
            _descriptorBuffer = buffers;
            var descriptorProperties = new VkPhysicalDeviceDescriptorBufferPropertiesEXT();
            var properties = new VkPhysicalDeviceProperties2 { pNext = buffers ? &descriptorProperties : null };
            instanceApi.vkGetPhysicalDeviceProperties2(physical, &properties);
            if (_push == null || (buffers && (!push || !descriptorProperties.bufferlessPushDescriptors)))
                throw new NotSupportedException("UI sprites require bufferless Vulkan push descriptors.");
            _resources = new VulkanResourceBindings(_interop, _api, _device, properties.properties.limits);
            CreateLayout();
            CreatePipelines();
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    internal bool TryDraw(ID3D12GraphicsCommandList list, LiveSpritePatch.Batch batch, in GraphicsState state,
        TransientUploadMemory upload, TransientConstantBuffer config, ManagedVulkanTextures.Texture color,
        ManagedVulkanTextures.Texture mask, uint instances, uint firstInstance)
    {
        var target = batch.Target;
        var targetResource = target.AutoResourceState?.D3DResource;
        var size = target.Resolution;
        var bounds = new Rectangle(0, 0, size.X, size.Y);
        var viewport = state.Viewport ?? new Viewport(size.X, size.Y);
        var clip = Rectangle.Intersect(bounds, state.ScissorRect ?? bounds);
        // The scissor lies outside the window (old layout after a resize): D3D12 draws nothing either.
        if (clip.Width <= 0 || clip.Height <= 0)
            return true;
        var page = batch.Page;
        if (target.Format != Format.R8G8B8A8_UNorm_SRgb || targetResource == null ||
            targetResource == color.Resource || targetResource == mask.Resource || size.X <= 0 || size.Y <= 0 ||
            viewport.Width <= 0 || viewport.Height <= 0 ||
            page.Stride != SpriteStride || (ulong)firstInstance + instances > UIBufferPage.ELEMENT_CAPACITY ||
            !_resources.TryUniform(upload, config, out var vertexConstants))
            return UiDrawCounts.Fallback("sprite target format, size or buffer layout");

        var buffer = _interop.GetBuffer(page.D3DResource, out ulong bufferOffset);
        if (buffer.Handle == 0)
            return UiDrawCounts.Fallback("sprite vertex buffer");
        BeginFrame();
        if (!TrySample(color, out var source) || !TrySample(mask, out var opacity) ||
            !TryAttachment(targetResource, target.Format, out var attachment))
        {
            if (!_reportedUnsupported)
            {
                _reportedUnsupported = true;
                Plugin.Log($"Vulkan sprite views unavailable: color {color.Description.Format} " +
                    $"{color.Description.Shader4ComponentMapping}, mask {mask.Description.Format} " +
                    $"{mask.Description.Shader4ComponentMapping}, target {target.Format}.");
            }
            return UiDrawCounts.Fallback(!TrySample(color, out _) ? "sprite color view" : !TrySample(mask, out _) ? "sprite mask view" : "sprite target view");
        }

        var sampler = new VkDescriptorImageInfo { sampler = _sampler };
        var writes = stackalloc VkWriteDescriptorSet[]
        {
            new() { dstBinding = 0, descriptorCount = 1, descriptorType = Descriptors[0], pBufferInfo = &vertexConstants },
            WriteImage(1, &source), WriteImage(2, &opacity), WriteImage(3, &sampler),
        };
        int variant = batch.Premultiply ? 1 : 0;
        VulkanOutputComparison comparison = null;
        if (_compare && !_compared[variant] && _frame >= 1900 && target.Name == "FinalLDRTexture")
        {
            var image = _interop.GetImage(targetResource, ResourceStates.RenderTarget, out _, out _);
            comparison = new VulkanOutputComparison(_api, _device, _instanceApi, _physical,
                batch.Premultiply ? "UI sprite premultiplied" : "UI sprite standard", image, 0,
                (uint)size.X, (uint)size.Y, attachment.imageLayout, VkPipelineStageFlags2.ColorAttachmentOutput,
                VkAccessFlags2.ColorAttachmentWrite, preserveBackground: true);
            comparison.PreserveBackground(_interop.Begin(list), restore: false);
            CheckInteropEnd(list);
            list.DrawInstanced(4, instances, 0, firstInstance);
            _compared[variant] = true;
        }
        VkCommandBuffer commands = _interop.Begin(list);
        if (comparison != null)
        {
            comparison.Copy(commands, afterNative: false);
            comparison.PreserveBackground(commands, restore: true);
        }
        var renderTarget = new VkRenderingAttachmentInfo
        {
            imageView = attachment.imageView, imageLayout = attachment.imageLayout,
            loadOp = VkAttachmentLoadOp.Load, storeOp = VkAttachmentStoreOp.Store,
        };
        var rendering = new VkRenderingInfo
        {
            renderArea = new VkRect2D(0, 0, (uint)size.X, (uint)size.Y), colorAttachmentCount = 1,
            layerCount = 1, pColorAttachments = &renderTarget,
        };
        var vkViewport = new VkViewport(viewport.X, viewport.Y, viewport.Width, viewport.Height,
            viewport.MinDepth, viewport.MaxDepth);
        var vkClip = new VkRect2D(clip.X, clip.Y, (uint)clip.Width, (uint)clip.Height);
        var blend = stackalloc float[] { 1, 1, 1, 1 };
        Barrier(commands, before: true);
        _api.vkCmdBeginRendering(commands, &rendering);
        _api.vkCmdBindPipeline(commands, VkPipelineBindPoint.Graphics, _pipelines[variant]);
        _push(commands, VkPipelineBindPoint.Graphics, _layout, 0, (uint)Descriptors.Length, writes);
        _api.vkCmdSetViewport(commands, 0, 1, &vkViewport);
        _api.vkCmdSetScissor(commands, 0, 1, &vkClip);
        _api.vkCmdSetBlendConstants(commands, blend);
        _api.vkCmdBindVertexBuffers(commands, 0, 1, &buffer, &bufferOffset);
        _api.vkCmdDraw(commands, 4, instances, 0, firstInstance);
        _api.vkCmdEndRendering(commands);
        comparison?.Copy(commands, afterNative: true);
        Barrier(commands, before: false);
        CheckInteropEnd(list);
        if (++_recorded[variant] is 1 or 100 or 10000)
            Plugin.Log($"Vulkan UI sprite draws ({(batch.Premultiply ? "premultiplied" : "standard")}): " +
                $"{_recorded[variant]}, last batch {instances} sprites at instance {firstInstance}.");
        return true;
    }

    private void CheckInteropEnd(ID3D12GraphicsCommandList list)
    {
        int status = _interop.End(list);
        if (status < 0)
            Plugin.Log($"Ending Vulkan sprite interop returned 0x{status:X8}.");
    }

    private void BeginFrame()
    {
        int frame = CoreSystems.FrameSpan.FrameId;
        if (_frame == frame)
            return;
        _frame = frame;
        _sampled.Clear();
        _attachments.Clear();
        _views = new VulkanResourceBindings.ViewLifetime(_api, _device);
        CoreSystems.GPUResourcePool.DelayedDisposeNonpooled(_views);
    }

    private bool TrySample(ManagedVulkanTextures.Texture texture, out VkDescriptorImageInfo info)
    {
        info = default;
        var description = texture.Description;
        var resource = texture.Resource;
        if (resource == null || resource.NativePointer == 0)
            return false;
        var key = (resource.NativePointer, description.Format, description.Texture2D.MostDetailedMip,
            description.Texture2D.MipLevels);
        if (_sampled.TryGetValue(key, out info))
            return true;
        if (!_resources.TrySample(_views, resource, description, ResourceStates.Common, out info))
            return false;
        _sampled.Add(key, info);
        return true;
    }

    private bool TryAttachment(ID3D12Resource resource, Format format, out VkDescriptorImageInfo info)
    {
        if (_attachments.TryGetValue(resource.NativePointer, out info))
            return true;
        if (!_resources.TryImage(_views, resource, format, ResourceStates.RenderTarget, 0, 1,
            VkImageUsageFlags.ColorAttachment, out info))
            return false;
        _attachments.Add(resource.NativePointer, info);
        return true;
    }

    private static VkWriteDescriptorSet WriteImage(uint binding, VkDescriptorImageInfo* info) =>
        new() { dstBinding = binding, descriptorCount = 1, descriptorType = Descriptors[binding], pImageInfo = info };

    private void Barrier(VkCommandBuffer commands, bool before)
    {
        const VkPipelineStageFlags2 render = VkPipelineStageFlags2.VertexInput | VkPipelineStageFlags2.VertexShader |
            VkPipelineStageFlags2.FragmentShader | VkPipelineStageFlags2.ColorAttachmentOutput;
        const VkPipelineStageFlags2 color = VkPipelineStageFlags2.ColorAttachmentOutput;
        const VkPipelineStageFlags2 all = VkPipelineStageFlags2.AllCommands;
        const VkAccessFlags2 memory = VkAccessFlags2.MemoryRead | VkAccessFlags2.MemoryWrite;
        if (VkStandalone.Enabled && !before)
            return; // Render12's next state request covers the target
        var barrier = new VkMemoryBarrier2
        {
            srcStageMask = before ? all : color, dstStageMask = before ? render : all,
            srcAccessMask = before ? memory : VkAccessFlags2.ColorAttachmentWrite,
            dstAccessMask = before ? VkAccessFlags2.VertexAttributeRead | VkAccessFlags2.UniformRead |
                VkAccessFlags2.ShaderSampledRead | VkAccessFlags2.ColorAttachmentRead | VkAccessFlags2.ColorAttachmentWrite : memory,
        };
        // Render12's states cover the inputs, so only blending over the previous draw is left.
        if (VkStandalone.Enabled)
            barrier = new VkMemoryBarrier2
            {
                srcStageMask = color, dstStageMask = color, srcAccessMask = VkAccessFlags2.ColorAttachmentWrite,
                dstAccessMask = VkAccessFlags2.ColorAttachmentRead | VkAccessFlags2.ColorAttachmentWrite,
            };
        var dependency = new VkDependencyInfo { memoryBarrierCount = 1, pMemoryBarriers = &barrier };
        _api.vkCmdPipelineBarrier2(commands, &dependency);
    }

    private void CreateLayout()
    {
        var bindings = stackalloc VkDescriptorSetLayoutBinding[Descriptors.Length];
        for (uint i = 0; i < Descriptors.Length; i++)
            bindings[i] = new VkDescriptorSetLayoutBinding
            {
                binding = i, descriptorType = Descriptors[i], descriptorCount = 1,
                stageFlags = i == 0 ? VkShaderStageFlags.Vertex : VkShaderStageFlags.Fragment,
            };
        var info = new VkDescriptorSetLayoutCreateInfo
        {
            flags = VkDescriptorSetLayoutCreateFlags.PushDescriptor |
                (_descriptorBuffer ? VkDescriptorSetLayoutCreateFlags.DescriptorBufferEXT : 0),
            bindingCount = (uint)Descriptors.Length, pBindings = bindings,
        };
        Check(_api.vkCreateDescriptorSetLayout(_device, &info, null, out _descriptors), "create sprite descriptor layout");
        var descriptors = _descriptors;
        var layout = new VkPipelineLayoutCreateInfo { setLayoutCount = 1, pSetLayouts = &descriptors };
        Check(_api.vkCreatePipelineLayout(_device, &layout, null, out _layout), "create sprite pipeline layout");
        var sampler = new VkSamplerCreateInfo
        {
            magFilter = VkFilter.Linear, minFilter = VkFilter.Linear, mipmapMode = VkSamplerMipmapMode.Linear,
            addressModeU = VkSamplerAddressMode.ClampToEdge, addressModeV = VkSamplerAddressMode.ClampToEdge,
            addressModeW = VkSamplerAddressMode.ClampToEdge, maxLod = Vulkan.VK_LOD_CLAMP_NONE,
        };
        Check(_api.vkCreateSampler(_device, &sampler, null, out _sampler), "create sprite sampler");
    }

    private void CreatePipelines()
    {
        string root = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../VRage/GameData/Engine/Shaders"));
        string primitives = Path.Combine(root, "Primitives");
        string scratch = Directory.CreateTempSubdirectory("se2vk-sprites-").FullName;
        VkShaderModule vertex = default;
        try
        {
            var compiler = new SpirvCompiler(root, scratch);
            string[] bindings = { "-spirv", "-fspv-target-env=vulkan1.3", "-fvk-use-dx-layout",
                "-fvk-t-shift", "1", "0", "-fvk-s-shift", "1", "0" };
            vertex = Compile(compiler, Path.Combine(primitives, "SpritesVertex.hlsl"), "__VertexShader",
                ShaderStage.Vertex, Array.Empty<(string, string)>(), [..bindings, "-fvk-invert-y"]);

            string pixel = File.ReadAllText(Path.Combine(primitives, "SpritesPixel.hlsl"));
            const string readColor = "    Texture2D<float4> colorTexture = GetTexture(PixelConstants.TextureIndex);";
            const string readMask = "GetTexture(PixelConstants.MaskTextureIndex)";
            const string signature = "void __PixelShader";
            if (!pixel.Contains(readColor, StringComparison.Ordinal) || !pixel.Contains(readMask, StringComparison.Ordinal))
                throw new NotSupportedException("The game's sprite texture lookups changed.");
            string file = Path.Combine(scratch, "SpritesPixel.hlsl");
            File.WriteAllText(file, pixel.Replace(readColor, "", StringComparison.Ordinal)
                .Replace(readMask, "spriteMask", StringComparison.Ordinal)
                .Replace(signature, "Texture2D<float4> colorTexture : register(t0);\n" +
                    "Texture2D<float4> spriteMask : register(t1);\n\n" + signature, StringComparison.Ordinal));

            var instance = new VkVertexInputBindingDescription { binding = 0, stride = SpriteStride, inputRate = VkVertexInputRate.Instance };
            var attributes = stackalloc VkVertexInputAttributeDescription[4];
            for (uint i = 0; i < 4; i++)
                attributes[i] = new VkVertexInputAttributeDescription
                {
                    location = i, binding = 0, offset = i * 8,
                    format = i == 3 ? VkFormat.R8G8B8A8Unorm : VkFormat.R16G16B16A16Sfloat,
                };
            var input = new VkPipelineVertexInputStateCreateInfo
            {
                vertexBindingDescriptionCount = 1, pVertexBindingDescriptions = &instance,
                vertexAttributeDescriptionCount = 4, pVertexAttributeDescriptions = attributes,
            };
            for (int i = 0; i < _pipelines.Length; i++)
            {
                (string, string)[] defines = i == 1 ? [("PREMULTIPLY_ALPHA", null)] : [];
                VkShaderModule fragment = Compile(compiler, file, "__PixelShader", ShaderStage.Pixel,
                    defines, [..bindings, "-I", primitives]);
                try
                {
                    _pipelines[i] = VulkanQuadPipeline.Create(_api, _device, VkFormat.R8G8B8A8Srgb,
                        BlendState.PremultipliedAlpha, vertex, fragment, _layout, _descriptorBuffer, input);
                }
                finally { _api.vkDestroyShaderModule(_device, fragment, null); }
            }
        }
        finally
        {
            _api.vkDestroyShaderModule(_device, vertex, null);
            Directory.Delete(scratch, recursive: true);
        }
    }

    private VkShaderModule Compile(SpirvCompiler compiler, string file, string entry, ShaderStage stage,
        (string, string)[] defines, string[] bindings)
    {
        var (spirv, errors) = compiler.Compile(file, entry, stage, defines, "6_1", bindings);
        if (spirv == null)
            throw new InvalidOperationException(errors);
        fixed (byte* code = spirv)
        {
            var info = new VkShaderModuleCreateInfo { pCode = (uint*)code, codeSize = (nuint)spirv.Length };
            Check(_api.vkCreateShaderModule(_device, &info, null, out var module), "create sprite shader module");
            return module;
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

    private static void Check(VkResult result, string operation)
    {
        if (result != VkResult.Success)
            throw new InvalidOperationException($"Could not {operation}: {result}.");
    }
}
