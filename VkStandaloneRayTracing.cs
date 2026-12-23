using System;
using System.Runtime.InteropServices;
using Vortice.Direct3D12;
using Vortice.DXGI;
using Vortice.Vulkan;

namespace SE2VK;

/// <summary>Ray tracing slots: DXR acceleration structures, state objects and dispatches on VK_KHR_ray_tracing_pipeline.</summary>
internal static unsafe partial class VkStandalone
{
    static partial void RayTracingSlots(VkStandIn device)
    {
        device["GetRaytracingAccelerationStructurePrebuildInfo"] =
            (nint)(delegate* unmanaged<nint, DxrInputs*, ulong*, void>)&GetPrebuildInfo;
        device["CreateStateObject"] = (nint)(delegate* unmanaged<nint, DxrStateObject*, Guid*, nint*, int>)&CreateStateObject;
    }

    static partial void RayTracingRecordingSlots(VkStandIn list)
    {
        list["BuildRaytracingAccelerationStructure"] = (nint)(delegate* unmanaged<nint, DxrBuild*, uint, DxrPostbuild*, void>)&BuildStructure;
        list["EmitRaytracingAccelerationStructurePostbuildInfo"] =
            (nint)(delegate* unmanaged<nint, DxrPostbuild*, uint, ulong*, void>)&EmitPostbuildInfo;
        list["CopyRaytracingAccelerationStructure"] = (nint)(delegate* unmanaged<nint, ulong, ulong, int, void>)&CopyStructure;
        list["SetPipelineState1"] = (nint)(delegate* unmanaged<nint, nint, void>)&SetStateObject;
        list["DispatchRays"] = (nint)(delegate* unmanaged<nint, DispatchRaysDescription*, void>)&DispatchRays;
    }

    [UnmanagedCallersOnly]
    private static void GetPrebuildInfo(nint self, DxrInputs* inputs, ulong* info)
    {
        // D3D12 reports invalid inputs as three zero sizes.
        new Span<ulong>(info, 3).Clear();
        Guard("GetRaytracingAccelerationStructurePrebuildInfo", () =>
        {
            var sizes = VkAccelerationStructures.For(VkStandIn.State<VkContext>(self)).Sizes(*inputs);
            info[0] = sizes.accelerationStructureSize;
            info[1] = sizes.buildScratchSize;
            info[2] = sizes.updateScratchSize;
        });
    }

    [UnmanagedCallersOnly]
    private static int CreateStateObject(nint self, DxrStateObject* description, Guid* iid, nint* result)
    {
        *result = 0;
        return Guard("CreateStateObject", () => *result = VkStateObject.Create(VkStandIn.State<VkContext>(self), description));
    }

    [UnmanagedCallersOnly]
    private static void BuildStructure(nint self, DxrBuild* build, uint infoCount, DxrPostbuild* infos) =>
        Guard("BuildRaytracingAccelerationStructure", () =>
        {
            var list = VkStandIn.State<VkListState>(self);
            var structures = VkAccelerationStructures.For(list.Context);
            structures.Build(list.Commands, *build);
            for (uint i = 0; i < infoCount; i++)
                structures.Postbuild(list.Commands, infos[i], [build->Destination]);
        });

    [UnmanagedCallersOnly]
    private static void EmitPostbuildInfo(nint self, DxrPostbuild* info, uint count, ulong* sources) =>
        Guard("EmitRaytracingAccelerationStructurePostbuildInfo", () =>
        {
            var list = VkStandIn.State<VkListState>(self);
            VkAccelerationStructures.For(list.Context).Postbuild(list.Commands, *info, new ReadOnlySpan<ulong>(sources, (int)count));
        });

    [UnmanagedCallersOnly]
    private static void CopyStructure(nint self, ulong destination, ulong source, int mode) =>
        Guard("CopyRaytracingAccelerationStructure", () =>
        {
            var list = VkStandIn.State<VkListState>(self);
            VkAccelerationStructures.For(list.Context).Copy(list.Commands, destination, source, (RaytracingAccelerationStructureCopyMode)mode);
        });

