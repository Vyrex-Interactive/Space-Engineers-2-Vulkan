using System;
using System.Collections.Generic;
using Vortice.Vulkan;

namespace SE2VK;

/// <summary>
/// SE2VK_RT_TRACE_TIMING=1: every Nth ray dispatch of a pipeline runs on both Render12 and Vulkan, each bracketed by GPU
/// timestamps in the same command buffer, and logs the average GPU time of each per pipeline. Measurement only: the
/// dispatch runs twice, so frame time rises while it is on.
/// </summary>
internal sealed unsafe class RtTiming
{
    internal static readonly bool Enabled = Environment.GetEnvironmentVariable("SE2VK_RT_TRACE_TIMING") == "1";
    private const int Slots = 128, PerSlot = 4;

    private readonly VkGameDevice _core;
    private readonly VkQueryPool _pool;
    private readonly string[] _owner = new string[Slots];
    private readonly Dictionary<string, (double Stock, double Native, int Count)> _sum = new();
    private int _next;

    private static RtTiming _shared;
    internal static RtTiming For(VkGameDevice core) => _shared ??= new RtTiming(core);

    private RtTiming(VkGameDevice core)
    {
        _core = core;
        var info = new VkQueryPoolCreateInfo { queryType = VkQueryType.Timestamp, queryCount = Slots * PerSlot };
        VkQueryPool pool;
        VkContextChecks.Check(core.Api.vkCreateQueryPool(core.Device, &info, null, &pool), "create RT timing query pool");
        _pool = pool;
    }

    /// <summary>Claims a slot and resets its queries; null when every slot still waits for its GPU result.</summary>
    internal uint? Begin(VkCommandBuffer cmd, string name)
    {
        Collect();
        int slot = _next;
        if (_owner[slot] != null)
            return null;
        _next = (slot + 1) % Slots;
        _owner[slot] = name;
        _core.Api.vkCmdResetQueryPool(cmd, _pool, (uint)(slot * PerSlot), PerSlot);
        return (uint)(slot * PerSlot);
    }

    /// <summary>Timestamp 0..3 of a slot: stock start, stock end, native start, native end.</summary>
    internal void Stamp(VkCommandBuffer cmd, uint first, int index) =>
        _core.Api.vkCmdWriteTimestamp(cmd, VkPipelineStageFlags.BottomOfPipe, _pool, first + (uint)index);

    private void Collect()
    {
        var data = stackalloc ulong[PerSlot * 2];
        for (int slot = 0; slot < Slots; slot++)
        {
            string name = _owner[slot];
            if (name == null)
                continue;
            var result = _core.Api.vkGetQueryPoolResults(_core.Device, _pool, (uint)(slot * PerSlot), PerSlot, (nuint)(PerSlot * 16), data, 16,
                VkQueryResultFlags.Bit64 | VkQueryResultFlags.WithAvailability);
            bool ready = result is VkResult.Success or VkResult.NotReady;
            for (int i = 0; i < PerSlot; i++)
                ready &= data[i * 2 + 1] != 0;
            if (!ready)
                continue;
            _owner[slot] = null;
            double period = _core.Limits.timestampPeriod * 1e-6;
            double stock = (data[2] - data[0]) * period, native = (data[6] - data[4]) * period;
            _sum.TryGetValue(name, out var s);
            s = (s.Stock + stock, s.Native + native, s.Count + 1);
            _sum[name] = s;
            if (s.Count is 1 or 10 || s.Count % 100 == 0)
                Plugin.Log($"RT timing {name}: stock {s.Stock / s.Count:F3} ms, native {s.Native / s.Count:F3} ms (avg of {s.Count}; last {stock:F3} / {native:F3}).");
        }
    }
}
