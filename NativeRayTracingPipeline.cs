using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Keen.VRage.Render12.Core;
using Keen.VRage.Render12.Core.CommandLists;
using Keen.VRage.Render12.Core.Device;
using Keen.VRage.Render12.Resources.BindableBuffers;
using Keen.VRage.Render12.Resources.DescriptorHeap;
using Keen.VRage.Render12.Resources.PipelineStates;
using Keen.VRage.Render12.Resources.Shaders;
using Keen.VRage.Render12.Resources.Utilities;
using Keen.VRage.Render12.Resources.Views;
using SE2VK.Shaders;
using Vortice.Direct3D12;
using Vortice.Vulkan;
using RenderRootParameter = Keen.VRage.Render12.Resources.RootSignature.RootParameter;
using RenderRootParameterType = Keen.VRage.Render12.Resources.RootSignature.RootParameterType;

namespace SE2VK;

/// <summary>
/// A DXR state object rebuilt as a VK_KHR_ray_tracing_pipeline with a shader binding table in the same layout as
/// Render12's (raygen at 0, misses at 64, two hit records per material). Single-view roots are push descriptors at
/// set 0, binding = root parameter index. SRVManaged and implicit samplers use VkBindless sets 1 and 2, and
/// descriptor-table roots one per-frame VkBindless table set at set 3 (binding = root index). When the root
/// signature has more single views than one push set holds, all but the TLAS go to set 3 as well.
/// </summary>
internal sealed unsafe class NativeRayTracingPipeline : INonpooledGPUResource
{
    private const uint Record = 32, MaxPushDescriptors = 32;
    private const VkShaderStageFlags RayStages = VkShaderStageFlags.RaygenKHR | VkShaderStageFlags.MissKHR |
        VkShaderStageFlags.ClosestHitKHR | VkShaderStageFlags.AnyHitKHR | VkShaderStageFlags.IntersectionKHR;

    private const uint TableSet = 3;

    private readonly VkGameDevice _core;
    private readonly VulkanResourceBindings _resources;
    private readonly (int Root, RootParamKind Kind, bool Structure)[] _slots;
    private readonly (int Root, RootParamKind Kind)[] _tables;
    private readonly VkDescriptorSetLayout _tableLayout;
    private readonly bool _bindless;
    private readonly VkPipelineLayout _layout;
    private readonly VkPipeline _pipeline;
    private readonly VkOwnedBuffer _table;
    private readonly VkStridedDeviceAddressRegionKHR _raygen, _miss, _hit;
    private readonly string _name;
    private bool _traced, _reportedFallback;
    private int _dispatches, _compared;
    // SE2VK_RT_TRACE_COMPARE=N (N>1) compares every Nth dispatch of each pipeline, at most 40 times, to catch dispatches that write data.
    private static readonly int CompareEvery = int.TryParse(Environment.GetEnvironmentVariable("SE2VK_RT_TRACE_COMPARE"), out var every) ? every : 0;

    private NativeRayTracingPipeline(VkGameDevice core, string name, (int, RootParamKind, bool)[] slots, (int, RootParamKind)[] tables,
        VkDescriptorSetLayout tableLayout, bool bindless, VkPipelineLayout layout, VkPipeline pipeline, VkOwnedBuffer table, ulong tableBase,
        int rayTypes, int hitGroups)
    {
        _core = core;
        _name = name;
        _slots = slots;
        _tables = tables;
        _tableLayout = tableLayout;
        _bindless = bindless;
        _layout = layout;
        _pipeline = pipeline;
        _table = table;
        _resources = new VulkanResourceBindings(core.Interop, core.Api, core.Device, core.Limits);
        _raygen = new VkStridedDeviceAddressRegionKHR { deviceAddress = tableBase, stride = Record, size = Record };
        _miss = new VkStridedDeviceAddressRegionKHR { deviceAddress = tableBase + 2 * Record, stride = Record, size = (ulong)rayTypes * Record };
        _hit = new VkStridedDeviceAddressRegionKHR
        {
            deviceAddress = tableBase + (ulong)(2 + rayTypes + rayTypes % 2) * Record, stride = Record, size = 2ul * (ulong)hitGroups * Record,
        };
    }

