using System;
using Keen.VRage.Render12.Core;
using Keen.VRage.Render12.Resources.Utilities;
using Vortice.Vulkan;

namespace SE2VK;

/// <summary>Verifies the game's pooled raster targets after their command buffer retires.</summary>
internal sealed unsafe class WaterRasterReadback : INonpooledGPUResource
{
    private readonly VkDeviceApi _api;
    private readonly VkDevice _device;
    private readonly VkExtent3D _extent;
    private readonly uint _components;
    private readonly ulong _bytesPerImage;
    private VkBuffer _buffer;
    private VkDeviceMemory _memory;
    private bool _recorded;

    private WaterRasterReadback(VkDeviceApi api, VkDevice device, uint width, uint height)
    {
        _api = api;
        _device = device;
        _extent = new VkExtent3D(width, height, 1);
        _components = checked(width * height * 2);
        _bytesPerImage = (ulong)_components * sizeof(float);
    }

    internal static WaterRasterReadback Schedule(VkDeviceApi api, VkDevice device, VkInstanceApi instanceApi,
        VkPhysicalDevice physical, uint width, uint height)
    {
        var readback = new WaterRasterReadback(api, device, width, height);
        try
        {
            var bufferInfo = new VkBufferCreateInfo { size = readback._bytesPerImage * 2, usage = VkBufferUsageFlags.TransferDst };
            Check(api.vkCreateBuffer(device, &bufferInfo, null, out readback._buffer), "create game raster readback buffer");
            api.vkGetBufferMemoryRequirements(device, readback._buffer, out VkMemoryRequirements requirements);
            var allocation = new VkMemoryAllocateInfo
            {
                allocationSize = requirements.size,
                memoryTypeIndex = VkContext.FindMemoryType(instanceApi, physical, requirements.memoryTypeBits,
                    VkMemoryPropertyFlags.HostVisible | VkMemoryPropertyFlags.HostCoherent),
            };
            Check(api.vkAllocateMemory(device, &allocation, null, out readback._memory), "allocate game raster readback memory");
            Check(api.vkBindBufferMemory(device, readback._buffer, readback._memory, 0), "bind game raster readback");
            CoreSystems.GPUResourcePool.DelayedDisposeNonpooled(readback);
            return readback;
        }
        catch
        {
            readback.GPUDispose();
            throw;
        }
    }

    internal void Record(VkCommandBuffer commands, VkImage max, VkImageLayout maxLayout, VkImage min, VkImageLayout minLayout)
    {
        Copy(commands, max, maxLayout, 0);
        Copy(commands, min, minLayout, _bytesPerImage);
        var hostBarrier = new VkMemoryBarrier2
        {
            srcStageMask = VkPipelineStageFlags2.Copy, srcAccessMask = VkAccessFlags2.TransferWrite,
            dstStageMask = VkPipelineStageFlags2.Host, dstAccessMask = VkAccessFlags2.HostRead,
        };
        var dependency = new VkDependencyInfo { memoryBarrierCount = 1, pMemoryBarriers = &hostBarrier };
        _api.vkCmdPipelineBarrier2(commands, &dependency);
        _recorded = true;
    }

    private void Copy(VkCommandBuffer commands, VkImage image, VkImageLayout layout, ulong offset)
    {
        Transition(commands, image, layout, VkImageLayout.TransferSrcOptimal, restore: false);
        var region = new VkBufferImageCopy
        {
            bufferOffset = offset, imageExtent = _extent,
            imageSubresource = new VkImageSubresourceLayers(VkImageAspectFlags.Color, 0, 0, 1),
        };
        _api.vkCmdCopyImageToBuffer(commands, image, VkImageLayout.TransferSrcOptimal, _buffer, 1, &region);
        Transition(commands, image, VkImageLayout.TransferSrcOptimal, layout, restore: true);
    }

    private void Transition(VkCommandBuffer commands, VkImage image, VkImageLayout oldLayout, VkImageLayout newLayout, bool restore)
    {
        var barrier = new VkImageMemoryBarrier2
        {
            image = image, subresourceRange = new VkImageSubresourceRange(VkImageAspectFlags.Color, 0, 1, 0, 1),
            oldLayout = oldLayout, newLayout = newLayout,
            srcStageMask = restore ? VkPipelineStageFlags2.Copy : VkPipelineStageFlags2.ColorAttachmentOutput,
            srcAccessMask = restore ? VkAccessFlags2.TransferRead : VkAccessFlags2.ColorAttachmentWrite,
            dstStageMask = restore ? VkPipelineStageFlags2.AllCommands : VkPipelineStageFlags2.Copy,
            dstAccessMask = restore ? VkAccessFlags2.MemoryRead | VkAccessFlags2.MemoryWrite : VkAccessFlags2.TransferRead,
            srcQueueFamilyIndex = Vulkan.VK_QUEUE_FAMILY_IGNORED, dstQueueFamilyIndex = Vulkan.VK_QUEUE_FAMILY_IGNORED,
        };
        var dependency = new VkDependencyInfo { imageMemoryBarrierCount = 1, pImageMemoryBarriers = &barrier };
        _api.vkCmdPipelineBarrier2(commands, &dependency);
    }

    public void GPUDispose()
    {
        void* mapped = null;
        try
        {
            if (_recorded)
            {
                Check(_api.vkMapMemory(_device, _memory, 0, _bytesPerImage * 2, 0, &mapped), "map retired raster output");
                float* data = (float*)mapped;
                for (uint i = 0; i < _components; i++)
                    if (data[i] != 0f || data[_components + i] != 1_000_000_000f)
                        throw new InvalidOperationException($"Game-device raster output mismatch at {i}: {data[i]}, {data[_components + i]}.");
                Plugin.Log($"Native Vulkan game-device raster readback verified both {_extent.width}×{_extent.height} water thickness attachments.");
            }
        }
        catch (Exception e)
        {
            Plugin.Log($"Game-device raster readback failed: {e}");
        }
        finally
        {
            if (mapped != null) _api.vkUnmapMemory(_device, _memory);
            _api.vkDestroyBuffer(_device, _buffer);
            _api.vkFreeMemory(_device, _memory);
            _buffer = default;
            _memory = default;
            _recorded = false;
        }
    }

    private static void Check(VkResult result, string operation)
    {
        if (result != VkResult.Success)
            throw new InvalidOperationException($"Could not {operation}: {result}.");
    }
}
