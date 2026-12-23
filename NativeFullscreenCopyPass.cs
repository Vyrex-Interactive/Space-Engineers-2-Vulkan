using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using Keen.VRage.Render12.Core;
using Keen.VRage.Render12.Resources.BindableBuffers;
using Keen.VRage.Render12.Resources.PipelineStates;
using Keen.VRage.Render12.Resources.Views;
using Keen.VRage.Render12.Utils;
using SE2VK.Shaders;
using Vortice.Direct3D12;
using Vortice.Mathematics;
using Vortice.Vulkan;

namespace SE2VK;

internal sealed unsafe class NativeFullscreenCopyPass : IDisposable
{
    private const int NormalizationBytes = 16;
    private static readonly (uint, VkDescriptorType)[] DrawBindings =
    {
        (0, VkDescriptorType.UniformBuffer), (1, VkDescriptorType.SampledImage), (2, VkDescriptorType.SampledImage),
        (3, VkDescriptorType.StorageBuffer), (9, VkDescriptorType.Sampler), (10, VkDescriptorType.Sampler),
    };
    private static readonly (uint, VkDescriptorType)[] PreprocessBindings =
    {
        (0, VkDescriptorType.UniformBuffer), (8, VkDescriptorType.SampledImage), (4, VkDescriptorType.StorageBuffer),
    };
    private readonly Vkd3dInterop _interop;
    private readonly VkDevice _device;
    private readonly VkDeviceApi _api;
    private readonly VkInstanceApi _instanceApi;
    private readonly VkPhysicalDevice _physical;
    private readonly VulkanResourceBindings _resources;
    private readonly bool _descriptorBuffer;
    private readonly delegate* unmanaged<VkCommandBuffer, VkPipelineBindPoint, VkPipelineLayout, uint, uint,
        VkWriteDescriptorSet*, void> _pushDescriptors;
    private readonly Dictionary<(VkFormat, BlendState), VkPipeline> _drawPipelines = new();
    private readonly HashSet<string> _loggedTargets = new();
    private readonly HashSet<(bool Normalize, int Width, int Height)> _compared = new();
    private readonly bool _compare = Environment.GetEnvironmentVariable("SE2VK_FULLSCREEN_COPY_TEST") == "1";
    private VkDescriptorSetLayout _drawDescriptors, _preprocessDescriptors;
    private VkPipelineLayout _drawLayout, _preprocessLayout;
    private VkShaderModule _vertex, _fragment;
    private VkPipeline _preprocess;
    private VkSampler _point, _linear;
    private bool _reportedPreprocess;

