using System;
using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Vortice.Direct3D12;
using Vortice.DXGI;
using Vortice.Vulkan;

namespace SE2VK;

/// <summary>Clears and texture copies on stand-in command lists, for what the native passes hand back to D3D12.</summary>
internal static unsafe partial class VkStandalone
{
    private readonly record struct ViewKey(VkFormat Format, uint Mip, uint Layer, uint Layers);

    [StructLayout(LayoutKind.Explicit, Size = 48)]
    private struct CopyLocation
    {
        [FieldOffset(0)] public nint Resource;
        [FieldOffset(8)] public TextureCopyType Type;
        [FieldOffset(16)] public uint Subresource;
        [FieldOffset(16)] public ulong Offset;
        [FieldOffset(24)] public Format Format;
        [FieldOffset(28)] public uint Width;
        [FieldOffset(32)] public uint Height;
        [FieldOffset(36)] public uint Depth;
        [FieldOffset(40)] public uint RowPitch;
    }

    private struct Box
    {
        public uint Left, Top, Front, Right, Bottom, Back;
    }

    // Views live as long as their image, which destroys them.
    private static readonly ConditionalWeakTable<VkOwnedImage, ConcurrentDictionary<ViewKey, VkImageView>> ClearViews = [];

    static partial void TransferSlots(VkStandIn list)
    {
        list["ClearRenderTargetView"] = (nint)(delegate* unmanaged<nint, VkViewSlot*, float*, uint, int*, void>)&ClearRenderTarget;
        list["ClearDepthStencilView"] = (nint)(delegate* unmanaged<nint, VkViewSlot*, ClearFlags, float, byte, uint, int*, void>)&ClearDepthStencil;
        list["ClearUnorderedAccessViewUint"] = (nint)(delegate* unmanaged<nint, nint, VkViewSlot*, nint, uint*, uint, int*, void>)&ClearUnorderedUint;
        list["CopyTextureRegion"] = (nint)(delegate* unmanaged<nint, CopyLocation*, uint, uint, uint, CopyLocation*, Box*, void>)&CopyTextureRegion;
    }

    private static VkImageView ClearView(VkOwnedImage image, ViewKey key)
    {
        var views = ClearViews.GetOrCreateValue(image);
        lock (views)
            return views.TryGetValue(key, out var view) ? view : views[key] = image.CreateView(VkImageViewType.Image2DArray, key.Format,
                key.Mip, 1, key.Layer, key.Layers, image.Aspect, (image.Aspect & VkImageAspectFlags.Color) != 0
                    ? VkImageUsageFlags.ColorAttachment : VkImageUsageFlags.DepthStencilAttachment);
    }

    /// <summary>Clears by starting and ending a render pass. Rectangles are left, top, right, bottom; none means all of it.</summary>
    private static void Clear(VkListState list, VkOwnedImage image, ViewKey key, VkRenderingAttachmentInfo* color,
        VkRenderingAttachmentInfo* depth, VkRenderingAttachmentInfo* stencil, uint count, int* rects)
    {
        uint width = Math.Max(1, image.Info.extent.width >> (int)key.Mip), height = Math.Max(1, image.Info.extent.height >> (int)key.Mip);
        for (uint i = 0; i < Math.Max(1, count); i++)
        {
            var area = count == 0 ? new VkRect2D(0, 0, width, height) : new VkRect2D(rects[4 * i], rects[4 * i + 1],
                (uint)(rects[4 * i + 2] - rects[4 * i]), (uint)(rects[4 * i + 3] - rects[4 * i + 1]));
            var info = new VkRenderingInfo
            {
                renderArea = area, layerCount = key.Layers, colorAttachmentCount = color != null ? 1u : 0, pColorAttachments = color,
                pDepthAttachment = depth, pStencilAttachment = stencil,
            };
            list.Context.DeviceApi.vkCmdBeginRendering(list.Commands, &info);
            list.Context.DeviceApi.vkCmdEndRendering(list.Commands);
        }
    }

