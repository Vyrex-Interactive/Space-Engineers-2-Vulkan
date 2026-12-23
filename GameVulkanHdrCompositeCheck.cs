using System;
using Vortice.Vulkan;

namespace SE2VK;

/// <summary>
/// Offscreen test of the phase 8 HDR composite: a random float16 scene and a random premultiplied sRGB UI are
/// composited and PQ-encoded by <see cref="GameVulkanHdrEncode"/>, then compared with a CPU reference.
/// </summary>
internal static unsafe class GameVulkanHdrCompositeCheck
{
    private const uint Size = 64;
    private const ulong Pixels = Size * Size;

    internal static bool Run(VkContext context, GameVulkanHdrEncode encode, float paperWhite, Action<string> log)
    {
        VkDeviceApi api = context.DeviceApi;
        VkDevice device = context.Device;
        var images = new (VkImage Image, VkDeviceMemory Memory)[3];
        VkImageView view = default;
        VkBuffer buffer = default;
        VkDeviceMemory memory = default;
        VkCommandPool pool = default;
        try
        {
            images[0] = CreateImage(context, VkFormat.R16G16B16A16Sfloat, VkImageUsageFlags.Sampled | VkImageUsageFlags.TransferDst);
            images[1] = CreateImage(context, VkFormat.R8G8B8A8Unorm, VkImageUsageFlags.Sampled | VkImageUsageFlags.TransferDst);
            images[2] = CreateImage(context, VkFormat.A2B10G10R10UnormPack32, VkImageUsageFlags.ColorAttachment | VkImageUsageFlags.TransferSrc);
            var viewInfo = new VkImageViewCreateInfo
            {
                image = images[2].Image, viewType = VkImageViewType.Image2D, format = VkFormat.A2B10G10R10UnormPack32,
                subresourceRange = new VkImageSubresourceRange(VkImageAspectFlags.Color, 0, 1, 0, 1),
            };
            Check(api.vkCreateImageView(device, &viewInfo, null, out view), "create the composite target view");

            ulong bytes = Pixels * (8 + 4 + 4);
            var bufferInfo = new VkBufferCreateInfo { size = bytes, usage = VkBufferUsageFlags.TransferSrc | VkBufferUsageFlags.TransferDst };
            Check(api.vkCreateBuffer(device, &bufferInfo, null, out buffer), "create the composite buffer");
            api.vkGetBufferMemoryRequirements(device, buffer, out VkMemoryRequirements requirements);
            var allocation = new VkMemoryAllocateInfo
            {
                allocationSize = requirements.size,
                memoryTypeIndex = context.FindMemoryType(requirements.memoryTypeBits, VkMemoryPropertyFlags.HostVisible | VkMemoryPropertyFlags.HostCoherent),
            };
            Check(api.vkAllocateMemory(device, &allocation, null, out memory), "allocate the composite buffer");
            Check(api.vkBindBufferMemory(device, buffer, memory, 0), "bind the composite buffer");
            void* mapped;
            Check(api.vkMapMemory(device, memory, 0, bytes, 0, &mapped), "map the composite buffer");
            var scene = (Half*)mapped;
            var ui = (byte*)mapped + Pixels * 8;
            var result = (uint*)((byte*)mapped + Pixels * 12);
            var random = new Random(8);
            for (int i = 0; i < (int)Pixels; i++)
            {
                for (int c = 0; c < 4; c++)
                {
                    scene[i * 4 + c] = (Half)(random.NextDouble() * 8);
                    ui[i * 4 + c] = (byte)random.Next(256);
                }
                long row = i / Size;
                if (row < 2)
                    ui[i * 4 + 3] = row == 0 ? (byte)0 : (byte)255;
                // Premultiplied: keep each decoded UI channel at or below its alpha.
                for (int c = 0; c < 3; c++)
                    while (Decode(ui[i * 4 + c]) > ui[i * 4 + 3] / 255.0)
                        ui[i * 4 + c]--;
            }

            var poolInfo = new VkCommandPoolCreateInfo { flags = VkCommandPoolCreateFlags.Transient, queueFamilyIndex = context.GraphicsFamily };
            Check(api.vkCreateCommandPool(device, &poolInfo, null, out pool), "create the composite pool");
            var allocate = new VkCommandBufferAllocateInfo { commandPool = pool, commandBufferCount = 1 };
            VkCommandBuffer commands;
            Check(api.vkAllocateCommandBuffers(device, &allocate, &commands), "allocate the composite commands");
            var begin = new VkCommandBufferBeginInfo { flags = VkCommandBufferUsageFlags.OneTimeSubmit };
            Check(api.vkBeginCommandBuffer(commands, &begin), "begin the composite commands");
            for (int i = 0; i < 2; i++)
            {
                Barrier(api, commands, images[i].Image, VkImageLayout.Undefined, VkImageLayout.TransferDstOptimal);
                Copy(api, commands, images[i].Image, buffer, i == 0 ? 0 : Pixels * 8, true);
                Barrier(api, commands, images[i].Image, VkImageLayout.TransferDstOptimal, VkImageLayout.ShaderReadOnlyOptimal);
            }
            Barrier(api, commands, images[2].Image, VkImageLayout.Undefined, VkImageLayout.ColorAttachmentOptimal);
            var extent = new VkExtent2D(Size, Size);
            encode.Record(commands,
                new VulkanBackbuffer(images[2].Image, view, extent,
                    new VkSurfaceFormatKHR { format = VkFormat.A2B10G10R10UnormPack32, colorSpace = VkColorSpaceKHR.Hdr10St2084EXT }),
                new VulkanPresentSource(images[0].Image, extent, VkFormat.R16G16B16A16Sfloat),
                new VulkanPresentSource(images[1].Image, extent, VkFormat.R8G8B8A8Unorm));
            Barrier(api, commands, images[2].Image, VkImageLayout.ColorAttachmentOptimal, VkImageLayout.TransferSrcOptimal);
            Copy(api, commands, images[2].Image, buffer, Pixels * 12, false);
            Check(api.vkEndCommandBuffer(commands), "end the composite commands");
            var command = new VkCommandBufferSubmitInfo { commandBuffer = commands };
            var submit = new VkSubmitInfo2 { commandBufferInfoCount = 1, pCommandBufferInfos = &command };
            Check(api.vkQueueSubmit2(context.GraphicsQueue, 1, &submit, default), "submit the composite");
            Check(api.vkQueueWaitIdle(context.GraphicsQueue), "wait for the composite");

            int worst = 0;
            long outside = 0;
            for (int i = 0; i < (int)Pixels; i++)
            {
                double alpha = ui[i * 4 + 3] / 255.0;
                Span<double> linear = stackalloc double[3];
                for (int c = 0; c < 3; c++)
                    linear[c] = (double)scene[i * 4 + c] * (1 - alpha) + Decode(ui[i * 4 + c]);
                for (int c = 0; c < 3; c++)
                {
                    int difference = Math.Abs(EncodePq(linear, c, paperWhite) - (int)((result[i] >> (10 * c)) & 0x3FF));
                    worst = Math.Max(worst, difference);
                    if (difference > 2)
                        outside++;
                }
            }
            api.vkUnmapMemory(device, memory);
            log($"HDR composite check {Size}×{Size} float16 scene + sRGB UI to PQ: {Pixels * 3 - (ulong)outside} of {Pixels * 3} " +
                $"channels within 2, largest difference {worst}" + (outside == 0 ? "." : $", {outside} outside. FAILED."));
            return outside == 0;
        }
        finally
        {
            encode.Forget(images[0].Image);
            api.vkDestroyCommandPool(device, pool, null);
            api.vkDestroyBuffer(device, buffer, null);
            api.vkFreeMemory(device, memory, null);
            api.vkDestroyImageView(device, view, null);
            foreach (var (image, imageMemory) in images)
            {
                api.vkDestroyImage(device, image, null);
                api.vkFreeMemory(device, imageMemory, null);
            }
        }
    }