    internal static NativeRayTracingPipeline Create(string name, RenderRootParameter[] parameters, RayTracingPSODescription description)
    {
        var core = VkGameDevice.Current;
        if (!core.RayTracing || !core.BufferDeviceAddress)
            throw new NotSupportedException("The game device has no VK_KHR_ray_tracing_pipeline.");
        var rays = description.RayShaderArray ?? [];
        if (rays.Length == 0 || rays.Length > 2)
            throw new NotSupportedException($"{rays.Length} ray types.");
        int hitGroups = rays.Max(r => r.HitGroupShaderArray?.Length ?? 0);
        var roots = parameters.Select(ToRoot).ToArray();
        bool spill = roots.Count(r => Single.Contains(r.Kind) && r.Space >= 0) > MaxPushDescriptors;

        // Stage list: raygen, one miss per ray type, then any-hit and closest-hit per material and ray type.
        var stages = new List<(byte[] Spirv, string Entry, VkShaderStageFlags Stage)>();
        var stageIndex = new Dictionary<(string, string), uint>();
        var used = new Dictionary<int, bool>(); // root -> bound as an acceleration structure
        var tables = new SortedSet<int>(); // roots in the table set
        bool bindless = false;
        uint AddStage(ShaderDescription shader, VkShaderStageFlags stage)
        {
            if (shader.Equals(default(ShaderDescription)))
                return Vulkan.VK_SHADER_UNUSED_KHR;
            string entry = shader.CustomOptions?.EntryFunction ?? throw new NotSupportedException("A ray tracing shader has no entry point.");
            byte[] spirv = CompileLibrary(shader, entry);
            SpirvFunctionMemory.Check(spirv);
            bindless |= NativeCachePass.RemapDescriptors(spirv, roots);
            foreach (var (root, isStructure) in Bindings(spirv, roots, spill))
            {
                if (IsTable(roots[root].Kind) || spill && !isStructure)
                {
                    tables.Add(root);
                    continue;
                }
                if (isStructure && roots[root].Kind != RootParamKind.IStructuredBufferView)
                    throw new NotSupportedException($"Root {root} ({roots[root].Kind}) is bound as an acceleration structure.");
                if (used.TryGetValue(root, out bool seen) && seen != isStructure)
                    throw new NotSupportedException($"Root {root} is bound as an acceleration structure and as a buffer.");
                used[root] = isStructure;
            }
            var key = (Convert.ToHexString(SHA256.HashData(spirv)), entry);
            if (!stageIndex.TryGetValue(key, out uint index))
            {
                stageIndex[key] = index = (uint)stages.Count;
                stages.Add((spirv, entry, stage));
            }
            return index;
        }

        var groups = new List<VkRayTracingShaderGroupCreateInfoKHR>();
        VkRayTracingShaderGroupCreateInfoKHR General(uint shader) => new()
        {
            type = VkRayTracingShaderGroupTypeKHR.General, generalShader = shader,
            closestHitShader = Vulkan.VK_SHADER_UNUSED_KHR, anyHitShader = Vulkan.VK_SHADER_UNUSED_KHR,
            intersectionShader = Vulkan.VK_SHADER_UNUSED_KHR,
        };
        groups.Add(General(AddStage(description.RayGenerationShader, VkShaderStageFlags.RaygenKHR)));
        foreach (var ray in rays)
            groups.Add(General(AddStage(ray.MissShader, VkShaderStageFlags.MissKHR)));
        var hitGroupIndex = new int[rays.Length, hitGroups];
        for (int i = 0; i < rays.Length; i++)
            for (int j = 0; j < hitGroups; j++)
            {
                var hit = j < (rays[i].HitGroupShaderArray?.Length ?? 0) ? rays[i].HitGroupShaderArray[j] : default;
                if (!hit.IntersectionShader.Equals(default(ShaderDescription)))
                    throw new NotSupportedException("Intersection shaders.");
                hitGroupIndex[i, j] = groups.Count;
                groups.Add(new VkRayTracingShaderGroupCreateInfoKHR
                {
                    type = VkRayTracingShaderGroupTypeKHR.TrianglesHitGroup, generalShader = Vulkan.VK_SHADER_UNUSED_KHR,
                    closestHitShader = AddStage(hit.ClosestHitShader, VkShaderStageFlags.ClosestHitKHR),
                    anyHitShader = AddStage(hit.AnyHitShader, VkShaderStageFlags.AnyHitKHR),
                    intersectionShader = Vulkan.VK_SHADER_UNUSED_KHR,
                });
            }

        var slots = used.OrderBy(pair => pair.Key).Select(pair => (pair.Key, roots[pair.Key].Kind, pair.Value)).ToArray();
        if (slots.Length > MaxPushDescriptors)
            throw new NotSupportedException($"{slots.Length} descriptors do not fit one push descriptor set.");
        var bindings = slots.Select(slot => new VkBinding((uint)slot.Key, DescriptorType(slot.Kind, slot.Value), 1, RayStages)).ToArray();
        var push = core.Pipelines.PushLayout(bindings);
        var layout = push.Layout;
        var tableRoots = tables.Select(root => (root, roots[root].Kind)).ToArray();
        VkDescriptorSetLayout tableLayout = default;
        if (bindless || tableRoots.Length != 0)
        {
            var sets = new List<VkDescriptorSetLayout> { push.Set, core.Bindless.ResourceLayout, core.Bindless.SamplerLayout };
            if (tableRoots.Length != 0)
            {
                var tableBindings = tableRoots.Select(t => new VkDescriptorSetLayoutBinding
                {
                    binding = (uint)t.root, descriptorType = DescriptorType(t.Kind, false),
                    descriptorCount = (uint)roots[t.root].Count, stageFlags = RayStages,
                }).ToArray();
                sets.Add(tableLayout = core.Bindless.TableLayout(tableBindings));
            }
            layout = core.Pipelines.Layout(sets.ToArray());
            bindless = true;
        }

        var properties = new VkPhysicalDeviceRayTracingPipelinePropertiesKHR();
        var properties2 = new VkPhysicalDeviceProperties2 { pNext = &properties };
        core.InstanceApi.vkGetPhysicalDeviceProperties2(core.Physical, &properties2);
        if (properties.shaderGroupHandleSize != Record || properties.shaderGroupBaseAlignment > 2 * Record ||
            Record % properties.shaderGroupHandleAlignment != 0)
            throw new NotSupportedException($"Shader group handles of {properties.shaderGroupHandleSize} bytes, " +
                $"base alignment {properties.shaderGroupBaseAlignment}; Render12's table layout needs 32 and 64.");
        if (description.MaxRecursionDepth > properties.maxRayRecursionDepth)
            throw new NotSupportedException($"Recursion depth {description.MaxRecursionDepth}.");

        Plugin.Log($"Compiling Vulkan ray tracing pipeline {name}: {stages.Count} stages ({stages.Sum(s => s.Spirv.Length)} SPIR-V bytes), {groups.Count} groups.");
        long started = System.Diagnostics.Stopwatch.GetTimestamp();
        var pipeline = CreatePipeline(core, layout, stages, groups, (uint)description.MaxRecursionDepth, name);
        Plugin.Log($"Driver compiled {name} in {System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalSeconds:F1} s.");
        VkOwnedBuffer table = null;
        try
        {
            var handles = new byte[groups.Count * Record];
            fixed (byte* data = handles)
                Check(core.Api.vkGetRayTracingShaderGroupHandlesKHR(core.Device, pipeline, 0, (uint)groups.Count, (ulong)handles.Length, data),
                    "read shader group handles");
            int records = 2 + rays.Length + rays.Length % 2 + 2 * hitGroups;
            ulong alignment = Math.Max(1u, properties.shaderGroupBaseAlignment);
            table = core.CreateBuffer(name + " SBT", (ulong)records * Record + alignment,
                VkBufferUsageFlags.ShaderBindingTableKHR | VkBufferUsageFlags.ShaderDeviceAddress, VkMemoryUse.Upload);
            ulong start = (table.Address + alignment - 1) / alignment * alignment;
            byte* mapped = table.Mapped + (start - table.Address);
            new Span<byte>(mapped, records * (int)Record).Clear();
            void Put(int recordIndex, int group) => handles.AsSpan(group * (int)Record, (int)Record).CopyTo(new Span<byte>(mapped + recordIndex * Record, (int)Record));
            Put(0, 0);
            for (int i = 0; i < rays.Length; i++)
                Put(2 + i, 1 + i);
            int hitStart = 2 + rays.Length + rays.Length % 2;
            for (int j = 0; j < hitGroups; j++)
                for (int r = 0; r < 2; r++)
                    Put(hitStart + 2 * j + r, hitGroupIndex[Math.Min(r, rays.Length - 1), j]);
            Plugin.Log($"Created Vulkan ray tracing pipeline {name}: {stages.Count} stages, {groups.Count} groups, {slots.Length} push descriptors " +
                $"(roots {string.Join(",", slots.Select(s => $"{s.Key}:{(s.Value ? "Structure" : s.Kind)}"))}), " +
                $"tables [{string.Join(",", tableRoots.Select(t => $"{t.root}:{t.Kind}"))}], bindless {bindless}.");
            return new NativeRayTracingPipeline(core, name, slots, tableRoots, tableLayout, bindless, layout, pipeline, table, start,
                rays.Length, hitGroups);
        }
        catch
        {
            table?.Retire();
            core.Api.vkDestroyPipeline(core.Device, pipeline, null);
            throw;
        }
    }