    internal NativeFullscreenCopyPass(ID3D12Device device)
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
                _pushDescriptors = (delegate* unmanaged<VkCommandBuffer, VkPipelineBindPoint, VkPipelineLayout, uint,
                    uint, VkWriteDescriptorSet*, void>)instanceApi.vkGetDeviceProcAddr(native, name).Value;
            var (buffers, push) = _interop.GetDescriptorBufferMode();
            _descriptorBuffer = buffers;
            var descriptorProperties = new VkPhysicalDeviceDescriptorBufferPropertiesEXT();
            var properties = new VkPhysicalDeviceProperties2 { pNext = buffers ? &descriptorProperties : null };
            instanceApi.vkGetPhysicalDeviceProperties2(physical, &properties);
            if (_pushDescriptors == null || (buffers && (!push || !descriptorProperties.bufferlessPushDescriptors)))
                throw new NotSupportedException("The fullscreen copy requires bufferless Vulkan push descriptors.");
            _resources = new VulkanResourceBindings(_interop, _api, _device, properties.properties.limits);
            _drawLayout = CreateLayout(DrawBindings, VkShaderStageFlags.Fragment, out _drawDescriptors);
            _preprocessLayout = CreateLayout(PreprocessBindings, VkShaderStageFlags.Compute, out _preprocessDescriptors);
            _point = CreateSampler(VkFilter.Nearest, VkSamplerMipmapMode.Nearest);
            _linear = CreateSampler(VkFilter.Linear, VkSamplerMipmapMode.Linear);
            CompileShaders();
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    internal bool TryDraw(ID3D12GraphicsCommandList list, LiveFullscreenCopyPatch.Invocation inputs,
        in GraphicsState state, TransientUploadMemory upload, TransientConstantBuffer config,
        IStructuredBufferView data, Color4? blendFactor)
    {
        var target = inputs.Destination;
        var resource = target.AutoResourceState?.D3DResource;
        if (resource == null || resource == inputs.Source.D3DResource || resource == inputs.Opacity?.D3DResource)
            return false;
        var size = target.Resolution;
        var bounds = new Rectangle(0, 0, size.X, size.Y);
        var rect = Rectangle.Intersect(bounds, state.ScissorRect ?? bounds);
        var viewport = state.Viewport ?? new Viewport(size.X, size.Y);
        var description = Vkd3dInterop.GetDescription(resource);
        if (size.X <= 0 || size.Y <= 0 || rect.IsEmpty || viewport.Width <= 0 || viewport.Height <= 0 ||
            description.Width != (uint)size.X || description.Height != (uint)size.Y)
            return false;

        var (structured, offset) = data.D3DResourceExt;
        if (offset < 0 || data.Stride != NormalizationBytes || data.ElementCount < 1 ||
            !_resources.TryUniform(upload, config, out var uniform) ||
            !_resources.TryStorage(structured, (ulong)offset, NormalizationBytes, out var normalization))
            return false;

        var views = new VulkanResourceBindings.ViewLifetime(_api, _device);
        bool queued = false;
        try
        {
            if (!TrySample(views, inputs.Source, ResourceStates.PixelShaderResource, out var source) ||
                !_resources.TryImage(views, resource, target.Format, ResourceStates.RenderTarget,
                    0, 1, VkImageUsageFlags.ColorAttachment, out var destination))
                return false;

            // The shader samples the second image only when the game enables opacity compositing.
            var opacity = source;
            if (inputs.Opacity != null &&
                !TrySample(views, inputs.Opacity, ResourceStates.PixelShaderResource, out opacity))
                return false;

            var format = VulkanResourceBindings.FormatForView(target.Format, VkFormat.Undefined);
            if (format == VkFormat.Undefined)
                return false;
            var pipeline = GetDrawPipeline(format, inputs.Blend);
            var point = new VkDescriptorImageInfo { sampler = _point };
            var linear = new VkDescriptorImageInfo { sampler = _linear };
            var writes = stackalloc VkWriteDescriptorSet[]
            {
                BufferWrite(DrawBindings[0], &uniform),
                ImageWrite(DrawBindings[1], &source),
                ImageWrite(DrawBindings[2], &opacity),
                BufferWrite(DrawBindings[3], &normalization),
                ImageWrite(DrawBindings[4], &point),
                ImageWrite(DrawBindings[5], &linear),
            };
            CoreSystems.GPUResourcePool.DelayedDisposeNonpooled(views);
            queued = true;

            VulkanOutputComparison comparison = null;
            if (_compare && inputs.Blend == BlendState.Opaque && rect == bounds &&
                format is VkFormat.R8G8B8A8Unorm or VkFormat.R8G8B8A8Srgb &&
                _compared.Add((inputs.Normalize, size.X, size.Y)))
            {
                VkImage image = _interop.GetImage(resource, ResourceStates.RenderTarget, out _, out _);
                string label = inputs.Normalize ? "Fullscreen normalized copy" : "Fullscreen copy";
                comparison = new VulkanOutputComparison(_api, _device, _instanceApi, _physical, label,
                    image, 0, (uint)size.X, (uint)size.Y, destination.imageLayout,
                    VkPipelineStageFlags2.ColorAttachmentOutput, VkAccessFlags2.ColorAttachmentWrite);
                list.DrawInstanced(4, 1, 0, 0);
            }
            VkCommandBuffer commands = _interop.Begin(list);
            comparison?.Copy(commands, afterNative: false);
            const VkPipelineStageFlags2 rasterStages = VkPipelineStageFlags2.FragmentShader | VkPipelineStageFlags2.ColorAttachmentOutput;
            const VkAccessFlags2 rasterAccess = VkAccessFlags2.UniformRead | VkAccessFlags2.ShaderSampledRead |
                VkAccessFlags2.ShaderStorageRead | VkAccessFlags2.ColorAttachmentRead | VkAccessFlags2.ColorAttachmentWrite;
            Barrier(commands, VkPipelineStageFlags2.AllCommands, VkAccessFlags2.MemoryRead | VkAccessFlags2.MemoryWrite,
                rasterStages, rasterAccess);

            var attachment = new VkRenderingAttachmentInfo
            {
                imageView = destination.imageView, imageLayout = destination.imageLayout,
                loadOp = VkAttachmentLoadOp.Load, storeOp = VkAttachmentStoreOp.Store,
            };
            var rendering = new VkRenderingInfo
            {
                renderArea = new VkRect2D(0, 0, (uint)size.X, (uint)size.Y), layerCount = 1,
                colorAttachmentCount = 1, pColorAttachments = &attachment,
            };
            var nativeViewport = new VkViewport(viewport.X, viewport.Y, viewport.Width, viewport.Height,
                viewport.MinDepth, viewport.MaxDepth);
            var scissor = new VkRect2D(rect.X, rect.Y, (uint)rect.Width, (uint)rect.Height);
            Color4 factor = blendFactor ?? new Color4(1, 1, 1, 1);
            var blend = stackalloc float[] { factor.R, factor.G, factor.B, factor.A };
            _api.vkCmdBeginRendering(commands, &rendering);
            _api.vkCmdBindPipeline(commands, VkPipelineBindPoint.Graphics, pipeline);
            _pushDescriptors(commands, VkPipelineBindPoint.Graphics, _drawLayout, 0, (uint)DrawBindings.Length, writes);
            _api.vkCmdSetViewport(commands, 0, 1, &nativeViewport);
            _api.vkCmdSetScissor(commands, 0, 1, &scissor);
            _api.vkCmdSetBlendConstants(commands, blend);
            _api.vkCmdDraw(commands, 4, 1, 0, 0);
            _api.vkCmdEndRendering(commands);
            comparison?.Copy(commands, afterNative: true);
            Barrier(commands, VkPipelineStageFlags2.ColorAttachmentOutput, VkAccessFlags2.ColorAttachmentWrite,
                VkPipelineStageFlags2.AllCommands, VkAccessFlags2.MemoryRead | VkAccessFlags2.MemoryWrite);
            ReportEnd(list);
            if (_loggedTargets.Add(target.Name))
                Plugin.Log($"Vulkan fullscreen copy: {inputs.Source.Name} → {target.Name}, {size}, {format}, {inputs.Blend}.");
            return true;
        }
        finally
        {
            if (!queued)
                views.GPUDispose();
        }
    }

