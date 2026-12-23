using System;
using Keen.VRage.Render12.Core;
using Keen.VRage.Render12.Resources.Utilities;
using Vortice.Vulkan;

namespace SE2VK;

/// <summary>
/// A Vulkan buffer with suballocated memory. Shared concurrently by the queue families it was created for.
/// Release with <see cref="Retire"/> (after the frames that may use it) or <see cref="GPUDispose"/> (now).
/// </summary>
internal sealed unsafe class VkOwnedBuffer : INonpooledGPUResource
{
    private readonly VkDeviceApi _api;
    private readonly VkDevice _device;
    private readonly VkMemoryAllocator _allocator;
    private VkAllocation _memory;
    private readonly VkAllocation _placed; // memory of a heap, freed with the heap

    public string Name { get; }
    public VkBuffer Buffer { get; private set; }
    public ulong Size { get; }
    public VkBufferUsageFlags Usage { get; }
    /// <summary>Persistently mapped pointer for upload and readback buffers, otherwise null.</summary>
    public byte* Mapped => _memory != null ? _memory.Mapped : _placed != null ? _placed.Mapped : null;
    /// <summary>Device address when created with <see cref="VkBufferUsageFlags.ShaderDeviceAddress"/>, otherwise 0.</summary>
    public ulong Address { get; }

    internal VkOwnedBuffer(VkDeviceApi api, VkDevice device, VkMemoryAllocator allocator, ReadOnlySpan<uint> families,
        string name, ulong size, VkBufferUsageFlags usage, VkMemoryUse use, VkAllocation placed = null)
    {
        _api = api;
        _device = device;
        _allocator = allocator;
        Name = name;
        Size = size;
        Usage = usage;
        try
        {
            fixed (uint* indices = families)
            {
                var info = new VkBufferCreateInfo
                {
                    size = size, usage = usage,
                    sharingMode = families.Length > 1 ? VkSharingMode.Concurrent : VkSharingMode.Exclusive,
                    queueFamilyIndexCount = families.Length > 1 ? (uint)families.Length : 0,
                    pQueueFamilyIndices = families.Length > 1 ? indices : null,
                };
                VkBuffer buffer;
                VkContextChecks.Check(api.vkCreateBuffer(device, &info, null, &buffer), $"create buffer {name}");
                Buffer = buffer;
            }
            if (placed == null)
                _memory = allocator.AllocateFor(Buffer, use);
            else
            {
                api.vkGetBufferMemoryRequirements(device, Buffer, out var requirements);
                placed.CheckFits(requirements, name);
                VkContextChecks.Check(api.vkBindBufferMemory(device, Buffer, placed.Memory, placed.Offset), $"place buffer {name}");
                _placed = placed;
            }
            if ((usage & VkBufferUsageFlags.ShaderDeviceAddress) != 0)
            {
                var address = new VkBufferDeviceAddressInfo { buffer = Buffer };
                Address = api.vkGetBufferDeviceAddress(device, &address);
            }
        }
        catch
        {
            GPUDispose();
            throw;
        }
    }

    public VkDescriptorBufferInfo Descriptor(ulong offset = 0, ulong range = Vulkan.VK_WHOLE_SIZE) =>
        new() { buffer = Buffer, offset = offset, range = range };

    /// <summary>Destroy after Render12's GPU retirement delay (4 frames).</summary>
    public void Retire() => CoreSystems.GPUResourcePool.DelayedDisposeNonpooled(this);

    public void GPUDispose()
    {
        if (Buffer.Handle != 0)
            _api.vkDestroyBuffer(_device, Buffer, null);
        Buffer = default;
        _allocator.Free(_memory);
        _memory = null;
    }
}

/// <summary>
/// A Vulkan image with suballocated memory, created in <see cref="VkImageLayout.Undefined"/>. Shared
/// concurrently by the queue families it was created for. Release like <see cref="VkOwnedBuffer"/>.
/// Views made with <see cref="CreateView"/> are destroyed with the image.
/// </summary>
internal sealed unsafe class VkOwnedImage : INonpooledGPUResource
{
    private readonly VkDeviceApi _api;
    private readonly VkDevice _device;
    private readonly VkMemoryAllocator _allocator;
    private readonly System.Collections.Generic.List<VkImageView> _views = new(2);
    private readonly System.Collections.Generic.Dictionary<ViewKey, VkImageView> _cached = [];

    /// <summary>Views that all images hold. It must not grow over resizes and world changes.</summary>
    internal static int LiveViews;
    private readonly System.Collections.Generic.List<VkOwnedBuffer> _staging = [];
    private VkAllocation _memory;

    public string Name { get; }
    public VkImage Image { get; private set; }
    public VkImageCreateInfo Info { get; }
    public VkImageAspectFlags Aspect { get; }
    public VkImageSubresourceRange All => new(Aspect, 0, Info.mipLevels, 0, Info.arrayLayers);

    /// <summary>A mapped buffer to fill the image from, on one queue. Destroyed with the image.</summary>
    internal VkOwnedBuffer AddStaging(ulong size)
    {
        var buffer = new VkOwnedBuffer(_api, _device, _allocator, [], Name + " data", size, VkBufferUsageFlags.TransferSrc, VkMemoryUse.Upload);
        lock (_views)
            _staging.Add(buffer);
        return buffer;
    }

