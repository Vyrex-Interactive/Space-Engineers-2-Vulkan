using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using Keen.VRage.Render12.Core;
using Keen.VRage.Render12.Resources.Utilities;
using Vortice.Vulkan;

namespace SE2VK;

/// <summary>
/// Which SE2VK-owned Vulkan object backs a Render12 resource. Keyed by the D3D12 resource's native pointer, so an
/// owner must Remove or Retire its entry before that D3D12 object is released and the address can be reused.
/// Thread-safe: Render12 creates and retires resources from worker threads.
/// </summary>
internal sealed class VkResourceTable
{
    internal sealed record Entry(INonpooledGPUResource Owned, VkState State, string Name);

    internal static readonly VkResourceTable Shared = new(owned => CoreSystems.GPUResourcePool.DelayedDisposeNonpooled(owned));

    private readonly ConcurrentDictionary<nint, Entry> _entries = new();
    // Buffers with a device address, sorted by it. Placed buffers may share one.
    private readonly List<VkOwnedBuffer> _byAddress = [];
    private readonly Action<INonpooledGPUResource> _retire;

    /// <param name="retire">Destroys a resource after the GPU is done with it; Render12's pool waits 4 frames.</param>
    internal VkResourceTable(Action<INonpooledGPUResource> retire) => _retire = retire;

    internal int Count => _entries.Count;

    internal void Register(nint resource, VkOwnedImage owned, VkState state) => Add(resource, new(owned, state, owned.Name));

    internal void Register(nint resource, VkOwnedBuffer owned, VkState state) => Add(resource, new(owned, state, owned.Name));

    private void Add(nint resource, Entry entry)
    {
        if (resource == 0 || !_entries.TryAdd(resource, entry))
            throw new InvalidOperationException($"Resource table already holds 0x{resource:x} ({entry.Name}).");
        if (entry.Owned is VkOwnedBuffer { Address: not 0 } buffer)
            lock (_byAddress)
                _byAddress.Insert(After(buffer.Address), buffer);
    }

    internal bool TryImage(nint resource, out VkOwnedImage image, out VkState state)
    {
        bool found = _entries.TryGetValue(resource, out var entry) && entry.Owned is VkOwnedImage;
        image = found ? (VkOwnedImage)entry.Owned : null;
        state = found ? entry.State : VkState.Undefined;
        return found;
    }

    internal bool TryBuffer(nint resource, out VkOwnedBuffer buffer, out VkState state)
    {
        bool found = _entries.TryGetValue(resource, out var entry) && entry.Owned is VkOwnedBuffer;
        buffer = found ? (VkOwnedBuffer)entry.Owned : null;
        state = found ? entry.State : VkState.Undefined;
        return found;
    }

    /// <summary>The buffer that holds a GPU virtual address, and the offset in it.</summary>
    internal bool TryBufferAt(ulong address, out VkOwnedBuffer buffer, out ulong offset)
    {
        lock (_byAddress)
            for (int i = After(address) - 1; i >= 0; i--)
                if (address - _byAddress[i].Address < _byAddress[i].Size)
                {
                    buffer = _byAddress[i];
                    offset = address - buffer.Address;
                    return true;
                }
        (buffer, offset) = (null, 0);
        return false;
    }

    /// <summary>Index of the first buffer that starts beyond the address.</summary>
    private int After(ulong address)
    {
        int low = 0, high = _byAddress.Count;
        while (low < high)
        {
            int middle = (low + high) / 2;
            if (_byAddress[middle].Address <= address)
                low = middle + 1;
            else
                high = middle;
        }
        return low;
    }

    private void Forget(Entry entry)
    {
        if (entry.Owned is VkOwnedBuffer { Address: not 0 } buffer)
            lock (_byAddress)
                _byAddress.Remove(buffer);
    }

    internal void SetState(nint resource, VkState state)
    {
        while (_entries.TryGetValue(resource, out var entry) && !_entries.TryUpdate(resource, entry with { State = state }, entry))
        {
        }
    }

    /// <summary>Drops the entry and destroys its resource after the retire delay.</summary>
    internal bool Retire(nint resource)
    {
        if (!_entries.TryRemove(resource, out var entry))
            return false;
        Forget(entry);
        _retire(entry.Owned);
        return true;
    }

    /// <summary>Drops the entry for an owner that destroys the resource itself.</summary>
    internal bool Remove(nint resource)
    {
        if (!_entries.TryRemove(resource, out var entry))
            return false;
        Forget(entry);
        return true;
    }
}
