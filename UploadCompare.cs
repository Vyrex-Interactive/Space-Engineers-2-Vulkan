using System;
using Keen.VRage.Render12.Core;
using Keen.VRage.Render12.Resources.Utilities;
using Vortice.Vulkan;

namespace SE2VK;

/// <summary>
/// SE2VK_NATIVE_UPLOAD_COMPARE: reads a texture subresource back after the Render12 upload and again after the Vulkan
/// upload (the image is overwritten with a marker in between) and compares the bytes.
/// </summary>
internal sealed unsafe class UploadCompare : INonpooledGPUResource
{
    private static readonly VkState Idle = VkState.From(Vortice.Direct3D12.ResourceStates.Common);
    private static readonly VkState TransferSource = VkState.From(Vortice.Direct3D12.ResourceStates.CopySource);
    private static readonly VkState TransferDest = VkState.From(Vortice.Direct3D12.ResourceStates.CopyDest);

    private readonly VkGameDevice _core;
    private readonly string _label;
    private readonly VkImage _image;
    private readonly VkState _common;
    private readonly VkImageSubresourceRange _range;
    private readonly VkImageSubresourceLayers _layers;
    private readonly VkExtent3D _extent;
    private readonly int _length;
    private readonly ulong _stride;
    private VkBuffer _buffer;
    private VkDeviceMemory _memory;
    private bool _complete;

    // The buffer holds [Render12 | Vulkan | marker], each _stride bytes.
    internal UploadCompare(VkGameDevice core, string label, VkImage image, VkState common, uint mip, uint layer,
        VkExtent3D extent, int length)
    {
        _core = core;
        _label = label;
        _image = image;
        _common = common;
        _range = new VkImageSubresourceRange(VkImageAspectFlags.Color, mip, 1, layer, 1);
        _layers = new VkImageSubresourceLayers(VkImageAspectFlags.Color, mip, layer, 1);
        _extent = extent;
        _length = length;
        _stride = (ulong)(length + 15) & ~15ul;
        var api = core.Api;
        var info = new VkBufferCreateInfo
        {
            size = _stride * 3, usage = VkBufferUsageFlags.TransferDst | VkBufferUsageFlags.TransferSrc,
        };
        Check(api.vkCreateBuffer(core.Device, &info, null, out _buffer));
        api.vkGetBufferMemoryRequirements(core.Device, _buffer, out VkMemoryRequirements requirements);
        var allocation = new VkMemoryAllocateInfo
        {
            allocationSize = requirements.size,
            memoryTypeIndex = VkContext.FindMemoryType(core.InstanceApi, core.Physical, requirements.memoryTypeBits,
                VkMemoryPropertyFlags.HostVisible | VkMemoryPropertyFlags.HostCoherent),
        };
        Check(api.vkAllocateMemory(core.Device, &allocation, null, out _memory));
        Check(api.vkBindBufferMemory(core.Device, _buffer, _memory, 0));
        CoreSystems.GPUResourcePool.DelayedDisposeNonpooled(this);
    }

    /// <summary>Copies the subresource into the Render12 slot, or the Vulkan slot when <paramref name="afterNative"/>.</summary>
    internal void Read(VkCommandBuffer commands, bool afterNative)
    {
        var api = _core.Api;
        var batch = new VkBarrierBatch(api);
        batch.Image(_image, _common, TransferSource, _range).Flush(commands);
        var region = new VkBufferImageCopy2
        {
            bufferOffset = afterNative ? _stride : 0, imageSubresource = _layers, imageExtent = _extent,
        };
        var copy = new VkCopyImageToBufferInfo2
        {
            srcImage = _image, srcImageLayout = TransferSource.Layout, dstBuffer = _buffer, regionCount = 1, pRegions = &region,
        };
        api.vkCmdCopyImageToBuffer2(commands, &copy);
        batch.Image(_image, TransferSource, _common, _range);
        if (afterNative)
            batch.Memory(new VkState(VkPipelineStageFlags2.Copy, VkAccessFlags2.TransferWrite, VkImageLayout.General),
                new VkState(VkPipelineStageFlags2.Host, VkAccessFlags2.HostRead, VkImageLayout.General));
        batch.Flush(commands);
        _complete = afterNative;
    }

    /// <summary>Fills the image region with a marker, so a skipped Vulkan upload cannot pass as equal.</summary>
    internal void Overwrite(VkCommandBuffer commands)
    {
        var api = _core.Api;
        api.vkCmdFillBuffer(commands, _buffer, _stride * 2, _stride, 0xA5A5A5A5);
        var batch = new VkBarrierBatch(api);
        var fill = new VkState(VkPipelineStageFlags2.AllTransfer, VkAccessFlags2.TransferWrite, VkImageLayout.General);
        batch.Memory(fill, TransferSource).Image(_image, _common, TransferDest, _range).Flush(commands);
        var region = new VkBufferImageCopy2 { bufferOffset = _stride * 2, imageSubresource = _layers, imageExtent = _extent };
        var copy = new VkCopyBufferToImageInfo2
        {
            srcBuffer = _buffer, dstImage = _image, dstImageLayout = TransferDest.Layout, regionCount = 1, pRegions = &region,
        };
        api.vkCmdCopyBufferToImage2(commands, &copy);
        batch.Image(_image, TransferDest, _common, _range).Flush(commands);
    }

    public void GPUDispose()
    {
        var api = _core.Api;
        void* data = null;
        try
        {
            if (!_complete)
                return;
            Check(api.vkMapMemory(_core.Device, _memory, 0, _stride * 3, 0, &data));
            var render12 = new ReadOnlySpan<byte>((byte*)data, _length);
            var vulkan = new ReadOnlySpan<byte>((byte*)data + _stride, _length);
            int different = 0, first = -1;
            for (int i = 0; i < _length; i++)
                if (render12[i] != vulkan[i] && different++ == 0)
                    first = i;
            Plugin.Log($"{_label}: {different}/{_length} bytes differ" + (first < 0 ? ", identical." :
                $", first at {first}: Render12 {Convert.ToHexString(render12.Slice(first, Math.Min(8, _length - first)))}, " +
                $"Vulkan {Convert.ToHexString(vulkan.Slice(first, Math.Min(8, _length - first)))}."));
        }
        catch (Exception e)
        {
            Plugin.Log($"{_label} readback failed: {e}");
        }
        finally
        {
            if (data != null)
                api.vkUnmapMemory(_core.Device, _memory);
            api.vkDestroyBuffer(_core.Device, _buffer, null);
            api.vkFreeMemory(_core.Device, _memory, null);
        }
    }

    private static void Check(VkResult result)
    {
        if (result != VkResult.Success)
            throw new InvalidOperationException($"Vulkan upload comparison operation failed: {result}.");
    }
}
