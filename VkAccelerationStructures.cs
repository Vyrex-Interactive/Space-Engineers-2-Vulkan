using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using Keen.VRage.Render12.Core;
using Keen.VRage.Render12.Resources.Utilities;
using Vortice.Direct3D12;
using Vortice.DXGI;
using Vortice.Vulkan;

namespace SE2VK;

/// <summary>
/// The acceleration structures of one device, keyed by GPU address, because D3D12 knows them only as addresses in buffers.
/// </summary>
internal sealed unsafe class VkAccelerationStructures
{
    private sealed record Entry(VkAccelerationStructureKHR Handle, VkAccelerationStructureTypeKHR Type, VkOwnedBuffer Buffer, ulong Size);

    private static readonly ConditionalWeakTable<VkContext, VkAccelerationStructures> All = [];

    /// <summary>Destroys an object after the GPU is done with it.</summary>
    internal static Action<INonpooledGPUResource> Retire = resource => CoreSystems.GPUResourcePool.DelayedDisposeNonpooled(resource);

    private readonly VkDevice _device;
    private readonly VkDeviceApi _api;
    private readonly Dictionary<ulong, Entry> _entries = [];
    private int _sweepAt = 1024;

    private VkAccelerationStructures(VkContext context)
    {
        if (!context.HasExtension("VK_KHR_acceleration_structure"))
            throw new NotSupportedException("The device has no VK_KHR_acceleration_structure.");
        (_device, _api) = (context.Device, context.DeviceApi);
        context.Disposing += () =>
        {
            foreach (var entry in _entries.Values)
                _api.vkDestroyAccelerationStructureKHR(_device, entry.Handle, null);
            _entries.Clear();
        };
    }

    internal static VkAccelerationStructures For(VkContext context) => All.GetValue(context, c => new(c));

    /// <summary>The structure last built or copied to this address.</summary>
    internal VkAccelerationStructureKHR At(ulong address) => Find(address).Handle;

    private Entry Find(ulong address)
    {
        lock (_entries)
            return _entries.TryGetValue(address, out var entry) && entry.Buffer.Buffer.Handle != 0 ? entry :
                throw new InvalidOperationException($"No acceleration structure was built at 0x{address:X}.");
    }

    internal VkAccelerationStructureBuildSizesInfoKHR Sizes(in DxrInputs inputs)
    {
        var (geometries, ranges) = Translate(inputs);
        fixed (VkAccelerationStructureGeometryKHR* g = geometries)
            return Sizes(Info(inputs, geometries.Length, g), ranges);
    }

    private VkAccelerationStructureBuildSizesInfoKHR Sizes(VkAccelerationStructureBuildGeometryInfoKHR info,
        VkAccelerationStructureBuildRangeInfoKHR[] ranges)
    {
        var sizes = new VkAccelerationStructureBuildSizesInfoKHR();
        fixed (uint* counts = ranges.Select(range => range.primitiveCount).ToArray())
            _api.vkGetAccelerationStructureBuildSizesKHR(_device, VkAccelerationStructureBuildTypeKHR.Device, &info, counts, &sizes);
        return sizes;
    }

    internal void Build(VkCommandBuffer commands, in DxrBuild build)
    {
        var (geometries, ranges) = Translate(build.Inputs);
        fixed (VkAccelerationStructureGeometryKHR* g = geometries)
        fixed (VkAccelerationStructureBuildRangeInfoKHR* r = ranges)
        {
            var info = Info(build.Inputs, geometries.Length, g);
            if ((build.Inputs.Flags & RaytracingAccelerationStructureBuildFlags.PerformUpdate) != 0)
            {
                info.mode = VkBuildAccelerationStructureModeKHR.Update;
                info.srcAccelerationStructure = At(build.Source);
            }
            info.dstAccelerationStructure = Place(build.Destination, Sizes(info, ranges).accelerationStructureSize, info.type);
            info.scratchData.deviceAddress = build.Scratch;
            BarrierBefore(commands);
            var range = r;
            _api.vkCmdBuildAccelerationStructuresKHR(commands, 1, &info, &range);
            BarrierAfter(commands);
        }
    }

