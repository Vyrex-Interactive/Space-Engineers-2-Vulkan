using System;
using System.Collections.Generic;
using System.Threading;
using HarmonyLib;
using Keen.VRage.Render12.Core;
using Keen.VRage.Render12.Core.CommandLists;
using Keen.VRage.Render12.Core.Device;
using Vortice.Direct3D12;
using Vortice.Vulkan;

namespace SE2VK.Vendor;

/// <summary>
/// SE2VK_GPU_CHECKPOINTS=1: every native recording is bracketed by VK_NV_device_diagnostic_checkpoints markers, and
/// on the first device loss the last started and last finished recording on each queue are logged. vkd3d-proton
/// enables the extension only with VKD3D_CONFIG=breadcrumbs; without it this logs that once and stays out of the way.
/// </summary>
internal static unsafe class GpuCheckpoints
{
    internal static readonly bool Enabled = Environment.GetEnvironmentVariable("SE2VK_GPU_CHECKPOINTS") == "1";

    // High half marks our markers against vkd3d's own; low half is (id << 1) | isEnd.
    private const ulong Tag = 0x5E2DC0DE00000000ul;
    private const int Ring = 1 << 16;
    private static readonly string[] Labels = new string[Ring];
    private static int _next;
    private static int _state; // 0 untried, 1 ready, 2 unavailable
    private static int _reported;
    private static delegate* unmanaged<VkCommandBuffer, void*, void> _set;
    private static delegate* unmanaged<VkQueue, uint*, VkCheckpointData2NV*, void> _get;
    private static VkGameDevice _device;
    private static readonly bool DryRun = Environment.GetEnvironmentVariable("SE2VK_GPU_CHECKPOINTS_DRYRUN") == "1";

    internal static void Apply(Harmony harmony)
    {
        if (!Enabled)
            return;
        // The game's own removal handler runs when Render12 sees DEVICE_REMOVED; it is private.
        var handler = AccessTools.Method(typeof(DeviceWrap), "WriteDredOutput");
        harmony.Patch(handler, prefix: new HarmonyMethod(typeof(GpuCheckpoints), nameof(OnGameDeviceRemoved)));
        // The game's own pass names: a marker at every GPU block start places a hang between two passes.
        harmony.Patch(AccessTools.Method(typeof(CopyCommandList), nameof(CopyCommandList.BeginBlock)),
            postfix: new HarmonyMethod(typeof(GpuCheckpoints), nameof(OnBlock)));
        Plugin.Log("GPU checkpoints requested (SE2VK_GPU_CHECKPOINTS=1).");
    }

    private static readonly AccessTools.FieldRef<CopyCommandList, ID3D12GraphicsCommandList4> ListField =
        AccessTools.FieldRefAccess<CopyCommandList, ID3D12GraphicsCommandList4>("_d3dCommandList");

    /// <summary>Names the next unlabelled <see cref="Mark"/> on this thread (a compute PSO and its group counts).</summary>
    [ThreadStatic] internal static string Detail;

    /// <summary>Start marker for a native recording that does not go through <see cref="VkGameDevice.Record"/>.</summary>
    internal static void Mark(VkCommandBuffer commands, string label)
    {
        string detail = Detail;
        Detail = null;
        if (_state == 1)
            Begin(_device, commands, detail == null ? label : $"{label} [{detail}]");
    }

    private static void OnBlock(CopyCommandList __instance, string tag)
    {
        if (_state == 2 || __instance.QueueType == CommandQueueType.Copy || CoreSystems.DeviceWrap == null)
            return;
        try
        {
            var device = VkGameDevice.Current;
            var list = ListField(__instance);
            var commands = device.Interop.Begin(list, null);
            Begin(device, commands, $"block {tag}");
            device.Interop.End(list);
        }
        catch (Exception e)
        {
            if (_state != 2)
                Plugin.Log($"GPU checkpoint block marker failed, block markers off: {e.Message}");
            _state = 2;
        }
    }

    private static void OnGameDeviceRemoved() => OnDeviceLost("Render12 device removed handler");

    /// <summary>Records the start marker and returns its id, or 0 when checkpoints are off or unavailable.</summary>
    internal static uint Begin(VkGameDevice device, VkCommandBuffer commands, string label)
    {
        if (!Enabled || !Ready(device))
            return 0;
        uint id = (uint)Interlocked.Increment(ref _next) & 0x7FFFFFFF;
        Labels[id & (Ring - 1)] = $"{label} (frame {CoreSystems.FrameSpan.FrameId})";
        if (DryRun && id == 3000)
            OnDeviceLost("dry run on a healthy device");
        _set(commands, (void*)(nint)(Tag | (ulong)id << 1));
        return id;
    }

