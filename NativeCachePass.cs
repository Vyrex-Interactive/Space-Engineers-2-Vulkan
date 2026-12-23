using System;
using System.IO;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using Keen.VRage.Render12.Core;
using Keen.VRage.Render12.Core.CommandLists;
using Keen.VRage.Render12.Core.Device;
using Keen.VRage.Render12.Resources.BindableBuffers;
using Keen.VRage.Render12.Resources.Views;
using Keen.VRage.Render12.Resources.Utilities;
using SE2VK.Shaders;
using Vortice.Direct3D12;
using Vortice.Vulkan;

namespace SE2VK;

/// <summary>ExecuteIndirect with a dispatch-only signature: <see cref="Count"/> dispatches read at Offset + i * Stride.</summary>
/// With a Source, <see cref="VkIndirectArguments"/> fills Buffer first.
internal readonly record struct VkIndirectDispatch(VkBuffer Buffer, ulong Offset, uint Stride, uint Count, IStructuredBufferView Resource,
    VkIndirectSource Source = null);

internal sealed unsafe class NativeCachePass : IDisposable, INonpooledGPUResource
{
    private const int Threads = 16;
    private readonly VkGameDevice _core;
    private readonly Vkd3dInterop _interop;
    private readonly VkDevice _device;
    private readonly VkDeviceApi _api;
    private readonly int _bufferCount;
    private readonly uint _stride;
    private readonly RootParam[] _roots;
    private VkRootBinder _binder;
    private VkPipeline _pipeline;

    internal NativeCachePass(string shader, int bufferCount, uint stride)
        : this(shader, CreateClearRoots(bufferCount), [("THREAD_BLOCK_SIZE", Threads.ToString())])
    {
        _stride = stride;
    }

