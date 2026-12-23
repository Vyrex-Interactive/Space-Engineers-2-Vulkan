using System;
using System.Collections.Generic;
using HarmonyLib;
using Keen.VRage.Library.Filesystem;
using Keen.VRage.Render12.Core;
using Keen.VRage.Library.Threading;
using System.Linq;
using Keen.VRage.Render12.Core.Device;

namespace SE2VK;

/// <summary>SE2VK_FRAME_STATS=1 (SE2VK_SHOT_FRAMES=a,b saves no-UI screenshots at those frames): logs the p50, mean and p99 frame interval at every 600 presented frames, for A/B frame-time runs.</summary>
internal static class RtFrameStats
{
    private static readonly List<double> Intervals = new();
    private static long _last;
    private static int _frames;

    internal static void Apply(Harmony harmony) =>
        harmony.Patch(AccessTools.Method(typeof(SwapChain), nameof(SwapChain.Present)),
            postfix: new HarmonyMethod(typeof(RtFrameStats), nameof(Present)) { priority = Priority.Last });

    private static readonly HashSet<int> ShotFrames = (Environment.GetEnvironmentVariable("SE2VK_SHOT_FRAMES") ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries).Select(int.Parse).ToHashSet();

    private static void Present()
    {
        if (ShotFrames.Contains(_frames + 1))
        {
            CoreSystems.ScreenshotsManager.RequestScreenshot(new FileHandleWritable(RootPath.AppData, $"SE2VK-RT-{_frames + 1}.png"),
                new TaskCompletionSource("SE2VK RT screenshot"), null, null, withoutUi: true, awaitWrite: false);
            Plugin.Log($"Requested screenshot at frame {_frames + 1}.");
        }
        long now = System.Diagnostics.Stopwatch.GetTimestamp();
        if (_last != 0)
            Intervals.Add(System.Diagnostics.Stopwatch.GetElapsedTime(_last, now).TotalMilliseconds);
        _last = now;
        if (++_frames % 600 != 0)
            return;
        var sorted = Intervals.ToArray();
        Array.Sort(sorted);
        double mean = 0;
        foreach (double v in sorted)
            mean += v / sorted.Length;
        Plugin.Log($"Frame stats {_frames}: p50 {sorted[sorted.Length / 2]:F2} ms, mean {mean:F2} ms, p99 {sorted[(int)(sorted.Length * 0.99)]:F2} ms (last {sorted.Length}), {VkOwnedImage.LiveViews} image views.");
        Intervals.Clear();
    }
}