    private static VkPipeline CreatePipeline(VkGameDevice core, VkPipelineLayout layout,
        List<(byte[] Spirv, string Entry, VkShaderStageFlags Stage)> stages, List<VkRayTracingShaderGroupCreateInfoKHR> groups, uint depth, string name)
    {
        var names = stages.Select(s => Marshal.StringToHGlobalAnsi(s.Entry)).ToArray();
        try
        {
            var stageInfos = new VkPipelineShaderStageCreateInfo[stages.Count];
            for (int i = 0; i < stages.Count; i++)
                stageInfos[i] = new VkPipelineShaderStageCreateInfo
                {
                    stage = stages[i].Stage, module = core.Pipelines.Module(stages[i].Spirv), pName = (byte*)names[i],
                };
            var groupInfos = groups.ToArray();
            fixed (VkPipelineShaderStageCreateInfo* pStages = stageInfos)
            fixed (VkRayTracingShaderGroupCreateInfoKHR* pGroups = groupInfos)
            {
                var info = new VkRayTracingPipelineCreateInfoKHR
                {
                    flags = core.DescriptorBuffer ? VkPipelineCreateFlags.DescriptorBufferEXT : 0,
                    stageCount = (uint)stageInfos.Length, pStages = pStages,
                    groupCount = (uint)groupInfos.Length, pGroups = pGroups,
                    maxPipelineRayRecursionDepth = depth, layout = layout,
                };
                VkPipeline pipeline;
                Check(core.Api.vkCreateRayTracingPipelinesKHR(core.Device, default, core.Pipelines.Cache, 1, &info, null, &pipeline),
                    $"create ray tracing pipeline {name}");
                return pipeline;
            }
        }
        finally
        {
            foreach (var p in names)
                Marshal.FreeHGlobal(p);
        }
    }

