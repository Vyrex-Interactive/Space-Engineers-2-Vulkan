using System;
using Keen.VRage.Render12.Core;
using Keen.VRage.Render12.Resources.PipelineStates;
using Vortice.Direct3D12;
using Vortice.Vulkan;

namespace SE2VK;

internal static unsafe class VulkanQuadPipeline
{
    internal static VkPipeline Create(VkDeviceApi api, VkDevice device, VkFormat format, BlendState state,
        VkShaderModule vertexModule, VkShaderModule fragmentModule, VkPipelineLayout layout,
        bool descriptorBuffer, VkPipelineVertexInputStateCreateInfo input,
        VkPrimitiveTopology topology = VkPrimitiveTopology.TriangleStrip)
    {
        var attachment = Attachment(state, 0);
        fixed (byte* vertex = "__VertexShader\0"u8, pixel = "__PixelShader\0"u8)
        {
            var stages = stackalloc VkPipelineShaderStageCreateInfo[]
            {
                new() { stage = VkShaderStageFlags.Vertex, module = vertexModule, pName = vertex },
                new() { stage = VkShaderStageFlags.Fragment, module = fragmentModule, pName = pixel },
            };
            var rendering = new VkPipelineRenderingCreateInfo { colorAttachmentCount = 1, pColorAttachmentFormats = &format };

            var assembly = new VkPipelineInputAssemblyStateCreateInfo { topology = topology };
            var viewport = new VkPipelineViewportStateCreateInfo { viewportCount = 1, scissorCount = 1 };
            var raster = new VkPipelineRasterizationStateCreateInfo
            {
                polygonMode = VkPolygonMode.Fill, cullMode = VkCullModeFlags.None,
                frontFace = VkFrontFace.CounterClockwise, lineWidth = 1,
            };
            var samples = new VkPipelineMultisampleStateCreateInfo { rasterizationSamples = VkSampleCountFlags.Count1 };
            var blend = new VkPipelineColorBlendStateCreateInfo { attachmentCount = 1, pAttachments = &attachment };
            var dynamic = stackalloc VkDynamicState[] { VkDynamicState.Viewport, VkDynamicState.Scissor, VkDynamicState.BlendConstants };
            var dynamics = new VkPipelineDynamicStateCreateInfo { dynamicStateCount = 3, pDynamicStates = dynamic };
            var info = new VkGraphicsPipelineCreateInfo
            {
                pNext = &rendering, layout = layout, flags = descriptorBuffer ? VkPipelineCreateFlags.DescriptorBufferEXT : 0,
                stageCount = 2, pStages = stages, pVertexInputState = &input, pInputAssemblyState = &assembly,
                pViewportState = &viewport, pRasterizationState = &raster, pMultisampleState = &samples,
                pColorBlendState = &blend, pDynamicState = &dynamics,
            };
            VkPipeline created;
            VkResult result = api.vkCreateGraphicsPipelines(device, default, 1, &info, null, &created);
            if (result != VkResult.Success)
                throw new InvalidOperationException($"Could not create a Vulkan graphics pipeline: {result}.");
            return created;
        }
    }

    internal static VkPipelineColorBlendAttachmentState Attachment(BlendState state, int target)
    {
        var d3dBlend = CoreSystems.BlendStates.GetD3D(in state);
        var colorBlend = d3dBlend.RenderTarget[d3dBlend.IndependentBlendEnable ? target : 0];
        return new VkPipelineColorBlendAttachmentState
        {
            blendEnable = (bool)colorBlend.BlendEnable,
            srcColorBlendFactor = ToFactor(colorBlend.SourceBlend), dstColorBlendFactor = ToFactor(colorBlend.DestinationBlend),
            colorBlendOp = ToOp(colorBlend.BlendOperation),
            srcAlphaBlendFactor = ToFactor(colorBlend.SourceBlendAlpha), dstAlphaBlendFactor = ToFactor(colorBlend.DestinationBlendAlpha),
            alphaBlendOp = ToOp(colorBlend.BlendOperationAlpha),
            colorWriteMask = (VkColorComponentFlags)colorBlend.RenderTargetWriteMask,
        };
    }

    private static VkBlendFactor ToFactor(Blend factor) => factor switch
    {
        Blend.Zero => VkBlendFactor.Zero,
        Blend.One => VkBlendFactor.One,
        Blend.SourceColor => VkBlendFactor.SrcColor,
        Blend.InverseSourceColor => VkBlendFactor.OneMinusSrcColor,
        Blend.SourceAlpha => VkBlendFactor.SrcAlpha,
        Blend.InverseSourceAlpha => VkBlendFactor.OneMinusSrcAlpha,
        Blend.DestinationColor => VkBlendFactor.DstColor,
        Blend.InverseDestinationColor => VkBlendFactor.OneMinusDstColor,
        Blend.DestinationAlpha => VkBlendFactor.DstAlpha,
        Blend.InverseDestinationAlpha => VkBlendFactor.OneMinusDstAlpha,
        Blend.SourceAlphaSaturate => VkBlendFactor.SrcAlphaSaturate,
        Blend.BlendFactor => VkBlendFactor.ConstantColor,
        Blend.InverseBlendFactor => VkBlendFactor.OneMinusConstantColor,
        Blend.Source1Color => VkBlendFactor.Src1Color,
        Blend.InverseSource1Color => VkBlendFactor.OneMinusSrc1Color,
        Blend.Source1Alpha => VkBlendFactor.Src1Alpha,
        Blend.InverseSource1Alpha => VkBlendFactor.OneMinusSrc1Alpha,
        _ => throw new NotSupportedException($"Unsupported copy blend factor {factor}."),
    };

    private static VkBlendOp ToOp(BlendOperation op) => op switch
    {
        BlendOperation.Add => VkBlendOp.Add,
        BlendOperation.Subtract => VkBlendOp.Subtract,
        BlendOperation.RevSubtract => VkBlendOp.ReverseSubtract,
        BlendOperation.Min => VkBlendOp.Min,
        BlendOperation.Max => VkBlendOp.Max,
        _ => throw new NotSupportedException($"Unsupported copy blend operation {op}."),
    };

}