    private static double Decode(byte value)
    {
        double v = value / 255.0;
        return v <= 0.04045 ? v / 12.92 : Math.Pow((v + 0.055) / 1.055, 2.4);
    }

    private static int EncodePq(Span<double> linear, int channel, float paperWhite)
    {
        ReadOnlySpan<double> row = channel switch
        {
            0 => [0.6274, 0.3293, 0.0433],
            1 => [0.0691, 0.9195, 0.0114],
            _ => [0.0164, 0.0880, 0.8956],
        };
        double l = Math.Clamp((row[0] * linear[0] + row[1] * linear[1] + row[2] * linear[2]) * paperWhite / 10000, 0, 1);
        double y = Math.Pow(l, 0.1593017578125);
        return (int)Math.Round(Math.Pow((0.8359375 + 18.8515625 * y) / (1 + 18.6875 * y), 78.84375) * 1023);
    }

    private static (VkImage, VkDeviceMemory) CreateImage(VkContext context, VkFormat format, VkImageUsageFlags usage)
    {
        var info = new VkImageCreateInfo
        {
            flags = VkImageCreateFlags.MutableFormat, imageType = VkImageType.Image2D, format = format, extent = new VkExtent3D(Size, Size, 1), mipLevels = 1, arrayLayers = 1,
            samples = VkSampleCountFlags.Count1, tiling = VkImageTiling.Optimal, usage = usage,
        };
        Check(context.DeviceApi.vkCreateImage(context.Device, &info, null, out VkImage image), "create a composite image");
        context.DeviceApi.vkGetImageMemoryRequirements(context.Device, image, out VkMemoryRequirements requirements);
        var allocation = new VkMemoryAllocateInfo
        {
            allocationSize = requirements.size,
            memoryTypeIndex = context.FindMemoryType(requirements.memoryTypeBits, VkMemoryPropertyFlags.DeviceLocal),
        };
        VkResult result = context.DeviceApi.vkAllocateMemory(context.Device, &allocation, null, out VkDeviceMemory memory);
        if (result != VkResult.Success)
        {
            context.DeviceApi.vkDestroyImage(context.Device, image, null);
            Check(result, "allocate a composite image");
        }
        Check(context.DeviceApi.vkBindImageMemory(context.Device, image, memory, 0), "bind a composite image");
        return (image, memory);
    }