    // SpirvSourcePatches and include-case fixes, staged once per process.
    private static readonly Lazy<ShaderIncludeTree> PatchedShaders = new(() =>
        new ShaderIncludeTree(Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../VRage/GameData/Engine/Shaders"))));

    internal NativeCachePass(string shader, RootParam[] roots,
        (string, string)[] defines, string entry = "__ComputeShader", string model = "6_1")
    {
        _roots = roots;
        _bufferCount = roots.Length;
        _core = VkGameDevice.Current;
        _interop = _core.Interop;
        _device = _core.Device;
        _api = _core.Api;
        CreatePipeline(shader, defines, CreateBufferLayout(shader, roots), entry, model);
    }

    internal bool TryRecord(ID3D12GraphicsCommandList list, IRWStructuredBufferView indices, IRWStructuredBufferView life,
        uint x, uint y, uint z)
    {
        var values = stackalloc VkRootDescriptor[_bufferCount];
        if (x == 0 || y != 1 || z != 1 ||
            !GetBuffer(indices, (ulong)x * Threads, out values[0].Buffer) ||
            (_bufferCount == 2 && !GetBuffer(life, (ulong)x * Threads, out values[1].Buffer)))
            return false;

        Record(list, values, default, x, y, z, barriers: true);
        return true;
    }

    private int _compares;

    internal bool TryRecord(ComputeCommandList commands, uint x, uint y, uint z, Action stockForComparison = null,
        string label = null, VkIndirectDispatch indirect = default)
    {
        if (indirect.Count == 0 && (x == 0 || y == 0 || z == 0))
            return false;
        var values = stackalloc VkRootDescriptor[_bufferCount];
        var views = new VulkanResourceBindings.ViewLifetime(_api, _device);
        var outputs = stockForComparison != null ? new List<VulkanComputeComparison.Output>() : null;
        // shortcut: views are made per dispatch and retired four frames later; cache them per D3D view if this shows in profiles.
        CoreSystems.GPUResourcePool.DelayedDisposeNonpooled(views);
        if (!_binder.TryResolve(commands, values, views, outputs, out var table))
            return false;
        _binder.PrepareStates(commands, indirect.Resource, indirect.Source?.CountResource);
        if (Vendor.FrameCounters.Enabled)
        {
            Vendor.FrameCounters.Add(Vendor.FrameCounters.Kind.Dispatches);
            Vendor.FrameCounters.Add(Vendor.FrameCounters.Kind.Views, views.Count);
            Vendor.FrameCounters.Max(Vendor.FrameCounters.Kind.MaxViews, views.Count);
            if (indirect.Count != 0)
                Vendor.FrameCounters.Add(Vendor.FrameCounters.Kind.Indirect);
            if (stockForComparison != null)
                Vendor.FrameCounters.Add(Vendor.FrameCounters.Kind.Compares);
        }
        if (Vendor.GpuCheckpoints.Enabled)
            Vendor.GpuCheckpoints.Detail = label ?? $"{x}x{y}x{z}";
        // Without D3D12, Render12's requested states become our barriers. They miss our own buffers and rewritten arguments.
        bool barriers = !VkStandalone.Enabled || indirect.Source != null;
        for (int i = 0; i < _roots.Length && !barriers; i++)
            barriers = commands._requestedRootParameters[i].Item2.Object is GameVulkanStorageBuffer;
        var list = commands._d3dCommandList;
        var comparison = outputs == null ? null : VulkanComputeComparison.TryCreate(_interop, _api, _device, outputs);
        if (comparison == null)
        {
            if (outputs != null)
                VulkanComputeComparison.Skipped(label, outputs);
            Record(list, values, table, x, y, z, barriers, indirect);
            return true;
        }
        comparison.Label = label;
        comparison.Save(_interop.Begin(list));
        _interop.End(list);
        stockForComparison();
        comparison.CaptureStockAndRestore(_interop.Begin(list));
        _interop.End(list);
        if (VulkanComputeComparison.IsControl(label) && (_compares++ & 1) != 0)
        {
            comparison.Label = "CONTROL " + label;
            stockForComparison();
        }
        else
            Record(list, values, table, x, y, z, barriers, indirect);
        comparison.CaptureNative(_interop.Begin(list));
        _interop.End(list);
        return true;
    }

    /// <param name="constant">Every command starts with a value for root 0, which must be a Constant32Bit.</param>
    internal bool TryIndirect(IStructuredBufferView arguments, int offset, uint stride, uint count, bool constant,
        IStructuredBufferView countBuffer, int countOffset, out VkIndirectDispatch indirect)
    {
        indirect = default;
        if (constant && _roots[0].Kind != RootParamKind.Constant32Bit)
            return false;
        if (constant || countBuffer != null)
            return _core.IndirectArguments.Value.TryPrepare(arguments, offset, stride, count, constant, countBuffer, countOffset, out indirect);
        var (resource, start) = arguments.D3DResourceExt;
        if (resource == null || start < 0 || offset < 0 || count == 0)
            return false;
        var buffer = _interop.GetBuffer(resource, out ulong baseOffset);
        ulong first = baseOffset + (ulong)start + (ulong)offset;
        if (buffer.Handle == 0 || first % 4 != 0)
            return false;
        indirect = new VkIndirectDispatch(buffer, first, stride, count, arguments);
        return true;
    }

    /// <summary>The root that made the last TryRecord fall back.</summary>
    internal string LastFailure => _binder.LastFailure;

    private void Record(ID3D12GraphicsCommandList list, VkRootDescriptor* values, in VkTableSet table,
        uint x, uint y, uint z, bool barriers, VkIndirectDispatch indirect = default)
    {
        VkCommandBuffer command = _interop.Begin(list);
        if (indirect.Source != null)
            _core.IndirectArguments.Value.Record(command, indirect);
        if (barriers)
            MemoryBarrier(command, VkAccessFlags2.MemoryRead | VkAccessFlags2.MemoryWrite,
                VkAccessFlags2.ShaderStorageRead | VkAccessFlags2.ShaderStorageWrite | VkAccessFlags2.UniformRead |
                VkAccessFlags2.ShaderSampledRead | VkAccessFlags2.IndirectCommandRead);
        _api.vkCmdBindPipeline(command, VkPipelineBindPoint.Compute, _pipeline);
        _binder.Bind(command, VkPipelineBindPoint.Compute, values, table);
        if (indirect.Count == 0)
            _api.vkCmdDispatch(command, x, y, z);
        for (uint i = 0; i < indirect.Count; i++)
        {
            if (indirect.Source is { Constant: true })
            {
                values[0].Buffer = new VkDescriptorBufferInfo { buffer = indirect.Buffer, offset = i * VkIndirectArguments.Slot, range = 4 };
                _binder.Bind(command, VkPipelineBindPoint.Compute, values, table);
            }
            _api.vkCmdDispatchIndirect(command, indirect.Buffer, indirect.Offset + i * indirect.Stride);
        }
        if (barriers)
            MemoryBarrier(command, VkAccessFlags2.ShaderStorageWrite, VkAccessFlags2.MemoryRead | VkAccessFlags2.MemoryWrite);
        int end = _interop.End(list);
        if (end < 0)
            Plugin.Log($"Ending live Vulkan command buffer interop returned 0x{end:X8} after dispatch.");
        _binder.Restore(list);
    }

    private bool GetBuffer(IRWStructuredBufferView view, ulong elements, out VkDescriptorBufferInfo info)
    {
        info = default;
        if (view.Stride != _stride || view.ElementCount <= 0 || (ulong)view.ElementCount < elements)
            return false;
        VkBuffer buffer = _interop.GetBuffer(view.D3DResource, out ulong baseOffset);
        ulong offset = checked(baseOffset + view.ByteOffset);
        ulong range = elements * _stride;
        if (buffer.Handle == 0 || offset % _core.Limits.minStorageBufferOffsetAlignment != 0 || range > _core.Limits.maxStorageBufferRange)
            return false;
        info = new VkDescriptorBufferInfo { buffer = buffer, offset = offset, range = range };
        return true;
    }

    private void MemoryBarrier(VkCommandBuffer command, VkAccessFlags2 before, VkAccessFlags2 after)
    {
        var barrier = new VkMemoryBarrier2
        {
            srcStageMask = VkPipelineStageFlags2.AllCommands,
            srcAccessMask = before,
            dstStageMask = VkPipelineStageFlags2.AllCommands,
            dstAccessMask = after,
        };
        var dependency = new VkDependencyInfo { memoryBarrierCount = 1, pMemoryBarriers = &barrier };
        _api.vkCmdPipelineBarrier2(command, &dependency);
    }

    private static RootParam[] CreateClearRoots(int count)
    {
        var roots = new RootParam[count];
        for (int i = 0; i < count; i++)
            roots[i] = new RootParam(RootParamKind.IRWStructuredBufferView, i, 0, Stages: VkShaderStageFlags.Compute);
        return roots;
    }

    // Each register class gets its own binding range in DXC's output, so a binding decodes back to
    // (space, class, register) without collisions, including resources outside the root signature.
    private const uint ClassRange = 100000;
    internal static readonly string[] ShiftArgs =
    [
        "-spirv", "-fspv-target-env=vulkan1.2", "-fvk-use-dx-layout",
        "-fvk-b-shift", "0", "all", "-fvk-s-shift", "100000", "all",
        "-fvk-u-shift", "200000", "all", "-fvk-t-shift", "300000", "all",
        // DXC types RWTexture2D<float2> as Rg32f; the view is often R16G16Unorm (RTGI_Flat_Normals), which is undefined behaviour. The game's Windows DXC 1.6 lacks the flag.
        .. (OperatingSystem.IsLinux() ? new[] { "-fspv-use-unknown-image-format" } : []),
    ];

    private static char RegisterClass(RootParamKind kind) => kind switch
    {
        RootParamKind.IConstantBufferView or RootParamKind.Constant32Bit or RootParamKind.VertexBias => 'b',
        RootParamKind.IRWStructuredBufferView or RootParamKind.IRWCountedStructuredBufferView or RootParamKind.IRWTexture2DView or
            RootParamKind.IRWTexture2DArrayView or RootParamKind.RWTexture2DViewTable => 'u',
        RootParamKind.Sampler => 's',
        _ => 't',
    };

    internal static VkDescriptorType DescriptorType(RootParamKind kind) => kind switch
    {
        RootParamKind.IConstantBufferView or RootParamKind.Constant32Bit or RootParamKind.VertexBias => VkDescriptorType.UniformBuffer,
        RootParamKind.ITexture2DView or RootParamKind.ITexture2DArrayView or RootParamKind.ITextureCubeView => VkDescriptorType.SampledImage,
        RootParamKind.IRWTexture2DView or RootParamKind.IRWTexture2DArrayView => VkDescriptorType.StorageImage,
        _ => VkDescriptorType.StorageBuffer,
    };

    // Set 0 holds one push descriptor per root, binding = root index, and the counter of a counted root at root count + index. The managed table lives in VkBindless set 1,
    // descriptor tables in VkRootBinder.TableSet.
    private static SpirvBindingLayout CreateBufferLayout(string shader, RootParam[] roots)
    {
        var slots = new List<SpirvBinding>(roots.Length);
        for (int i = 0; i < roots.Length; i++)
            if (roots[i].Kind != RootParamKind.SRVManaged && !VkRootBinder.IsTable(roots[i].Kind))
                slots.Add(new SpirvBinding(i, 0, i, DescriptorType(roots[i].Kind), 1, VkShaderStageFlags.Compute));
        for (int i = 0; i < roots.Length; i++)
            if (roots[i].Kind == RootParamKind.IRWCountedStructuredBufferView)
                slots.Add(new SpirvBinding(i, 0, roots.Length + i, VkDescriptorType.StorageBuffer, 1, VkShaderStageFlags.Compute));
        return new SpirvBindingLayout(ShiftArgs, slots.ToArray());
    }

    // VkBindless binding of a managed-table register (Common/Resources/Managed.hlsli ranges).
    private static uint ManagedBinding(int register) => register switch
    {
        < 8192 => 0, < 9216 => 1, < 25600 => 2, _ => 3,
    };

    /// <summary>
    /// Moves every descriptor the module still uses to set 0, binding = root parameter index. Registers of an
    /// SRVManaged root go to <see cref="VkBindless.ResourceSet"/>, table roots to <see cref="VkRootBinder.TableSet"/>, and samplers outside the roots (Render12's
    /// static s0-s9 space0 and LOD-biased s0-s2 space1) to <see cref="VkBindless.SamplerSet"/>, only when
    /// <paramref name="implicitBinding"/> does not place them. Returns whether the module needs the bindless sets.
    /// </summary>
    internal static bool RemapDescriptors(byte[] spirv, RootParam[] roots, Func<uint, char, int, int> implicitBinding = null)
    {
        var words = MemoryMarshal.Cast<byte, uint>(spirv.AsSpan());
        var sets = new Dictionary<uint, int>();
        var bindings = new Dictionary<uint, int>();
        var types = new Dictionary<uint, int>(); // result id -> word index of its OpType*/OpVariable
        bool bindless = false;
        for (int i = 5; i < words.Length;)
        {
            uint header = words[i];
            int length = (int)(header >> 16);
            if (length == 0 || length > words.Length - i)
                throw new InvalidOperationException("Invalid SPIR-V instruction size.");
            if ((header & 0xffff) == 71 && length >= 4) // OpDecorate
            {
                if (words[i + 2] == 34) sets[words[i + 1]] = i + 3; // DescriptorSet
                else if (words[i + 2] == 33) bindings[words[i + 1]] = i + 3; // Binding
            }
            uint op = header & 0xffff;
            if (op is 26 or 25 or 28 or 29 && length >= 2) types[words[i + 1]] = i; // OpTypeSampler/Image/Array/RuntimeArray
            else if (op is 32 or 59 && length >= 4) types[words[i + (op == 32 ? 1 : 2)]] = i; // OpTypePointer, OpVariable
            i += length;
        }
        foreach (var (target, bindingWord) in bindings)
        {
            if (!sets.TryGetValue(target, out int setWord))
                throw new NotSupportedException("A SPIR-V binding has no descriptor set.");
            uint space = words[setWord], binding = words[bindingWord];
            bool counter = binding / ClassRange == 4; // vk::counter_binding in SpirvSourcePatches
            char cls = counter ? 'u' : "bsut"[(int)Math.Min(binding / ClassRange, 3)];
            // D3D binds a texture declared at register(sN) as an SRV, so treat it as tN (PostProcess/CopyPreprocess.hlsl).
            if (cls == 's' && !IsSampler(words, types, target))
                cls = 't';
            int register = (int)(binding % ClassRange);
            int root = Array.FindIndex(roots, r => r.Space == space && RegisterClass(r.Kind) == cls &&
                register >= r.Register && register < r.Register + r.Count);
            if (root < 0 && implicitBinding != null)
                root = implicitBinding(space, cls, register);
            if (root >= 0 && IsArrayedImage(words, types, target))
                roots[root] = roots[root] with { Arrayed = true };
            if (root >= 0 && VkRootBinder.IsTable(roots[root].Kind))
            {
                // One binding per table root, so only an array declared at the table's first register maps.
                if (register != roots[root].Register)
                    throw new NotSupportedException($"Shader declares {cls}{register} space {space} apart from its table array.");
                words[setWord] = VkRootBinder.TableSet;
                words[bindingWord] = (uint)root;
                bindless = true;
                continue;
            }
            if (root >= 0 && roots[root].Kind == RootParamKind.SRVManaged)
            {
                words[setWord] = VkBindless.ResourceSet;
                words[bindingWord] = ManagedBinding(register - roots[root].Register);
                bindless = true;
                continue;
            }
            if (root < 0 && cls == 's' && (space == 0 && register < 10 || space == 1 && register < 3))
            {
                words[setWord] = VkBindless.SamplerSet;
                words[bindingWord] = (space == 0 ? VkBindless.StaticSamplerBinding : VkBindless.DynamicSamplerBinding) + (uint)register;
                bindless = true;
                continue;
            }
            if (root < 0)
                throw new NotSupportedException($"Shader uses {cls}{register} space {space}, which is not in its root signature.");
            words[setWord] = 0;
            words[bindingWord] = (uint)(counter ? roots.Length + root : root);
        }
        return bindless;
    }

    // Word index of the type a variable holds behind its pointer and arrays, or -1 for a type that is not in the table.
    private static int InnerType(Span<uint> words, Dictionary<uint, int> types, uint variable)
    {
        uint id = variable;
        for (int depth = 0; depth < 4 && types.TryGetValue(id, out int at); depth++)
        {
            switch (words[at] & 0xffff)
            {
                case 59: id = words[at + 1]; break; // variable -> pointer type
                case 32: id = words[at + 3]; break; // pointer -> pointee
                case 28 or 29: id = words[at + 2]; break; // array -> element
                default: return at;
            }
        }
        return -1;
    }

    private static bool IsSampler(Span<uint> words, Dictionary<uint, int> types, uint variable) =>
        InnerType(words, types, variable) is >= 0 and var at && (words[at] & 0xffff) == 26;

    private static bool IsArrayedImage(Span<uint> words, Dictionary<uint, int> types, uint variable) =>
        InnerType(words, types, variable) is >= 0 and var at && (words[at] & 0xffff) == 25 && words[at + 5] == 1;

    private static readonly string CacheDirectory = Path.Combine(Path.GetDirectoryName(typeof(NativeCachePass).Assembly.Location)!, "spirv-cache");

    internal static byte[] CompileCached(string shaderRoot, string shader, string entry, string model,
        (string, string)[] defines, string[] args, ShaderStage stage = ShaderStage.Compute)
    {
        string full = Path.Combine(shaderRoot, shader);
        string key = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(
            string.Join("\0", [shader, entry, model, .. defines.Select(d => d.Item1 + "=" + d.Item2), .. args,
                Environment.GetEnvironmentVariable("SE2VK_DXC") ?? "", ShaderStamp(shaderRoot), Shaders.SpirvSourcePatches.Version]))));
        string cached = Path.Combine(CacheDirectory, key + ".spv");
        if (File.Exists(cached))
            return File.ReadAllBytes(cached);
        string scratch = Directory.CreateTempSubdirectory("se2vk-compute-").FullName;
        try
        {
            var (spirv, errors) = new SpirvCompiler(shaderRoot, scratch).Compile(full, entry, stage, defines, model, args);
            if (spirv == null)
                throw new InvalidOperationException(errors);
            Directory.CreateDirectory(CacheDirectory);
            string partial = $"{cached}.{Guid.NewGuid():N}.tmp"; // two threads can compile the same shader
            File.WriteAllBytes(partial, spirv);
            File.Move(partial, cached, overwrite: true);
            return spirv;
        }
        finally
        {
            Directory.Delete(scratch, recursive: true);
        }
    }

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, string> Stamps = new();

