using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Threading;
using HarmonyLib;
using Keen.VRage.Render12.Core;
using Keen.VRage.Render12.Core.Device;
using Keen.VRage.Render12.Resources.DescriptorHeap;
using Keen.VRage.Render12.Resources.ManagedResources;
using Keen.VRage.Render12.Resources.Samplers;
using Vortice.Direct3D12;

namespace SE2VK;

// Mirrors the managed (bindless) SRVs that Render12 publishes for the current frame, including streaming
// replacements, for every managed type. Feeds VkBindless once it exists.
internal static class ManagedVulkanTextures
{
    internal readonly record struct Texture(ID3D12Resource Resource, ShaderResourceViewDescription Description);
    private static readonly ConditionalWeakTable<DescriptorHeapPool, TextureTable> Tables = new();
    private static AccessTools.FieldRef<DescriptorHeapPool, object> _heapLock;
    private static bool _applied;

    internal static void Apply(Harmony harmony)
    {
        if (_applied)
            return;
        _applied = true;
        var pool = typeof(DescriptorHeapPool);
        _heapLock = AccessTools.FieldRefAccess<DescriptorHeapPool, object>("_lock");
        var create = AccessTools.Method(pool, nameof(DescriptorHeapPool.CreateManaged), new[]
        {
            typeof(ManagedResourceType), typeof(ID3D12Resource), typeof(ShaderResourceViewDescription).MakeByRefType(),
        });
        Patch(harmony, create, nameof(Created));
        Patch(harmony, AccessTools.Method(pool, nameof(DescriptorHeapPool.UpdateManaged)), nameof(Updated));
        Patch(harmony, AccessTools.Method(pool, nameof(DescriptorHeapPool.FreeManaged)), nameof(Freed));
        Patch(harmony, AccessTools.Method(pool, nameof(DescriptorHeapPool.UpdateImmediateHeap)), nameof(Publish));
        harmony.Patch(AccessTools.Method(typeof(SamplerManager), nameof(SamplerManager.OnBeginFrame)),
            postfix: Hook(nameof(SamplersChanged)));
    }

    internal static bool TryGet(int index, out Texture texture) => TryGet(ManagedResourceType.Texture, index, out texture);

    internal static bool TryGet(ManagedResourceType type, int index, out Texture texture)
    {
        var pool = CoreSystems.DescriptorHeap;
        lock (_heapLock(pool))
            return Tables.GetOrCreateValue(pool).Visible(type).TryGetValue(index, out texture);
    }

    /// <summary>Runs <paramref name="action"/> under Render12's heap lock with the visible and pending entries.</summary>
    internal static void Snapshot(Action<ManagedResourceType, int, Texture?, bool> action)
    {
        var pool = CoreSystems.DescriptorHeap;
        lock (_heapLock(pool))
        {
            var table = Tables.GetOrCreateValue(pool);
            foreach (var (type, visible) in table.VisibleByType)
                foreach (var (index, texture) in visible)
                    action(type, index, texture, true);
            foreach (var ((type, index), texture) in table.Pending)
                action(type, index, texture, false);
        }
    }

    private static void Patch(Harmony harmony, System.Reflection.MethodInfo original, string postfix) =>
        harmony.Patch(original, prefix: Hook(nameof(LockHeap)), postfix: Hook(postfix), finalizer: Hook(nameof(UnlockHeap)));

    private static HarmonyMethod Hook(string name) => new(typeof(ManagedVulkanTextures), name);

    // Hold Render12's own lock through its write and the mirrored update to preserve their ordering.
    private static void LockHeap(DescriptorHeapPool __instance, out object __state)
    {
        object gate = _heapLock(__instance);
        Monitor.Enter(gate);
        __state = gate;
    }

    private static void UnlockHeap(object __state)
    {
        if (__state != null)
            Monitor.Exit(__state);
    }

    private static void Created(DescriptorHeapPool __instance, ManagedResourceType type, ID3D12Resource d3dResource,
        in ShaderResourceViewDescription d3dDescription, int __result) =>
        Set(__instance, type, __result, new Texture(d3dResource, d3dDescription), immediate: true);

    private static void Updated(DescriptorHeapPool __instance, ManagedResourceType type, int localOffset,
        ID3D12Resource d3dResource, in ShaderResourceViewDescription d3dDescription) =>
        Set(__instance, type, localOffset, new Texture(d3dResource, d3dDescription), immediate: false);

    private static void Set(DescriptorHeapPool pool, ManagedResourceType type, int index, Texture value, bool immediate)
    {
        var table = Tables.GetOrCreateValue(pool);
        // The game immediately writes the first SRV for a new slot. Later updates are published at frame start.
        bool first = immediate || !table.Live.Contains((type, index));
        if (first)
            table.Visible(type)[index] = value;
        table.Live.Add((type, index));
        table.Pending[(type, index)] = value;
        VkBindless.Mirror?.Set(type, index, value, first);
    }

    private static void Freed(DescriptorHeapPool __instance, ManagedResourceType type, int localOffset)
    {
        var table = Tables.GetOrCreateValue(__instance);
        table.Live.Remove((type, localOffset));
        table.Pending[(type, localOffset)] = null;
        VkBindless.Mirror?.Set(type, localOffset, null, false);
    }

    private static void Publish(DescriptorHeapPool __instance)
    {
        var table = Tables.GetOrCreateValue(__instance);
        foreach (var ((type, index), texture) in table.Pending)
        {
            if (texture.HasValue)
                table.Visible(type)[index] = texture.Value;
            else
                table.Visible(type).Remove(index);
        }
        table.Pending.Clear();
        VkBindless.Mirror?.Publish();
    }

    private static void SamplersChanged(float lodBias) => VkBindless.Mirror?.SetDynamicSamplers(lodBias);

    private sealed class TextureTable
    {
        internal readonly Dictionary<ManagedResourceType, Dictionary<int, Texture>> VisibleByType = new();
        internal readonly Dictionary<(ManagedResourceType, int), Texture?> Pending = new();
        internal readonly HashSet<(ManagedResourceType, int)> Live = new();

        internal Dictionary<int, Texture> Visible(ManagedResourceType type)
        {
            if (!VisibleByType.TryGetValue(type, out var visible))
                VisibleByType[type] = visible = new Dictionary<int, Texture>();
            return visible;
        }
    }
}
