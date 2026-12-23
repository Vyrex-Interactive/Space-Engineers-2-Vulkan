using System;
using System.Threading;
using Keen.VRage.Render12.Core;

namespace SE2VK.Vendor;

/// <summary>
/// SE2VK_FRAME_COUNTERS=1: per game frame, logs native dispatches, views made, descriptor table use and
/// views still alive (retired four frames late), for frames 300-450 and every 120th. Device loss B diagnostics.
/// </summary>
internal static class FrameCounters
{
    internal static readonly bool Enabled = Environment.GetEnvironmentVariable("SE2VK_FRAME_COUNTERS") == "1";
    internal enum Kind { Dispatches, Indirect, Views, MaxViews, Tables, TableBytes, PushWrites, TableFull, Compares }

    private static readonly long[] _counts = new long[Enum.GetValues<Kind>().Length];
    private static readonly object _gate = new();
    private static int _frame = -1;
    private static long _live;

    internal static void Add(Kind kind, long n = 1)
    {
        if (!Enabled)
            return;
        Roll();
        Interlocked.Add(ref _counts[(int)kind], n);
    }

    internal static void Max(Kind kind, long n)
    {
        if (!Enabled)
            return;
        Roll();
        long old;
        while (n > (old = Interlocked.Read(ref _counts[(int)kind])) && Interlocked.CompareExchange(ref _counts[(int)kind], n, old) != old) { }
    }

    internal static void Live(long n)
    {
        if (Enabled)
            Interlocked.Add(ref _live, n);
    }

    private static void Roll()
    {
        int frame = CoreSystems.FrameSpan.FrameId;
        if (frame == _frame)
            return;
        lock (_gate)
        {
            if (frame == _frame)
                return;
            if (_frame >= 0 && (_frame is >= 300 and <= 450 || _frame % 120 == 0))
                Plugin.Log($"FrameCounters frame {_frame}: dispatches {_counts[0]} (indirect {_counts[1]}), views {_counts[2]} (max/dispatch {_counts[3]}), " +
                    $"tables {_counts[4]} {_counts[5] >> 10} KiB of 2048 (full {_counts[7]}), push writes {_counts[6]}, compares {_counts[8]}, views alive {Interlocked.Read(ref _live)}.");
            Array.Clear(_counts);
            _frame = frame;
        }
    }
}