    [UnmanagedCallersOnly]
    private static void SetStateObject(nint self, nint stateObject)
    {
        var list = VkStandIn.State<VkListState>(self);
        list.StateObject = VkStandIn.State<VkStateObject>(stateObject);
        list.Pipeline = VkStandIn.Name(stateObject);
    }

    [UnmanagedCallersOnly]
    private static void DispatchRays(nint self, DispatchRaysDescription* rays) => Guard("DispatchRays", () =>
    {
        var list = VkStandIn.State<VkListState>(self);
        if (list.StateObject.Traceable)
            list.StateObject.Trace(list.Commands, *rays);
        else
            CountSkipped(list);
    });

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, bool> Reported = new();

    // An exception that leaves an UnmanagedCallersOnly method ends the process.
    private static int Guard(string call, Action body)
    {
        try
        {
            body();
            return 0;
        }
        catch (Exception error)
        {
            if (Reported.TryAdd(call + error.Message, true))
                Log($"{call} failed: {(error is NotSupportedException or InvalidOperationException ? error.Message : error)}");
            return unchecked((int)0x80004005); // E_FAIL
        }
    }
}

#pragma warning disable CS0649 // Render12 fills these
/// <summary>D3D12_BUILD_RAYTRACING_ACCELERATION_STRUCTURE_INPUTS</summary>
internal struct DxrInputs
{
    internal RaytracingAccelerationStructureType Type;
    internal RaytracingAccelerationStructureBuildFlags Flags;
    internal uint Count;
    internal ElementsLayout Layout;
    /// <summary>GPU address of the instances, or CPU pointer to the geometry descriptions.</summary>
    internal ulong Descriptions;
}

/// <summary>D3D12_BUILD_RAYTRACING_ACCELERATION_STRUCTURE_DESC</summary>
internal struct DxrBuild
{
    internal ulong Destination;
    internal DxrInputs Inputs;
    internal ulong Source, Scratch;
}

/// <summary>D3D12_RAYTRACING_ACCELERATION_STRUCTURE_POSTBUILD_INFO_DESC</summary>
internal struct DxrPostbuild
{
    internal ulong Destination;
    internal int Type;
}

/// <summary>D3D12_RAYTRACING_GEOMETRY_DESC</summary>
[StructLayout(LayoutKind.Explicit, Size = 56)]
internal struct DxrGeometry
{
    [FieldOffset(0)] internal RaytracingGeometryType Type;
    [FieldOffset(4)] internal RaytracingGeometryFlags Flags;
    [FieldOffset(8)] internal ulong Transform;
    [FieldOffset(16)] internal Format IndexFormat;
    [FieldOffset(20)] internal Format VertexFormat;
    [FieldOffset(24)] internal uint IndexCount;
    [FieldOffset(28)] internal uint VertexCount;
    [FieldOffset(32)] internal ulong Indices;
    [FieldOffset(40)] internal ulong Vertices;
    [FieldOffset(48)] internal ulong VertexStride;
}

/// <summary>D3D12_STATE_OBJECT_DESC</summary>
internal unsafe struct DxrStateObject
{
    internal StateObjectType Type;
    internal uint Count;
    internal DxrSubobject* Subobjects;
}

/// <summary>D3D12_STATE_SUBOBJECT</summary>
internal unsafe struct DxrSubobject
{
    internal StateSubObjectType Type;
    internal void* Description;
}

/// <summary>D3D12_DXIL_LIBRARY_DESC</summary>
internal unsafe struct DxrLibrary
{
    internal byte* Code;
    internal nuint Size;
    internal uint Count;
    internal DxrExport* Exports;
}

/// <summary>D3D12_EXPORT_DESC</summary>
internal unsafe struct DxrExport
{
    internal char* Name, Original;
    internal uint Flags;
}

/// <summary>D3D12_HIT_GROUP_DESC</summary>
internal unsafe struct DxrHitGroup
{
    internal char* Name;
    internal HitGroupType Type;
    internal char* AnyHit, ClosestHit, Intersection;
}