    [UnmanagedCallersOnly]
    private static void ClearRenderTarget(nint self, VkViewSlot* slot, float* color, uint count, int* rects)
    {
        try
        {
            if (!VkResourceTable.Shared.TryImage(slot->Resource, out var image, out _))
                return;
            var view = slot->Description<RenderTargetViewDescription>();
            bool volume = image.Info.imageType == VkImageType.Image3D;
            var key = !slot->Described ? new ViewKey(image.Info.format, 0, 0, volume ? image.Info.extent.depth : image.Info.arrayLayers) : view.ViewDimension switch
            {
                RenderTargetViewDimension.Texture2DArray => new ViewKey(default, view.Texture2DArray.MipSlice, view.Texture2DArray.FirstArraySlice, view.Texture2DArray.ArraySize),
                RenderTargetViewDimension.Texture3D => new ViewKey(default, view.Texture3D.MipSlice, view.Texture3D.FirstWSlice, view.Texture3D.WSize),
                RenderTargetViewDimension.Texture2D => new ViewKey(default, view.Texture2D.MipSlice, 0, 1),
                _ => throw new NotSupportedException($"{view.ViewDimension} render target"),
            };
            uint available = volume ? Math.Max(1, image.Info.extent.depth >> (int)key.Mip) : image.Info.arrayLayers;
            key = key with { Format = VkFormats.ForView(view.Format, image.Info.format), Layers = Math.Min(key.Layers, available - key.Layer) };
            var attachment = new VkRenderingAttachmentInfo
            {
                imageView = ClearView(image, key), imageLayout = VkImageLayout.ColorAttachmentOptimal,
                loadOp = VkAttachmentLoadOp.Clear, storeOp = VkAttachmentStoreOp.Store,
            };
            // Integer targets take the numbers, not the bits.
            var name = key.Format.ToString();
            attachment.clearValue.color = name.EndsWith("Uint") ? new VkClearColorValue((uint)color[0], (uint)color[1], (uint)color[2], (uint)color[3])
                : name.EndsWith("Sint") ? new VkClearColorValue((int)color[0], (int)color[1], (int)color[2], (int)color[3])
                : new VkClearColorValue(color[0], color[1], color[2], color[3]);
            Clear(VkStandIn.State<VkListState>(self), image, key, &attachment, null, null, count, rects);
        }
        catch (Exception e)
        {
            Fail("clear of a render target", e);
        }
    }

    [UnmanagedCallersOnly]
    private static void ClearDepthStencil(nint self, VkViewSlot* slot, ClearFlags flags, float depth, byte stencil, uint count, int* rects)
    {
        try
        {
            if (!VkResourceTable.Shared.TryImage(slot->Resource, out var image, out _))
                return;
            var view = slot->Description<DepthStencilViewDescription>();
            var key = !slot->Described ? new ViewKey(default, 0, 0, image.Info.arrayLayers) : view.ViewDimension switch
            {
                DepthStencilViewDimension.Texture2DArray => new ViewKey(default, view.Texture2DArray.MipSlice, view.Texture2DArray.FirstArraySlice, view.Texture2DArray.ArraySize),
                DepthStencilViewDimension.Texture2D => new ViewKey(default, view.Texture2D.MipSlice, 0, 1),
                _ => throw new NotSupportedException($"{view.ViewDimension} depth target"),
            };
            key = key with { Format = image.Info.format, Layers = Math.Min(key.Layers, image.Info.arrayLayers - key.Layer) };
            var attachment = new VkRenderingAttachmentInfo
            {
                imageView = ClearView(image, key), imageLayout = VkImageLayout.DepthStencilAttachmentOptimal,
                loadOp = VkAttachmentLoadOp.Clear, storeOp = VkAttachmentStoreOp.Store,
            };
            attachment.clearValue.depthStencil = new VkClearDepthStencilValue(depth, stencil);
            bool clearsDepth = (flags & ClearFlags.Depth) != 0 && (image.Aspect & VkImageAspectFlags.Depth) != 0;
            bool clearsStencil = (flags & ClearFlags.Stencil) != 0 && (image.Aspect & VkImageAspectFlags.Stencil) != 0;
            if (clearsDepth || clearsStencil)
                Clear(VkStandIn.State<VkListState>(self), image, key, null, clearsDepth ? &attachment : null, clearsStencil ? &attachment : null, count, rects);
        }
        catch (Exception e)
        {
            Fail("clear of a depth target", e);
        }
    }

    [UnmanagedCallersOnly]
    private static void ClearUnorderedUint(nint self, nint visible, VkViewSlot* slot, nint resource, uint* values, uint count, int* rects)
    {
        try
        {
            var list = VkStandIn.State<VkListState>(self);
            var api = list.Context.DeviceApi;
            var view = slot->Description<UnorderedAccessViewDescription>();
            // D3D12 orders this clear with UAV barriers, which here cover shader stages only.
            var barriers = new VkBarrierBatch(api);
            barriers.Memory(Everything, Everything).Flush(list.Commands);
            if (VkResourceTable.Shared.TryBuffer(resource, out var buffer, out _))
            {
                ulong stride = view.Buffer.StructureByteStride != 0 ? view.Buffer.StructureByteStride
                    : view.Format is Format.Unknown or Format.R32_Typeless ? 4 : (ulong)view.Format.GetBitsPerPixel() / 8;
                if (stride % 4 != 0 || stride > 4 && (values[0] != values[1] || values[0] != values[2] || values[0] != values[3]))
                    throw new NotSupportedException($"{view.Format} buffer view");
                ulong offset = slot->Described ? view.Buffer.FirstElement * stride : 0, size = slot->Described ? view.Buffer.NumElements * stride : buffer.Size & ~3ul;
                api.vkCmdFillBuffer(list.Commands, buffer.Buffer, offset, size, values[0]);
            }
            else if (VkResourceTable.Shared.TryImage(resource, out var image, out _))
            {
                bool zero = (values[0] | values[1] | values[2] | values[3]) == 0;
                if (count != 0 || !zero && !image.Info.format.ToString().EndsWith("Uint"))
                    throw new NotSupportedException($"{image.Info.format} with a value or rectangles");
                var range = image.All;
                if (slot->Described)
                    (range.baseMipLevel, range.levelCount, range.baseArrayLayer, range.layerCount) = view.ViewDimension switch
                    {
                        UnorderedAccessViewDimension.Texture2D => (view.Texture2D.MipSlice, 1u, 0u, 1u),
                        UnorderedAccessViewDimension.Texture2DArray => (view.Texture2DArray.MipSlice, 1u, view.Texture2DArray.FirstArraySlice,
                            Math.Min(view.Texture2DArray.ArraySize, image.Info.arrayLayers - view.Texture2DArray.FirstArraySlice)),
                        UnorderedAccessViewDimension.Texture3D when view.Texture3D.FirstWSlice == 0 => (view.Texture3D.MipSlice, 1u, 0u, 1u),
                        _ => throw new NotSupportedException($"{view.ViewDimension} view"),
                    };
                var color = new VkClearColorValue(values[0], values[1], values[2], values[3]);
                api.vkCmdClearColorImage(list.Commands, image.Image, VkImageLayout.General, &color, 1, &range);
            }
            barriers.Memory(Everything, Everything).Flush(list.Commands);
        }
        catch (Exception e)
        {
            Fail("clear of an unordered view", e);
        }
    }

