using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using Keen.VRage.Render12.Core;
using Keen.VRage.Render12.Core.CommandLists;
using Keen.VRage.Render12.Core.Device;
using Keen.VRage.Render12.Resources.PipelineStates;
using Keen.VRage.Render12.Resources.Views;
using Vortice.Direct3D12;

namespace SE2VK;

internal static class LiveComputePatch
{
    internal const string InitializeCache = "ClearIRCachePoolJob";
    internal const string ClearGrid = "ClearGridJob";
    private static readonly Harmony DeviceLifetime = new(Plugin.HarmonyId + ".device");
    private static readonly Pass Pool = new("Lighting/IRCache/IRCacheClearPool.hlsl", 2, sizeof(uint));
    private static readonly Pass Grid = new("Lighting/IRCache/IRCacheClearGrid.hlsl", 1, sizeof(uint) * 2);
    private static bool _unloading;

    internal static void Apply(Harmony harmony)
    {
        var dispatch = AccessTools.Method(typeof(ComputeCommandList), nameof(ComputeCommandList.Dispatch),
            new[] { typeof(ComputePSO), typeof(int), typeof(int), typeof(int) });
        _unloading = false;
        DeviceLifetime.Patch(AccessTools.Method(typeof(DeviceWrap), nameof(DeviceWrap.Dispose)),
            prefix: new HarmonyMethod(typeof(LiveComputePatch), nameof(DisposeDevice)));
        try
        {
            harmony.Patch(dispatch, transpiler: new HarmonyMethod(typeof(LiveComputePatch), nameof(Transpile)));
            if (Environment.GetEnvironmentVariable("SE2VK_NATIVE_COMPUTE_PSOS") is { Length: > 0 } and not "0" ||
                Environment.GetEnvironmentVariable("SE2VK_NATIVE_PARTICLES") == "1")
            {
                NativeComputePipelinePatch.Apply(dispatch);
                if (Environment.GetEnvironmentVariable("SE2VK_NATIVE_CACHE_SCRATCH") == "1")
                    NativeCacheBufferPatch.Apply(harmony);
            }
        }
        catch
        {
            Stop();
            throw;
        }
        Plugin.Log("Linux live Vulkan compute dispatch hook installed.");
    }

    private static IEnumerable<CodeInstruction> Transpile(IEnumerable<CodeInstruction> input)
    {
        var instructions = input.ToList();
        var dispatch = AccessTools.Method(typeof(ID3D12GraphicsCommandList), nameof(ID3D12GraphicsCommandList.Dispatch),
            new[] { typeof(uint), typeof(uint), typeof(uint) });
        var matches = instructions.Select((instruction, index) => (instruction, index))
            .Where(item => item.instruction.Calls(dispatch)).ToArray();
        if (matches.Length != 1)
            throw new InvalidOperationException("The game's compute dispatch changed. Expected one D3D12 dispatch call.");

        int location = matches[0].index;
        var loadPso = new CodeInstruction(OpCodes.Ldarg_1);
        loadPso.labels.AddRange(instructions[location].labels);
        loadPso.blocks.AddRange(instructions[location].blocks);
        instructions[location] = loadPso;
        instructions.Insert(location + 1, new CodeInstruction(OpCodes.Ldarg_0));
        instructions.Insert(location + 2,
            new CodeInstruction(OpCodes.Call, AccessTools.Method(typeof(LiveComputePatch), nameof(Dispatch))));
        return instructions;
    }

    // Keep Keen's normal dispatch preparation, resource-state resolves and statistics.
    // Replace only the dispatch instruction for the native implementation.
    private static void Dispatch(ID3D12GraphicsCommandList list, uint x, uint y, uint z, ComputePSO pso, ComputeCommandList commands)
    {
        if (!_unloading)
        {
            if (pso.Name == "ToneMapping" && LiveToneMappingPatch.TryRecord(list, x, y, z))
                return;
            if (pso.Name == "CopyPreprocessJob" && LiveFullscreenCopyPatch.TryPreprocess(list, commands, x, y, z))
                return;
            switch (pso.Name)
            {
                case InitializeCache when !Pool.Unavailable && pso.RootSignature.RootParameters.Length == Pool.BufferCount:
                    if (Pool.TryRecord(pso.Name, list, CoreSystems.IRCacheResources.AllocationPoolBuffer,
                        CoreSystems.IRCacheResources.LifeBuffer, x, y, z))
                        return;
                    break;
                case ClearGrid when !Grid.Unavailable && pso.RootSignature.RootParameters.Length == Grid.BufferCount:
                    if (Grid.TryRecord(pso.Name, list, CoreSystems.IRCacheResources.GridCellToEntryBuffer, null, x, y, z))
                        return;
                    break;
            }
        }
        list.Dispatch(x, y, z);
    }

    private static void DisposeDevice()
    {
        // CoreSystems flushes and waits for the renderer's queues before disposing the device.
        Pool.Dispose();
        Grid.Dispose();
        LiveToneMappingPatch.DisposeDevice();
        if (_unloading)
            DeviceLifetime.UnpatchAll(DeviceLifetime.Id);
    }

    internal static void Stop()
    {
        _unloading = true;
        NativeComputePipelinePatch.Stop();
        NativeCacheBufferPatch.Stop();
        // A command buffer can still reference the pipeline even after plugin termination.
        // Keep the cleanup hook through renderer shutdown in that case.
        if (Pool.Program == null && Grid.Program == null && !LiveToneMappingPatch.HasResources)
            DeviceLifetime.UnpatchAll(DeviceLifetime.Id);
    }

    private sealed class Pass(string shader, int bufferCount, uint stride)
    {
        internal int BufferCount => bufferCount;
        internal NativeCachePass Program { get; private set; }
        internal bool Unavailable { get; private set; }
        private bool _reported;

        internal bool TryRecord(string name, ID3D12GraphicsCommandList list,
            IRWStructuredBufferView first, IRWStructuredBufferView second,
            uint x, uint y, uint z)
        {
            try
            {
                Program ??= new NativeCachePass(shader, bufferCount, stride);
                if (!Program.TryRecord(list, first, second, x, y, z))
                {
                    Unavailable = true;
                    Plugin.Log($"The live {name} buffers do not fit the Vulkan storage descriptor requirements.");
                    return false;
                }
            }
            catch (Exception e)
            {
                Unavailable = true;
                Plugin.Log($"Could not prepare the live Vulkan {name} pass: {e}");
                return false;
            }
            if (!_reported)
            {
                _reported = true;
                Plugin.Log($"Live render pass {name} replaced its D3D12 dispatch with vkCmdDispatch ({x} × {y} × {z}) on the game's Vulkan command buffer.");
            }
            return true;
        }

        internal void Dispose()
        {
            Program?.Dispose();
            Program = null;
            _reported = false;
            Unavailable = false;
        }
    }
}