    internal bool TryPreprocess(ID3D12GraphicsCommandList list, ITexture2DView input, TransientUploadMemory upload,
        TransientConstantBuffer config, IRWStructuredBufferView data)
    {
        if (data.Stride != NormalizationBytes || data.ElementCount < 1 ||
            !_resources.TryUniform(upload, config, out var uniform) ||
            !_resources.TryStorage(data.D3DResource, data.ByteOffset, NormalizationBytes, out var output))
            return false;

        var views = new VulkanResourceBindings.ViewLifetime(_api, _device);
        bool queued = false;
        try
        {
            if (!TrySample(views, input, ResourceStates.NonPixelShaderResource, out var source))
                return false;
            var writes = stackalloc VkWriteDescriptorSet[]
            {
                BufferWrite(PreprocessBindings[0], &uniform),
                ImageWrite(PreprocessBindings[1], &source),
                BufferWrite(PreprocessBindings[2], &output),
            };
            CoreSystems.GPUResourcePool.DelayedDisposeNonpooled(views);
            queued = true;
            VulkanOutputComparison comparison = null;
            if (_compare && !_reportedPreprocess)
            {
                comparison = new VulkanOutputComparison(_api, _device, _instanceApi, _physical,
                    "Fullscreen normalization reduction", output.buffer, output.offset);
                list.Dispatch(1, 1, 1);
            }
            VkCommandBuffer commands = _interop.Begin(list);
            comparison?.Copy(commands, afterNative: false);
            Barrier(commands, VkPipelineStageFlags2.AllCommands, VkAccessFlags2.MemoryRead | VkAccessFlags2.MemoryWrite,
                VkPipelineStageFlags2.ComputeShader,
                VkAccessFlags2.UniformRead | VkAccessFlags2.ShaderSampledRead | VkAccessFlags2.ShaderStorageWrite);
            _api.vkCmdBindPipeline(commands, VkPipelineBindPoint.Compute, _preprocess);
            _pushDescriptors(commands, VkPipelineBindPoint.Compute, _preprocessLayout, 0, (uint)PreprocessBindings.Length, writes);
            _api.vkCmdDispatch(commands, 1, 1, 1);
            comparison?.Copy(commands, afterNative: true);
            Barrier(commands, VkPipelineStageFlags2.ComputeShader, VkAccessFlags2.ShaderStorageWrite,
                VkPipelineStageFlags2.AllCommands, VkAccessFlags2.MemoryRead | VkAccessFlags2.MemoryWrite);
            ReportEnd(list);
            if (!_reportedPreprocess)
            {
                _reportedPreprocess = true;
                Plugin.Log($"Vulkan fullscreen copy normalization dispatched for {input.Name}.");
            }
            return true;
        }
        finally
        {
            if (!queued)
                views.GPUDispose();
        }
    }

