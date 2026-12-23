using System;
using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using Vortice.Direct3D12;
using Vortice.DXGI;
using Vortice.Vulkan;

namespace SE2VK;

/// <summary>State of a stand-in ID3D12Heap: one whole VkDeviceMemory that placed resources share.</summary>
internal sealed class VkHeapState(VkContext context, HeapType type, VkAllocation memory) : IDisposable
{
    internal readonly HeapType Type = type;
    internal readonly VkAllocation Memory = memory;
    public void Dispose() => context.Memory.Free(Memory);
}

/// <summary>Resources, heaps and their sizes without a D3D12 device.</summary>
internal static unsafe partial class VkStandalone
{
    private const int Failed = unchecked((int)0x80004005), InvalidArgument = unchecked((int)0x80070057);
    private const ulong Tile = 65536, SmallTile = 4096;
    private const VkBufferUsageFlags BufferUsage = VkBufferUsageFlags.TransferSrc | VkBufferUsageFlags.TransferDst |
        VkBufferUsageFlags.UniformTexelBuffer | VkBufferUsageFlags.StorageTexelBuffer | VkBufferUsageFlags.UniformBuffer |
        VkBufferUsageFlags.StorageBuffer | VkBufferUsageFlags.IndexBuffer | VkBufferUsageFlags.VertexBuffer |
        VkBufferUsageFlags.IndirectBuffer | VkBufferUsageFlags.ShaderDeviceAddress;
    private const VkBufferUsageFlags RayBufferUsage = VkBufferUsageFlags.AccelerationStructureStorageKHR |
        VkBufferUsageFlags.AccelerationStructureBuildInputReadOnlyKHR | VkBufferUsageFlags.ShaderBindingTableKHR;

    private static VkStandIn _heaps;
    private static readonly ConcurrentDictionary<nint, (VkState State, bool Zero)> InitialWork = [];
    private static readonly ConcurrentQueue<(nint Resource, VkBuffer Data, VkBufferImageCopy Region)> Writes = [];
    // Set after every add. An empty ConcurrentDictionary takes all its locks in IsEmpty, at every submit.
    private static int _initialWorkAdded;

    static partial void ResourceSlots(VkStandIn device)
    {
        _heaps = new VkStandIn("ID3D12Heap", Log);
        device["CreateHeap"] = (nint)(delegate* unmanaged<nint, HeapDescription*, Guid*, nint*, int>)&CreateHeap;
        device["CreateCommittedResource"] = (nint)(delegate* unmanaged<nint, HeapProperties*, HeapFlags, ResourceDescription*,
            ResourceStates, void*, Guid*, nint*, int>)&CreateCommittedResource;
        device["CreatePlacedResource"] = (nint)(delegate* unmanaged<nint, nint, ulong, ResourceDescription*, ResourceStates, void*,
            Guid*, nint*, int>)&CreatePlacedResource;
        device["GetResourceAllocationInfo"] = (nint)(delegate* unmanaged<nint, ResourceAllocationInfo*, uint, uint,
            ResourceDescription*, ResourceAllocationInfo*>)&GetResourceAllocationInfo;
        device["GetCopyableFootprints"] = (nint)(delegate* unmanaged<nint, ResourceDescription*, uint, uint, ulong,
            PlacedSubresourceFootPrint*, uint*, ulong*, ulong*, void>)&GetCopyableFootprints;
    }

    /// <summary>Fills one mip of a common-state 2D texture before the next submit, for WriteToSubresource.</summary>
    internal static bool WriteTexture(nint resource, Format format, uint subresource, void* data, uint rowPitch)
    {
        try
        {
            if (!VkResourceTable.Shared.TryImage(resource, out var image, out _) || image.Info.extent.depth != 1)
                throw new NotSupportedException("not a 2D texture");
            uint block = format.IsCompressed() ? 4u : 1u, bytes = (uint)format.GetBitsPerPixel() * block * block / 8;
            var range = Range(image, subresource);
            uint width = Math.Max(1, image.Info.extent.width >> (int)range.baseMipLevel), height = Math.Max(1, image.Info.extent.height >> (int)range.baseMipLevel);
            ulong size = (ulong)rowPitch * ((height + block - 1) / block - 1) + (width + block - 1) / block * bytes;
            var staging = image.AddStaging(size);
            Buffer.MemoryCopy(data, staging.Mapped, size, size);
            Writes.Enqueue((resource, staging.Buffer, new VkBufferImageCopy
            {
                bufferRowLength = rowPitch / bytes * block, imageExtent = new(width, height, 1),
                imageSubresource = new(range.aspectMask, range.baseMipLevel, range.baseArrayLayer, 1),
            }));
            System.Threading.Volatile.Write(ref _initialWorkAdded, 1);
            return true;
        }
        catch (Exception e)
        {
            Fail("texture write", e);
            return false;
        }
    }