    internal static void End(VkCommandBuffer commands, uint id)
    {
        if (id != 0)
            _set(commands, (void*)(nint)(Tag | (ulong)id << 1 | 1));
    }

    private static bool Ready(VkGameDevice device)
    {
        if (_state == 1)
            return true;
        if (_state == 2)
            return false;
        lock (Labels)
        {
            if (_state != 0)
                return _state == 1;
            bool has = Array.IndexOf(device.Interop.GetDeviceExtensions(), "VK_NV_device_diagnostic_checkpoints") >= 0;
            if (has)
            {
                fixed (byte* set = "vkCmdSetCheckpointNV\0"u8)
                fixed (byte* get = "vkGetQueueCheckpointData2NV\0"u8)
                {
                    _set = (delegate* unmanaged<VkCommandBuffer, void*, void>)device.InstanceApi.vkGetDeviceProcAddr(device.Device, set).Value;
                    _get = (delegate* unmanaged<VkQueue, uint*, VkCheckpointData2NV*, void>)device.InstanceApi.vkGetDeviceProcAddr(device.Device, get).Value;
                }
                has = _set != null && _get != null;
            }
            _device = device;
            Plugin.Log(has ? "GPU checkpoints active on the game device." :
                "GPU checkpoints unavailable: the vkd3d device lacks VK_NV_device_diagnostic_checkpoints (run with VKD3D_CONFIG=breadcrumbs).");
            _state = has ? 1 : 2;
            return has;
        }
    }

    /// <summary>Logs the last started and finished native recording per queue. Only the first call reports.</summary>
    internal static void OnDeviceLost(string source)
    {
        if (_state != 1 || Interlocked.Exchange(ref _reported, 1) != 0)
            return;
        try
        {
            Plugin.Log($"Reading GPU checkpoints after: {source}, current frame {CoreSystems.FrameSpan.FrameId}.");
            var context = CoreSystems.DeviceContext;
            var queues = new (string Name, CommandQueue Queue)[]
            {
                ("direct", context.DirectQueue), ("compute", context.ComputeQueue),
                ("copy", context.CopyQueue), ("present", context.PresentQueue),
            };
            var seen = new HashSet<nint>();
            foreach (var (name, queue) in queues)
            {
                if (queue == null)
                    continue;
                var vk = _device.Interop.GetQueue(queue.D3DQueue).Queue;
                if (!seen.Add((nint)vk.Handle))
                {
                    Plugin.Log($"Checkpoints {name} queue: same Vulkan queue as an earlier one.");
                    continue;
                }
                uint count = 0;
                _get(vk, &count, null);
                var data = new VkCheckpointData2NV[count];
                for (int i = 0; i < count; i++)
                    data[i].sType = VkStructureType.CheckpointData2NV;
                fixed (VkCheckpointData2NV* p = data)
                    _get(vk, &count, p);
                if (count == 0)
                    Plugin.Log($"Checkpoints {name} queue: none recorded.");
                for (int i = 0; i < count; i++)
                {
                    ulong marker = (ulong)(nint)data[i].pCheckpointMarker;
                    Plugin.Log($"Checkpoints {name} queue, stage {data[i].stage}: {Describe(marker)}");
                    // CPU record order around the marker: the first entries after it are the likeliest stuck work.
                    if ((marker & 0xFFFFFFFF00000000ul) == Tag && i == 0)
                    {
                        long id = (long)(marker >> 1) & 0x7FFFFFFF;
                        for (long n = Math.Max(1, id - 6); n <= id + 14; n++)
                            Plugin.Log($"  {name} #{n}: {Labels[n & (Ring - 1)]}");
                    }
                }
            }
        }
        catch (Exception e)
        {
            Plugin.Log($"Reading GPU checkpoints failed: {e}");
        }
    }

    private static string Describe(ulong marker)
    {
        if ((marker & 0xFFFFFFFF00000000ul) != Tag)
            return $"foreign marker 0x{marker:X} (vkd3d breadcrumb)";
        uint id = (uint)(marker >> 1) & 0x7FFFFFFF;
        return $"{((marker & 1) != 0 ? "finished" : "started")} #{id} {Labels[id & (Ring - 1)] ?? "?"}";
    }
}