    private bool TrySample(VulkanResourceBindings.ViewLifetime views, ITexture2DView texture, ResourceStates state,
        out VkDescriptorImageInfo image) =>
        _resources.TrySample(views, texture.D3DResource, texture.D3DSRVDescription, state, out image);

    private static VkWriteDescriptorSet BufferWrite((uint Binding, VkDescriptorType Type) binding, VkDescriptorBufferInfo* buffer) =>
        new() { dstBinding = binding.Binding, descriptorType = binding.Type, descriptorCount = 1, pBufferInfo = buffer };

    private static VkWriteDescriptorSet ImageWrite((uint Binding, VkDescriptorType Type) binding, VkDescriptorImageInfo* image) =>
        new() { dstBinding = binding.Binding, descriptorType = binding.Type, descriptorCount = 1, pImageInfo = image };

    private void Barrier(VkCommandBuffer commands, VkPipelineStageFlags2 from, VkAccessFlags2 writes,
        VkPipelineStageFlags2 to, VkAccessFlags2 reads)
    {
        var barrier = new VkMemoryBarrier2 { srcStageMask = from, srcAccessMask = writes, dstStageMask = to, dstAccessMask = reads };
        var dependency = new VkDependencyInfo { memoryBarrierCount = 1, pMemoryBarriers = &barrier };
        _api.vkCmdPipelineBarrier2(commands, &dependency);
    }

    private void ReportEnd(ID3D12GraphicsCommandList list)
    {
        int status = _interop.End(list);
        if (status < 0)
            Plugin.Log($"Ending Vulkan fullscreen copy interop returned 0x{status:X8}.");
    }

    private VkPipelineLayout CreateLayout((uint Binding, VkDescriptorType Type)[] bindings, VkShaderStageFlags stage,
        out VkDescriptorSetLayout descriptors)
    {
        var slots = stackalloc VkDescriptorSetLayoutBinding[bindings.Length];
        for (int i = 0; i < bindings.Length; i++)
            slots[i] = new VkDescriptorSetLayoutBinding
            {
                binding = bindings[i].Binding, descriptorType = bindings[i].Type, descriptorCount = 1, stageFlags = stage,
            };
        var info = new VkDescriptorSetLayoutCreateInfo
        {
            flags = VkDescriptorSetLayoutCreateFlags.PushDescriptor |
                (_descriptorBuffer ? VkDescriptorSetLayoutCreateFlags.DescriptorBufferEXT : 0),
            bindingCount = (uint)bindings.Length, pBindings = slots,
        };
        Check(_api.vkCreateDescriptorSetLayout(_device, &info, null, out descriptors), "create copy descriptors");
        var set = descriptors;
        var layout = new VkPipelineLayoutCreateInfo { setLayoutCount = 1, pSetLayouts = &set };
        Check(_api.vkCreatePipelineLayout(_device, &layout, null, out var pipelineLayout), "create copy pipeline layout");
        return pipelineLayout;
    }

    private VkSampler CreateSampler(VkFilter filter, VkSamplerMipmapMode mip)
    {
        var info = new VkSamplerCreateInfo
        {
            magFilter = filter, minFilter = filter, mipmapMode = mip,
            addressModeU = VkSamplerAddressMode.ClampToEdge, addressModeV = VkSamplerAddressMode.ClampToEdge,
            addressModeW = VkSamplerAddressMode.ClampToEdge, maxLod = Vulkan.VK_LOD_CLAMP_NONE,
        };
        Check(_api.vkCreateSampler(_device, &info, null, out var sampler), "create a copy sampler");
        return sampler;
    }