    /// <summary>Records vkCmdTraceRaysKHR in place of the D3D12 DispatchRays. Render12 already resolved resource states.</summary>
    internal bool TryTrace(ComputeCommandList commands, in DispatchRaysDescription description, bool compare)
    {
        var buffers = stackalloc VkDescriptorBufferInfo[_slots.Length];
        var images = stackalloc VkDescriptorImageInfo[_slots.Length];
        var structures = stackalloc VkAccelerationStructureKHR[_slots.Length];
        var views = new VulkanResourceBindings.ViewLifetime(_core.Api, _core.Device);
        CoreSystems.GPUResourcePool.DelayedDisposeNonpooled(views);
        VkTableSet table = default;
        string failure = TryResolve(commands, views, buffers, images, structures) ??
            (_tables.Length == 0 ? null : !_core.Bindless.TryTable(_tableLayout, out table) ? "this frame's table space is full" : TryTables(commands, views, table));
        if (failure != null)
        {
            if (!_reportedFallback)
            {
                _reportedFallback = true;
                Plugin.Log($"{_name} traced through Render12: {failure}.");
            }
            return false;
        }
        var list = commands._d3dCommandList;
        uint width = description.Width, height = description.Height, depth = description.Depth;
        VulkanComputeComparison comparison = null;
        uint? stamp = null;
        if (RtTiming.Enabled && _dispatches++ % 4 == 0)
        {
            var timing = RtTiming.For(_core);
            using (var start = _core.Record(list))
                if ((stamp = timing.Begin(start.Commands, _name)) is { } first)
                    timing.Stamp(start.Commands, first, 0);
            if (stamp != null)
            {
                list.DispatchRays(description);
                using var end = _core.Record(list);
                timing.Stamp(end.Commands, stamp.Value, 1);
            }
        }
        // Early dispatches often write nothing (empty cache), so a few later ones are checked too.
        if (compare && (CompareEvery > 1 ? ++_dispatches % CompareEvery == 0 && _compared++ < 40 : _dispatches++ is 0 or 600 or 1200 or 2400 or 3600 or 6000))
        {
            var outputs = new List<VulkanComputeComparison.Output>();
            for (int i = 0; i < _slots.Length; i++)
                if (_slots[i].Kind == RootParamKind.IRWStructuredBufferView)
                    outputs.Add(new(_slots[i].Root, buffers[i]));
                else if (_slots[i].Kind == RootParamKind.IRWTexture2DView &&
                    commands._requestedRootParameters[_slots[i].Root].Item2.Object is IRWTexture2DView target)
                {
                    uint mip = target.D3DUAVDescription.Texture2D.MipSlice;
                    var image = _core.Interop.GetImage(target.D3DResource, ResourceStates.UnorderedAccess, out _, out var format);
                    var size = target.D3DResourceDescription;
                    outputs.Add(new(_slots[i].Root, default, image, mip, new VkExtent3D(Math.Max(1u, (uint)size.Width >> (int)mip),
                        Math.Max(1u, size.Height >> (int)mip), 1), VulkanComputeComparison.TexelBytes(format)));
                }
            comparison = VulkanComputeComparison.TryCreate(_core.Interop, _core.Api, _core.Device, outputs);
            if (comparison != null)
            {
                comparison.Label = $"ray dispatch {_name} ({width}x{height}x{depth})";
                using (var save = _core.Record(list))
                    comparison.Save(save.Commands);
                list.DispatchRays(description);
                using (var stock = _core.Record(list))
                    comparison.CaptureStockAndRestore(stock.Commands);
            }
        }

        var writes = stackalloc VkWriteDescriptorSet[_slots.Length];
        var structureWrites = stackalloc VkWriteDescriptorSetAccelerationStructureKHR[_slots.Length];
        for (int i = 0; i < _slots.Length; i++)
        {
            var type = DescriptorType(_slots[i].Kind, _slots[i].Structure);
            writes[i] = new VkWriteDescriptorSet { dstBinding = (uint)_slots[i].Root, descriptorCount = 1, descriptorType = type };
            if (type == VkDescriptorType.AccelerationStructureKHR)
            {
                structureWrites[i] = new VkWriteDescriptorSetAccelerationStructureKHR { accelerationStructureCount = 1, pAccelerationStructures = &structures[i] };
                writes[i].pNext = &structureWrites[i];
            }
            else if (type is VkDescriptorType.SampledImage or VkDescriptorType.StorageImage)
                writes[i].pImageInfo = &images[i];
            else
                writes[i].pBufferInfo = &buffers[i];
        }
        using (var recording = _core.Record(list))
        {
            var cmd = recording.Commands;
            if (stamp != null)
                RtTiming.For(_core).Stamp(cmd, stamp.Value, 2);
            Barrier(cmd, VkPipelineStageFlags2.AllCommands, VkAccessFlags2.MemoryWrite, VkPipelineStageFlags2.RayTracingShaderKHR,
                VkAccessFlags2.ShaderRead | VkAccessFlags2.ShaderWrite | VkAccessFlags2.UniformRead | VkAccessFlags2.AccelerationStructureReadKHR);
            _core.Api.vkCmdBindPipeline(cmd, VkPipelineBindPoint.RayTracingKHR, _pipeline);
            if (_bindless)
                _core.Bindless.Bind(cmd, VkPipelineBindPoint.RayTracingKHR, _layout);
            if (_tables.Length != 0)
                _core.Bindless.BindTable(cmd, VkPipelineBindPoint.RayTracingKHR, _layout, TableSet, table);
            if (_slots.Length != 0)
                _core.PushDescriptors(cmd, VkPipelineBindPoint.RayTracingKHR, _layout, new ReadOnlySpan<VkWriteDescriptorSet>(writes, _slots.Length));
            var raygen = _raygen;
            var miss = _miss;
            var hit = _hit;
            var callable = default(VkStridedDeviceAddressRegionKHR);
            _core.Api.vkCmdTraceRaysKHR(cmd, &raygen, &miss, &hit, &callable, width, height, depth);
            Barrier(cmd, VkPipelineStageFlags2.RayTracingShaderKHR, VkAccessFlags2.ShaderWrite, VkPipelineStageFlags2.AllCommands,
                VkAccessFlags2.MemoryRead | VkAccessFlags2.MemoryWrite);
            if (stamp != null)
                RtTiming.For(_core).Stamp(cmd, stamp.Value, 3);
            comparison?.CaptureNative(cmd);
        }
        if (_bindless)
            _core.Bindless.Restore(list);
        if (!_traced)
        {
            _traced = true;
            Plugin.Log($"Traced {_name} with vkCmdTraceRaysKHR ({width}x{height}x{depth}).");
        }
        return true;
    }

