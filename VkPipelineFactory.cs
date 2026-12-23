using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using Vortice.Direct3D12;
using Vortice.Vulkan;

namespace SE2VK;

/// <summary>One binding of a push-descriptor set. Register-to-binding numbering is the caller's choice.</summary>
internal readonly record struct VkBinding(uint Binding, VkDescriptorType Type, uint Count = 1,
    VkShaderStageFlags Stages = VkShaderStageFlags.All);

/// <summary>Fixed-function state for <see cref="VkPipelineFactory.Graphics"/>. Viewport, scissor, topology (within
/// its class), blend constants and stencil reference are always dynamic.</summary>
internal sealed class VkGraphicsDesc
{
    public VkPipelineLayout Layout;
    public byte[] Vertex, Fragment, Hull, Domain, Geometry;
    public string VertexEntry = "main", FragmentEntry = "main", HullEntry = "main", DomainEntry = "main", GeometryEntry = "main";
    public VkFormat[] ColorFormats = Array.Empty<VkFormat>();
    public VkFormat DepthFormat = VkFormat.Undefined;
    /// <summary>One per color attachment, or null for opaque writes of all channels.</summary>
    public VkPipelineColorBlendAttachmentState[] Blend;
    public VkPrimitiveTopology Topology = VkPrimitiveTopology.TriangleList;
    public uint PatchControlPoints;
    public VkPolygonMode Fill = VkPolygonMode.Fill;
    public VkCullModeFlags Cull = VkCullModeFlags.None;
    /// <summary>D3D12 front faces are clockwise. Keep this with a negative-height viewport.</summary>
    public VkFrontFace FrontFace = VkFrontFace.Clockwise;
    public bool DepthClamp, DepthTest, DepthWrite, Stencil;
    public VkCompareOp DepthCompare = VkCompareOp.GreaterOrEqual;
    public VkStencilOpState StencilFront, StencilBack;
    public float DepthBias, DepthBiasClamp, DepthBiasSlope;
    public VkVertexInputBindingDescription[] VertexBindings = Array.Empty<VkVertexInputBindingDescription>();
    public VkVertexInputAttributeDescription[] VertexAttributes = Array.Empty<VkVertexInputAttributeDescription>();
    public VkSampleCountFlags Samples = VkSampleCountFlags.Count1;
    public bool AlphaToCoverage;
    public string Name;
}

/// <summary>
/// Creates and owns pipeline objects on one device. Push-descriptor layouts, samplers and shader modules are
/// deduplicated. Pipelines are not cached here because callers know their own variant keys; they are destroyed
/// with the factory. When the device binds descriptors through descriptor buffers (vkd3d-proton does), every
/// layout and pipeline gets the descriptor-buffer flag so it coexists with the game's bindings. Thread-safe.
/// </summary>
internal sealed unsafe class VkPipelineFactory : IDisposable
{
    private readonly VkDeviceApi _api;
    private readonly VkDevice _device;
    private readonly bool _descriptorBuffer;
    private readonly string _cachePath;
    private readonly VkPipelineCache _cache;
    private readonly object _gate = new();
    private readonly Dictionary<string, (VkDescriptorSetLayout, VkPipelineLayout)> _layouts = new();
    private readonly Dictionary<string, VkSampler> _samplers = new();
    private readonly Dictionary<string, VkShaderModule> _modules = new();
    private readonly List<VkPipeline> _pipelines = new();
    private readonly List<VkPipelineLayout> _pipelineLayouts = new();

    public VkPipelineFactory(VkDeviceApi api, VkDevice device, bool descriptorBuffer, string cachePath)
    {
        _api = api;
        _device = device;
        _descriptorBuffer = descriptorBuffer;
        _cachePath = cachePath;
        byte[] data = Array.Empty<byte>();
        try
        {
            if (cachePath != null && File.Exists(cachePath))
                data = File.ReadAllBytes(cachePath);
        }
        catch (IOException) { }
        fixed (byte* initial = data)
        {
            // The driver validates the header and ignores data from another driver or GPU.
            var info = new VkPipelineCacheCreateInfo { initialDataSize = (nuint)data.Length, pInitialData = initial };
            Check(_api.vkCreatePipelineCache(_device, &info, null, out _cache), "create the pipeline cache");
        }
    }

