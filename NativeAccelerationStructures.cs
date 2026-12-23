using System;
using System.Collections.Generic;
using Keen.VRage.Render12.Core;
using Keen.VRage.Render12.Resources.Utilities;
using Vortice.Direct3D12;
using Vortice.DXGI;
using Vortice.Vulkan;

namespace SE2VK;

/// <summary>Builds DXR acceleration structures with VK_KHR_acceleration_structure on the game's Vulkan device.</summary>
internal sealed unsafe partial class NativeAccelerationStructures : IDisposable
{
    private static readonly object Gate = new();
    private static NativeAccelerationStructures _current;
    private static bool _unavailable;

    private readonly Vkd3dInterop _interop;
    private readonly VkDevice _device;
    private readonly VkDeviceApi _api;
    private readonly VkInstanceApi _instanceApi;
    private readonly VkPhysicalDevice _physical;
    private readonly ulong _scratchAlignment;
    private readonly HashSet<ulong> _live = new();
    private bool _reportedBlas, _reportedTlas;
    internal long Builds;

    private NativeAccelerationStructures(ID3D12Device device)
    {
        Check(Vulkan.vkInitialize(), "initialize the Vulkan loader");
        _interop = new Vkd3dInterop(device);
        try
        {
            var (instance, physical, nativeDevice) = _interop.GetHandles();
            _device = nativeDevice;
            var instanceApi = new VkInstanceApi(instance);
            _instanceApi = instanceApi;
            _physical = physical;
            _api = new VkDeviceApi(instanceApi, nativeDevice);
            if (_api.vkCmdBuildAccelerationStructuresKHR_ptr.Value == null || _api.vkCreateAccelerationStructureKHR_ptr.Value == null)
                throw new NotSupportedException("The game's Vulkan device has no VK_KHR_acceleration_structure.");
            var properties = new VkPhysicalDeviceAccelerationStructurePropertiesKHR();
            var props = new VkPhysicalDeviceProperties2 { pNext = &properties };
            instanceApi.vkGetPhysicalDeviceProperties2(physical, &props);
            _scratchAlignment = Math.Max(1u, properties.minAccelerationStructureScratchOffsetAlignment);
            if (CompareEnabled)
                CreateComparePipeline();
        }
        catch
        {
            DisposeCompare();
            _interop.Dispose();
            throw;
        }
    }

    internal static NativeAccelerationStructures Current
    {
        get
        {
            if (_current != null || _unavailable)
                return _current;
            lock (Gate)
            {
                if (_current != null || _unavailable)
                    return _current;
                try
                {
                    _current = new NativeAccelerationStructures(CoreSystems.DeviceWrap.D3DDevice);
                    Plugin.Log("Native Vulkan acceleration structure builder ready.");
                }
                catch (Exception error)
                {
                    _unavailable = true;
                    Plugin.Log($"Native Vulkan acceleration structures are unavailable: {error}");
                }
                return _current;
            }
        }
    }

    internal static void ReleaseDevice()
    {
        lock (Gate)
        {
            _current?.Dispose();
            _current = null;
            _unavailable = false;
        }
    }

    /// <summary>Holds geometry descriptions for one build; the arrays stay pinned by the caller.</summary>
    private ref struct Inputs
    {
        internal VkAccelerationStructureBuildGeometryInfoKHR Info;
        internal VkAccelerationStructureGeometryKHR[] Geometries;
        internal VkAccelerationStructureBuildRangeInfoKHR[] Ranges;
        internal uint[] Counts;
    }