    // Same read state Render12's SetupRootParameters requests for SRVs.
    private static ResourceStates ShaderRead(ComputeCommandList commands) => commands.QueueType == CommandQueueType.Compute
        ? ResourceStates.NonPixelShaderResource : ResourceStates.AllShaderResource;

    /// <summary>Null when every push-descriptor root resolved, otherwise which one did not.</summary>
    private string TryResolve(ComputeCommandList commands, VulkanResourceBindings.ViewLifetime views,
        VkDescriptorBufferInfo* buffers, VkDescriptorImageInfo* images, VkAccelerationStructureKHR* structures)
    {
        var requested = commands._requestedRootParameters;
        var shaderRead = ShaderRead(commands);
        for (int i = 0; i < _slots.Length; i++)
        {
            var value = requested[_slots[i].Root].Item2;
            if (!TryRoot(_slots[i].Kind, _slots[i].Structure, value, views, shaderRead, out buffers[i], out images[i], out structures[i]))
                return $"root {_slots[i].Root} {_slots[i].Kind} got {value.Object?.GetType().Name ?? "null"}";
        }
        return null;
    }

    private bool TryRoot(RootParamKind kind, bool structure, ComputeCommandList.RootElementValue value, VulkanResourceBindings.ViewLifetime views,
        ResourceStates shaderRead, out VkDescriptorBufferInfo buffer, out VkDescriptorImageInfo image, out VkAccelerationStructureKHR tlas)
    {
        buffer = default;
        image = default;
        tlas = default;
        // A null root reads as a null descriptor, like Render12's null SRV/UAV/CBV.
        return (kind, value.Object) switch
        {
            (RootParamKind.IStructuredBufferView, IStructuredBufferView view) when structure => TryTopLevel(view, out tlas),
            (RootParamKind.IStructuredBufferView or RootParamKind.IRWStructuredBufferView, GameVulkanStorageBuffer native) =>
                Take(native.Descriptor, out buffer),
            (RootParamKind.IRWStructuredBufferView, IRWStructuredBufferView rw) =>
                _resources.TryStorage(rw.D3DResource, rw.ByteOffset, (ulong)rw.Stride * (ulong)rw.ElementCount, out buffer),
            (RootParamKind.IStructuredBufferView, IStructuredBufferView ro) => TryBuffer(ro, out buffer),
            (RootParamKind.IStructuredBufferView or RootParamKind.IRWStructuredBufferView, null) when !structure =>
                Take(new VkDescriptorBufferInfo { range = Vulkan.VK_WHOLE_SIZE }, out buffer),
            (RootParamKind.Constant32Bit, _) => TryConstant(value.Constant, out buffer),
            (RootParamKind.IConstantBufferView, _) when value.TransientConstantBuffer is { } transient =>
                _resources.TryUniform(CoreSystems.BindableBuffers._transientConstantBufferMemory, transient, out buffer),
            (RootParamKind.IConstantBufferView, PersistentConstantBuffer constant) => _resources.TryUniform(constant, out buffer),
            (RootParamKind.IConstantBufferView, null) => Take(new VkDescriptorBufferInfo { range = Vulkan.VK_WHOLE_SIZE }, out buffer),
            (RootParamKind.ITexture2DView, ITexture2DView texture) =>
                _resources.TrySample(views, texture.D3DResource, texture.D3DSRVDescription, shaderRead, out image),
            (RootParamKind.ITextureCubeView, ITextureCubeView cube) => TryCube(views, cube, shaderRead, out image),
            (RootParamKind.IRWTexture2DView, IRWTexture2DView target) => TryStorageImage(views, target, out image),
            (RootParamKind.ITexture2DView or RootParamKind.ITextureCubeView, null) =>
                Take(new VkDescriptorImageInfo { imageLayout = VkImageLayout.ShaderReadOnlyOptimal }, out image),
            (RootParamKind.IRWTexture2DView, null) => Take(new VkDescriptorImageInfo { imageLayout = VkImageLayout.General }, out image),
            _ => false,
        };
    }