    public bool DescriptorBuffer => _descriptorBuffer;
    public VkPipelineCache Cache => _cache;

    /// <summary>Push-descriptor set layout at set 0 and its pipeline layout, with optional push constants.</summary>
    public (VkDescriptorSetLayout Set, VkPipelineLayout Layout) PushLayout(ReadOnlySpan<VkBinding> bindings,
        uint pushConstantBytes = 0, VkShaderStageFlags pushStages = VkShaderStageFlags.All)
    {
        var key = new StringBuilder().Append(pushConstantBytes).Append('/').Append((uint)pushStages);
        foreach (var b in bindings)
            key.Append('|').Append(b.Binding).Append(',').Append((int)b.Type).Append(',').Append(b.Count).Append(',').Append((uint)b.Stages);
        string name = key.ToString();
        lock (_gate)
        {
            if (_layouts.TryGetValue(name, out var cached))
                return cached;
            var slots = stackalloc VkDescriptorSetLayoutBinding[Math.Max(1, bindings.Length)];
            for (int i = 0; i < bindings.Length; i++)
                slots[i] = new VkDescriptorSetLayoutBinding
                {
                    binding = bindings[i].Binding, descriptorType = bindings[i].Type,
                    descriptorCount = bindings[i].Count, stageFlags = bindings[i].Stages,
                };
            var setInfo = new VkDescriptorSetLayoutCreateInfo
            {
                flags = VkDescriptorSetLayoutCreateFlags.PushDescriptor |
                    (_descriptorBuffer ? VkDescriptorSetLayoutCreateFlags.DescriptorBufferEXT : 0),
                bindingCount = (uint)bindings.Length, pBindings = slots,
            };
            Check(_api.vkCreateDescriptorSetLayout(_device, &setInfo, null, out var set), "create a push descriptor layout");
            var range = new VkPushConstantRange { stageFlags = pushStages, size = pushConstantBytes };
            var layoutInfo = new VkPipelineLayoutCreateInfo
            {
                setLayoutCount = 1, pSetLayouts = &set,
                pushConstantRangeCount = pushConstantBytes == 0 ? 0u : 1u, pPushConstantRanges = &range,
            };
            var status = _api.vkCreatePipelineLayout(_device, &layoutInfo, null, out var layout);
            if (status != VkResult.Success)
            {
                _api.vkDestroyDescriptorSetLayout(_device, set, null);
                Check(status, "create a pipeline layout");
            }
            return _layouts[name] = (set, layout);
        }
    }

    /// <summary>Pipeline layout over caller-owned set layouts (for example a bindless set at set 1).</summary>
    public VkPipelineLayout Layout(ReadOnlySpan<VkDescriptorSetLayout> sets, uint pushConstantBytes = 0,
        VkShaderStageFlags pushStages = VkShaderStageFlags.All)
    {
        var range = new VkPushConstantRange { stageFlags = pushStages, size = pushConstantBytes };
        fixed (VkDescriptorSetLayout* p = sets)
        {
            var info = new VkPipelineLayoutCreateInfo
            {
                setLayoutCount = (uint)sets.Length, pSetLayouts = p,
                pushConstantRangeCount = pushConstantBytes == 0 ? 0u : 1u, pPushConstantRanges = &range,
            };
            Check(_api.vkCreatePipelineLayout(_device, &info, null, out var layout), "create a pipeline layout");
            lock (_gate)
                _pipelineLayouts.Add(layout);
            return layout;
        }
    }