    private static void AddInitialWork(nint resource, VkState state, bool zero)
    {
        InitialWork[resource] = (state, zero);
        System.Threading.Volatile.Write(ref _initialWorkAdded, 1);
    }

    /// <summary>
    /// Records what D3D12 promises about new resources: images in their initial state and zeroed buffers. The queue
    /// calls it before each submit, and every later submit on any queue has to wait for that work. False when there was none.
    /// </summary>
    internal static bool RecordInitialWork(VkContext context, VkCommandBuffer commands)
    {
        if (System.Threading.Interlocked.Exchange(ref _initialWorkAdded, 0) == 0)
            return false;
        var barriers = new VkBarrierBatch(context.DeviceApi);
        var all = new VkState(VkPipelineStageFlags2.AllCommands, VkAccessFlags2.MemoryRead | VkAccessFlags2.MemoryWrite, VkImageLayout.Undefined);
        // Counted first: a later write may be for an image that Keys does not have yet, and waits for the next submit.
        int writes = Writes.Count;
        foreach (nint resource in InitialWork.Keys)
        {
            if (!InitialWork.TryRemove(resource, out var work))
                continue;
            // A resource released before its first submit has left the table.
            if (VkResourceTable.Shared.TryImage(resource, out var image, out _))
                barriers.Image(image.Image, VkState.Undefined, all with { Layout = work.State.Layout }, image.All);
            else if (work.Zero && VkResourceTable.Shared.TryBuffer(resource, out var buffer, out _))
                context.DeviceApi.vkCmdFillBuffer(commands, buffer.Buffer, 0, Vulkan.VK_WHOLE_SIZE, 0);
        }
        barriers.Flush(commands);
        while (writes-- > 0 && Writes.TryDequeue(out var write))
            if (VkResourceTable.Shared.TryImage(write.Resource, out var image, out _))
                context.DeviceApi.vkCmdCopyBufferToImage(commands, write.Data, image.Image, VkImageLayout.General, 1, &write.Region);
        barriers.Memory(new VkState(VkPipelineStageFlags2.Clear | VkPipelineStageFlags2.Copy, VkAccessFlags2.TransferWrite, VkImageLayout.Undefined), all);
        barriers.Flush(commands);
        return true;
    }

    private static VkMemoryUse Use(in HeapProperties heap) => heap.Type switch
    {
        HeapType.Default => VkMemoryUse.Device,
        HeapType.Readback => VkMemoryUse.Readback,
        HeapType.Custom when heap.CPUPageProperty == CpuPageProperty.WriteBack => VkMemoryUse.Readback,
        HeapType.Custom when heap.CPUPageProperty != CpuPageProperty.WriteCombine => VkMemoryUse.Device,
        _ => VkMemoryUse.Upload,
    };

    [UnmanagedCallersOnly]
    private static int CreateHeap(nint self, HeapDescription* description, Guid* iid, nint* result)
    {
        *result = 0;
        try
        {
            var context = VkStandIn.State<VkContext>(self);
            var requirements = new VkMemoryRequirements { size = description->SizeInBytes, alignment = Tile, memoryTypeBits = uint.MaxValue };
            var memory = context.Memory.Allocate(requirements, Use(description->Properties), linear: true, dedicated: true);
            *result = _heaps.Create(new VkHeapState(context, description->Properties.Type, memory));
            return 0;
        }
        catch (Exception e)
        {
            return Fail("heap", e);
        }
    }

    [UnmanagedCallersOnly]
    private static int CreateCommittedResource(nint self, HeapProperties* heap, HeapFlags flags, ResourceDescription* description,
        ResourceStates state, void* clear, Guid* iid, nint* result)
    {
        *result = 0;
        try
        {
            *result = CreateResource(VkStandIn.State<VkContext>(self), *description, heap->Type, Use(*heap), state, null,
                (flags & HeapFlags.CreateNotZeroed) == 0);
            return 0;
        }
        catch (Exception e)
        {
            return Fail("committed resource", e);
        }
    }