    private string TryTables(ComputeCommandList commands, VulkanResourceBindings.ViewLifetime views, in VkTableSet table)
    {
        var requested = commands._requestedRootParameters;
        var shaderRead = ShaderRead(commands);
        for (uint slot = 0; slot < _tables.Length; slot++)
        {
            var (root, kind) = _tables[slot];
            if (Single.Contains(kind))
            {
                if (!TryRoot(kind, false, requested[root].Item2, views, shaderRead, out var single, out var singleImage, out _))
                    return $"root {root} {kind} got {requested[root].Item2.Object?.GetType().Name ?? "null"}";
                if (singleImage.imageView.Handle != 0)
                    table.Write(slot, 0, singleImage);
                else if (single.buffer.Handle != 0)
                    table.Write(slot, 0, single.buffer, single.offset, single.range);
                continue;
            }
            object entries = requested[root].Item2.Object;
            int count = entries is IResourceTable resourceTable ? resourceTable.DescriptorCount : 0;
            for (int i = 0; i < count; i++)
            {
                VkDescriptorImageInfo image = default;
                VkDescriptorBufferInfo buffer = default;
                // Empty entries keep the null descriptor TryTable wrote, like Render12's null SRVs.
                bool ok = (kind, entries) switch
                {
                    (RootParamKind.Texture2DTable, Texture2DTable t) => t[i] is not { } texture ||
                        _resources.TrySample(views, texture.D3DResource, texture.D3DSRVDescription, shaderRead, out image),
                    (RootParamKind.CubeTextureTable, TextureCubeTable t) => t[i] is not { } cube || TryCube(views, cube, shaderRead, out image),
                    // Render12's table SRV starts at element 0 of the resource, whatever the view's offset.
                    (RootParamKind.StructuredBufferTable, StructuredBufferTable t) => t[i] is not { } ro ||
                        _resources.TryStorage(ro.D3DResourceExt.D3DResource, 0, (ulong)ro.Stride * (ulong)ro.ElementCount, out buffer),
                    _ => false,
                };
                if (!ok)
                    return $"table root {root} {kind} entry {i} ({entries?.GetType().Name ?? "null"})";
                if (image.imageView.Handle != 0)
                    table.Write(slot, (uint)i, image);
                else if (buffer.buffer.Handle != 0)
                    table.Write(slot, (uint)i, buffer.buffer, buffer.offset, buffer.range);
            }
            if (count == 0)
                return $"table root {root} {kind} got {entries?.GetType().Name ?? "null"}";
        }
        return null;
    }

    private static bool Take<T>(T value, out T slot)
    {
        slot = value;
        return true;
    }

    private static bool TryTopLevel(IStructuredBufferView view, out VkAccelerationStructureKHR structure)
    {
        structure = default;
        var (resource, offset) = view.D3DResourceExt;
        var builder = NativeAccelerationStructures.Current;
        return builder != null && offset >= 0 && builder.TryViewTopLevel(resource, view.GPUVirtualAddress,
            (ulong)view.Stride * (ulong)view.ElementCount - (ulong)offset, out structure);
    }

    private bool TryBuffer(IStructuredBufferView view, out VkDescriptorBufferInfo info)
    {
        info = default;
        var (resource, offset) = view.D3DResourceExt;
        return offset >= 0 && _resources.TryStorage(resource, (ulong)offset, (ulong)view.Stride * (ulong)view.ElementCount, out info);
    }

