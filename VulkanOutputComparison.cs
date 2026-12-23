using System;
using Keen.VRage.Render12.Core;
using Keen.VRage.Render12.Resources.Utilities;
using Vortice.Vulkan;

namespace SE2VK;

// Compares the two implementations on the same command list with identical inputs and output format.
internal sealed unsafe class VulkanOutputComparison : INonpooledGPUResource
{
    private readonly VkDeviceApi _api;
    private readonly VkDevice _device;
    private readonly string _label;
    private readonly VkImageLayout _layout;
    private readonly VkPipelineStageFlags2 _writer;
    private readonly VkAccessFlags2 _writes;
    private readonly VkExtent3D _extent;
    private readonly VkImage _image;
    private readonly uint _mip;
    private readonly int _length;
    private readonly int _allocationLength;
    private readonly bool _preserveBackground;
    private readonly VkBuffer _sourceBuffer;
    private readonly ulong _sourceOffset;
    private VkBuffer _buffer;
    private VkDeviceMemory _memory;
    private bool _complete;

    internal VulkanOutputComparison(VkDeviceApi api, VkDevice device, VkInstanceApi instance, VkPhysicalDevice physical,
        string label, VkImage image, uint mip, uint width, uint height,
        VkImageLayout layout, VkPipelineStageFlags2 writer, VkAccessFlags2 writes, bool preserveBackground = false,
        int texelBytes = 4)
        : this(api, device, instance, physical, label, checked((int)(width * height) * texelBytes), preserveBackground)
    {
        _layout = layout;
        _writer = writer;
        _writes = writes;
        _extent = new VkExtent3D(width, height, 1);
        _image = image;
        _mip = mip;
    }

    internal VulkanOutputComparison(VkDeviceApi api, VkDevice device, VkInstanceApi instance, VkPhysicalDevice physical,
        string label, VkBuffer buffer, ulong offset)
        : this(api, device, instance, physical, label, 2 * sizeof(float))
    {
        _sourceBuffer = buffer;
        _sourceOffset = offset;
    }

    private VulkanOutputComparison(VkDeviceApi api, VkDevice device, VkInstanceApi instance, VkPhysicalDevice physical,
        string label, int length, bool preserveBackground = false)
    {
        _api = api;
        _device = device;
        _label = label;
        _length = length;
        _preserveBackground = preserveBackground;
        _allocationLength = checked(length * (preserveBackground ? 3 : 2));
        try
        {
            var info = new VkBufferCreateInfo
            {
                size = (ulong)_allocationLength, usage = VkBufferUsageFlags.TransferDst |
                    (preserveBackground ? VkBufferUsageFlags.TransferSrc : 0),
            };
            Check(api.vkCreateBuffer(device, &info, null, out _buffer));
            api.vkGetBufferMemoryRequirements(device, _buffer, out VkMemoryRequirements requirements);
            var allocation = new VkMemoryAllocateInfo
            {
                allocationSize = requirements.size,
                memoryTypeIndex = VkContext.FindMemoryType(instance, physical, requirements.memoryTypeBits,
                    VkMemoryPropertyFlags.HostVisible | VkMemoryPropertyFlags.HostCoherent),
            };
            Check(api.vkAllocateMemory(device, &allocation, null, out _memory));
            Check(api.vkBindBufferMemory(device, _buffer, _memory, 0));
            CoreSystems.GPUResourcePool.DelayedDisposeNonpooled(this);
        }
        catch
        {
            GPUDispose();
            throw;
        }
    }

