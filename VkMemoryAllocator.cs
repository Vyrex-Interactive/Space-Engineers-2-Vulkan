using System;
using System.Collections.Generic;
using Vortice.Vulkan;

namespace SE2VK;

/// <summary>First-fit range allocator with coalescing; the bookkeeping half of <see cref="VkMemoryAllocator"/>.</summary>
internal sealed class RangeAllocator(ulong size)
{
    // Free ranges keyed by offset. Blocks hold few hundred live ranges, so a sorted list is enough.
    private readonly SortedList<ulong, ulong> _free = new() { { 0, size } };

    public ulong Size => size;
    public ulong Used { get; private set; }
    public bool Empty => Used == 0;

    public bool TryAllocate(ulong length, ulong alignment, out ulong offset)
    {
        offset = 0;
        if (length == 0 || length > size - Used)
            return false;
        alignment = Math.Max(1, alignment);
        for (int i = 0; i < _free.Count; i++)
        {
            ulong start = _free.Keys[i], free = _free.Values[i];
            ulong aligned = (start + alignment - 1) / alignment * alignment;
            ulong padding = aligned - start;
            if (padding > free || free - padding < length)
                continue;
            _free.RemoveAt(i);
            if (padding != 0)
                _free.Add(start, padding);
            ulong tail = free - padding - length;
            if (tail != 0)
                _free.Add(aligned + length, tail);
            Used += length;
            offset = aligned;
            return true;
        }
        return false;
    }

    public void Free(ulong offset, ulong length)
    {
        int next = 0;
        while (next < _free.Count && _free.Keys[next] < offset)
            next++;
        if (next < _free.Count && offset + length > _free.Keys[next] ||
            next > 0 && _free.Keys[next - 1] + _free.Values[next - 1] > offset)
            throw new InvalidOperationException($"Range {offset}+{length} overlaps a free range (double free).");
        ulong start = offset, end = offset + length;
        if (next < _free.Count && _free.Keys[next] == end)
        {
            end += _free.Values[next];
            _free.RemoveAt(next);
        }
        if (next > 0 && _free.Keys[next - 1] + _free.Values[next - 1] == start)
        {
            start = _free.Keys[next - 1];
            _free.RemoveAt(next - 1);
        }
        _free.Add(start, end - start);
        Used -= length;
    }
}

/// <summary>One suballocation. <see cref="Mapped"/> is non-null for host-visible memory (persistently mapped).</summary>
internal sealed unsafe class VkAllocation
{
    public VkDeviceMemory Memory { get; internal init; }
    public ulong Offset { get; internal init; }
    public ulong Size { get; internal init; }
    public uint MemoryType { get; internal init; }
    public byte* Mapped { get; internal init; }
    internal VkMemoryAllocator.Block Block { get; init; }
    internal bool Freed;

    /// <summary>For a range of a heap: Size is what is left from Offset to the heap's end.</summary>
    internal void CheckFits(in VkMemoryRequirements requirements, string name)
    {
        if ((requirements.memoryTypeBits & (1u << (int)MemoryType)) == 0 || requirements.size > Size || Offset % requirements.alignment != 0)
            throw new InvalidOperationException($"{name} needs {requirements.size} bytes aligned to {requirements.alignment} in types " +
                $"0x{requirements.memoryTypeBits:X}; the heap has {Size} at {Offset} in type {MemoryType}.");
    }
}

internal enum VkMemoryUse
{
    /// <summary>GPU only.</summary>
    Device,
    /// <summary>CPU writes, GPU reads; prefers device-local host-visible memory (resizable BAR).</summary>
    Upload,
    /// <summary>GPU writes, CPU reads; prefers cached memory.</summary>
    Readback,
}

/// <summary>
/// Suballocates Vulkan device memory in large blocks per memory type. Linear resources (buffers) and optimal
/// images live in separate blocks, so <c>bufferImageGranularity</c> never applies. Thread-safe.
/// </summary>
internal sealed unsafe class VkMemoryAllocator : IDisposable
{
    private const ulong DeviceBlock = 256ul << 20, HostBlock = 64ul << 20, BarBlock = 16ul << 20;

    internal sealed class Block(VkDeviceMemory memory, ulong size, uint type, bool linear, byte* mapped)
    {
        public readonly VkDeviceMemory Memory = memory;
        public readonly RangeAllocator Ranges = new(size);
        public readonly uint Type = type;
        public readonly bool Linear = linear;
        public readonly byte* Mapped = mapped;
        public bool Dedicated;
    }