    [UnmanagedCallersOnly]
    private static int CreatePlacedResource(nint self, nint heap, ulong offset, ResourceDescription* description,
        ResourceStates state, void* clear, Guid* iid, nint* result)
    {
        *result = 0;
        try
        {
            var from = VkStandIn.State<VkHeapState>(heap);
            var memory = from.Memory;
            if (offset > memory.Size)
                return InvalidArgument;
            var range = new VkAllocation
            {
                Memory = memory.Memory, Offset = memory.Offset + offset, Size = memory.Size - offset, MemoryType = memory.MemoryType,
                Mapped = memory.Mapped == null ? null : memory.Mapped + offset, Block = memory.Block,
            };
            // Placed resources may alias, so D3D12 leaves their contents undefined.
            *result = CreateResource(VkStandIn.State<VkContext>(self), *description, from.Type, VkMemoryUse.Device, state, range, false);
            return 0;
        }
        catch (Exception e)
        {
            return Fail("placed resource", e);
        }
    }

    private static int Fail(string what, Exception error)
    {
        Log($"Could not create a {what}: {error.Message}");
        return error.Message.StartsWith("Out of Vulkan memory") ? unchecked((int)0x8007000E) : Failed;
    }

    private static nint CreateResource(VkContext context, ResourceDescription description, HeapType heap, VkMemoryUse use,
        ResourceStates state, VkAllocation placed, bool zero)
    {
        ID3D12Resource resource;
        if (description.Dimension == ResourceDimension.Buffer)
        {
            var usage = BufferUsage | (context.HasExtension("VK_KHR_ray_tracing_pipeline") ? RayBufferUsage : 0);
            var buffer = new VkOwnedBuffer(context.DeviceApi, context.Device, context.Memory, context.Families, "D3D12 buffer",
                description.Width, usage, use, placed);
            resource = VkResourceHandle.Create(description, heap, buffer.Address, (nint)buffer.Mapped);
            VkResourceTable.Shared.Register(resource.NativePointer, buffer, VkState.From(state));
            if (zero && buffer.Mapped != null)
                NativeMemory.Clear(buffer.Mapped, (nuint)description.Width);
            else if (zero)
                AddInitialWork(resource.NativePointer, default, true);
            return resource.NativePointer;
        }

        // shortcut: new textures are not zeroed, because Render12 uploads, clears or renders them first.
        if (description.MipLevels == 0)
            description.MipLevels = (ushort)(1 + System.Numerics.BitOperations.Log2((uint)Math.Max(Math.Max(description.Width, description.Height),
                description.Dimension == ResourceDimension.Texture3D ? description.DepthOrArraySize : 1u)));
        var info = Describe(description);
        var image = new VkOwnedImage(context.DeviceApi, context.Device, context.Memory, context.Families, "D3D12 texture", info, placed);
        resource = VkResourceHandle.Create(description, heap);
        var initial = StateOf(state, (image.Aspect & VkImageAspectFlags.Depth) != 0);
        VkResourceTable.Shared.Register(resource.NativePointer, image, initial);
        AddInitialWork(resource.NativePointer, initial, false);
        return resource.NativePointer;
    }

    private static VkImageCreateInfo Describe(in ResourceDescription description)
    {
        var format = VkFormats.ForImage(description.Format, description.Flags);
        if (format == VkFormat.Undefined || description.Layout == TextureLayout.RowMajor)
            throw new NotSupportedException($"{description.Format} {description.Layout} texture");
        bool volume = description.Dimension == ResourceDimension.Texture3D;
        bool depth = (VkOwnedImage.AspectOf(format) & VkImageAspectFlags.Depth) != 0;
        uint layers = volume ? 1u : description.DepthOrArraySize;
        var usage = VkImageUsageFlags.TransferSrc | VkImageUsageFlags.TransferDst;
        if ((description.Flags & ResourceFlags.DenyShaderResource) == 0)
            usage |= VkImageUsageFlags.Sampled;
        if ((description.Flags & ResourceFlags.AllowUnorderedAccess) != 0)
            usage |= VkImageUsageFlags.Storage;
        if ((description.Flags & ResourceFlags.AllowRenderTarget) != 0)
            usage |= VkImageUsageFlags.ColorAttachment;
        if ((description.Flags & ResourceFlags.AllowDepthStencil) != 0)
            usage |= VkImageUsageFlags.DepthStencilAttachment;
        // Views may use another format of the family, and only that one may support storage (sRGB does not).
        var flags = depth ? 0 : VkImageCreateFlags.MutableFormat | VkImageCreateFlags.ExtendedUsage;
        if (volume && (usage & VkImageUsageFlags.ColorAttachment) != 0)
            flags |= VkImageCreateFlags.Array2DCompatible;
        if (description.Dimension == ResourceDimension.Texture2D && layers >= 6 && description.Width == description.Height &&
            description.SampleDescription.Count <= 1)
            flags |= VkImageCreateFlags.CubeCompatible;
        var info = VkOwnedImage.Describe(format, (uint)description.Width, description.Height, usage, description.MipLevels, layers,
            volume ? description.DepthOrArraySize : 1u, flags, (VkSampleCountFlags)Math.Max(1u, description.SampleDescription.Count));
        info.imageType = description.Dimension switch
        {
            ResourceDimension.Texture1D => VkImageType.Image1D,
            ResourceDimension.Texture3D => VkImageType.Image3D,
            _ => VkImageType.Image2D,
        };
        return info;
    }

