using System;
using System.IO;
using Keen.VRage.Render12.Core;
using Keen.VRage.Render12.Resources.Utilities;
using Keen.VRage.Render12.Resources.Views;
using SE2VK.Shaders;
using Vortice.Direct3D12;
using Vortice.DXGI;
using Vortice.Vulkan;

namespace SE2VK;

internal sealed unsafe class WaterThicknessDraw : IDisposable
{
    internal const VkFormat ColorFormat = VkFormat.R32G32Sfloat;
    private readonly Vkd3dInterop _interop;
    private readonly VkDevice _device;
    private readonly VkDeviceApi _api;
    private readonly VkInstanceApi _instanceApi;
    private readonly VkPhysicalDevice _physical;
    private VkPipelineLayout _layout;
    private VkPipeline _pipeline;

    internal WaterThicknessDraw(ID3D12Device device)
    {
        Check(Vulkan.vkInitialize(), "initialize Vulkan");
        _interop = new Vkd3dInterop(device);
        try
        {
            var (instance, physical, nativeDevice) = _interop.GetHandles();
            _device = nativeDevice;
            _physical = physical;
            _instanceApi = new VkInstanceApi(instance);
            _api = new VkDeviceApi(_instanceApi, nativeDevice);
            CreatePipeline(_interop.GetDescriptorBufferMode().Enabled);
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    internal WaterThicknessDraw(VkContext context)
    {
        _device = context.Device;
        _api = context.DeviceApi;
        try
        {
            CreatePipeline(useDescriptorBuffers: false);
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    internal bool TryRecord(ID3D12GraphicsCommandList list, IRenderTargetView maximum, IRenderTargetView minimum,
        bool verifyOutputs = false)
    {
        var extent = maximum.Resolution;
        if (extent.X <= 0 || extent.Y <= 0 || extent != minimum.Resolution ||
            !TryGetTarget(maximum, out var maxResource, out var maxImage, out var maxLayout) ||
            !TryGetTarget(minimum, out var minResource, out var minImage, out var minLayout) ||
            maxImage == minImage)
            return false;

        VkImageView maxView = CreateRetainedView(maxResource, maxImage);
        VkImageView minView = CreateRetainedView(minResource, minImage);
        WaterRasterReadback readback = verifyOutputs
            ? WaterRasterReadback.Schedule(_api, _device, _instanceApi, _physical, (uint)extent.X, (uint)extent.Y)
            : null;
        VkCommandBuffer commands = _interop.Begin(list);
        Barrier(commands, beforeRendering: true);
        Record(commands, maxView, maxLayout, minView, minLayout, (uint)extent.X, (uint)extent.Y);
        readback?.Record(commands, maxImage, maxLayout, minImage, minLayout);
        Barrier(commands, beforeRendering: false);
        int end = _interop.End(list);
        if (end < 0)
            Plugin.Log($"Ending Vulkan water thickness draw interop returned 0x{end:X8} after recording.");
        return true;
    }

    internal void Record(VkCommandBuffer commands, VkImageView maxView, VkImageLayout maxLayout,
        VkImageView minView, VkImageLayout minLayout, uint width, uint height)
    {
        var attachments = stackalloc VkRenderingAttachmentInfo[2];
        attachments[0] = ColorAttachment(maxView, maxLayout);
        attachments[1] = ColorAttachment(minView, minLayout);
        var scissor = new VkRect2D(0, 0, width, height);
        var begin = new VkRenderingInfo
        {
            renderArea = scissor, layerCount = 1, colorAttachmentCount = 2, pColorAttachments = attachments,
        };
        var viewport = new VkViewport(0, 0, width, height, 0, 1);
        _api.vkCmdBeginRendering(commands, &begin);
        _api.vkCmdBindPipeline(commands, VkPipelineBindPoint.Graphics, _pipeline);
        _api.vkCmdSetViewport(commands, 0, 1, &viewport);
        _api.vkCmdSetScissor(commands, 0, 1, &scissor);
        _api.vkCmdDraw(commands, 4, 1, 0, 0);
        _api.vkCmdEndRendering(commands);
    }

    private bool TryGetTarget(IRenderTargetView view, out ID3D12Resource resource, out VkImage image, out VkImageLayout layout)
    {
        resource = null;
        image = default;
        layout = default;
        var tracked = view.AutoResourceState;
        if (view.Format != Format.R32G32_Float || tracked == null || tracked.CurrentState != ResourceStates.RenderTarget)
            return false;
        resource = tracked.D3DResource;
        ResourceDescription desc = Vkd3dInterop.GetDescription(resource);
        if (desc.Dimension != ResourceDimension.Texture2D || desc.MipLevels != 1 ||
            desc.DepthOrArraySize != 1 || desc.SampleDescription.Count != 1 ||
            desc.Width != (ulong)view.Resolution.X || desc.Height != (uint)view.Resolution.Y)
            return false;
        image = _interop.GetImage(resource, ResourceStates.RenderTarget, out layout, out VkFormat format);
        return image.Handle != 0 && format == ColorFormat &&
            layout is VkImageLayout.ColorAttachmentOptimal or VkImageLayout.General;
    }

    private VkImageView CreateRetainedView(ID3D12Resource resource, VkImage image)
    {
        var info = new VkImageViewCreateInfo
        {
            image = image, viewType = VkImageViewType.Image2D, format = ColorFormat,
            subresourceRange = new VkImageSubresourceRange(VkImageAspectFlags.Color, 0, 1, 0, 1),
        };
        Check(_api.vkCreateImageView(_device, &info, null, out VkImageView view), "create water thickness attachment view");
        var retirement = new AttachmentLifetime(_api, _device, view, resource.NativePointer);
        try
        {
            CoreSystems.GPUResourcePool.DelayedDisposeNonpooled(retirement);
        }
        catch
        {
            retirement.GPUDispose();
            throw;
        }
        return view;
    }

    private static VkRenderingAttachmentInfo ColorAttachment(VkImageView view, VkImageLayout layout) => new()
    {
        imageView = view, imageLayout = layout, loadOp = VkAttachmentLoadOp.DontCare, storeOp = VkAttachmentStoreOp.Store,
    };

    private void Barrier(VkCommandBuffer commands, bool beforeRendering)
    {
        const VkAccessFlags2 generalAccess = VkAccessFlags2.MemoryRead | VkAccessFlags2.MemoryWrite;
        var barrier = new VkMemoryBarrier2
        {
            srcStageMask = beforeRendering ? VkPipelineStageFlags2.AllCommands : VkPipelineStageFlags2.ColorAttachmentOutput,
            srcAccessMask = beforeRendering ? generalAccess : VkAccessFlags2.ColorAttachmentWrite,
            dstStageMask = beforeRendering ? VkPipelineStageFlags2.ColorAttachmentOutput : VkPipelineStageFlags2.AllCommands,
            dstAccessMask = beforeRendering ? VkAccessFlags2.ColorAttachmentWrite : generalAccess,
        };
        var dependency = new VkDependencyInfo { memoryBarrierCount = 1, pMemoryBarriers = &barrier };
        _api.vkCmdPipelineBarrier2(commands, &dependency);
    }

    private void CreatePipeline(bool useDescriptorBuffers)
    {
        string root = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../VRage/GameData/Engine/Shaders"));
        using var scratch = new ShaderScratch();
        var compiler = new SpirvCompiler(root, scratch.Path);
        VkShaderModule vertexModule = default, fragmentModule = default;
        try
        {
            vertexModule = CreateModule(compiler, Path.Combine(root, "ScreenSpaceVertexShader.hlsl"), "__VertexShader",
                ShaderStage.Vertex, new[] { "-spirv", "-fspv-target-env=vulkan1.2", "-fvk-use-dx-layout", "-fvk-invert-y" });
            fragmentModule = CreateModule(compiler, Path.Combine(root, "Water/Mesh/ClearThicknessBuffers.hlsl"), "__PixelShader",
                ShaderStage.Pixel, new[] { "-spirv", "-fspv-target-env=vulkan1.2", "-fvk-use-dx-layout" });
            var layoutInfo = new VkPipelineLayoutCreateInfo();
            Check(_api.vkCreatePipelineLayout(_device, &layoutInfo, null, out _layout), "create water pipeline layout");

            fixed (byte* vertexName = "__VertexShader\0"u8, fragmentName = "__PixelShader\0"u8)
            {
                var stages = stackalloc VkPipelineShaderStageCreateInfo[2];
                stages[0] = new VkPipelineShaderStageCreateInfo { stage = VkShaderStageFlags.Vertex, module = vertexModule, pName = vertexName };
                stages[1] = new VkPipelineShaderStageCreateInfo { stage = VkShaderStageFlags.Fragment, module = fragmentModule, pName = fragmentName };
                var formats = stackalloc VkFormat[] { ColorFormat, ColorFormat };
                var rendering = new VkPipelineRenderingCreateInfo { colorAttachmentCount = 2, pColorAttachmentFormats = formats };
                var input = new VkPipelineVertexInputStateCreateInfo();
                var assembly = new VkPipelineInputAssemblyStateCreateInfo { topology = VkPrimitiveTopology.TriangleStrip };
                var viewport = new VkPipelineViewportStateCreateInfo { viewportCount = 1, scissorCount = 1 };
                var raster = new VkPipelineRasterizationStateCreateInfo
                {
                    polygonMode = VkPolygonMode.Fill, cullMode = VkCullModeFlags.None, frontFace = VkFrontFace.CounterClockwise, lineWidth = 1,
                };
                var samples = new VkPipelineMultisampleStateCreateInfo { rasterizationSamples = VkSampleCountFlags.Count1 };
                var attachments = stackalloc VkPipelineColorBlendAttachmentState[2];
                attachments[0] = attachments[1] = new VkPipelineColorBlendAttachmentState
                {
                    colorWriteMask = VkColorComponentFlags.R | VkColorComponentFlags.G,
                };
                var blend = new VkPipelineColorBlendStateCreateInfo { attachmentCount = 2, pAttachments = attachments };
                var dynamicStates = stackalloc VkDynamicState[] { VkDynamicState.Viewport, VkDynamicState.Scissor };
                var dynamicInfo = new VkPipelineDynamicStateCreateInfo { dynamicStateCount = 2, pDynamicStates = dynamicStates };
                var info = new VkGraphicsPipelineCreateInfo
                {
                    pNext = &rendering, layout = _layout,
                    flags = useDescriptorBuffers ? VkPipelineCreateFlags.DescriptorBufferEXT : 0,
                    stageCount = 2, pStages = stages, pVertexInputState = &input, pInputAssemblyState = &assembly,
                    pViewportState = &viewport, pRasterizationState = &raster, pMultisampleState = &samples,
                    pColorBlendState = &blend, pDynamicState = &dynamicInfo,
                };
                VkPipeline pipeline;
                Check(_api.vkCreateGraphicsPipelines(_device, default, 1, &info, null, &pipeline), "create water graphics pipeline");
                _pipeline = pipeline;
            }
        }
        finally
        {
            if (vertexModule.Handle != 0) _api.vkDestroyShaderModule(_device, vertexModule);
            if (fragmentModule.Handle != 0) _api.vkDestroyShaderModule(_device, fragmentModule);
        }
    }

    private VkShaderModule CreateModule(SpirvCompiler compiler, string path, string entry, ShaderStage stage, string[] args)
    {
        var (spirv, errors) = compiler.Compile(path, entry, stage, Array.Empty<(string, string)>(), "6_1", args);
        if (spirv == null)
            throw new InvalidOperationException(errors);
        fixed (byte* code = spirv)
        {
            var info = new VkShaderModuleCreateInfo { pCode = (uint*)code, codeSize = (nuint)spirv.Length };
            Check(_api.vkCreateShaderModule(_device, &info, null, out VkShaderModule module), "create water shader module");
            return module;
        }
    }

    public void Dispose()
    {
        if (_pipeline.Handle != 0) _api.vkDestroyPipeline(_device, _pipeline);
        if (_layout.Handle != 0) _api.vkDestroyPipelineLayout(_device, _layout);
        _interop?.Dispose();
    }

    private static void Check(VkResult result, string operation)
    {
        if (result != VkResult.Success)
            throw new InvalidOperationException($"Could not {operation}: {result}.");
    }

    private sealed class AttachmentLifetime : INonpooledGPUResource
    {
        private readonly VkDeviceApi _api;
        private readonly VkDevice _device;
        private readonly VkImageView _view;
        private nint _resource;

        internal AttachmentLifetime(VkDeviceApi api, VkDevice device, VkImageView view, nint resource)
        {
            _api = api;
            _device = device;
            _view = view;
            _resource = resource;
            nint* table = *(nint**)resource;
            ((delegate* unmanaged<nint, uint>)table[1])(resource);
        }

        public void GPUDispose()
        {
            if (_resource == 0)
                return;
            _api.vkDestroyImageView(_device, _view);
            nint* table = *(nint**)_resource;
            ((delegate* unmanaged<nint, uint>)table[2])(_resource);
            _resource = 0;
        }
    }

    private sealed class ShaderScratch : IDisposable
    {
        internal string Path { get; } = Directory.CreateTempSubdirectory("se2vk-water-").FullName;

        public void Dispose() => Directory.Delete(Path, recursive: true);
    }
}