    internal VkOwnedImage(VkDeviceApi api, VkDevice device, VkMemoryAllocator allocator, ReadOnlySpan<uint> families,
        string name, VkImageCreateInfo info, VkAllocation placed = null)
    {
        _api = api;
        _device = device;
        _allocator = allocator;
        Name = name;
        Aspect = AspectOf(info.format);
        try
        {
            fixed (uint* indices = families)
            {
                info.sharingMode = families.Length > 1 ? VkSharingMode.Concurrent : VkSharingMode.Exclusive;
                info.queueFamilyIndexCount = families.Length > 1 ? (uint)families.Length : 0;
                info.pQueueFamilyIndices = families.Length > 1 ? indices : null;
                info.initialLayout = VkImageLayout.Undefined;
                VkImage image;
                VkContextChecks.Check(api.vkCreateImage(device, &info, null, &image), $"create image {name}");
                Image = image;
                info.pQueueFamilyIndices = null;
                Info = info;
            }
            if (placed == null)
                _memory = allocator.AllocateFor(Image, VkMemoryUse.Device, info.tiling == VkImageTiling.Linear);
            else
            {
                api.vkGetImageMemoryRequirements(device, Image, out var requirements);
                placed.CheckFits(requirements, name);
                VkContextChecks.Check(api.vkBindImageMemory(device, Image, placed.Memory, placed.Offset), $"place image {name}");
            }
        }
        catch
        {
            GPUDispose();
            throw;
        }
    }

    /// <summary>2D-style image helper; for cubes pass <paramref name="layers"/> 6 and the cube flag.</summary>
    internal static VkImageCreateInfo Describe(VkFormat format, uint width, uint height, VkImageUsageFlags usage,
        uint mips = 1, uint layers = 1, uint depth = 1, VkImageCreateFlags flags = 0,
        VkSampleCountFlags samples = VkSampleCountFlags.Count1) => new()
    {
        flags = flags, imageType = depth > 1 ? VkImageType.Image3D : VkImageType.Image2D, format = format,
        extent = new VkExtent3D(width, height, depth), mipLevels = mips, arrayLayers = layers, samples = samples,
        tiling = VkImageTiling.Optimal, usage = usage,
    };

    public VkImageView CreateView(VkImageViewType type, VkFormat format = VkFormat.Undefined, uint mip = 0,
        uint mips = Vulkan.VK_REMAINING_MIP_LEVELS, uint layer = 0, uint layers = Vulkan.VK_REMAINING_ARRAY_LAYERS,
        VkImageAspectFlags aspect = 0, VkImageUsageFlags usage = 0)
    {
        var viewUsage = new VkImageViewUsageCreateInfo { usage = usage };
        var info = new VkImageViewCreateInfo
        {
            pNext = usage != 0 ? &viewUsage : null, image = Image, viewType = type,
            format = format == VkFormat.Undefined ? Info.format : format,
            subresourceRange = new VkImageSubresourceRange(aspect == 0 ? Aspect : aspect, mip, mips, layer, layers),
        };
        VkImageView view;
        VkContextChecks.Check(_api.vkCreateImageView(_device, &info, null, &view), $"create a view of {Name}");
        lock (_views)
            _views.Add(view);
        System.Threading.Interlocked.Increment(ref LiveViews);
        return view;
    }

    private readonly record struct ViewKey(VkImageViewType Type, VkFormat Format, VkImageUsageFlags Usage,
        VkComponentSwizzle R, VkComponentSwizzle G, VkComponentSwizzle B, VkComponentSwizzle A,
        VkImageAspectFlags Aspect, uint Mip, uint Mips, uint Layer, uint Layers);

    /// <summary>The view that <paramref name="create"/> describes, made once and destroyed with the image.</summary>
    internal VkImageView View(VkImageViewCreateInfo create, VkImageUsageFlags usage)
    {
        var (swizzle, range) = (create.components, create.subresourceRange);
        var key = new ViewKey(create.viewType, create.format, usage, swizzle.r, swizzle.g, swizzle.b, swizzle.a,
            range.aspectMask, range.baseMipLevel, range.levelCount, range.baseArrayLayer, range.layerCount);
        lock (_views)
        {
            if (_cached.TryGetValue(key, out var known))
                return known;
            var viewUsage = new VkImageViewUsageCreateInfo { usage = usage };
            create.pNext = &viewUsage;
            VkImageView view;
            VkContextChecks.Check(_api.vkCreateImageView(_device, &create, null, &view), $"create a view of {Name}");
            _views.Add(view);
            System.Threading.Interlocked.Increment(ref LiveViews);
            return _cached[key] = view;
        }
    }

    public void Retire() => CoreSystems.GPUResourcePool.DelayedDisposeNonpooled(this);

    public void GPUDispose()
    {
        lock (_views)
        {
            foreach (var view in _views)
                _api.vkDestroyImageView(_device, view, null);
            System.Threading.Interlocked.Add(ref LiveViews, -_views.Count);
            _views.Clear();
            _cached.Clear();
            foreach (var buffer in _staging)
                buffer.GPUDispose();
            _staging.Clear();
        }
        if (Image.Handle != 0)
            _api.vkDestroyImage(_device, Image, null);
        Image = default;
        _allocator.Free(_memory);
        _memory = null;
    }

    internal static VkImageAspectFlags AspectOf(VkFormat format) => format switch
    {
        VkFormat.D16Unorm or VkFormat.D32Sfloat or VkFormat.X8D24UnormPack32 => VkImageAspectFlags.Depth,
        VkFormat.D16UnormS8Uint or VkFormat.D24UnormS8Uint or VkFormat.D32SfloatS8Uint =>
            VkImageAspectFlags.Depth | VkImageAspectFlags.Stencil,
        VkFormat.S8Uint => VkImageAspectFlags.Stencil,
        _ => VkImageAspectFlags.Color,
    };
}

internal static class VkContextChecks
{
    internal static void Check(VkResult status, string operation)
    {
        if (status != VkResult.Success)
            throw new InvalidOperationException($"Could not {operation}: {status}.");
    }
}