    // shortcut: symlinked (unpatched) files count by newest time, real files by content; hash all if stale SPIR-V shows up.
    private static string ShaderStamp(string root) => Stamps.GetOrAdd(root, r =>
    {
        using var hash = System.Security.Cryptography.IncrementalHash.CreateHash(System.Security.Cryptography.HashAlgorithmName.SHA256);
        long newest = 0;
        foreach (string file in Directory.EnumerateFiles(r, "*.hlsl*", SearchOption.AllDirectories).Order(StringComparer.Ordinal))
        {
            var info = new FileInfo(file);
            if (info.LinkTarget == null)
                hash.AppendData(File.ReadAllBytes(file));
            else
                newest = Math.Max(newest, info.ResolveLinkTarget(true)!.LastWriteTimeUtc.Ticks);
        }
        return newest + Convert.ToHexString(hash.GetHashAndReset());
    });

    private void CreatePipeline(string shader, (string, string)[] defines, SpirvBindingLayout bindings, string entry, string model)
    {
        string shaderRoot = PatchedShaders.Value.Root;
        VkShaderModule module = default;
        try
        {
            byte[] spirv = CompileCached(shaderRoot, shader, entry, model, defines, bindings.DxcArgs);
            SpirvFunctionMemory.Check(spirv);
            _binder = new VkRootBinder(_core, _roots, bindings.Bindings, RemapDescriptors(spirv, _roots));
            fixed (byte* code = spirv)
            {
                var info = new VkShaderModuleCreateInfo { pCode = (uint*)code, codeSize = (nuint)spirv.Length };
                Check(_api.vkCreateShaderModule(_device, &info, null, out module), "create cache shader module");
            }
            fixed (byte* name = System.Text.Encoding.UTF8.GetBytes(entry + "\0"))
            {
                var stage = new VkPipelineShaderStageCreateInfo { stage = VkShaderStageFlags.Compute, module = module, pName = name };
                var info = new VkComputePipelineCreateInfo
                {
                    layout = _binder.Layout, stage = stage,
                    flags = _core.DescriptorBuffer ? VkPipelineCreateFlags.DescriptorBufferEXT : 0,
                };
                VkPipeline pipeline;
                Check(_api.vkCreateComputePipelines(_device, default, 1, &info, null, &pipeline), "create cache compute pipeline");
                _pipeline = pipeline;
            }
        }
        finally
        {
            if (module.Handle != 0)
                _api.vkDestroyShaderModule(_device, module);
        }
    }

    public void GPUDispose() => Dispose();

    public void Dispose()
    {
        if (_pipeline.Handle != 0) _api.vkDestroyPipeline(_device, _pipeline);
    }

    private static void Check(VkResult result, string what)
    {
        if (result != VkResult.Success)
            throw new InvalidOperationException($"Failed to {what}: {result}");
    }
}