    public VkShaderModule Module(byte[] spirv)
    {
        if (spirv == null || spirv.Length == 0 || spirv.Length % 4 != 0)
            throw new ArgumentException("SPIR-V must be a non-empty multiple of 4 bytes.", nameof(spirv));
        string key = Convert.ToHexString(SHA256.HashData(spirv));
        lock (_gate)
        {
            if (_modules.TryGetValue(key, out var module))
                return module;
            fixed (byte* code = spirv)
            {
                var info = new VkShaderModuleCreateInfo { pCode = (uint*)code, codeSize = (nuint)spirv.Length };
                Check(_api.vkCreateShaderModule(_device, &info, null, out module), "create a shader module");
            }
            return _modules[key] = module;
        }
    }

    public VkPipeline Compute(VkPipelineLayout layout, byte[] spirv, string entry = "main")
    {
        var module = Module(spirv);
        var name = Utf8(entry);
        fixed (byte* entryName = name)
        {
            var info = new VkComputePipelineCreateInfo
            {
                flags = _descriptorBuffer ? VkPipelineCreateFlags.DescriptorBufferEXT : 0, layout = layout,
                stage = new VkPipelineShaderStageCreateInfo { stage = VkShaderStageFlags.Compute, module = module, pName = entryName },
            };
            VkPipeline pipeline;
            Check(_api.vkCreateComputePipelines(_device, _cache, 1, &info, null, &pipeline), $"create compute pipeline '{entry}'");
            return Track(pipeline);
        }
    }