    internal void PreserveBackground(VkCommandBuffer command, bool restore)
    {
        var transferLayout = restore ? VkImageLayout.TransferDstOptimal : VkImageLayout.TransferSrcOptimal;
        var transferAccess = restore ? VkAccessFlags2.TransferWrite : VkAccessFlags2.TransferRead;
        var image = new VkImageMemoryBarrier2
        {
            image = _image, subresourceRange = new VkImageSubresourceRange(VkImageAspectFlags.Color, _mip, 1, 0, 1),
            oldLayout = _layout, newLayout = transferLayout,
            srcStageMask = VkPipelineStageFlags2.AllCommands, srcAccessMask = VkAccessFlags2.MemoryRead | VkAccessFlags2.MemoryWrite,
            dstStageMask = VkPipelineStageFlags2.Copy, dstAccessMask = transferAccess,
            srcQueueFamilyIndex = Vulkan.VK_QUEUE_FAMILY_IGNORED, dstQueueFamilyIndex = Vulkan.VK_QUEUE_FAMILY_IGNORED,
        };
        var dependency = new VkDependencyInfo { imageMemoryBarrierCount = 1, pImageMemoryBarriers = &image };
        var region = new VkBufferImageCopy2
        {
            bufferOffset = (ulong)_length * 2, imageExtent = _extent,
            imageSubresource = new VkImageSubresourceLayers(VkImageAspectFlags.Color, _mip, 0, 1),
        };
        var read = new VkBufferMemoryBarrier2
        {
            buffer = _buffer, offset = region.bufferOffset, size = (ulong)_length, srcStageMask = VkPipelineStageFlags2.Copy,
            srcAccessMask = VkAccessFlags2.TransferWrite, dstStageMask = VkPipelineStageFlags2.Copy,
            dstAccessMask = VkAccessFlags2.TransferRead, srcQueueFamilyIndex = Vulkan.VK_QUEUE_FAMILY_IGNORED,
            dstQueueFamilyIndex = Vulkan.VK_QUEUE_FAMILY_IGNORED,
        };
        if (restore)
        {
            dependency.bufferMemoryBarrierCount = 1;
            dependency.pBufferMemoryBarriers = &read;
        }
        _api.vkCmdPipelineBarrier2(command, &dependency);
        if (restore)
        {
            var copy = new VkCopyBufferToImageInfo2
            {
                srcBuffer = _buffer, dstImage = _image, dstImageLayout = transferLayout, regionCount = 1, pRegions = &region,
            };
            _api.vkCmdCopyBufferToImage2(command, &copy);
        }
        else
        {
            var copy = new VkCopyImageToBufferInfo2
            {
                srcImage = _image, srcImageLayout = transferLayout, dstBuffer = _buffer, regionCount = 1, pRegions = &region,
            };
            _api.vkCmdCopyImageToBuffer2(command, &copy);
        }
        image.oldLayout = transferLayout;
        image.newLayout = _layout;
        image.srcStageMask = VkPipelineStageFlags2.Copy;
        image.srcAccessMask = transferAccess;
        image.dstStageMask = VkPipelineStageFlags2.AllCommands;
        image.dstAccessMask = VkAccessFlags2.MemoryRead | VkAccessFlags2.MemoryWrite;
        dependency.bufferMemoryBarrierCount = 0;
        _api.vkCmdPipelineBarrier2(command, &dependency);
    }

    internal void Copy(VkCommandBuffer commands, bool afterNative)
    {
        if (_sourceBuffer.Handle != 0)
        {
            CopyBuffer(commands, afterNative);
            return;
        }
        const VkImageLayout transfer = VkImageLayout.TransferSrcOptimal;
        const VkPipelineStageFlags2 copy = VkPipelineStageFlags2.Copy;
        var barrier = new VkImageMemoryBarrier2
        {
            image = _image, subresourceRange = new VkImageSubresourceRange(VkImageAspectFlags.Color, _mip, 1, 0, 1),
            oldLayout = _layout, newLayout = transfer, srcStageMask = _writer, dstStageMask = copy,
            srcAccessMask = _writes, dstAccessMask = VkAccessFlags2.TransferRead,
            srcQueueFamilyIndex = Vulkan.VK_QUEUE_FAMILY_IGNORED,
            dstQueueFamilyIndex = Vulkan.VK_QUEUE_FAMILY_IGNORED,
        };
        var dependency = new VkDependencyInfo { imageMemoryBarrierCount = 1, pImageMemoryBarriers = &barrier };
        _api.vkCmdPipelineBarrier2(commands, &dependency);
        var copyRegion = new VkBufferImageCopy2
        {
            bufferOffset = afterNative ? (ulong)_length : 0, imageExtent = _extent,
            imageSubresource = new VkImageSubresourceLayers(VkImageAspectFlags.Color, _mip, 0, 1),
        };
        var info = new VkCopyImageToBufferInfo2
        {
            srcImage = _image, srcImageLayout = transfer, dstBuffer = _buffer, regionCount = 1, pRegions = &copyRegion,
        };
        _api.vkCmdCopyImageToBuffer2(commands, &info);
        barrier.oldLayout = transfer;
        barrier.newLayout = _layout;
        barrier.srcStageMask = copy;
        barrier.srcAccessMask = VkAccessFlags2.TransferRead;
        barrier.dstStageMask = VkPipelineStageFlags2.AllCommands;
        barrier.dstAccessMask = VkAccessFlags2.MemoryRead | VkAccessFlags2.MemoryWrite;
        var host = new VkMemoryBarrier2
        {
            srcStageMask = copy, srcAccessMask = VkAccessFlags2.TransferWrite,
            dstStageMask = VkPipelineStageFlags2.Host, dstAccessMask = VkAccessFlags2.HostRead,
        };
        if (afterNative)
        {
            dependency.memoryBarrierCount = 1;
            dependency.pMemoryBarriers = &host;
        }
        _api.vkCmdPipelineBarrier2(commands, &dependency);
        _complete = afterNative;
    }

