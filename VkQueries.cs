using System;
using System.Runtime.InteropServices;
using Vortice.Direct3D12;
using Vortice.Vulkan;

namespace SE2VK;

// Query heaps: Render12 only uses timestamps.
internal static unsafe partial class VkStandalone
{
    private static VkStandIn _queryHeaps;

    private static void QueryHeapSlots(VkStandIn device)
    {
        _queryHeaps = new VkStandIn("ID3D12QueryHeap", Log);
        device["CreateQueryHeap"] = (nint)(delegate* unmanaged<nint, QueryHeapDescription*, Guid*, nint*, int>)&CreateQueryHeap;
    }

    static partial void QueryRecordingSlots(VkStandIn list)
    {
        list["EndQuery"] = (nint)(delegate* unmanaged<nint, nint, int, uint, void>)&EndQuery;
        list["ResolveQueryData"] = (nint)(delegate* unmanaged<nint, nint, int, uint, uint, nint, ulong, void>)&ResolveQueryData;
    }

    [UnmanagedCallersOnly]
    private static int CreateQueryHeap(nint self, QueryHeapDescription* description, Guid* iid, nint* result)
    {
        var (type, count) = (description->Type, (uint)description->Count);
        return Create(_queryHeaps, result, "CreateQueryHeap", () =>
            type is QueryHeapType.Timestamp or QueryHeapType.CopyQueueTimestamp
                ? new VkQueryHeapState(VkStandIn.State<VkContext>(self), count)
                : throw new NotSupportedException($"Query heap type {type}."));
    }

    [UnmanagedCallersOnly]
    private static void EndQuery(nint self, nint heap, int type, uint index)
    {
        var (list, queries) = (VkStandIn.State<VkListState>(self), VkStandIn.State<VkQueryHeapState>(heap));
        var api = list.Context.DeviceApi;
        // D3D12 rewrites a query without a reset. The host can reset it even inside rendering or on a copy queue,
        // and Render12 only reuses a heap after the frame that used it is done.
        api.vkResetQueryPool(list.Context.Device, queries.Pool, index, 1);
        api.vkCmdWriteTimestamp2(list.Commands, VkPipelineStageFlags2.AllCommands, queries.Pool, index);
    }

    [UnmanagedCallersOnly]
    private static void ResolveQueryData(nint self, nint heap, int type, uint start, uint count, nint buffer, ulong offset)
    {
        if (!VkResourceTable.Shared.TryBuffer(buffer, out var target, out _))
        {
            Log("ResolveQueryData skipped: the target is not an SE2VK buffer.");
            return;
        }
        var list = VkStandIn.State<VkListState>(self);
        list.Context.DeviceApi.vkCmdCopyQueryPoolResults(list.Commands, VkStandIn.State<VkQueryHeapState>(heap).Pool,
            start, count, target.Buffer, offset, sizeof(ulong), VkQueryResultFlags.Bit64 | VkQueryResultFlags.Wait);
    }
}

/// <summary>State of a stand-in query heap.</summary>
internal sealed unsafe class VkQueryHeapState : IDisposable
{
    private readonly VkContext _context;
    internal readonly VkQueryPool Pool;

    internal VkQueryHeapState(VkContext context, uint count)
    {
        _context = context;
        var info = new VkQueryPoolCreateInfo { queryType = VkQueryType.Timestamp, queryCount = count };
        VkContextChecks.Check(context.DeviceApi.vkCreateQueryPool(context.Device, &info, null, out Pool), "create query pool");
        context.DeviceApi.vkResetQueryPool(context.Device, Pool, 0, count);
    }

    public void Dispose() => _context.DeviceApi.vkDestroyQueryPool(_context.Device, Pool, null);
}