    private static bool TryTranslate(BuildRaytracingAccelerationStructureInputs inputs, out Inputs result)
    {
        result = default;
        if ((inputs.Flags & RaytracingAccelerationStructureBuildFlags.PerformUpdate) != 0)
            return false;
        // D3D12 and Vulkan share the bit values of the five build preference flags.
        var flags = (VkBuildAccelerationStructureFlagsKHR)((int)inputs.Flags & 0x1F);
        int count = checked((int)inputs.DescriptorsCount);
        if (inputs.Type == RaytracingAccelerationStructureType.TopLevel)
        {
            var geometry = new VkAccelerationStructureGeometryKHR { geometryType = VkGeometryTypeKHR.Instances };
            geometry.geometry.instances = new VkAccelerationStructureGeometryInstancesDataKHR
            {
                arrayOfPointers = inputs.Layout == ElementsLayout.ArrayOfPointers,
                data = new VkDeviceOrHostAddressConstKHR { deviceAddress = count > 0 ? inputs.InstanceDescriptions : 0 },
            };
            result.Geometries = [geometry];
            result.Ranges = [new VkAccelerationStructureBuildRangeInfoKHR { primitiveCount = (uint)count }];
            result.Counts = [(uint)count];
            result.Info = new VkAccelerationStructureBuildGeometryInfoKHR
            {
                type = VkAccelerationStructureTypeKHR.TopLevel, flags = flags, mode = VkBuildAccelerationStructureModeKHR.Build,
                geometryCount = 1,
            };
            return true;
        }
        if (inputs.Type != RaytracingAccelerationStructureType.BottomLevel || inputs.Layout != ElementsLayout.Array)
            return false;
        var descriptions = inputs.GeometryDescriptions;
        if (count > 0 && (descriptions == null || descriptions.Length < count))
            return false;
        result.Geometries = new VkAccelerationStructureGeometryKHR[count];
        result.Ranges = new VkAccelerationStructureBuildRangeInfoKHR[count];
        result.Counts = new uint[count];
        for (int i = 0; i < count; i++)
        {
            var source = descriptions[i];
            if (source.Type != RaytracingGeometryType.Triangles || source.Triangles.VertexFormat != Format.R32G32B32_Float)
                return false;
            var triangles = source.Triangles;
            VkIndexType indexType;
            switch (triangles.IndexFormat)
            {
                case Format.Unknown: indexType = VkIndexType.NoneKHR; break;
                case Format.R32_UInt: indexType = VkIndexType.Uint32; break;
                case Format.R16_UInt: indexType = VkIndexType.Uint16; break;
                default: return false;
            }
            uint primitives = (indexType == VkIndexType.NoneKHR ? triangles.VertexCount : triangles.IndexCount) / 3;
            var geometry = new VkAccelerationStructureGeometryKHR
            {
                geometryType = VkGeometryTypeKHR.Triangles,
                // Opaque and NoDuplicateAnyHitInvocation have the same bits in both APIs.
                flags = (VkGeometryFlagsKHR)((int)source.Flags & 0x3),
            };
            geometry.geometry.triangles = new VkAccelerationStructureGeometryTrianglesDataKHR
            {
                vertexFormat = VkFormat.R32G32B32Sfloat,
                vertexData = new VkDeviceOrHostAddressConstKHR { deviceAddress = triangles.VertexBuffer.StartAddress },
                vertexStride = triangles.VertexBuffer.StrideInBytes,
                maxVertex = Math.Max(1u, triangles.VertexCount) - 1,
                indexType = indexType,
                indexData = new VkDeviceOrHostAddressConstKHR { deviceAddress = indexType == VkIndexType.NoneKHR ? 0 : triangles.IndexBuffer },
                transformData = new VkDeviceOrHostAddressConstKHR { deviceAddress = triangles.Transform3x4 },
            };
            result.Geometries[i] = geometry;
            result.Ranges[i] = new VkAccelerationStructureBuildRangeInfoKHR { primitiveCount = primitives };
            result.Counts[i] = primitives;
        }
        result.Info = new VkAccelerationStructureBuildGeometryInfoKHR
        {
            type = VkAccelerationStructureTypeKHR.BottomLevel, flags = flags, mode = VkBuildAccelerationStructureModeKHR.Build,
            geometryCount = (uint)count,
        };
        return true;
    }

