using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using Keen.VRage.Render12.Core;
using Keen.VRage.Render12.Resources.BindableBuffers;
using Keen.VRage.Render12.Resources.PipelineStates;
using Keen.VRage.Render12.UIStage.Buffers;
using Keen.VRage.Render12.Resources.Views;
using SE2VK.Shaders;
using Vortice.Direct3D12;
using Vortice.DXGI;
using Vortice.Mathematics;
using Vortice.Vulkan;

namespace SE2VK;

internal sealed unsafe class NativeVectorPass : IDisposable
{
    private const uint VertexStride = 68;
    private static readonly VkDescriptorType[] Descriptors =
        { VkDescriptorType.UniformBuffer, VkDescriptorType.SampledImage, VkDescriptorType.SampledImage };
    private readonly Vkd3dInterop _interop;
    private readonly VkDevice _device;
    private readonly VkDeviceApi _api;
    private readonly VkInstanceApi _instanceApi;
    private readonly VkPhysicalDevice _physical;
    private readonly VulkanResourceBindings _resources;
    private readonly bool _descriptorBuffer;
    private readonly string _shaderRoot;
    private readonly delegate* unmanaged<VkCommandBuffer, VkPipelineBindPoint, VkPipelineLayout, uint, uint,
        VkWriteDescriptorSet*, void> _push;
    private readonly ulong[] _recorded = new ulong[4];
    private readonly int[] _compared = new int[4];
    private readonly bool _compare = Environment.GetEnvironmentVariable("SE2VK_VECTOR_COMPARE") == "1";
    private bool _reportedUnsupported;
    private VkDescriptorSetLayout _descriptors;
    private VkPipelineLayout _layout;
    private int _frame = int.MinValue;
    private VulkanResourceBindings.ViewLifetime _views;
    private readonly Dictionary<(nint, Format, uint, uint), VkDescriptorImageInfo> _sampled = new();
    private readonly Dictionary<(nint, Format), VkDescriptorImageInfo> _attachments = new();
    private readonly Dictionary<(LiveVectorPatch.Variant, uint), VkPipeline> _pipelinesByStride = new();
    private readonly PassCreation[] _creations = [new(), new(), new(), new()];

    internal NativeVectorPass(ID3D12Device device)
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
                throw new NotSupportedException("Vector UI requires bufferless Vulkan push descriptors.");
            _resources = new VulkanResourceBindings(_interop, _api, _device, properties.properties.limits);
            CreateLayout();
            _shaderRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../VRage/GameData/Engine/Shaders"));
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    internal bool TryDraw(ID3D12GraphicsCommandList list, LiveVectorPatch.Batch batch, in GraphicsState state,
        PersistentConstantBuffer config, ITexture2DView curve, ITexture2DView band,
        uint indices, uint firstIndex, int firstVertex)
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
        var format = batch.Variant == LiveVectorPatch.Variant.Coverage ? Format.R8G8B8A8_UNorm : Format.R8G8B8A8_UNorm_SRgb;
        if (target.Format != format || targetResource == null || size.X <= 0 || size.Y <= 0 ||
            viewport.Width <= 0 || viewport.Height <= 0 ||
            batch.Vertex.Stride < VertexStride || batch.Index.Stride is not (2 or 4) ||
            (ulong)firstIndex + indices > UIBufferPage.ELEMENT_CAPACITY ||
            !_resources.TryUniform(config, out var vertexConstants))
            return UiDrawCounts.Fallback("vector target format, size or buffer layout");

        var vertexBuffer = _interop.GetBuffer(batch.Vertex.D3DResource, out ulong vertexOffset);
        var indexBuffer = _interop.GetBuffer(batch.Index.D3DResource, out ulong indexOffset);
        if (vertexBuffer.Handle == 0 || indexBuffer.Handle == 0)
            return UiDrawCounts.Fallback("vector vertex or index buffer");
        BeginFrame();
        if (!TrySample(curve, out var curvature) || !TrySample(band, out var bands) ||
            !TryAttachment(targetResource, target.Format, out var attachment))
        {
            if (!_reportedUnsupported)
            {
                _reportedUnsupported = true;
                Plugin.Log($"Vulkan vector views unavailable: curve {curve.D3DSRVDescription.Format}, " +
                    $"band {band.D3DSRVDescription.Format}, target {target.Format}.");
            }
            return UiDrawCounts.Fallback(!TrySample(curve, out _) ? "vector curve view" : !TrySample(band, out _) ? "vector band view" : "vector target view");
        }

