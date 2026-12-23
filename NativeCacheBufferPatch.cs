using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using Keen.VRage.Render12.Core;
using Keen.VRage.Render12.Core.Device;
using Keen.VRage.Render12.LightingStage;
using Keen.VRage.Render12.Resources.Utilities;
using Keen.VRage.Render12.Resources.Views;
using Keen.VRage.Render12.Utils;
using Vortice.Vulkan;

namespace SE2VK;

internal static class NativeCacheBufferPatch
{
    private static readonly Harmony Lifetime = new(Plugin.HarmonyId + ".cache-buffers");
    private static ScratchPool _pool;
    private static bool _unavailable;
    private static bool _stopping;
    [ThreadStatic] private static Scratch _current;

    internal static void Apply(Harmony harmony)
    {
        _stopping = false;
        harmony.Patch(AccessTools.Method(typeof(IRCachePrepareJob), nameof(IRCachePrepareJob.DoWork)),
            transpiler: Hook(nameof(Transpile)), finalizer: Hook(nameof(Leave)));
        Lifetime.Patch(AccessTools.Method(typeof(DeviceWrap), nameof(DeviceWrap.Dispose)),
            prefix: Hook(nameof(ReleaseDevice)));
        Plugin.Log("Native Vulkan irradiance-cache scratch buffer hook installed.");
    }

    internal static void Stop()
    {
        _stopping = true;
        if (_pool == null)
            Lifetime.UnpatchAll(Lifetime.Id);
    }

    private static HarmonyMethod Hook(string name) => new(typeof(NativeCacheBufferPatch), name);

    private static IEnumerable<CodeInstruction> Transpile(IEnumerable<CodeInstruction> input)
    {
        var instructions = input.ToList();
        int update = instructions.FindIndex(i => i.operand is MethodInfo method && method.Name == "Update" &&
            method.ReturnType == typeof(IRCachePrepareJob.JobSnapshot));
        if (update < 0)
            throw new InvalidOperationException("Could not find the irradiance-cache job snapshot.");

        ReplaceAccess(instructions, nameof(IRCachePrepareJob._entryOccupancyBuffer), nameof(HasOccupancy),
            nameof(OccupancyUav), nameof(OccupancySrv), reads: 2, writes: 3);
        ReplaceAccess(instructions, nameof(IRCachePrepareJob._segmentSumBuffer), nameof(HasSegments),
            nameof(SegmentsUav), nameof(SegmentsSrv), reads: 2, writes: 1);
        instructions.InsertRange(update + 1,
            [new(OpCodes.Dup), new(OpCodes.Call, AccessTools.Method(typeof(NativeCacheBufferPatch), nameof(Enter)))]);
        return instructions;
    }

    private static void ReplaceAccess(List<CodeInstruction> instructions, string fieldName, string exists,
        string uav, string srv, int reads, int writes)
    {
        var field = AccessTools.Field(typeof(IRCachePrepareJob), fieldName);
        int checks = 0;
        for (int i = 0; i < instructions.Count - 1; i++)
        {
            var load = instructions[i];
            if (!load.LoadsField(field))
                continue;
            string replacement;
            var next = instructions[i + 1];
            if (next.opcode == OpCodes.Brtrue || next.opcode == OpCodes.Brtrue_S)
            {
                checks++;
                replacement = exists;
            }
            else if (next.operand is MethodInfo binder && binder.DeclaringType == typeof(RootParameterBuilder))
            {
                replacement = binder.Name switch
                {
                    nameof(RootParameterBuilder.AddSRV) => srv,
                    nameof(RootParameterBuilder.AddUAV) => uav,
                    _ => throw new InvalidOperationException($"Unexpected {fieldName} binding: {binder.Name}."),
                };
                if (replacement == srv)
                    reads--;
                else
                    writes--;
            }
            else
                throw new InvalidOperationException($"Unexpected {fieldName} access.");
            load.opcode = OpCodes.Call;
            load.operand = AccessTools.Method(typeof(NativeCacheBufferPatch), replacement);
        }
        if (checks != 1 || reads != 0 || writes != 0)
            throw new InvalidOperationException($"The irradiance-cache buffer binding pattern for {fieldName} changed.");
    }

