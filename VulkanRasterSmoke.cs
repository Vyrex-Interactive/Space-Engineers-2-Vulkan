using System;
using Vortice.Vulkan;

namespace SE2VK;

internal static unsafe class VulkanRasterSmoke
{
    private const uint Size = 8;
    private const uint FloatsPerImage = Size * Size * 2;
    private const uint BytesPerImage = FloatsPerImage * sizeof(float);
    private const VkImageLayout RenderLayout = VkImageLayout.ColorAttachmentOptimal;

    internal static void Run(VkContext context)
    {
        var api = context.DeviceApi;
        VkDevice device = context.Device;
        using var draw = new WaterThicknessDraw(context);
        using var maximum = new VulkanColorTarget(context, WaterThicknessDraw.ColorFormat, Size, Size,
            VkImageUsageFlags.ColorAttachment | VkImageUsageFlags.TransferSrc);
        using var minimum = new VulkanColorTarget(context, WaterThicknessDraw.ColorFormat, Size, Size,
            VkImageUsageFlags.ColorAttachment | VkImageUsageFlags.TransferSrc);
        VkBuffer buffer = default;
        VkDeviceMemory memory = default;
        VkCommandPool pool = default;
        void* mapped = null;
        try
        {
            var desc = new VkBufferCreateInfo { size = BytesPerImage * 2, usage = VkBufferUsageFlags.TransferDst };
            Check(api.vkCreateBuffer(device, &desc, null, out buffer), "create readback buffer");
            api.vkGetBufferMemoryRequirements(device, buffer, out VkMemoryRequirements requirements);
            var allocation = new VkMemoryAllocateInfo
            {
                allocationSize = requirements.size,
                memoryTypeIndex = context.FindMemoryType(requirements.memoryTypeBits,
                    VkMemoryPropertyFlags.HostVisible | VkMemoryPropertyFlags.HostCoherent),
            };
            Check(api.vkAllocateMemory(device, &allocation, null, out memory), "allocate readback memory");
            Check(api.vkBindBufferMemory(device, buffer, memory, 0), "bind readback buffer");
            Check(api.vkMapMemory(device, memory, 0, requirements.size, 0, &mapped), "map readback memory");
            new Span<float>(mapped, (int)FloatsPerImage * 2).Fill(-1);

            var poolInfo = new VkCommandPoolCreateInfo { queueFamilyIndex = context.GraphicsFamily };
            Check(api.vkCreateCommandPool(device, &poolInfo, null, out pool), "create raster command pool");
            var allocate = new VkCommandBufferAllocateInfo { commandPool = pool, commandBufferCount = 1 };
            VkCommandBuffer commands;
            Check(api.vkAllocateCommandBuffers(device, &allocate, &commands), "allocate raster command buffer");
            var begin = new VkCommandBufferBeginInfo { flags = VkCommandBufferUsageFlags.OneTimeSubmit };
            Check(api.vkBeginCommandBuffer(commands, &begin), "begin raster command buffer");
            PrepareAttachments(api, commands, maximum.Image, minimum.Image);
            draw.Record(commands, maximum.View, RenderLayout, minimum.View, RenderLayout, Size, Size);
            ReadImage(api, commands, maximum.Image, buffer, 0);
            ReadImage(api, commands, minimum.Image, buffer, BytesPerImage);
            var hostBarrier = new VkMemoryBarrier2
            {
                srcStageMask = VkPipelineStageFlags2.Copy, srcAccessMask = VkAccessFlags2.TransferWrite,
                dstStageMask = VkPipelineStageFlags2.Host, dstAccessMask = VkAccessFlags2.HostRead,
            };
            var dependency = new VkDependencyInfo { memoryBarrierCount = 1, pMemoryBarriers = &hostBarrier };
            api.vkCmdPipelineBarrier2(commands, &dependency);
            Check(api.vkEndCommandBuffer(commands), "end raster command buffer");
            var submitBuffer = new VkCommandBufferSubmitInfo { commandBuffer = commands };
            var submit = new VkSubmitInfo2 { commandBufferInfoCount = 1, pCommandBufferInfos = &submitBuffer };
            Check(api.vkQueueSubmit2(context.GraphicsQueue, 1, &submit, default), "submit raster commands");
            Check(api.vkQueueWaitIdle(context.GraphicsQueue), "wait for raster queue");

            var data = new ReadOnlySpan<float>(mapped, (int)FloatsPerImage * 2);
            for (int i = 0; i < FloatsPerImage; i++)
                if (data[i] != 0f || data[(int)FloatsPerImage + i] != 1_000_000_000f)
                    throw new InvalidOperationException($"Water thickness raster readback mismatch at {i}: {data[i]}, {data[(int)FloatsPerImage + i]}.");
            Plugin.Log("Native Vulkan raster smoke verified both water thickness outputs at every pixel of an 8×8 draw.");
        }
        finally
        {
            if (mapped != null) api.vkUnmapMemory(device, memory);
            api.vkDestroyCommandPool(device, pool);
            api.vkDestroyBuffer(device, buffer);
            api.vkFreeMemory(device, memory);
        }
    }