    private void CompileShaders()
    {
        string root = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../VRage/GameData/Engine/Shaders"));
        string scratch = Directory.CreateTempSubdirectory("se2vk-fullscreen-copy-").FullName;
        VkShaderModule compute = default;
        try
        {
            var compiler = new SpirvCompiler(root, scratch);
            string[] bindings =
            {
                "-spirv", "-fspv-target-env=vulkan1.3", "-fvk-use-dx-layout",
                "-fvk-t-shift", "1", "0", "-fvk-u-shift", "4", "0", "-fvk-s-shift", "8", "0",
            };
            _vertex = Compile(compiler, root, "ScreenSpaceVertexShader.hlsl", "__VertexShader", ShaderStage.Vertex,
                Array.Empty<(string, string)>(), [..bindings, "-fvk-invert-y"]);
            _fragment = Compile(compiler, root, "PostProcess/Copy.hlsl", "__PixelShader", ShaderStage.Pixel,
                new (string, string)[] { ("POSTPROCESS_ENABLED", null) }, bindings);
            compute = Compile(compiler, root, "PostProcess/CopyPreprocess.hlsl", "__ComputeShader", ShaderStage.Compute,
                new[] { ("THREAD_GROUP_SIZE", "16") }, bindings);
            fixed (byte* entry = "__ComputeShader\0"u8)
            {
                var info = new VkComputePipelineCreateInfo
                {
                    flags = _descriptorBuffer ? VkPipelineCreateFlags.DescriptorBufferEXT : 0,
                    layout = _preprocessLayout,
                    stage = new VkPipelineShaderStageCreateInfo { stage = VkShaderStageFlags.Compute, module = compute, pName = entry },
                };
                VkPipeline pipeline;
                Check(_api.vkCreateComputePipelines(_device, default, 1, &info, null, &pipeline), "create copy normalization pipeline");
                _preprocess = pipeline;
            }
        }
        finally
        {
            _api.vkDestroyShaderModule(_device, compute, null);
            Directory.Delete(scratch, recursive: true);
        }
    }

    private VkShaderModule Compile(SpirvCompiler compiler, string root, string shader, string entry, ShaderStage stage,
        (string, string)[] defines, string[] bindings)
    {
        var (spirv, errors) = compiler.Compile(Path.Combine(root, shader), entry, stage, defines, "6_1", bindings);
        if (spirv == null)
            throw new InvalidOperationException(errors);
        fixed (byte* code = spirv)
        {
            var info = new VkShaderModuleCreateInfo { pCode = (uint*)code, codeSize = (nuint)spirv.Length };
            Check(_api.vkCreateShaderModule(_device, &info, null, out var module), "create copy shader module");
            return module;
        }
    }

    private VkPipeline GetDrawPipeline(VkFormat format, BlendState state)
    {
        if (_drawPipelines.TryGetValue((format, state), out var pipeline))
            return pipeline;
        pipeline = VulkanQuadPipeline.Create(_api, _device, format, state, _vertex, _fragment,
            _drawLayout, _descriptorBuffer, new VkPipelineVertexInputStateCreateInfo());
        _drawPipelines.Add((format, state), pipeline);
        return pipeline;
    }

    public void Dispose()
    {
        if (_api != null)
        {
            foreach (var pipeline in _drawPipelines.Values)
                _api.vkDestroyPipeline(_device, pipeline, null);
            _api.vkDestroyPipeline(_device, _preprocess, null);
            _api.vkDestroyShaderModule(_device, _vertex, null);
            _api.vkDestroyShaderModule(_device, _fragment, null);
            _api.vkDestroySampler(_device, _point, null);
            _api.vkDestroySampler(_device, _linear, null);
            _api.vkDestroyPipelineLayout(_device, _drawLayout, null);
            _api.vkDestroyPipelineLayout(_device, _preprocessLayout, null);
            _api.vkDestroyDescriptorSetLayout(_device, _drawDescriptors, null);
            _api.vkDestroyDescriptorSetLayout(_device, _preprocessDescriptors, null);
        }
        _interop.Dispose();
    }

    private static void Check(VkResult result, string operation)
    {
        if (result != VkResult.Success)
            throw new InvalidOperationException($"Could not {operation}: {result}.");
    }
}