    private static void Enter(IRCachePrepareJob.JobSnapshot snapshot)
    {
        if (_stopping || _unavailable || !NativeComputePipelinePatch.IsNative(snapshot.ReanchorEntriesPSO) ||
            !NativeComputePipelinePatch.IsNative(snapshot.PrefixScanPSO) ||
            !NativeComputePipelinePatch.IsNative(snapshot.PrefixScanSegmentsPSO) ||
            !NativeComputePipelinePatch.IsNative(snapshot.PrefixScanMergePSO) ||
            !NativeComputePipelinePatch.IsNative(snapshot.CompactIndirectionBufferPSO))
            return;
        try
        {
            _pool ??= new ScratchPool();
            var scratch = _pool.Borrow();
            try
            {
                CoreSystems.GPUResourcePool.DelayedDisposeNonpooled(scratch);
                _current = scratch;
            }
            catch
            {
                _pool.Return(scratch);
                throw;
            }
        }
        catch (Exception error)
        {
            _unavailable = true;
            Plugin.Log($"Native Vulkan cache scratch buffers unavailable: {error}");
        }
    }

    private static void Leave() => _current = null;

    private static bool HasOccupancy(IRCachePrepareJob job) => _current != null || job._entryOccupancyBuffer != null;
    private static bool HasSegments(IRCachePrepareJob job) => _current != null || job._segmentSumBuffer != null;

    private static IRWStructuredBufferView OccupancyUav(IRCachePrepareJob job) =>
        (IRWStructuredBufferView)_current?.Occupancy ?? job._entryOccupancyBuffer;

    private static IStructuredBufferView OccupancySrv(IRCachePrepareJob job) =>
        (IStructuredBufferView)_current?.Occupancy ?? job._entryOccupancyBuffer;

    private static IRWStructuredBufferView SegmentsUav(IRCachePrepareJob job) =>
        (IRWStructuredBufferView)_current?.Segments ?? job._segmentSumBuffer;

    private static IStructuredBufferView SegmentsSrv(IRCachePrepareJob job) =>
        (IStructuredBufferView)_current?.Segments ?? job._segmentSumBuffer;

    private static void ReleaseDevice()
    {
        _pool?.Dispose();
        _pool = null;
        _unavailable = false;
        if (_stopping)
            Lifetime.UnpatchAll(Lifetime.Id);
    }

    private sealed class ScratchPool : IDisposable
    {
        private readonly Stack<Scratch> _free = new();
        private readonly List<Scratch> _allocated = new();
        private readonly VkDevice _device;
        private readonly VkDeviceApi _api;
        private readonly VkPhysicalDevice _physical;
        private readonly VkInstanceApi _instance;
        private readonly uint[] _families;
        private bool _disposed;
        private int _reused;

        internal ScratchPool()
        {
            using var interop = new Vkd3dInterop(CoreSystems.DeviceWrap.D3DDevice);
            var (instance, physical, device) = interop.GetHandles();
            _instance = new VkInstanceApi(instance);
            _physical = physical;
            _device = device;
            _api = new VkDeviceApi(_instance, device);
            var context = CoreSystems.DeviceContext;
            _families = new[] { context.DirectQueue, context.ComputeQueue }.Where(queue => queue != null)
                .Select(queue => interop.GetQueue(queue.D3DQueue).Family).Distinct().ToArray();
        }

        internal Scratch Borrow()
        {
            if (_free.TryPop(out var scratch))
            {
                if (++_reused is 1 or 100 or 1000)
                    Plugin.Log($"Reused retired Vulkan cache scratch buffers {_reused} times.");
                return scratch;
            }

            var occupancy = Create("IRCacheEntryOccupancyBuffer", 65536);
            try
            {
                var segments = Create("segmentSumBuffer", 1024);
                scratch = new Scratch(this, occupancy, segments);
                _allocated.Add(scratch);
                Plugin.Log($"Allocated Vulkan cache scratch pair {_allocated.Count}, 266240 bytes without D3D12 resources.");
                return scratch;
            }
            catch
            {
                occupancy.Dispose();
                throw;
            }
        }

        private GameVulkanStorageBuffer Create(string name, int count) =>
            new(_api, _device, _instance, _physical, _families, name, count);

        internal void Return(Scratch scratch)
        {
            if (!_disposed)
                _free.Push(scratch);
        }

        public void Dispose()
        {
            _disposed = true;
            // The renderer has drained its queues before DeviceWrap disposal.
            foreach (var scratch in _allocated)
                scratch.Destroy();
            Plugin.Log($"Released Vulkan cache scratch pool ({_allocated.Count} allocated pairs, {_reused} reuses).");
            _free.Clear();
            _allocated.Clear();
        }
    }

    private sealed record Scratch(ScratchPool Pool, GameVulkanStorageBuffer Occupancy, GameVulkanStorageBuffer Segments)
        : INonpooledGPUResource
    {
        public void GPUDispose() => Pool.Return(this);

        internal void Destroy()
        {
            Segments.Dispose();
            Occupancy.Dispose();
        }
    }
}