    private void CopyBuffer(VkCommandBuffer commands, bool afterNative)
    {
        var source = new VkBufferMemoryBarrier2
        {
            buffer = _sourceBuffer, offset = _sourceOffset, size = (ulong)_length,
            srcStageMask = VkPipelineStageFlags2.ComputeShader, srcAccessMask = VkAccessFlags2.ShaderStorageWrite,
            dstStageMask = VkPipelineStageFlags2.Copy, dstAccessMask = VkAccessFlags2.TransferRead,
            srcQueueFamilyIndex = Vulkan.VK_QUEUE_FAMILY_IGNORED,
            dstQueueFamilyIndex = Vulkan.VK_QUEUE_FAMILY_IGNORED,
        };
        var dependency = new VkDependencyInfo { bufferMemoryBarrierCount = 1, pBufferMemoryBarriers = &source };
        _api.vkCmdPipelineBarrier2(commands, &dependency);
        var region = new VkBufferCopy2
        {
            srcOffset = _sourceOffset, dstOffset = afterNative ? (ulong)_length : 0, size = (ulong)_length,
        };
        var info = new VkCopyBufferInfo2 { srcBuffer = _sourceBuffer, dstBuffer = _buffer, regionCount = 1, pRegions = &region };
        _api.vkCmdCopyBuffer2(commands, &info);
        source.srcStageMask = VkPipelineStageFlags2.Copy;
        source.srcAccessMask = VkAccessFlags2.TransferRead;
        source.dstStageMask = VkPipelineStageFlags2.AllCommands;
        source.dstAccessMask = VkAccessFlags2.MemoryRead | VkAccessFlags2.MemoryWrite;
        var host = new VkMemoryBarrier2
        {
            srcStageMask = VkPipelineStageFlags2.Copy, srcAccessMask = VkAccessFlags2.TransferWrite,
            dstStageMask = VkPipelineStageFlags2.Host, dstAccessMask = VkAccessFlags2.HostRead,
        };
        if (afterNative)
        {
            dependency.memoryBarrierCount = 1;
            dependency.pMemoryBarriers = &host;
        }
        _api.vkCmdPipelineBarrier2(commands, &dependency);
        _complete = afterNative;
    }

    public void GPUDispose()
    {
        void* data = null;
        try
        {
            if (!_complete)
                return;
            Check(_api.vkMapMemory(_device, _memory, 0, (ulong)_allocationLength, 0, &data));
            byte* stock = (byte*)data;
            byte* native = stock + _length;
            if (_sourceBuffer.Handle != 0)
            {
                float* render12 = (float*)stock;
                float* vulkan = (float*)native;
                Plugin.Log($"{_label} parity: Render12 [{render12[0]:R}, {render12[1]:R}], " +
                    $"Vulkan [{vulkan[0]:R}, {vulkan[1]:R}], identical bytes: " +
                    new ReadOnlySpan<byte>(stock, _length).SequenceEqual(new ReadOnlySpan<byte>(native, _length)));
                return;
            }
            int first = -1, different = 0, largerThanOne = 0, maximum = 0, minimumColor = 255, maximumColor = 0, changed = 0;
            long total = 0;
            for (int i = 0; i < _length; i++)
            {
                int difference = Math.Abs(stock[i] - native[i]);
                if (difference != 0 && different++ == 0)
                    first = i;
                if (difference > 1)
                    largerThanOne++;
                maximum = Math.Max(maximum, difference);
                total += difference;
                if (_preserveBackground && native[i] != native[_length + i])
                    changed++;
                if ((i & 3) != 3)
                {
                    minimumColor = Math.Min(minimumColor, stock[i]);
                    maximumColor = Math.Max(maximumColor, stock[i]);
                }
            }
            Plugin.Log($"{_label} parity ({_extent.width}×{_extent.height}): " +
                $"{different}/{_length} channels differ, {largerThanOne} by more than one, " +
                $"maximum {maximum}, mean {(double)total / _length:F6}, Render12 RGB range {minimumColor}–{maximumColor}." +
                (_preserveBackground ? $" Native draw changed {changed} background channels." : "") +
                (first < 0 ? "" : $" First difference at byte {first}: Render12 " +
                    $"{Convert.ToHexString(new ReadOnlySpan<byte>(stock + (first & ~7), Math.Min(8, _length - (first & ~7))))}, Vulkan " +
                    $"{Convert.ToHexString(new ReadOnlySpan<byte>(native + (first & ~7), Math.Min(8, _length - (first & ~7))))}."));
        }
        catch (Exception e)
        {
            Plugin.Log($"{_label} parity readback failed: {e}");
        }
        finally
        {
            if (data != null)
                _api.vkUnmapMemory(_device, _memory);
            _api.vkDestroyBuffer(_device, _buffer, null);
            _api.vkFreeMemory(_device, _memory, null);
        }
    }

    private static void Check(VkResult result)
    {
        if (result != VkResult.Success)
            throw new InvalidOperationException($"Vulkan parity readback operation failed: {result}.");
    }
}