    private readonly VkDeviceApi _api;
    private readonly VkDevice _device;
    private readonly VkPhysicalDeviceMemoryProperties _properties;
    private readonly bool _deviceAddress;
    private readonly List<Block> _blocks = new();
    private readonly object _gate = new();
    private ulong _dedicatedBytes;

    public VkMemoryAllocator(VkDeviceApi api, VkDevice device, VkInstanceApi instance, VkPhysicalDevice physical,
        bool deviceAddress)
    {
        _api = api;
        _device = device;
        _deviceAddress = deviceAddress;
        VkPhysicalDeviceMemoryProperties properties;
        instance.vkGetPhysicalDeviceMemoryProperties(physical, &properties);
        _properties = properties;
    }

    public VkAllocation Allocate(VkMemoryRequirements requirements, VkMemoryUse use, bool linear, bool dedicated = false,
        VkImage dedicatedImage = default)
    {
        var types = Candidates(requirements.memoryTypeBits, use);
        lock (_gate)
        {
            // Try the preferred types first; a full heap (often the 256 MiB BAR window) falls through to the next.
            foreach (uint type in types)
            {
                ulong blockSize = BlockSize(type);
                bool alone = dedicated || dedicatedImage.Handle != 0 || requirements.size > blockSize / 2;
                if (!alone)
                    foreach (var block in _blocks)
                        if (!block.Dedicated && block.Type == type && block.Linear == linear &&
                            block.Ranges.TryAllocate(requirements.size, requirements.alignment, out ulong offset))
                            return Result(block, offset, requirements.size);
                var created = CreateBlock(type, alone ? requirements.size : blockSize, linear, dedicatedImage);
                if (created == null)
                    continue;
                created.Dedicated = alone;
                if (!created.Ranges.TryAllocate(requirements.size, requirements.alignment, out ulong first))
                    throw new InvalidOperationException("A new Vulkan memory block could not hold its first allocation.");
                _blocks.Add(created);
                if (alone)
                    _dedicatedBytes += requirements.size;
                return Result(created, first, requirements.size);
            }
        }
        throw new InvalidOperationException($"Out of Vulkan memory for {requirements.size >> 10} KiB ({use}) in types [{string.Join(", ", types)}].");
    }

    public void Free(VkAllocation allocation)
    {
        if (allocation == null)
            return;
        lock (_gate)
        {
            if (allocation.Freed)
                throw new InvalidOperationException("Vulkan allocation freed twice.");
            allocation.Freed = true;
            var block = allocation.Block;
            block.Ranges.Free(allocation.Offset, allocation.Size);
            // Keep one empty shared block per type so per-frame churn does not hit vkAllocateMemory.
            if (!block.Ranges.Empty || !block.Dedicated && !HasOtherEmpty(block))
                return;
            if (block.Dedicated)
                _dedicatedBytes -= allocation.Size;
            _blocks.Remove(block);
            _api.vkFreeMemory(_device, block.Memory, null);
        }
    }

    public VkAllocation AllocateFor(VkBuffer buffer, VkMemoryUse use)
    {
        _api.vkGetBufferMemoryRequirements(_device, buffer, out var requirements);
        var allocation = Allocate(requirements, use, linear: true);
        var status = _api.vkBindBufferMemory(_device, buffer, allocation.Memory, allocation.Offset);
        if (status != VkResult.Success)
        {
            Free(allocation);
            throw new InvalidOperationException($"vkBindBufferMemory failed: {status}.");
        }
        return allocation;
    }

    public VkAllocation AllocateFor(VkImage image, VkMemoryUse use, bool linearTiling = false)
    {
        var query = new VkImageMemoryRequirementsInfo2 { image = image };
        var dedicated = new VkMemoryDedicatedRequirements();
        var requirements = new VkMemoryRequirements2 { pNext = &dedicated };
        _api.vkGetImageMemoryRequirements2(_device, &query, &requirements);
        // Render targets the driver wants alone (often full-screen color/depth) get their own VkDeviceMemory.
        bool alone = dedicated.requiresDedicatedAllocation || dedicated.prefersDedicatedAllocation;
        var allocation = Allocate(requirements.memoryRequirements, use, linearTiling, dedicatedImage: alone ? image : default);
        var status = _api.vkBindImageMemory(_device, image, allocation.Memory, allocation.Offset);
        if (status != VkResult.Success)
        {
            Free(allocation);
            throw new InvalidOperationException($"vkBindImageMemory failed: {status}.");
        }
        return allocation;
    }

    public (int Blocks, ulong Reserved, ulong Used, ulong Dedicated) Statistics()
    {
        lock (_gate)
        {
            ulong reserved = 0, used = 0;
            foreach (var block in _blocks)
            {
                reserved += block.Ranges.Size;
                used += block.Ranges.Used;
            }
            return (_blocks.Count, reserved, used, _dedicatedBytes);
        }
    }