    public VkPipeline Graphics(VkGraphicsDesc desc)
    {
        var stageList = new List<(VkShaderStageFlags Stage, byte[] Code, string Entry)>();
        void Add(VkShaderStageFlags stage, byte[] code, string entry)
        {
            if (code != null)
                stageList.Add((stage, code, entry));
        }
        Add(VkShaderStageFlags.Vertex, desc.Vertex, desc.VertexEntry);
        Add(VkShaderStageFlags.TessellationControl, desc.Hull, desc.HullEntry);
        Add(VkShaderStageFlags.TessellationEvaluation, desc.Domain, desc.DomainEntry);
        Add(VkShaderStageFlags.Geometry, desc.Geometry, desc.GeometryEntry);
        Add(VkShaderStageFlags.Fragment, desc.Fragment, desc.FragmentEntry);
        if (desc.Vertex == null)
            throw new ArgumentException("A graphics pipeline needs a vertex shader.", nameof(desc));

        var names = stageList.Select(s => Utf8(s.Entry)).ToArray();
        var handles = new System.Runtime.InteropServices.GCHandle[names.Length];
        try
        {
            var stages = stackalloc VkPipelineShaderStageCreateInfo[stageList.Count];
            for (int i = 0; i < stageList.Count; i++)
            {
                handles[i] = System.Runtime.InteropServices.GCHandle.Alloc(names[i], System.Runtime.InteropServices.GCHandleType.Pinned);
                stages[i] = new VkPipelineShaderStageCreateInfo
                {
                    stage = stageList[i].Stage, module = Module(stageList[i].Code),
                    pName = (byte*)handles[i].AddrOfPinnedObject(),
                };
            }

            int colors = desc.ColorFormats.Length;
            var blends = stackalloc VkPipelineColorBlendAttachmentState[Math.Max(1, colors)];
            for (int i = 0; i < colors; i++)
                blends[i] = desc.Blend != null ? desc.Blend[i] : new VkPipelineColorBlendAttachmentState
                {
                    colorWriteMask = VkColorComponentFlags.All,
                };
            var dynamic = stackalloc VkDynamicState[]
            {
                VkDynamicState.Viewport, VkDynamicState.Scissor, VkDynamicState.PrimitiveTopology,
                VkDynamicState.BlendConstants, VkDynamicState.StencilReference,
            };
            fixed (VkFormat* formats = desc.ColorFormats)
            fixed (VkVertexInputBindingDescription* vb = desc.VertexBindings)
            fixed (VkVertexInputAttributeDescription* va = desc.VertexAttributes)
            {
                bool stencil = desc.Stencil && HasStencil(desc.DepthFormat);
                var rendering = new VkPipelineRenderingCreateInfo
                {
                    colorAttachmentCount = (uint)colors, pColorAttachmentFormats = formats,
                    depthAttachmentFormat = desc.DepthFormat,
                    stencilAttachmentFormat = HasStencil(desc.DepthFormat) ? desc.DepthFormat : VkFormat.Undefined,
                };
                var vertexInput = new VkPipelineVertexInputStateCreateInfo
                {
                    vertexBindingDescriptionCount = (uint)desc.VertexBindings.Length, pVertexBindingDescriptions = vb,
                    vertexAttributeDescriptionCount = (uint)desc.VertexAttributes.Length, pVertexAttributeDescriptions = va,
                };
                var assembly = new VkPipelineInputAssemblyStateCreateInfo { topology = desc.Topology };
                var tessellation = new VkPipelineTessellationStateCreateInfo { patchControlPoints = desc.PatchControlPoints };
                var viewport = new VkPipelineViewportStateCreateInfo { viewportCount = 1, scissorCount = 1 };
                var raster = new VkPipelineRasterizationStateCreateInfo
                {
                    depthClampEnable = desc.DepthClamp, polygonMode = desc.Fill, cullMode = desc.Cull,
                    frontFace = desc.FrontFace, lineWidth = 1,
                    depthBiasEnable = desc.DepthBias != 0 || desc.DepthBiasSlope != 0,
                    depthBiasConstantFactor = desc.DepthBias, depthBiasClamp = desc.DepthBiasClamp,
                    depthBiasSlopeFactor = desc.DepthBiasSlope,
                };
                var multisample = new VkPipelineMultisampleStateCreateInfo
                {
                    rasterizationSamples = desc.Samples, alphaToCoverageEnable = desc.AlphaToCoverage,
                };
                var depth = new VkPipelineDepthStencilStateCreateInfo
                {
                    depthTestEnable = desc.DepthTest, depthWriteEnable = desc.DepthWrite,
                    depthCompareOp = desc.DepthTest ? desc.DepthCompare : VkCompareOp.Always,
                    stencilTestEnable = stencil, front = desc.StencilFront, back = desc.StencilBack,
                };
                var blend = new VkPipelineColorBlendStateCreateInfo { attachmentCount = (uint)colors, pAttachments = blends };
                var dynamicState = new VkPipelineDynamicStateCreateInfo { dynamicStateCount = 5, pDynamicStates = dynamic };
                var info = new VkGraphicsPipelineCreateInfo
                {
                    pNext = &rendering, flags = _descriptorBuffer ? VkPipelineCreateFlags.DescriptorBufferEXT : 0,
                    stageCount = (uint)stageList.Count, pStages = stages,
                    pVertexInputState = &vertexInput, pInputAssemblyState = &assembly,
                    pTessellationState = desc.Hull != null ? &tessellation : null,
                    pViewportState = &viewport, pRasterizationState = &raster, pMultisampleState = &multisample,
                    pDepthStencilState = &depth, pColorBlendState = &blend, pDynamicState = &dynamicState,
                    layout = desc.Layout,
                };
                VkPipeline pipeline;
                CheckPipeline(_api.vkCreateGraphicsPipelines(_device, _cache, 1, &info, null, &pipeline),
                    $"create graphics pipeline '{desc.Name}'");
                return Track(pipeline);
            }
        }
        finally
        {
            foreach (var handle in handles)
                if (handle.IsAllocated)
                    handle.Free();
        }
    }