    internal bool TryGetSizes(BuildRaytracingAccelerationStructureInputs inputs, out RaytracingAccelerationStructurePrebuildInfo info)
    {
        info = default;
        if (!TryTranslate(inputs, out var translated))
            return false;
        var sizes = GetSizes(ref translated);
        info = new RaytracingAccelerationStructurePrebuildInfo
        {
            ResultDataMaxSizeInBytes = sizes.accelerationStructureSize,
            ScratchDataSizeInBytes = sizes.buildScratchSize,
            UpdateScratchDataSizeInBytes = sizes.updateScratchSize,
        };
        return true;
    }

    private VkAccelerationStructureBuildSizesInfoKHR GetSizes(ref Inputs inputs)
    {
        var sizes = new VkAccelerationStructureBuildSizesInfoKHR();
        fixed (VkAccelerationStructureGeometryKHR* geometries = inputs.Geometries)
        fixed (uint* counts = inputs.Counts)
        {
            var info = inputs.Info;
            info.pGeometries = geometries;
            _api.vkGetAccelerationStructureBuildSizesKHR(_device, VkAccelerationStructureBuildTypeKHR.Device, &info, counts, &sizes);
        }
        return sizes;
    }

    internal bool TryBuild(ID3D12GraphicsCommandList list, in BuildRaytracingAccelerationStructureDescription description,
        ID3D12Resource destination)
    {
        if (description.SourceAccelerationStructureData != 0 ||
            description.ScratchAccelerationStructureData % _scratchAlignment != 0 ||
            !TryTranslate(description.Inputs, out var inputs))
            return false;
        var sizes = GetSizes(ref inputs);
        if (!TryCreateOver(destination, description.DestinationAccelerationStructureData, sizes.accelerationStructureSize,
            inputs.Info.type, out var structure))
            return false;

        VkCommandBuffer command = _interop.Begin(list);
        Barrier(command, VkPipelineStageFlags2.AllCommands, VkAccessFlags2.MemoryWrite,
            VkAccessFlags2.AccelerationStructureReadKHR | VkAccessFlags2.AccelerationStructureWriteKHR | VkAccessFlags2.ShaderRead);
        RecordBuild(command, ref inputs, structure, description.ScratchAccelerationStructureData);
        Barrier(command, VkPipelineStageFlags2.AccelerationStructureBuildKHR,
            VkAccessFlags2.AccelerationStructureWriteKHR, VkAccessFlags2.MemoryRead | VkAccessFlags2.MemoryWrite);
        EndInterop(list);

        // The handle is only needed while the build executes; later readers use the device address.
        Retire(structure);
        Builds++;
        bool top = inputs.Info.type == VkAccelerationStructureTypeKHR.TopLevel;
        if (top ? !_reportedTlas : !_reportedBlas)
        {
            if (top) _reportedTlas = true; else _reportedBlas = true;
            Plugin.Log($"Built a {(top ? "TLAS" : "BLAS")} with vkCmdBuildAccelerationStructuresKHR: {inputs.Info.geometryCount} geometries, " +
                $"{(inputs.Ranges.Length > 0 ? inputs.Ranges[0].primitiveCount : 0)} primitives in the first, {sizes.accelerationStructureSize} bytes.");
        }
        return true;
    }

    /// <summary>Creates a structure handle over the vkd3d buffer that backs a D3D12 acceleration structure address.</summary>
    private bool TryCreateOver(ID3D12Resource resource, ulong address, ulong size, VkAccelerationStructureTypeKHR type,
        out VkAccelerationStructureKHR structure)
    {
        structure = default;
        if (resource == null)
            return false;
        ulong start = resource.GPUVirtualAddress;
        ulong relative = address - start;
        ulong width = Vkd3dInterop.GetDescription(resource).Width;
        if (address < start || relative > width || size > width - relative)
            return false;
        VkBuffer buffer = _interop.GetBuffer(resource, out ulong baseOffset);
        if (buffer.Handle == 0 || !TryCreate(buffer, baseOffset + relative, size, type, out structure))
            return false;
        // TLAS instances and the game's shaders refer to structures by their D3D12 GPU virtual address.
        ulong actual = AddressOf(structure);
        if (actual == address)
            return true;
        Destroy(structure);
        Plugin.Log($"Vulkan acceleration structure address 0x{actual:X} differs from D3D12 0x{address:X}.");
        return false;
    }

