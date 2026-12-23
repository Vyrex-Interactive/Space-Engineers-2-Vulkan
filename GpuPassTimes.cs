using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection.Emit;
using HarmonyLib;
using Keen.VRage.Render12.Core.CommandLists;
using Keen.VRage.Render12.Core.Device;
using Keen.VRage.Render12.Core.Profiling;
using Keen.VRage.Render12.Core.Systems;

namespace SE2VK;

/// <summary>
/// SE2VK_GPU_PASSES=2: the GPU time of Render12's blocks down to that depth, and one deeper in the post passes, from its own timestamps, so it works with every
/// renderer. Every 300 frames gpu-passes.tsv next to the DLL gets the means, and gpu-frame.tsv the order of the last frame.
/// </summary>
internal static class GpuPassTimes
{
    private const int Window = 300;
    private static readonly Dictionary<(CommandQueueType Queue, string Path), (double Seconds, int Count)> Sums = new();
    private static readonly string Folder = Path.GetDirectoryName(typeof(GpuPassTimes).Assembly.Location);
    private const int PostDepth = 3;
    private static int _depth, _limit, _frames;
    private static double _graphics, _compute, _both;

    internal static void Apply(Harmony harmony)
    {
        if (!int.TryParse(Environment.GetEnvironmentVariable("SE2VK_GPU_PASSES"), out _depth) || _depth < 1)
            return;
        var deeper = new HarmonyMethod(typeof(GpuPassTimes), nameof(Deeper));
        harmony.Patch(AccessTools.Method(typeof(CopyCommandList), nameof(CopyCommandList.BeginBlock)), transpiler: deeper);
        harmony.Patch(AccessTools.Method(typeof(CopyCommandList), nameof(CopyCommandList.EndBlock)), transpiler: deeper);
        _limit = _depth;
        // One level deeper here only: the levels below the geometry passes would split their draws.
        harmony.Patch(AccessTools.Method(typeof(SceneDrawSystem), "ExecutePostPasses"),
            prefix: new HarmonyMethod(typeof(GpuPassTimes), nameof(BeginPost)), finalizer: new HarmonyMethod(typeof(GpuPassTimes), nameof(EndPost)));
        harmony.Patch(AccessTools.Method(typeof(GPUProfiler), nameof(GPUProfiler.ComputeFrameWorkTimeS)),
            prefix: new HarmonyMethod(typeof(GpuPassTimes), nameof(Collect)));
        Plugin.Log($"GPU pass times down to block depth {_depth}.");
    }

    // Render12 times blocks while "_openedBlockCount <= 1" (begin) or "< 1" (end). The other uses of 1 there count up and down.
    private static IEnumerable<CodeInstruction> Deeper(IEnumerable<CodeInstruction> input)
    {
        var code = input.ToList();
        var hits = Enumerable.Range(1, code.Count - 2).Where(i => code[i].opcode == OpCodes.Ldc_I4_1 &&
            code[i - 1].opcode == OpCodes.Ldfld && code[i - 1].operand is System.Reflection.FieldInfo { Name: "_openedBlockCount" } &&
            code[i + 1].opcode != OpCodes.Add && code[i + 1].opcode != OpCodes.Sub).ToArray();
        if (hits.Length != 1)
            throw new InvalidOperationException($"Expected one block depth limit, found {hits.Length}.");
        code[hits[0]].opcode = OpCodes.Ldsfld;
        code[hits[0]].operand = AccessTools.Field(typeof(GpuPassTimes), nameof(_limit));
        return code;
    }

    private static void BeginPost() => _limit = Math.Max(_depth, PostDepth);
    private static void EndPost() => _limit = _depth;

    private static void Collect(GPUProfiler __instance)
    {
        var reports = __instance._tmpReports;
        var path = new string[Math.Max(_depth, PostDepth)];
        var frame = _frames + 1 == Window ? new List<(double Begin, string Line)>() : null;
        double start = reports.Count == 0 ? 0 : reports.Min(r => r.BeginTimeS);
        // A block is reported after its children, so walking backwards meets the parent first.
        for (int i = reports.Count - 1; i >= 0; i--)
        {
            var report = reports[i];
            path[report.Depth] = report.Tag;
            string name = string.Join(" / ", path, 0, report.Depth + 1);
            var sum = Sums.GetValueOrDefault((report.QueueType, name));
            Sums[(report.QueueType, name)] = (sum.Seconds + report.Duration.TotalSeconds, sum.Count + 1);
            frame?.Add((report.BeginTimeS, FormattableString.Invariant(
                $"{(report.BeginTimeS - start) * 1000:F3}\t{(report.EndTimeS - start) * 1000:F3}\t{report.QueueType}\t{name}")));
        }
        var graphics = Merge(reports.Where(r => r.Depth == 0 && r.QueueType == CommandQueueType.Direct).Select(r => (r.BeginTimeS, r.EndTimeS)));
        var compute = Merge(reports.Where(r => r.Depth == 0 && r.QueueType == CommandQueueType.Compute).Select(r => (r.BeginTimeS, r.EndTimeS)));
        _graphics += Length(graphics);
        _compute += Length(compute);
        _both += Length(graphics) + Length(compute) - Length(Merge(graphics.Concat(compute)));
        if (++_frames < Window)
            return;
        var lines = Sums.OrderByDescending(x => x.Value.Seconds).Select(x => FormattableString.Invariant(
            $"{x.Value.Seconds / Window * 1000:F3}\t{(double)x.Value.Count / Window:F2}\t{x.Key.Queue}\t{x.Key.Path}"));
        string total = FormattableString.Invariant(
            $"graphics {_graphics / Window * 1000:F2} ms, compute {_compute / Window * 1000:F2} ms, both at once {_both / Window * 1000:F2} ms");
        File.WriteAllLines(Path.Combine(Folder, "gpu-passes.tsv"), lines.Prepend("ms\tper frame\tqueue\tblock").Prepend("# " + total));
        File.WriteAllLines(Path.Combine(Folder, "gpu-frame.tsv"), frame.OrderBy(x => x.Begin).Select(x => x.Line).Prepend("begin ms\tend ms\tqueue\tblock"));
        Plugin.Log($"GPU per frame: {total}.");
        Sums.Clear();
        _frames = 0;
        _graphics = _compute = _both = 0;
    }

    private static double Length(List<(double Begin, double End)> spans) => spans.Sum(s => s.End - s.Begin);

    private static List<(double Begin, double End)> Merge(IEnumerable<(double Begin, double End)> spans)
    {
        var merged = new List<(double Begin, double End)>();
        foreach (var span in spans.Where(s => s.End > s.Begin).OrderBy(s => s.Begin))
        {
            if (merged.Count > 0 && span.Begin <= merged[^1].End)
                merged[^1] = (merged[^1].Begin, Math.Max(merged[^1].End, span.End));
            else
                merged.Add(span);
        }
        return merged;
    }
}