        var writes = stackalloc VkWriteDescriptorSet[]
        {
            new() { dstBinding = 0, descriptorCount = 1, descriptorType = Descriptors[0], pBufferInfo = &vertexConstants },
            WriteImage(1, &curvature), WriteImage(2, &bands),
        };
        int variant = (int)batch.Variant;
        if (!_pipelinesByStride.TryGetValue((batch.Variant, (uint)batch.Vertex.Stride), out var pipeline))
        {
            if (TryCreatePipeline(batch.Variant, (uint)batch.Vertex.Stride) is not { } created)
                return UiDrawCounts.Fallback("vector pipeline disabled by an error");
            pipeline = created;
        }
        VulkanOutputComparison comparison = null;
        if (_compare && _compared[variant] < 3 && indices >= 24 && (target.Name == "FinalLDRTexture" || batch.Variant == LiveVectorPatch.Variant.Coverage))
        {
            var image = _interop.GetImage(targetResource, ResourceStates.RenderTarget, out _, out _);
            comparison = new VulkanOutputComparison(_api, _device, _instanceApi, _physical,
                $"UI vector {batch.Variant}", image, 0, (uint)size.X, (uint)size.Y, attachment.imageLayout,
                VkPipelineStageFlags2.ColorAttachmentOutput, VkAccessFlags2.ColorAttachmentWrite, preserveBackground: true);
            comparison.PreserveBackground(_interop.Begin(list), restore: false);
            CheckInteropEnd(list);
            list.DrawIndexedInstanced(indices, 1, firstIndex, firstVertex, 0);
            _compared[variant]++;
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
        _api.vkCmdBindPipeline(commands, VkPipelineBindPoint.Graphics, pipeline);
        _push(commands, VkPipelineBindPoint.Graphics, _layout, 0, (uint)Descriptors.Length, writes);
        _api.vkCmdSetViewport(commands, 0, 1, &vkViewport);
        _api.vkCmdSetScissor(commands, 0, 1, &vkClip);
        _api.vkCmdSetBlendConstants(commands, blend);
        _api.vkCmdBindVertexBuffers(commands, 0, 1, &vertexBuffer, &vertexOffset);
        _api.vkCmdBindIndexBuffer(commands, indexBuffer, indexOffset, batch.Index.Stride == 2 ? VkIndexType.Uint16 : VkIndexType.Uint32);
        _api.vkCmdDrawIndexed(commands, indices, 1, firstIndex, firstVertex, 0);
        _api.vkCmdEndRendering(commands);
        comparison?.Copy(commands, afterNative: true);
        Barrier(commands, before: false);
        CheckInteropEnd(list);
        if (++_recorded[variant] is 1 or 100 or 10000)
            Plugin.Log($"Vulkan UI vector draws ({batch.Variant}): {_recorded[variant]}, last batch {indices} indices.");
        return true;
    }

    private void CheckInteropEnd(ID3D12GraphicsCommandList list)
    {
        int status = _interop.End(list);
        if (status < 0)
            Plugin.Log($"Ending Vulkan vector interop returned 0x{status:X8}.");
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

    private bool TrySample(ITexture2DView texture, out VkDescriptorImageInfo info)
    {
        info = default;
        var description = texture.D3DSRVDescription;
        var resource = texture.D3DResource;
        if (resource == null || resource.NativePointer == 0)
            return false;
        var key = (resource.NativePointer, description.Format, description.Texture2D.MostDetailedMip,
            description.Texture2D.MipLevels);
        if (_sampled.TryGetValue(key, out info))
            return true;
        var readState = texture.AutoResourceState == null ? ResourceStates.Common : ResourceStates.PixelShaderResource;
        if (!_resources.TrySample(_views, resource, description, readState, out info))
            return false;
        _sampled.Add(key, info);
        return true;
    }

    private bool TryAttachment(ID3D12Resource resource, Format format, out VkDescriptorImageInfo info)
    {
        if (_attachments.TryGetValue((resource.NativePointer, format), out info))
            return true;
        if (!_resources.TryImage(_views, resource, format, ResourceStates.RenderTarget, 0, 1,
            VkImageUsageFlags.ColorAttachment, out info))
            return false;
        _attachments.Add((resource.NativePointer, format), info);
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
            dstAccessMask = before ? VkAccessFlags2.VertexAttributeRead | VkAccessFlags2.IndexRead | VkAccessFlags2.UniformRead |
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
                stageFlags = i == 0 ? VkShaderStageFlags.Vertex | VkShaderStageFlags.Fragment : VkShaderStageFlags.Fragment,
            };
        var info = new VkDescriptorSetLayoutCreateInfo
        {
            flags = VkDescriptorSetLayoutCreateFlags.PushDescriptor |
                (_descriptorBuffer ? VkDescriptorSetLayoutCreateFlags.DescriptorBufferEXT : 0),
            bindingCount = (uint)Descriptors.Length, pBindings = bindings,
        };
        Check(_api.vkCreateDescriptorSetLayout(_device, &info, null, out _descriptors), "create vector descriptor layout");
        var descriptors = _descriptors;
        var layout = new VkPipelineLayoutCreateInfo { setLayoutCount = 1, pSetLayouts = &descriptors };
        Check(_api.vkCreatePipelineLayout(_device, &layout, null, out _layout), "create vector pipeline layout");
    }