    private bool HasOtherEmpty(Block block)
    {
        foreach (var other in _blocks)
            if (other != block && !other.Dedicated && other.Type == block.Type && other.Linear == block.Linear &&
                other.Ranges.Empty)
                return true;
        return false;
    }

    private static VkAllocation Result(Block block, ulong offset, ulong size) => new()
    {
        Memory = block.Memory, Offset = offset, Size = size, MemoryType = block.Type, Block = block,
        Mapped = block.Mapped == null ? null : block.Mapped + offset,
    };

    private Block CreateBlock(uint type, ulong size, bool linear, VkImage dedicatedImage = default)
    {
        var flags = new VkMemoryAllocateFlagsInfo { flags = VkMemoryAllocateFlags.DeviceAddress };
        var dedicatedInfo = new VkMemoryDedicatedAllocateInfo { image = dedicatedImage };
        // Device-address flags only matter for buffers; a dedicated image block has no other tenant.
        var info = new VkMemoryAllocateInfo
        {
            pNext = dedicatedImage.Handle != 0 ? &dedicatedInfo : _deviceAddress ? &flags : null,
            allocationSize = size, memoryTypeIndex = type,
        };
        VkDeviceMemory memory;
        var status = _api.vkAllocateMemory(_device, &info, null, &memory);
        if (status is VkResult.ErrorOutOfDeviceMemory or VkResult.ErrorOutOfHostMemory)
            return null;
        if (status != VkResult.Success)
            throw new InvalidOperationException($"vkAllocateMemory of {size >> 20} MiB in type {type} failed: {status}.");
        void* mapped = null;
        if (Host(type) && (status = _api.vkMapMemory(_device, memory, 0, Vulkan.VK_WHOLE_SIZE, 0, &mapped)) != VkResult.Success)
        {
            _api.vkFreeMemory(_device, memory, null);
            throw new InvalidOperationException($"vkMapMemory failed: {status}.");
        }
        return new Block(memory, size, type, linear, (byte*)mapped);
    }

    private ulong BlockSize(uint type)
    {
        var flags = _properties.memoryTypes[(int)type].propertyFlags;
        // Device-local host-visible memory is a small BAR window without resizable BAR, so keep its blocks small.
        return (flags & VkMemoryPropertyFlags.HostVisible) == 0 ? DeviceBlock :
            (flags & VkMemoryPropertyFlags.DeviceLocal) != 0 ? BarBlock : HostBlock;
    }

    private bool Host(uint type) =>
        (_properties.memoryTypes[(int)type].propertyFlags & VkMemoryPropertyFlags.HostVisible) != 0;

    private List<uint> Candidates(uint allowed, VkMemoryUse use)
    {
        // Each list is tried in order: the first is the preferred set of flags, the last is the minimum.
        VkMemoryPropertyFlags[] wanted = use switch
        {
            VkMemoryUse.Device => new[] { VkMemoryPropertyFlags.DeviceLocal, VkMemoryPropertyFlags.None },
            VkMemoryUse.Upload => new[]
            {
                VkMemoryPropertyFlags.DeviceLocal | VkMemoryPropertyFlags.HostVisible | VkMemoryPropertyFlags.HostCoherent,
                VkMemoryPropertyFlags.HostVisible | VkMemoryPropertyFlags.HostCoherent,
            },
            _ => new[]
            {
                VkMemoryPropertyFlags.HostVisible | VkMemoryPropertyFlags.HostCoherent | VkMemoryPropertyFlags.HostCached,
                VkMemoryPropertyFlags.HostVisible | VkMemoryPropertyFlags.HostCoherent,
            },
        };
        var types = new List<uint>(4);
        foreach (var required in wanted)
            for (uint i = 0; i < _properties.memoryTypeCount; i++)
            {
                var flags = _properties.memoryTypes[(int)i].propertyFlags;
                // Skip AMD device-coherent and protected types; they are slower or need extra features.
                if ((allowed & (1u << (int)i)) != 0 && (flags & required) == required && !types.Contains(i) &&
                    (flags & (VkMemoryPropertyFlags.Protected | VkMemoryPropertyFlags.DeviceCoherentAMD)) == 0)
                    types.Add(i);
            }
        if (types.Count == 0)
            throw new InvalidOperationException($"No Vulkan memory type for {use} in mask 0x{allowed:X8}.");
        return types;
    }

    public void Dispose()
    {
        lock (_gate)
        {
            foreach (var block in _blocks)
                _api.vkFreeMemory(_device, block.Memory, null);
            _blocks.Clear();
        }
    }
}