    [UnmanagedCallersOnly]
    private static ResourceAllocationInfo* GetResourceAllocationInfo(nint self, ResourceAllocationInfo* result, uint nodes, uint count,
        ResourceDescription* descriptions)
    {
        ulong size = 0, alignment = SmallTile;
        try
        {
            var context = VkStandIn.State<VkContext>(self);
            for (uint i = 0; i < count; i++)
            {
                ulong length = descriptions[i].Width, step = Tile;
                if (descriptions[i].Dimension != ResourceDimension.Buffer)
                {
                    var info = Describe(descriptions[i]);
                    var families = context.Families;
                    fixed (uint* indices = families)
                    {
                        if (families.Length > 1)
                        {
                            info.sharingMode = VkSharingMode.Concurrent;
                            info.queueFamilyIndexCount = (uint)families.Length;
                            info.pQueueFamilyIndices = indices;
                        }
                        var query = new VkDeviceImageMemoryRequirements { pCreateInfo = &info };
                        var requirements = new VkMemoryRequirements2();
                        context.DeviceApi.vkGetDeviceImageMemoryRequirements(context.Device, &query, &requirements);
                        length = requirements.memoryRequirements.size;
                        // Render12 asks for 4 KiB placement of small textures and checks whether it got it.
                        step = descriptions[i].Alignment == SmallTile && length <= Tile &&
                            requirements.memoryRequirements.alignment <= SmallTile ? SmallTile
                            : Math.Max(Tile, requirements.memoryRequirements.alignment);
                    }
                }
                alignment = Math.Max(alignment, step);
                size = Align(Align(size, step) + length, step);
            }
        }
        catch (Exception e)
        {
            Fail("size for a texture", e);
            size = ulong.MaxValue; // D3D12's answer for an invalid description
        }
        *result = new ResourceAllocationInfo { SizeInBytes = size, Alignment = alignment };
        return result;
    }

    private static ulong Align(ulong value, ulong alignment) => (value + alignment - 1) / alignment * alignment;

    [UnmanagedCallersOnly]
    private static void GetCopyableFootprints(nint self, ResourceDescription* description, uint first, uint count, ulong start,
        PlacedSubresourceFootPrint* layouts, uint* rowCounts, ulong* rowSizes, ulong* total)
    {
        var format = description->Format;
        bool buffer = description->Dimension == ResourceDimension.Buffer, volume = description->Dimension == ResourceDimension.Texture3D;
        uint mips = Math.Max(1u, description->MipLevels), layers = volume ? 1u : Math.Max(1u, description->DepthOrArraySize);
        uint block = format.IsCompressed() ? 4u : 1u;
        ulong end = start, offset = start;
        for (uint i = 0; i < count; i++)
        {
            uint subresource = first + i, mip = subresource % mips, plane = subresource / (mips * layers);
            var planeFormat = !VkFormats.HasStencil(format) ? format : plane == 0 ? Format.R32_Typeless : Format.R8_Typeless;
            uint bytes = buffer ? 1u : (uint)planeFormat.GetBitsPerPixel() * block * block / 8;
            uint width = (uint)Math.Max(1, description->Width >> (int)mip), height = Math.Max(1u, description->Height >> (int)mip);
            uint depth = volume ? Math.Max(1u, (uint)description->DepthOrArraySize >> (int)mip) : 1;
            uint columns = (width + block - 1) / block, rows = (height + block - 1) / block;
            ulong rowSize = (ulong)columns * bytes, pitch = Align(rowSize, 256);
            offset = Align(end, 512);
            if (layouts != null)
                layouts[i] = new PlacedSubresourceFootPrint
                {
                    Offset = offset,
                    Footprint = new SubresourceFootPrint(planeFormat, columns * block, rows * block, depth, (uint)pitch),
                };
            if (rowCounts != null)
                rowCounts[i] = rows;
            if (rowSizes != null)
                rowSizes[i] = rowSize;
            end = offset + pitch * (rows * (ulong)depth - 1) + rowSize;
        }
        if (total != null)
            *total = end - start;
    }
}