    /// <summary>A handle over a TLAS the game keeps at <paramref name="address"/>, valid for the current frame.</summary>
    internal bool TryViewTopLevel(ID3D12Resource resource, ulong address, ulong size, out VkAccelerationStructureKHR structure)
    {
        if (!TryCreateOver(resource, address, size, VkAccelerationStructureTypeKHR.TopLevel, out structure))
            return false;
        Retire(structure);
        return true;
    }

    private bool TryCreate(VkBuffer buffer, ulong offset, ulong size, VkAccelerationStructureTypeKHR type, out VkAccelerationStructureKHR structure)
    {
        var create = new VkAccelerationStructureCreateInfoKHR { buffer = buffer, offset = offset, size = size, type = type };
        VkAccelerationStructureKHR created;
        bool ok = _api.vkCreateAccelerationStructureKHR(_device, &create, null, &created) == VkResult.Success;
        structure = ok ? created : default;
        if (ok)
            lock (_live)
                _live.Add(created.Handle);
        return ok;
    }

    private ulong AddressOf(VkAccelerationStructureKHR structure)
    {
        var info = new VkAccelerationStructureDeviceAddressInfoKHR { accelerationStructure = structure };
        return _api.vkGetAccelerationStructureDeviceAddressKHR(_device, &info);
    }

    private void RecordBuild(VkCommandBuffer command, ref Inputs inputs, VkAccelerationStructureKHR structure, ulong scratch)
    {
        fixed (VkAccelerationStructureGeometryKHR* geometries = inputs.Geometries)
        fixed (VkAccelerationStructureBuildRangeInfoKHR* ranges = inputs.Ranges)
        {
            var info = inputs.Info;
            info.pGeometries = geometries;
            info.dstAccelerationStructure = structure;
            info.scratchData = new VkDeviceOrHostAddressKHR { deviceAddress = scratch };
            var rangeList = ranges;
            _api.vkCmdBuildAccelerationStructuresKHR(command, 1, &info, &rangeList);
        }
    }

    private void EndInterop(ID3D12GraphicsCommandList list)
    {
        int end = _interop.End(list);
        if (end < 0)
            Plugin.Log($"Ending live Vulkan command buffer interop returned 0x{end:X8} after acceleration structure work.");
    }

    private void Retire(VkAccelerationStructureKHR structure) =>
        CoreSystems.GPUResourcePool.DelayedDisposeNonpooled(new Retired(this, structure));

    private void Barrier(VkCommandBuffer command, VkPipelineStageFlags2 sourceStage, VkAccessFlags2 before, VkAccessFlags2 after)
    {
        var barrier = new VkMemoryBarrier2
        {
            srcStageMask = sourceStage, srcAccessMask = before,
            dstStageMask = VkPipelineStageFlags2.AllCommands, dstAccessMask = after,
        };
        var dependency = new VkDependencyInfo { memoryBarrierCount = 1, pMemoryBarriers = &barrier };
        _api.vkCmdPipelineBarrier2(command, &dependency);
    }

    private void Destroy(VkAccelerationStructureKHR structure)
    {
        lock (_live)
            if (!_live.Remove(structure.Handle))
                return;
        _api.vkDestroyAccelerationStructureKHR(_device, structure, null);
    }

    public void Dispose()
    {
        lock (_live)
        {
            foreach (ulong handle in _live)
                _api.vkDestroyAccelerationStructureKHR(_device, new VkAccelerationStructureKHR(handle), null);
            _live.Clear();
        }
        DisposeCompare();
        Plugin.Log($"Native Vulkan acceleration structure builder released after {Builds} builds.");
        _interop.Dispose();
    }

    private sealed class Retired(NativeAccelerationStructures owner, VkAccelerationStructureKHR structure) : INonpooledGPUResource
    {
        public void GPUDispose() => owner.Destroy(structure);
    }

    private static void Check(VkResult result, string what)
    {
        if (result != VkResult.Success)
            throw new InvalidOperationException($"Failed to {what}: {result}");
    }
}