    private VkPipeline? TryCreatePipeline(LiveVectorPatch.Variant variant, uint stride) =>
        (VkPipeline?)_creations[(int)variant].Try(() => (object)CreatePipeline(variant, stride));

    private VkPipeline CreatePipeline(LiveVectorPatch.Variant variant, uint stride)
    {
        string shader = variant switch
        {
            LiveVectorPatch.Variant.General => "VectorGeneral",
            LiveVectorPatch.Variant.Multicolor => "VectorMultiColor",
            _ => "VectorFont",
        };
        string scratch = Directory.CreateTempSubdirectory("se2vk-vectors-").FullName;
        VkShaderModule vertex = default, fragment = default;
        try
        {
            var compiler = new SpirvCompiler(_shaderRoot, scratch);
            string[] bindings = { "-spirv", "-fspv-target-env=vulkan1.3", "-fvk-use-dx-layout", "-fvk-t-shift", "1", "0" };
            vertex = Compile(compiler, Path.Combine(_shaderRoot, "Primitives", shader + "Vertex.hlsl"),
                "__VertexShader", ShaderStage.Vertex, [], [..bindings, "-fvk-invert-y"]);
            fragment = Compile(compiler, Path.Combine(_shaderRoot, "Primitives", shader + "Pixel.hlsl"),
                "__PixelShader", ShaderStage.Pixel, [], bindings);
            var binding = new VkVertexInputBindingDescription { binding = 0, stride = stride, inputRate = VkVertexInputRate.Vertex };
            var attributes = stackalloc VkVertexInputAttributeDescription[5];
            for (uint i = 0; i < 5; i++)
                attributes[i] = new VkVertexInputAttributeDescription
                {
                    location = i, binding = 0, offset = i * 16,
                    format = i == 4 ? VkFormat.R8G8B8A8Unorm : VkFormat.R32G32B32A32Sfloat,
                };
            var input = new VkPipelineVertexInputStateCreateInfo
            {
                vertexBindingDescriptionCount = 1, pVertexBindingDescriptions = &binding,
                vertexAttributeDescriptionCount = 5, pVertexAttributeDescriptions = attributes,
            };
            bool coverage = variant == LiveVectorPatch.Variant.Coverage;
            var created = VulkanQuadPipeline.Create(_api, _device, coverage ? VkFormat.R8G8B8A8Unorm : VkFormat.R8G8B8A8Srgb,
                coverage ? BlendState.SlugCoverage : BlendState.Slug, vertex, fragment, _layout, _descriptorBuffer, input,
                VkPrimitiveTopology.TriangleList);
            _pipelinesByStride.Add((variant, stride), created);
            return created;
        }
        finally
        {
            _api.vkDestroyShaderModule(_device, fragment, null);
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
            Check(_api.vkCreateShaderModule(_device, &info, null, out var module), "create vector shader module");
            return module;
        }
    }

    public void Dispose()
    {
        if (_api != null)
        {
            foreach (var pipeline in _pipelinesByStride.Values)
                _api.vkDestroyPipeline(_device, pipeline, null);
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