    private static void PrepareAttachments(VkDeviceApi api, VkCommandBuffer commands, VkImage maximum, VkImage minimum)
    {
        var images = stackalloc VkImageMemoryBarrier2[2];
        for (int i = 0; i < 2; i++)
        {
            images[i] = new VkImageMemoryBarrier2
            {
                image = i == 0 ? maximum : minimum,
                subresourceRange = new VkImageSubresourceRange(VkImageAspectFlags.Color, 0, 1, 0, 1),
                oldLayout = VkImageLayout.Undefined, newLayout = RenderLayout,
                dstStageMask = VkPipelineStageFlags2.ColorAttachmentOutput, dstAccessMask = VkAccessFlags2.ColorAttachmentWrite,
                srcQueueFamilyIndex = Vulkan.VK_QUEUE_FAMILY_IGNORED, dstQueueFamilyIndex = Vulkan.VK_QUEUE_FAMILY_IGNORED,
            };
        }
        var dependency = new VkDependencyInfo { imageMemoryBarrierCount = 2, pImageMemoryBarriers = images };
        api.vkCmdPipelineBarrier2(commands, &dependency);
    }

    private static void ReadImage(VkDeviceApi api, VkCommandBuffer commands, VkImage source, VkBuffer buffer, ulong offset)
    {
        var barrier = new VkImageMemoryBarrier2
        {
            image = source, subresourceRange = new VkImageSubresourceRange(VkImageAspectFlags.Color, 0, 1, 0, 1),
            oldLayout = RenderLayout, newLayout = VkImageLayout.TransferSrcOptimal,
            srcStageMask = VkPipelineStageFlags2.ColorAttachmentOutput, srcAccessMask = VkAccessFlags2.ColorAttachmentWrite,
            dstStageMask = VkPipelineStageFlags2.Copy, dstAccessMask = VkAccessFlags2.TransferRead,
            srcQueueFamilyIndex = Vulkan.VK_QUEUE_FAMILY_IGNORED, dstQueueFamilyIndex = Vulkan.VK_QUEUE_FAMILY_IGNORED,
        };
        var dependency = new VkDependencyInfo { imageMemoryBarrierCount = 1, pImageMemoryBarriers = &barrier };
        api.vkCmdPipelineBarrier2(commands, &dependency);
        var region = new VkBufferImageCopy
        {
            bufferOffset = offset, imageExtent = new VkExtent3D(Size, Size, 1),
            imageSubresource = new VkImageSubresourceLayers(VkImageAspectFlags.Color, 0, 0, 1),
        };
        api.vkCmdCopyImageToBuffer(commands, source, VkImageLayout.TransferSrcOptimal, buffer, 1, &region);
    }

    private static void Check(VkResult result, string operation)
    {
        if (result != VkResult.Success)
            throw new InvalidOperationException($"Could not {operation}: {result}.");
    }
}
