using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Reflection.Emit;
using System.Threading;
using System.Threading.Tasks;
using HarmonyLib;
using Keen.VRage.Render12.Core;
using Keen.VRage.Render12.Core.CommandLists;
using Keen.VRage.Render12.Resources.PipelineStates;
using Vortice.Direct3D12;

namespace SE2VK;

/// <summary>
/// Replaces the D3D12 DispatchRays with vkCmdTraceRaysKHR once a Vulkan copy of the state object is ready
/// (default on, SE2VK_NATIVE_RT_TRACE=0 opts out). Render12 still sets the D3D12 state, root arguments and resource states.
/// SE2VK_RT_TRACE_COMPARE=1 checks each pipeline's first dispatch against Render12.
/// </summary>
internal static class RayTracingDispatchPatch
{
    private sealed class Entry
    {
        public Task<NativeRayTracingPipeline> Build;
        public bool Disposed;
    }

    private static readonly ConcurrentDictionary<RayTracingPSO, Entry> Pipelines = new();
    private static readonly bool Compare = int.TryParse(Environment.GetEnvironmentVariable("SE2VK_RT_TRACE_COMPARE"), out var compareMode) && compareMode >= 1;

    internal static void Apply(Harmony harmony)
    {
        harmony.Patch(AccessTools.Method(typeof(RayTracingPSO), nameof(RayTracingPSO.CreateShaderTable)),
            postfix: new HarmonyMethod(typeof(RayTracingDispatchPatch), nameof(Created)));
        harmony.Patch(AccessTools.Method(typeof(RayTracingPSO), nameof(RayTracingPSO.GPUDispose)),
            prefix: new HarmonyMethod(typeof(RayTracingDispatchPatch), nameof(Disposed)));
        harmony.Patch(AccessTools.Method(typeof(ComputeCommandList), nameof(ComputeCommandList.DispatchRays)),
            transpiler: new HarmonyMethod(typeof(RayTracingDispatchPatch), nameof(Transpile)));
        Plugin.Log("Native Vulkan ray dispatch hooks installed.");
    }

    private static void Created(RayTracingPSO __instance, RayTracingPSODescription psoDescription)
    {
        if (!__instance.IsValid() || Pipelines.ContainsKey(__instance))
            return;
        string name = __instance.Name;
        var parameters = __instance.RootSignature.RootParameters.ToArray();
        Plugin.Log($"Building Vulkan copy of ray tracing state object {name}.");
        var entry = new Entry();
        entry.Build = Task.Run(() =>
        {
            try
            {
                var pipeline = NativeRayTracingPipeline.Create(name, parameters, psoDescription);
                lock (entry)
                {
                    if (!entry.Disposed)
                        return pipeline;
                }
                pipeline.GPUDispose();
            }
            catch (Exception error)
            {
                Plugin.Log($"Ray tracing pipeline {name} stays on Render12: {(error is NotSupportedException ? error.Message : error.ToString())} " +
                    $"Roots: {string.Join(", ", parameters.Select(p => $"{p.Type} {p.InitialRegister}/{p.Space}x{p.DescriptorCount}"))}.");
            }
            return null;
        });
        Pipelines[__instance] = entry;
    }

    // RayTracingPSO.Initialize and pool reuse both go through GPUDispose, so the Vulkan copy follows the state object.
    private static void Disposed(RayTracingPSO __instance)
    {
        if (!Pipelines.TryRemove(__instance, out var entry))
            return;
        lock (entry)
        {
            entry.Disposed = true;
            if (entry.Build.IsCompletedSuccessfully && entry.Build.Result is { } pipeline)
                CoreSystems.GPUResourcePool.DelayedDisposeNonpooled(pipeline);
        }
    }

    private static IEnumerable<CodeInstruction> Transpile(IEnumerable<CodeInstruction> input)
    {
        var instructions = input.ToList();
        var dispatch = AccessTools.Method(typeof(ID3D12GraphicsCommandList4), nameof(ID3D12GraphicsCommandList4.DispatchRays));
        int[] calls = instructions.Select((instruction, index) => (instruction, index)).Where(i => i.instruction.Calls(dispatch)).Select(i => i.index).ToArray();
        if (calls.Length != 1)
            throw new InvalidOperationException($"The game's DispatchRays changed. Expected one D3D12 DispatchRays call, found {calls.Length}.");
        int location = calls[0];
        var self = new CodeInstruction(OpCodes.Ldarg_0) { labels = instructions[location].labels, blocks = instructions[location].blocks };
        instructions[location] = new CodeInstruction(OpCodes.Call, AccessTools.Method(typeof(RayTracingDispatchPatch), nameof(Trace)));
        instructions.InsertRange(location, [self, new CodeInstruction(OpCodes.Ldarg_1)]);
        return instructions;
    }

    private static void Trace(ID3D12GraphicsCommandList4 list, DispatchRaysDescription description, ComputeCommandList commands, RayTracingPSO pso)
    {
        long start = System.Diagnostics.Stopwatch.GetTimestamp();
        if (Pipelines.TryGetValue(pso, out var entry) && entry.Build.IsCompletedSuccessfully && entry.Build.Result is { } pipeline &&
            pipeline.TryTrace(commands, description, Compare))
        {
            Interlocked.Add(ref _recordTicks, System.Diagnostics.Stopwatch.GetTimestamp() - start);
            if (Interlocked.Increment(ref _native) is 1 or 10 or 100 || _native % 600 == 0)
                Plugin.Log($"RT trace proof: {_native} native vkCmdTraceRaysKHR dispatches, {Interlocked.Read(ref _stock)} on Render12; " +
                    $"CPU record {System.Diagnostics.Stopwatch.GetElapsedTime(0, Interlocked.Read(ref _recordTicks)).TotalMilliseconds * 1000 / _native:F1} us per dispatch.");
            return;
        }
        Interlocked.Increment(ref _stock);
        list.DispatchRays(description);
    }

    private static long _native, _stock, _recordTicks;
}