    internal void Copy(VkCommandBuffer commands, ulong destination, ulong source, RaytracingAccelerationStructureCopyMode mode)
    {
        var from = Find(source);
        ulong size = from.Size;
        if (mode == RaytracingAccelerationStructureCopyMode.Compact && VkResourceTable.Shared.TryBufferAt(destination, out var buffer, out ulong offset))
            // shortcut: the compacted size is only on the GPU, so the range can overlap a neighbor; read it back if a pass needs exact ranges
            size = Math.Min(size, buffer.Size - offset);
        var info = new VkCopyAccelerationStructureInfoKHR
        {
            src = from.Handle, dst = Place(destination, size, from.Type),
            mode = mode switch
            {
                RaytracingAccelerationStructureCopyMode.Clone => VkCopyAccelerationStructureModeKHR.Clone,
                RaytracingAccelerationStructureCopyMode.Compact => VkCopyAccelerationStructureModeKHR.Compact,
                _ => throw new NotSupportedException($"Acceleration structure copy mode {mode}."),
            },
        };
        BarrierBefore(commands);
        _api.vkCmdCopyAccelerationStructureKHR(commands, &info);
        BarrierAfter(commands);
    }

    internal void Postbuild(VkCommandBuffer commands, in DxrPostbuild info, ReadOnlySpan<ulong> sources)
    {
        if (info.Type != 0) // COMPACTED_SIZE
            throw new NotSupportedException($"Postbuild info type {info.Type}.");
        if (!VkResourceTable.Shared.TryBufferAt(info.Destination, out var buffer, out ulong offset))
            throw new InvalidOperationException($"No buffer at 0x{info.Destination:X}.");
        var create = new VkQueryPoolCreateInfo
        {
            queryType = VkQueryType.AccelerationStructureCompactedSizeKHR, queryCount = (uint)sources.Length,
        };
        VkContextChecks.Check(_api.vkCreateQueryPool(_device, &create, null, out var pool), "create a compacted size query pool");
        Retire(new Retired(() => _api.vkDestroyQueryPool(_device, pool, null)));
        _api.vkResetQueryPool(_device, pool, 0, create.queryCount);
        var handles = stackalloc VkAccelerationStructureKHR[sources.Length];
        for (int i = 0; i < sources.Length; i++)
            handles[i] = At(sources[i]);
        BarrierBefore(commands);
        _api.vkCmdWriteAccelerationStructuresPropertiesKHR(commands, create.queryCount, handles, create.queryType, pool, 0);
        _api.vkCmdCopyQueryPoolResults(commands, pool, 0, create.queryCount, buffer.Buffer, offset, sizeof(ulong),
            VkQueryResultFlags.Bit64 | VkQueryResultFlags.Wait);
        Barrier(commands, VkPipelineStageFlags2.Copy, VkAccessFlags2.TransferWrite, VkPipelineStageFlags2.AllCommands,
            VkAccessFlags2.MemoryRead | VkAccessFlags2.MemoryWrite);
    }

    /// <summary>The handle for a structure at this address; reuses the one of an earlier build when it fits.</summary>
    private VkAccelerationStructureKHR Place(ulong address, ulong size, VkAccelerationStructureTypeKHR type)
    {
        if (!VkResourceTable.Shared.TryBufferAt(address, out var buffer, out ulong offset) || size > buffer.Size - offset)
            throw new InvalidOperationException($"No buffer with room for {size} bytes at 0x{address:X}.");
        lock (_entries)
        {
            if (_entries.TryGetValue(address, out var old))
            {
                if (old.Buffer == buffer && old.Type == type && old.Size >= size)
                    return old.Handle;
                _entries.Remove(address);
                Retire(new Retired(() => _api.vkDestroyAccelerationStructureKHR(_device, old.Handle, null)));
            }
            if (_entries.Count >= _sweepAt)
                Sweep();
            var create = new VkAccelerationStructureCreateInfoKHR { buffer = buffer.Buffer, offset = offset, size = size, type = type };
            VkAccelerationStructureKHR handle;
            VkContextChecks.Check(_api.vkCreateAccelerationStructureKHR(_device, &create, null, &handle), "create an acceleration structure");
            _entries.Add(address, new(handle, type, buffer, size));
            // Instances and shaders refer to a structure by the D3D12 address.
            var query = new VkAccelerationStructureDeviceAddressInfoKHR { accelerationStructure = handle };
            ulong actual = _api.vkGetAccelerationStructureDeviceAddressKHR(_device, &query);
            return actual == address ? handle :
                throw new NotSupportedException($"The driver put a structure at 0x{actual:X} instead of 0x{address:X}.");
        }
    }

    // A destroyed buffer already waited for the GPU, so its structures can go at once.
    private void Sweep()
    {
        foreach (var (address, entry) in _entries.Where(pair => pair.Value.Buffer.Buffer.Handle == 0).ToArray())
        {
            _api.vkDestroyAccelerationStructureKHR(_device, entry.Handle, null);
            _entries.Remove(address);
        }
        _sweepAt = Math.Max(1024, 2 * _entries.Count);
    }

