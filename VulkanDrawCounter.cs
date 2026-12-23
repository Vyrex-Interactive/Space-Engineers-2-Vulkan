using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using Vortice.Vulkan;

namespace SE2VK;

/// <summary>Counts the draws, dispatches and ray traces recorded through the function tables passed to <see cref="Attach"/>.</summary>
internal static unsafe class VulkanDrawCounter
{
    private static readonly string[] Calls =
    [
        "vkCmdDraw", "vkCmdDrawIndexed", "vkCmdDrawIndirect", "vkCmdDrawIndexedIndirect", "vkCmdDrawIndirectCount",
        "vkCmdDrawIndexedIndirectCount", "vkCmdDispatch", "vkCmdDispatchIndirect", "vkCmdTraceRaysKHR",
    ];
    private static readonly nint[] Real = new nint[Calls.Length];
    internal static int Recorded;

    // Harmony cannot patch Vortice's own draw methods, which hold function pointers in locals.
    internal static void Attach(VkDeviceApi __instance)
    {
        for (int call = 0; call < Calls.Length; call++)
        {
            var field = typeof(VkDeviceApi).GetField(Calls[call] + "_ptr");
            nint real = Unsafe.BitCast<PFN_vkVoidFunction, nint>((PFN_vkVoidFunction)field.GetValue(__instance));
            if (real == 0)
                continue;
            Real[call] = real;
            field.SetValue(__instance, Unsafe.BitCast<nint, PFN_vkVoidFunction>(Counting(call)));
        }
    }

    private static nint Counting(int call) => call switch
    {
        0 => (nint)(delegate* unmanaged<nint, uint, uint, uint, uint, void>)&Draw,
        1 => (nint)(delegate* unmanaged<nint, uint, uint, uint, int, uint, void>)&DrawIndexed,
        2 => (nint)(delegate* unmanaged<nint, ulong, ulong, uint, uint, void>)&DrawIndirect,
        3 => (nint)(delegate* unmanaged<nint, ulong, ulong, uint, uint, void>)&DrawIndexedIndirect,
        4 => (nint)(delegate* unmanaged<nint, ulong, ulong, ulong, ulong, uint, uint, void>)&DrawIndirectCount,
        5 => (nint)(delegate* unmanaged<nint, ulong, ulong, ulong, ulong, uint, uint, void>)&DrawIndexedIndirectCount,
        6 => (nint)(delegate* unmanaged<nint, uint, uint, uint, void>)&Dispatch,
        7 => (nint)(delegate* unmanaged<nint, ulong, ulong, void>)&DispatchIndirect,
        _ => (nint)(delegate* unmanaged<nint, void*, void*, void*, void*, uint, uint, uint, void>)&TraceRays,
    };

    private static nint Count(int call)
    {
        Interlocked.Increment(ref Recorded);
        return Real[call];
    }

    [UnmanagedCallersOnly]
    private static void Draw(nint list, uint vertices, uint instances, uint firstVertex, uint firstInstance) =>
        ((delegate* unmanaged<nint, uint, uint, uint, uint, void>)Count(0))(list, vertices, instances, firstVertex, firstInstance);

    [UnmanagedCallersOnly]
    private static void DrawIndexed(nint list, uint indices, uint instances, uint firstIndex, int offset, uint firstInstance) =>
        ((delegate* unmanaged<nint, uint, uint, uint, int, uint, void>)Count(1))(list, indices, instances, firstIndex, offset, firstInstance);

    [UnmanagedCallersOnly]
    private static void DrawIndirect(nint list, ulong buffer, ulong offset, uint draws, uint stride) =>
        ((delegate* unmanaged<nint, ulong, ulong, uint, uint, void>)Count(2))(list, buffer, offset, draws, stride);

    [UnmanagedCallersOnly]
    private static void DrawIndexedIndirect(nint list, ulong buffer, ulong offset, uint draws, uint stride) =>
        ((delegate* unmanaged<nint, ulong, ulong, uint, uint, void>)Count(3))(list, buffer, offset, draws, stride);

    [UnmanagedCallersOnly]
    private static void DrawIndirectCount(nint list, ulong buffer, ulong offset, ulong counts, ulong countOffset, uint max, uint stride) =>
        ((delegate* unmanaged<nint, ulong, ulong, ulong, ulong, uint, uint, void>)Count(4))(list, buffer, offset, counts, countOffset, max, stride);

    [UnmanagedCallersOnly]
    private static void DrawIndexedIndirectCount(nint list, ulong buffer, ulong offset, ulong counts, ulong countOffset, uint max, uint stride) =>
        ((delegate* unmanaged<nint, ulong, ulong, ulong, ulong, uint, uint, void>)Count(5))(list, buffer, offset, counts, countOffset, max, stride);

    [UnmanagedCallersOnly]
    private static void Dispatch(nint list, uint x, uint y, uint z) =>
        ((delegate* unmanaged<nint, uint, uint, uint, void>)Count(6))(list, x, y, z);

    [UnmanagedCallersOnly]
    private static void DispatchIndirect(nint list, ulong buffer, ulong offset) =>
        ((delegate* unmanaged<nint, ulong, ulong, void>)Count(7))(list, buffer, offset);

    [UnmanagedCallersOnly]
    private static void TraceRays(nint list, void* raygen, void* miss, void* hit, void* callable, uint x, uint y, uint z) =>
        ((delegate* unmanaged<nint, void*, void*, void*, void*, uint, uint, uint, void>)Count(8))(list, raygen, miss, hit, callable, x, y, z);
}