    [UnmanagedCallersOnly]
    private static void CopyTextureRegion(nint self, CopyLocation* to, uint x, uint y, uint z, CopyLocation* from, Box* box)
    {
        try
        {
            var list = VkStandIn.State<VkListState>(self);
            var api = list.Context.DeviceApi;
            bool toImage = VkResourceTable.Shared.TryImage(to->Resource, out var target, out _);
            bool fromImage = VkResourceTable.Shared.TryImage(from->Resource, out var source, out _);
            VkExtent3D extent = box != null ? new(box->Right - box->Left, box->Bottom - box->Top, box->Back - box->Front)
                : fromImage ? MipExtent(source, from->Subresource) : new(from->Width, from->Height, from->Depth);
            var start = box != null ? new VkOffset3D((int)box->Left, (int)box->Top, (int)box->Front) : default;
            var end = new VkOffset3D((int)x, (int)y, (int)z);
            if (extent.width == 0 || extent.height == 0 || extent.depth == 0)
                return;
            if (toImage && fromImage)
            {
                var region = new VkImageCopy
                {
                    srcSubresource = Layers(source, from->Subresource), srcOffset = start,
                    dstSubresource = Layers(target, to->Subresource), dstOffset = end, extent = extent,
                };
                api.vkCmdCopyImage(list.Commands, source.Image, VkImageLayout.General, target.Image, VkImageLayout.General, 1, &region);
            }
            else if (toImage && VkResourceTable.Shared.TryBuffer(from->Resource, out var upload, out _))
            {
                // A footprint is padded to whole blocks; the image's own edge is not.
                var size = MipExtent(target, to->Subresource);
                extent = new(Math.Min(extent.width, size.width - x), Math.Min(extent.height, size.height - y), Math.Min(extent.depth, size.depth - z));
                var region = BufferRegion(from, start);
                (region.imageSubresource, region.imageOffset, region.imageExtent) = (Layers(target, to->Subresource), end, extent);
                api.vkCmdCopyBufferToImage(list.Commands, upload.Buffer, target.Image, VkImageLayout.General, 1, &region);
            }
            else if (fromImage && VkResourceTable.Shared.TryBuffer(to->Resource, out var readback, out _))
            {
                var region = BufferRegion(to, end);
                (region.imageSubresource, region.imageOffset, region.imageExtent) = (Layers(source, from->Subresource), start, extent);
                api.vkCmdCopyImageToBuffer(list.Commands, source.Image, VkImageLayout.General, readback.Buffer, 1, &region);
            }
        }
        catch (Exception e)
        {
            Fail("texture copy", e);
        }
    }

    private static VkExtent3D MipExtent(VkOwnedImage image, uint subresource)
    {
        int mip = (int)(subresource % image.Info.mipLevels);
        var size = image.Info.extent;
        return new(Math.Max(1, size.width >> mip), Math.Max(1, size.height >> mip), Math.Max(1, size.depth >> mip));
    }

    private static VkImageSubresourceLayers Layers(VkOwnedImage image, uint subresource)
    {
        var range = Range(image, subresource);
        return new(range.aspectMask, range.baseMipLevel, range.baseArrayLayer, 1);
    }

    /// <summary>Where a texel of a placed footprint is in its buffer. Vulkan counts rows in texels, D3D12 in bytes.</summary>
    private static VkBufferImageCopy BufferRegion(CopyLocation* placed, VkOffset3D at)
    {
        uint block = placed->Format.IsCompressed() ? 4u : 1u;
        uint bytes = (uint)placed->Format.GetBitsPerPixel() * block * block / 8;
        uint rows = (placed->Height + block - 1) / block;
        return new VkBufferImageCopy
        {
            bufferOffset = placed->Offset + ((ulong)at.z * rows + (uint)at.y / block) * placed->RowPitch + (uint)at.x / block * bytes,
            bufferRowLength = placed->RowPitch / bytes * block,
            bufferImageHeight = rows * block,
        };
    }
}