    public VkSampler Sampler(in VkSamplerCreateInfo info)
    {
        var reduction = info.pNext == null ? VkSamplerReductionMode.WeightedAverage :
            ((VkSamplerReductionModeCreateInfo*)info.pNext)->reductionMode;
        string key = $"{info.magFilter},{info.minFilter},{info.mipmapMode},{info.addressModeU},{info.addressModeV}," +
            $"{info.addressModeW},{info.mipLodBias},{info.anisotropyEnable},{info.maxAnisotropy},{info.compareEnable}," +
            $"{info.compareOp},{info.minLod},{info.maxLod},{info.borderColor},{info.unnormalizedCoordinates},{reduction}";
        lock (_gate)
        {
            if (_samplers.TryGetValue(key, out var sampler))
                return sampler;
            fixed (VkSamplerCreateInfo* p = &info)
                Check(_api.vkCreateSampler(_device, p, null, out sampler), "create a sampler");
            return _samplers[key] = sampler;
        }
    }

    public VkSampler Sampler(SamplerDescription d3d) => Sampler(d3d.Filter, d3d.AddressU, d3d.AddressV, d3d.AddressW,
        d3d.MipLODBias, d3d.MaxAnisotropy, d3d.ComparisonFunction, BorderColorOf(d3d.BorderColor), d3d.MinLOD, d3d.MaxLOD);

    public VkSampler Sampler(StaticSamplerDescription d3d) => Sampler(d3d.Filter, d3d.AddressU, d3d.AddressV, d3d.AddressW,
        d3d.MipLODBias, d3d.MaxAnisotropy, d3d.ComparisonFunction, d3d.BorderColor switch
        {
            StaticBorderColor.OpaqueBlack => VkBorderColor.FloatOpaqueBlack,
            StaticBorderColor.OpaqueWhite => VkBorderColor.FloatOpaqueWhite,
            _ => VkBorderColor.FloatTransparentBlack,
        }, d3d.MinLOD, d3d.MaxLOD);

    private VkSampler Sampler(Filter filter, TextureAddressMode u, TextureAddressMode v, TextureAddressMode w, float bias,
        uint anisotropy, ComparisonFunction compare, VkBorderColor border, float minLod, float maxLod)
    {
        int f = (int)filter;
        // D3D12 filter bits: mip linear 0x1, mag linear 0x4, min linear 0x10, anisotropic 0x40, reduction 0x180.
        bool anisotropic = (f & 0x40) != 0;
        int reductionBits = (f >> 7) & 3;
        var reduction = new VkSamplerReductionModeCreateInfo
        {
            reductionMode = reductionBits == 2 ? VkSamplerReductionMode.Min : VkSamplerReductionMode.Max,
        };
        var info = new VkSamplerCreateInfo
        {
            pNext = reductionBits >= 2 ? &reduction : null,
            magFilter = (f & 0x4) != 0 || anisotropic ? VkFilter.Linear : VkFilter.Nearest,
            minFilter = (f & 0x10) != 0 || anisotropic ? VkFilter.Linear : VkFilter.Nearest,
            mipmapMode = (f & 0x1) != 0 || anisotropic ? VkSamplerMipmapMode.Linear : VkSamplerMipmapMode.Nearest,
            addressModeU = Address(u), addressModeV = Address(v), addressModeW = Address(w),
            mipLodBias = bias, anisotropyEnable = anisotropic && anisotropy > 1, maxAnisotropy = Math.Clamp(anisotropy, 1, 16),
            compareEnable = reductionBits == 1, compareOp = CompareOf(compare),
            minLod = minLod, maxLod = maxLod >= float.MaxValue ? Vulkan.VK_LOD_CLAMP_NONE : maxLod,
            borderColor = border,
        };
        return Sampler(info);
    }

    public static VkCompareOp CompareOf(ComparisonFunction function) => function switch
    {
        ComparisonFunction.Never => VkCompareOp.Never,
        ComparisonFunction.Less => VkCompareOp.Less,
        ComparisonFunction.Equal => VkCompareOp.Equal,
        ComparisonFunction.LessEqual => VkCompareOp.LessOrEqual,
        ComparisonFunction.Greater => VkCompareOp.Greater,
        ComparisonFunction.NotEqual => VkCompareOp.NotEqual,
        ComparisonFunction.GreaterEqual => VkCompareOp.GreaterOrEqual,
        _ => VkCompareOp.Always,
    };

