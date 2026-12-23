using System;
using System.Collections.Generic;
using System.IO;
using SE2VK.Shaders;
using Vortice.Vulkan;

namespace SE2VK;

/// <summary>
/// Draws the game's sRGB final image into an HDR10 (BT.2020, PQ) or SDR swapchain image. SDR white maps to
/// <see cref="PaperWhite"/> nits, so the frame keeps its SDR look while the swapchain stays in HDR10 for HDR
/// producers. Pipelines are per target format; each source image gets one cached view and descriptor set.
/// Composite mode (phase 8 HDR): the scene is linear BT.709 in a float target with 1.0 at SDR white, the UI is
/// premultiplied in an sRGB-encoded 8-bit target, and the result is UI over scene, then encoded.
/// </summary>
internal sealed unsafe class GameVulkanHdrEncode : IDisposable
{
    private const string Source = """
        [[vk::binding(0, 0)]] Texture2D<float4> Frame;
        [[vk::binding(1, 0)]] SamplerState Linear;
        [[vk::binding(2, 0)]] Texture2D<float4> Ui;
        struct Constants { float PaperWhite; uint Encoding; uint Composite; };
        [[vk::push_constant]] Constants C;

        float4 VSMain(uint id : SV_VertexID, out float2 uv : TEXCOORD0) : SV_Position
        {
            uv = float2((id << 1) & 2, id & 2);
            return float4(uv * 2 - 1, 0, 1);
        }

        float4 PSMain(float4 position : SV_Position, float2 uv : TEXCOORD0) : SV_Target
        {
            float3 linear709 = Frame.SampleLevel(Linear, uv, 0).rgb;
            if (C.Composite != 0)
            {
                float4 ui = Ui.SampleLevel(Linear, uv, 0);
                linear709 = linear709 * (1 - ui.a) + ui.rgb;
            }
            if (C.Encoding == 0)
                return float4(linear709, 1);
            if (C.Encoding == 2)
                return float4(select(linear709 <= 0.0031308, linear709 * 12.92, 1.055 * pow(linear709, 1 / 2.4) - 0.055), 1);
            // BT.709 to BT.2020 primaries (ITU-R BT.2087), then SMPTE ST 2084.
            float3 rgb2020 = mul(float3x3(0.6274, 0.3293, 0.0433, 0.0691, 0.9195, 0.0114, 0.0164, 0.0880, 0.8956), linear709);
            float3 y = pow(saturate(rgb2020 * C.PaperWhite / 10000.0), 0.1593017578125);
            return float4(pow((0.8359375 + 18.8515625 * y) / (1 + 18.6875 * y), 78.84375), 1);
        }
        """;

    private readonly VkContext _context;
    private readonly VkSampler _sampler;
    private readonly VkDescriptorSetLayout _setLayout;
    private readonly VkPipelineLayout _layout;
    private readonly VkDescriptorPool _pool;
    private readonly VkShaderModule _vertex, _fragment;
    private readonly Dictionary<VkFormat, VkPipeline> _pipelines = new();
    private readonly Dictionary<(VkImage Scene, VkImage Ui), (VkImageView Scene, VkImageView Ui, VkDescriptorSet Set)> _sources = new();

    internal static float PaperWhite { get; } =
        float.TryParse(Environment.GetEnvironmentVariable("SE2VK_HDR_PAPER_WHITE"), out float nits) && nits > 0 ? nits : 203;

    private VkDeviceApi Api => _context.DeviceApi;
    private VkDevice Device => _context.Device;