    private static VkAccelerationStructureBuildGeometryInfoKHR Info(in DxrInputs inputs, int count, VkAccelerationStructureGeometryKHR* geometries) => new()
    {
        type = inputs.Type == RaytracingAccelerationStructureType.TopLevel ? VkAccelerationStructureTypeKHR.TopLevel :
            VkAccelerationStructureTypeKHR.BottomLevel,
        // Both APIs share the bit values of the five build preferences.
        flags = (VkBuildAccelerationStructureFlagsKHR)((int)inputs.Flags & 0x1F),
        mode = VkBuildAccelerationStructureModeKHR.Build,
        geometryCount = (uint)count, pGeometries = geometries,
    };

    private static (VkAccelerationStructureGeometryKHR[], VkAccelerationStructureBuildRangeInfoKHR[]) Translate(in DxrInputs inputs)
    {
        if (inputs.Type == RaytracingAccelerationStructureType.TopLevel)
        {
            var instances = new VkAccelerationStructureGeometryKHR { geometryType = VkGeometryTypeKHR.Instances };
            instances.geometry.instances = new VkAccelerationStructureGeometryInstancesDataKHR
            {
                arrayOfPointers = inputs.Layout == ElementsLayout.ArrayOfPointers,
                data = new VkDeviceOrHostAddressConstKHR { deviceAddress = inputs.Descriptions },
            };
            return ([instances], [new() { primitiveCount = inputs.Count }]);
        }

        var geometries = new VkAccelerationStructureGeometryKHR[inputs.Count];
        var ranges = new VkAccelerationStructureBuildRangeInfoKHR[inputs.Count];
        for (int i = 0; i < geometries.Length; i++)
        {
            var source = inputs.Layout == ElementsLayout.ArrayOfPointers ? *((DxrGeometry**)inputs.Descriptions)[i] :
                ((DxrGeometry*)inputs.Descriptions)[i];
            if (source.Type != RaytracingGeometryType.Triangles || source.VertexFormat != Format.R32G32B32_Float)
                throw new NotSupportedException($"{source.Type} geometry with {source.VertexFormat} vertices.");
            var indexType = source.IndexFormat switch
            {
                Format.Unknown => VkIndexType.NoneKHR,
                Format.R16_UInt => VkIndexType.Uint16,
                Format.R32_UInt => VkIndexType.Uint32,
                _ => throw new NotSupportedException($"{source.IndexFormat} indices."),
            };
            geometries[i] = new VkAccelerationStructureGeometryKHR
            {
                geometryType = VkGeometryTypeKHR.Triangles,
                flags = (VkGeometryFlagsKHR)source.Flags, // same bits in both APIs
            };
            geometries[i].geometry.triangles = new VkAccelerationStructureGeometryTrianglesDataKHR
            {
                vertexFormat = VkFormat.R32G32B32Sfloat, vertexStride = source.VertexStride,
                vertexData = new VkDeviceOrHostAddressConstKHR { deviceAddress = source.Vertices },
                maxVertex = Math.Max(1, source.VertexCount) - 1, indexType = indexType,
                indexData = new VkDeviceOrHostAddressConstKHR { deviceAddress = source.Indices },
                transformData = new VkDeviceOrHostAddressConstKHR { deviceAddress = source.Transform },
            };
            ranges[i].primitiveCount = (indexType == VkIndexType.NoneKHR ? source.VertexCount : source.IndexCount) / 3;
        }
        return (geometries, ranges);
    }

    private void BarrierBefore(VkCommandBuffer commands) => Barrier(commands, VkPipelineStageFlags2.AllCommands, VkAccessFlags2.MemoryWrite,
        VkPipelineStageFlags2.AccelerationStructureBuildKHR,
        VkAccessFlags2.AccelerationStructureReadKHR | VkAccessFlags2.AccelerationStructureWriteKHR | VkAccessFlags2.ShaderRead);

    private void BarrierAfter(VkCommandBuffer commands) => Barrier(commands, VkPipelineStageFlags2.AccelerationStructureBuildKHR,
        VkAccessFlags2.AccelerationStructureWriteKHR, VkPipelineStageFlags2.AllCommands, VkAccessFlags2.MemoryRead | VkAccessFlags2.MemoryWrite);

    private void Barrier(VkCommandBuffer commands, VkPipelineStageFlags2 sourceStage, VkAccessFlags2 source,
        VkPipelineStageFlags2 destinationStage, VkAccessFlags2 destination) =>
        new VkBarrierBatch(_api).Memory(new VkState(sourceStage, source, VkImageLayout.Undefined),
            new VkState(destinationStage, destination, VkImageLayout.Undefined)).Flush(commands);

    private sealed class Retired(Action dispose) : INonpooledGPUResource
    {
        public void GPUDispose() => dispose();
    }
}