    private static VkSamplerAddressMode Address(TextureAddressMode mode) => mode switch
    {
        TextureAddressMode.Mirror => VkSamplerAddressMode.MirroredRepeat,
        TextureAddressMode.Clamp => VkSamplerAddressMode.ClampToEdge,
        TextureAddressMode.Border => VkSamplerAddressMode.ClampToBorder,
        TextureAddressMode.MirrorOnce => VkSamplerAddressMode.MirrorClampToEdge,
        _ => VkSamplerAddressMode.Repeat,
    };

    // shortcut: non-preset D3D12 border colors snap to the nearest preset, add VK_EXT_custom_border_color if a pass needs one.
    private static VkBorderColor BorderColorOf(Vortice.Mathematics.Color4 c) =>
        c.A < 0.5f ? VkBorderColor.FloatTransparentBlack :
        c.R + c.G + c.B > 1.5f ? VkBorderColor.FloatOpaqueWhite : VkBorderColor.FloatOpaqueBlack;

    private static bool HasStencil(VkFormat format) =>
        format is VkFormat.D24UnormS8Uint or VkFormat.D32SfloatS8Uint or VkFormat.D16UnormS8Uint or VkFormat.S8Uint;

    private static byte[] Utf8(string text) => Encoding.UTF8.GetBytes(text + "\0");

    private VkPipeline Track(VkPipeline pipeline)
    {
        lock (_gate)
            _pipelines.Add(pipeline);
        return pipeline;
    }

    /// <summary>Destroys a pipeline from this factory now. The caller guarantees the GPU no longer uses it.</summary>
    public void Destroy(VkPipeline pipeline)
    {
        lock (_gate)
            if (!_pipelines.Remove(pipeline))
                return;
        _api.vkDestroyPipeline(_device, pipeline, null);
    }

    public void SaveCache()
    {
        if (_cachePath == null)
            return;
        ulong size;
        if (_api.vkGetPipelineCacheData(_device, _cache, &size, null) != VkResult.Success || size == 0)
            return;
        var data = new byte[size];
        fixed (byte* p = data)
            if (_api.vkGetPipelineCacheData(_device, _cache, &size, p) != VkResult.Success)
                return;
        try
        {
            string temporary = _cachePath + ".tmp";
            File.WriteAllBytes(temporary, data.AsSpan(0, (int)size).ToArray());
            File.Move(temporary, _cachePath, overwrite: true);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    public void Dispose()
    {
        SaveCache();
        lock (_gate)
        {
            foreach (var pipeline in _pipelines)
                _api.vkDestroyPipeline(_device, pipeline, null);
            foreach (var layout in _pipelineLayouts)
                _api.vkDestroyPipelineLayout(_device, layout, null);
            foreach (var (set, layout) in _layouts.Values)
            {
                _api.vkDestroyPipelineLayout(_device, layout, null);
                _api.vkDestroyDescriptorSetLayout(_device, set, null);
            }
            foreach (var sampler in _samplers.Values)
                _api.vkDestroySampler(_device, sampler, null);
            foreach (var module in _modules.Values)
                _api.vkDestroyShaderModule(_device, module, null);
            _pipelines.Clear();
            _pipelineLayouts.Clear();
            _layouts.Clear();
            _samplers.Clear();
            _modules.Clear();
        }
        _api.vkDestroyPipelineCache(_device, _cache, null);
    }

    /// <summary>A shortage of memory gets its own exception, because it can pass.</summary>
    internal static void CheckPipeline(VkResult status, string operation)
    {
        if (status is VkResult.ErrorOutOfHostMemory or VkResult.ErrorOutOfDeviceMemory)
            throw new InsufficientMemoryException($"Could not {operation}: {status}.");
        Check(status, operation);
    }

    private static void Check(VkResult status, string operation)
    {
        if (status != VkResult.Success)
            throw new InvalidOperationException($"Could not {operation}: {status}.");
    }
}