    internal GameVulkanHdrEncode(VkContext context)
    {
        _context = context;
        try
        {
            var samplerInfo = new VkSamplerCreateInfo
            {
                magFilter = VkFilter.Linear, minFilter = VkFilter.Linear,
                addressModeU = VkSamplerAddressMode.ClampToEdge, addressModeV = VkSamplerAddressMode.ClampToEdge,
                addressModeW = VkSamplerAddressMode.ClampToEdge, maxLod = 0,
            };
            Check(Api.vkCreateSampler(Device, &samplerInfo, null, out _sampler), "create the HDR encode sampler");
            var bindings = stackalloc VkDescriptorSetLayoutBinding[3];
            bindings[0] = new VkDescriptorSetLayoutBinding { binding = 0, descriptorType = VkDescriptorType.SampledImage,
                descriptorCount = 1, stageFlags = VkShaderStageFlags.Fragment };
            bindings[1] = new VkDescriptorSetLayoutBinding { binding = 1, descriptorType = VkDescriptorType.Sampler,
                descriptorCount = 1, stageFlags = VkShaderStageFlags.Fragment };
            bindings[2] = new VkDescriptorSetLayoutBinding { binding = 2, descriptorType = VkDescriptorType.SampledImage,
                descriptorCount = 1, stageFlags = VkShaderStageFlags.Fragment };
            var setInfo = new VkDescriptorSetLayoutCreateInfo { bindingCount = 3, pBindings = bindings };
            Check(Api.vkCreateDescriptorSetLayout(Device, &setInfo, null, out _setLayout), "create the HDR encode set layout");
            var range = new VkPushConstantRange { stageFlags = VkShaderStageFlags.Fragment, size = 12 };
            VkDescriptorSetLayout setLayout = _setLayout;
            var layoutInfo = new VkPipelineLayoutCreateInfo
            {
                setLayoutCount = 1, pSetLayouts = &setLayout, pushConstantRangeCount = 1, pPushConstantRanges = &range,
            };
            Check(Api.vkCreatePipelineLayout(Device, &layoutInfo, null, out _layout), "create the HDR encode pipeline layout");
            var sizes = stackalloc VkDescriptorPoolSize[2];
            sizes[0] = new VkDescriptorPoolSize { type = VkDescriptorType.SampledImage, descriptorCount = 64 };
            sizes[1] = new VkDescriptorPoolSize { type = VkDescriptorType.Sampler, descriptorCount = 32 };
            var poolInfo = new VkDescriptorPoolCreateInfo
            {
                flags = VkDescriptorPoolCreateFlags.FreeDescriptorSet, maxSets = 32, poolSizeCount = 2, pPoolSizes = sizes,
            };
            Check(Api.vkCreateDescriptorPool(Device, &poolInfo, null, out _pool), "create the HDR encode descriptor pool");

            string scratch = Directory.CreateTempSubdirectory("se2vk-hdr-").FullName;
            try
            {
                string path = Path.Combine(scratch, "HdrEncode.hlsl");
                File.WriteAllText(path, Source);
                var compiler = new SpirvCompiler(scratch, scratch);
                string[] args = { "-spirv", "-fspv-target-env=vulkan1.3" };
                _vertex = CreateModule(compiler.Compile(path, "VSMain", ShaderStage.Vertex, [], "6_0", args), "vertex");
                _fragment = CreateModule(compiler.Compile(path, "PSMain", ShaderStage.Pixel, [], "6_0", args), "fragment");
            }
            finally
            {
                Directory.Delete(scratch, recursive: true);
            }
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    private VkShaderModule CreateModule((byte[] Spirv, string Errors) result, string stage)
    {
        if (result.Spirv == null)
            throw new InvalidOperationException($"Could not compile the HDR encode {stage} shader: {result.Errors}");
        fixed (byte* code = result.Spirv)
        {
            var info = new VkShaderModuleCreateInfo { codeSize = (nuint)result.Spirv.Length, pCode = (uint*)code };
            Check(Api.vkCreateShaderModule(Device, &info, null, out VkShaderModule module), $"create the HDR encode {stage} module");
            return module;
        }
    }

    /// <summary>Records the encode, or with <paramref name="ui"/> the composite. Sources must be in SHADER_READ_ONLY_OPTIMAL.</summary>
    internal void Record(VkCommandBuffer commands, VulkanBackbuffer target, VulkanPresentSource source, VulkanPresentSource? ui = null)
    {
        VkDescriptorSet set = GetSet(source, ui);
        VkPipeline pipeline = GetPipeline(target.Format.format);
        var attachment = new VkRenderingAttachmentInfo
        {
            imageView = target.View, imageLayout = VkImageLayout.ColorAttachmentOptimal,
            loadOp = VkAttachmentLoadOp.DontCare, storeOp = VkAttachmentStoreOp.Store,
        };
        var rendering = new VkRenderingInfo
        {
            renderArea = new VkRect2D(default, target.Extent), layerCount = 1,
            colorAttachmentCount = 1, pColorAttachments = &attachment,
        };
        Api.vkCmdBeginRendering(commands, &rendering);
        var viewport = new VkViewport { width = target.Extent.width, height = target.Extent.height, maxDepth = 1 };
        var scissor = new VkRect2D(default, target.Extent);
        Api.vkCmdSetViewport(commands, 0, 1, &viewport);
        Api.vkCmdSetScissor(commands, 0, 1, &scissor);
        Api.vkCmdBindPipeline(commands, VkPipelineBindPoint.Graphics, pipeline);
        Api.vkCmdBindDescriptorSets(commands, VkPipelineBindPoint.Graphics, _layout, 0, 1, &set, 0, null);
        // 0 writes linear for an sRGB-format target, 1 encodes PQ, 2 encodes sRGB for a UNORM target.
        uint encoding = target.Format.colorSpace == VkColorSpaceKHR.Hdr10St2084EXT ? 1u :
            target.Format.format is VkFormat.B8G8R8A8Srgb or VkFormat.R8G8B8A8Srgb or VkFormat.A8B8G8R8SrgbPack32 ? 0u : 2u;
        var constants = stackalloc uint[] { BitConverter.SingleToUInt32Bits(PaperWhite), encoding, ui.HasValue ? 1u : 0u };
        Api.vkCmdPushConstants(commands, _layout, VkShaderStageFlags.Fragment, 0, 12, constants);
        Api.vkCmdDraw(commands, 3, 1, 0, 0);
        Api.vkCmdEndRendering(commands);
    }

    /// <summary>Drops the cached views of a source image. The caller has waited for the GPU to stop reading it.</summary>
    internal void Forget(VkImage image)
    {
        foreach (var key in new List<(VkImage Scene, VkImage Ui)>(_sources.Keys))
        {
            if (key.Scene != image && key.Ui != image)
                continue;
            _sources.Remove(key, out var cached);
            VkDescriptorSet set = cached.Set;
            Api.vkFreeDescriptorSets(Device, _pool, 1, &set);
            Api.vkDestroyImageView(Device, cached.Scene, null);
            Api.vkDestroyImageView(Device, cached.Ui, null);
        }
    }

    private VkDescriptorSet GetSet(VulkanPresentSource source, VulkanPresentSource? ui)
    {
        var key = (source.Image, ui?.Image ?? default);
        if (_sources.TryGetValue(key, out var cached))
            return cached.Set;
        VkImageView sceneView = CreateView(source), uiView = default;
        VkDescriptorSet set = default;
        try
        {
            if (ui.HasValue)
                uiView = CreateView(ui.Value);
            VkDescriptorSetLayout layout = _setLayout;
            var allocate = new VkDescriptorSetAllocateInfo { descriptorPool = _pool, descriptorSetCount = 1, pSetLayouts = &layout };
            Check(Api.vkAllocateDescriptorSets(Device, &allocate, &set), "allocate the HDR encode descriptor set");
        }
        catch
        {
            Api.vkDestroyImageView(Device, sceneView, null);
            Api.vkDestroyImageView(Device, uiView, null);
            throw;
        }
        var scene = new VkDescriptorImageInfo { imageView = sceneView, imageLayout = VkImageLayout.ShaderReadOnlyOptimal };
        var sampler = new VkDescriptorImageInfo { sampler = _sampler };
        var overlay = new VkDescriptorImageInfo { imageView = uiView, imageLayout = VkImageLayout.ShaderReadOnlyOptimal };
        var writes = stackalloc VkWriteDescriptorSet[3];
        writes[0] = new VkWriteDescriptorSet { dstSet = set, dstBinding = 0, descriptorCount = 1,
            descriptorType = VkDescriptorType.SampledImage, pImageInfo = &scene };
        writes[1] = new VkWriteDescriptorSet { dstSet = set, dstBinding = 1, descriptorCount = 1,
            descriptorType = VkDescriptorType.Sampler, pImageInfo = &sampler };
        writes[2] = new VkWriteDescriptorSet { dstSet = set, dstBinding = 2, descriptorCount = 1,
            descriptorType = VkDescriptorType.SampledImage, pImageInfo = &overlay };
        Api.vkUpdateDescriptorSets(Device, ui.HasValue ? 3u : 2u, writes, 0, null);
        _sources[key] = (sceneView, uiView, set);
        return set;
    }

    private VkImageView CreateView(VulkanPresentSource source)
    {
        // 8-bit UNORM images are sRGB-encoded, so an sRGB view lets the sampler decode them. Storage usage
        // on the image is not allowed for sRGB formats, hence the usage restriction.
        var usage = new VkImageViewUsageCreateInfo { usage = VkImageUsageFlags.Sampled };
        var viewInfo = new VkImageViewCreateInfo
        {
            pNext = &usage, image = source.Image, viewType = VkImageViewType.Image2D,
            format = source.Format switch
            {
                VkFormat.R8G8B8A8Unorm => VkFormat.R8G8B8A8Srgb,
                VkFormat.B8G8R8A8Unorm => VkFormat.B8G8R8A8Srgb,
                _ => source.Format,
            },
            subresourceRange = new VkImageSubresourceRange(VkImageAspectFlags.Color, 0, 1, 0, 1),
        };
        Check(Api.vkCreateImageView(Device, &viewInfo, null, out VkImageView view), "create the HDR encode source view");
        return view;
    }

    private VkPipeline GetPipeline(VkFormat format)
    {
        if (_pipelines.TryGetValue(format, out var cached))
            return cached;
        fixed (byte* vsName = "VSMain\0"u8, psName = "PSMain\0"u8)
        {
            var stages = stackalloc VkPipelineShaderStageCreateInfo[2];
            stages[0] = new VkPipelineShaderStageCreateInfo { stage = VkShaderStageFlags.Vertex, module = _vertex, pName = vsName };
            stages[1] = new VkPipelineShaderStageCreateInfo { stage = VkShaderStageFlags.Fragment, module = _fragment, pName = psName };
            var vertexInput = new VkPipelineVertexInputStateCreateInfo();
            var assembly = new VkPipelineInputAssemblyStateCreateInfo { topology = VkPrimitiveTopology.TriangleList };
            var viewport = new VkPipelineViewportStateCreateInfo { viewportCount = 1, scissorCount = 1 };
            var raster = new VkPipelineRasterizationStateCreateInfo { cullMode = VkCullModeFlags.None, lineWidth = 1 };
            var multisample = new VkPipelineMultisampleStateCreateInfo { rasterizationSamples = VkSampleCountFlags.Count1 };
            var blend = new VkPipelineColorBlendAttachmentState
            {
                colorWriteMask = VkColorComponentFlags.R | VkColorComponentFlags.G | VkColorComponentFlags.B | VkColorComponentFlags.A,
            };
            var blending = new VkPipelineColorBlendStateCreateInfo { attachmentCount = 1, pAttachments = &blend };
            var dynamicStates = stackalloc VkDynamicState[] { VkDynamicState.Viewport, VkDynamicState.Scissor };
            var dynamic = new VkPipelineDynamicStateCreateInfo { dynamicStateCount = 2, pDynamicStates = dynamicStates };
            var rendering = new VkPipelineRenderingCreateInfo { colorAttachmentCount = 1, pColorAttachmentFormats = &format };
            var info = new VkGraphicsPipelineCreateInfo
            {
                pNext = &rendering, stageCount = 2, pStages = stages, pVertexInputState = &vertexInput,
                pInputAssemblyState = &assembly, pViewportState = &viewport, pRasterizationState = &raster,
                pMultisampleState = &multisample, pColorBlendState = &blending, pDynamicState = &dynamic, layout = _layout,
            };
            VkPipeline pipeline;
            Check(Api.vkCreateGraphicsPipelines(Device, default, 1, &info, null, &pipeline), "create the HDR encode pipeline");
            _pipelines[format] = pipeline;
            return pipeline;
        }
    }

    public void Dispose()
    {
        foreach (var key in new List<(VkImage Scene, VkImage Ui)>(_sources.Keys))
            Forget(key.Scene);
        foreach (var pipeline in _pipelines.Values)
            Api.vkDestroyPipeline(Device, pipeline, null);
        _pipelines.Clear();
        Api.vkDestroyShaderModule(Device, _vertex, null);
        Api.vkDestroyShaderModule(Device, _fragment, null);
        Api.vkDestroyDescriptorPool(Device, _pool, null);
        Api.vkDestroyPipelineLayout(Device, _layout, null);
        Api.vkDestroyDescriptorSetLayout(Device, _setLayout, null);
        Api.vkDestroySampler(Device, _sampler, null);
    }

    private static void Check(VkResult result, string operation)
    {
        if (result != VkResult.Success)
            throw new InvalidOperationException($"Could not {operation}: {result}.");
    }
}