    private bool TryConstant(int constant, out VkDescriptorBufferInfo info) =>
        _core.TryConstants(new ReadOnlySpan<byte>(&constant, 4), out info);

    private bool TryCube(VulkanResourceBindings.ViewLifetime views, ITextureCubeView cube, ResourceStates state, out VkDescriptorImageInfo info)
    {
        info = default;
        var srv = cube.D3DSRVDescription;
        return srv.ViewDimension == ShaderResourceViewDimension.TextureCube && srv.TextureCube.ResourceMinLODClamp == 0 &&
            srv.Shader4ComponentMapping == ShaderComponentMapping.Default &&
            _resources.TryImage(views, cube.D3DResource, srv.Format, state, srv.TextureCube.MostDetailedMip, srv.TextureCube.MipLevels,
                VkImageUsageFlags.Sampled, out info, cube: true);
    }

    private bool TryStorageImage(VulkanResourceBindings.ViewLifetime views, IRWTexture2DView target, out VkDescriptorImageInfo info)
    {
        info = default;
        var uav = target.D3DUAVDescription;
        return uav.ViewDimension == UnorderedAccessViewDimension.Texture2D && uav.Texture2D.PlaneSlice == 0 &&
            _resources.TryImage(views, target.D3DResource, uav.Format, ResourceStates.UnorderedAccess, uav.Texture2D.MipSlice, 1,
                VkImageUsageFlags.Storage, out info);
    }

    private void Barrier(VkCommandBuffer cmd, VkPipelineStageFlags2 sourceStage, VkAccessFlags2 source,
        VkPipelineStageFlags2 destinationStage, VkAccessFlags2 destination)
    {
        var barrier = new VkMemoryBarrier2
        {
            srcStageMask = sourceStage, srcAccessMask = source, dstStageMask = destinationStage, dstAccessMask = destination,
        };
        var dependency = new VkDependencyInfo { memoryBarrierCount = 1, pMemoryBarriers = &barrier };
        _core.Api.vkCmdPipelineBarrier2(cmd, &dependency);
    }

    public void GPUDispose()
    {
        _core.Api.vkDestroyPipeline(_core.Device, _pipeline, null);
        _table.Retire();
    }

    private static readonly HashSet<RootParamKind> Single =
    [
        RootParamKind.IConstantBufferView, RootParamKind.IStructuredBufferView, RootParamKind.IRWStructuredBufferView,
        RootParamKind.ITexture2DView, RootParamKind.ITextureCubeView, RootParamKind.IRWTexture2DView, RootParamKind.Constant32Bit,
    ];

    private static bool IsTable(RootParamKind kind) =>
        kind is RootParamKind.Texture2DTable or RootParamKind.CubeTextureTable or RootParamKind.StructuredBufferTable;

    // Roots this class cannot bind get a space no register lives in, so a shader using them fails to map.
    private static RootParam ToRoot(RenderRootParameter parameter) =>
        Enum.TryParse(parameter.Type.ToString(), out RootParamKind kind) &&
        (Single.Contains(kind) && parameter.DescriptorCount == 1 || IsTable(kind) || kind == RootParamKind.SRVManaged)
            ? new RootParam(kind, parameter.InitialRegister, parameter.Space, parameter.DescriptorCount, RayStages)
            : new RootParam(RootParamKind.Constant32Bit, 0, -1);

    private static VkDescriptorType DescriptorType(RootParamKind kind, bool structure) => kind switch
    {
        _ when structure => VkDescriptorType.AccelerationStructureKHR,
        RootParamKind.IConstantBufferView or RootParamKind.Constant32Bit => VkDescriptorType.UniformBuffer,
        RootParamKind.ITexture2DView or RootParamKind.ITextureCubeView or RootParamKind.Texture2DTable or RootParamKind.CubeTextureTable =>
            VkDescriptorType.SampledImage,
        RootParamKind.IRWTexture2DView => VkDescriptorType.StorageImage,
        _ => VkDescriptorType.StorageBuffer,
    };