    private static void Copy(VkDeviceApi api, VkCommandBuffer commands, VkImage image, VkBuffer buffer, ulong offset, bool upload)
    {
        var region = new VkBufferImageCopy
        {
            bufferOffset = offset, imageSubresource = new VkImageSubresourceLayers(VkImageAspectFlags.Color, 0, 0, 1),
            imageExtent = new VkExtent3D(Size, Size, 1),
        };
        if (upload)
            api.vkCmdCopyBufferToImage(commands, buffer, image, VkImageLayout.TransferDstOptimal, 1, &region);
        else
            api.vkCmdCopyImageToBuffer(commands, image, VkImageLayout.TransferSrcOptimal, buffer, 1, &region);
    }

    private static void Barrier(VkDeviceApi api, VkCommandBuffer commands, VkImage image, VkImageLayout from, VkImageLayout to)
    {
        var barrier = new VkImageMemoryBarrier2
        {
            image = image, subresourceRange = new VkImageSubresourceRange(VkImageAspectFlags.Color, 0, 1, 0, 1),
            oldLayout = from, newLayout = to,
            srcStageMask = VkPipelineStageFlags2.AllCommands, srcAccessMask = VkAccessFlags2.MemoryWrite | VkAccessFlags2.MemoryRead,
            dstStageMask = VkPipelineStageFlags2.AllCommands, dstAccessMask = VkAccessFlags2.MemoryWrite | VkAccessFlags2.MemoryRead,
            srcQueueFamilyIndex = Vulkan.VK_QUEUE_FAMILY_IGNORED, dstQueueFamilyIndex = Vulkan.VK_QUEUE_FAMILY_IGNORED,
        };
        var dependency = new VkDependencyInfo { imageMemoryBarrierCount = 1, pImageMemoryBarriers = &barrier };
        api.vkCmdPipelineBarrier2(commands, &dependency);
    }

    private static void Check(VkResult result, string operation)
    {
        if (result != VkResult.Success)
            throw new InvalidOperationException($"Could not {operation}: {result}.");
    }
}