    /// <summary>Root index of every set-0 or table-set descriptor the module uses, after <see cref="NativeCachePass.RemapDescriptors"/>,
    /// and whether it is an acceleration structure. Moves descriptor-table roots, and with <paramref name="spill"/> every
    /// other non-TLAS root, to <see cref="TableSet"/>.</summary>
    private static IEnumerable<(int Root, bool Structure)> Bindings(byte[] spirv, RootParam[] roots, bool spill)
    {
        var words = MemoryMarshal.Cast<byte, uint>(spirv.AsSpan());
        var structureTypes = new HashSet<uint>();
        var pointers = new Dictionary<uint, uint>();
        var variables = new Dictionary<uint, uint>();
        var bindings = new Dictionary<uint, uint>();
        var sets = new Dictionary<uint, int>(); // variable -> word index of its DescriptorSet operand
        for (int i = 5; i < words.Length;)
        {
            uint header = words[i];
            int length = (int)(header >> 16);
            switch (header & 0xffff)
            {
                case 5341: structureTypes.Add(words[i + 1]); break; // OpTypeAccelerationStructureKHR
                case 32: pointers[words[i + 1]] = words[i + 3]; break; // OpTypePointer
                case 59: variables[words[i + 2]] = words[i + 1]; break; // OpVariable
                case 71 when words[i + 2] == 33: bindings[words[i + 1]] = words[i + 3]; break; // OpDecorate Binding
                case 71 when words[i + 2] == 34: sets[words[i + 1]] = i + 3; break; // OpDecorate DescriptorSet
            }
            i += Math.Max(1, length);
        }
        var result = new List<(int, bool)>();
        foreach (var (target, binding) in bindings)
        {
            // RemapDescriptors already moved table roots to TableSet; those still need a binding in the table layout.
            if (words[sets[target]] is not (0 or TableSet))
                continue;
            bool structure = variables.TryGetValue(target, out uint type) && pointers.TryGetValue(type, out uint pointee) &&
                structureTypes.Contains(pointee);
            if (IsTable(roots[binding].Kind) || spill && !structure)
                words[sets[target]] = TableSet;
            result.Add(((int)binding, structure));
        }
        return result;
    }

    private static readonly string ShaderRoot =
        Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../VRage/GameData/Engine/Shaders"));
    private static readonly string CacheDirectory =
        Path.Combine(Path.GetDirectoryName(typeof(NativeRayTracingPipeline).Assembly.Location)!, "spirv-cache");
    private static readonly string[] ShiftArgs = NativeCachePass.ShiftArgs;
    private static Dictionary<string, string> _shaderFiles;
    private static string _shaderStamp;
    private static ShaderIncludeTree _staged;

    private static byte[] CompileLibrary(ShaderDescription shader, string entry)
    {
        lock (ShiftArgs)
        {
            _shaderFiles ??= Directory.EnumerateFiles(ShaderRoot, "*.hlsl", SearchOption.AllDirectories)
                .ToDictionary(path => Path.GetRelativePath(ShaderRoot, path).Replace('\\', '/').ToLowerInvariant(), StringComparer.Ordinal);
            // shortcut: the newest shader file time stands in for the include set; hash includes if stale SPIR-V shows up.
            _shaderStamp ??= Directory.EnumerateFiles(ShaderRoot, "*.hlsl*", SearchOption.AllDirectories).Max(File.GetLastWriteTimeUtc).Ticks.ToString();
            // Case-fixed includes: DXC segfaults instead of failing when an include such as <Raytracing/...> is missing.
            if (_staged == null)
            {
                _staged = new ShaderIncludeTree(ShaderRoot);
                AppDomain.CurrentDomain.ProcessExit += (_, _) => _staged.Dispose();
            }
        }
        string file = _shaderFiles.GetValueOrDefault(shader.Handle.RelativePath.Replace('\\', '/').ToLowerInvariant())
            ?? throw new NotSupportedException($"Shader {shader.Handle.RelativePath} is not in the game's shader folder.");
        var options = shader.CustomOptions.Value;
        string model = $"{options.ShaderModel.Major}_{options.ShaderModel.Minor}";
        var defines = (shader.Defines ?? []).Select(d => (d.Name, string.IsNullOrEmpty(d.Value) ? null : d.Value)).ToArray();
        string key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join("\0",
            [file, entry, model, "lib", .. defines.Select(d => d.Name + "=" + d.Item2), .. ShiftArgs,
                Environment.GetEnvironmentVariable("SE2VK_DXC") ?? "", _shaderStamp, SE2VK.Shaders.SpirvSourcePatches.Version]))));
        string cached = Path.Combine(CacheDirectory, key + ".spv");
        if (File.Exists(cached))
            return File.ReadAllBytes(cached);
        string scratch = Directory.CreateTempSubdirectory("se2vk-rt-").FullName;
        try
        {
            var (spirv, errors) = new SpirvCompiler(_staged.Root, scratch).Compile(Path.Combine(_staged.Root, Path.GetRelativePath(ShaderRoot, file)), entry, ShaderStage.Library, defines, model, ShiftArgs);
            if (spirv == null)
                throw new InvalidOperationException($"{file} ({entry}) [{string.Join(' ', defines.Select(d => d.Item2 == null ? d.Name : d.Name + '=' + d.Item2))}]: {errors}");
            Directory.CreateDirectory(CacheDirectory);
            // PSOs compile in parallel, so two threads can write the same key.
            string temporary = $"{cached}.{Environment.CurrentManagedThreadId}.tmp";
            File.WriteAllBytes(temporary, spirv);
            File.Move(temporary, cached, overwrite: true);
            return spirv;
        }
        finally
        {
            Directory.Delete(scratch, recursive: true);
        }
    }

    private static void Check(VkResult result, string what)
    {
        if (result != VkResult.Success)
            throw new InvalidOperationException($"Could not {what}: {result}.");
    }
}
