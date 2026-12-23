using System;
using Vortice.Vulkan;

namespace SE2VK;

/// <summary>
/// SE2VK_PRESENT_READBACK=1: reads back the presented swapchain image and the game's final image in the same
/// submission, then compares every pixel. Same-size frames must match within 1 code value (8-bit SDR) or
/// 2 code values (10-bit PQ, against a CPU encode of the source).
/// </summary>
internal sealed unsafe class GameVulkanPresentCheck(VkContext context, Action<string> log)
{
    internal static readonly bool Enabled = Environment.GetEnvironmentVariable("SE2VK_PRESENT_READBACK") == "1";
    private VkBuffer _buffer;
    private VkDeviceMemory _memory;
    private ulong _size;
    private VulkanBackbuffer _target;
    private VulkanPresentSource _source;
    private bool _recorded;

    private VkDeviceApi Api => context.DeviceApi;

    internal Action<VkCommandBuffer, VulkanBackbuffer> Arm(VulkanPresentSource source, VkImageLayout sourceLayout, VkImageLayout targetLayout,
        float paperWhite)
    {
        _source = source;
        _paperWhite = paperWhite;
        return (commands, target) =>
        {
            _target = target;
            if (target.Extent.width != source.Extent.width || target.Extent.height != source.Extent.height)
            {
                log($"Present readback skipped: {source.Extent.width}×{source.Extent.height} scales to " +
                    $"{target.Extent.width}×{target.Extent.height}.");
                return;
            }
            ulong pixels = (ulong)source.Extent.width * source.Extent.height * 4;
            Allocate(pixels * 2);
            Barrier(commands, target.Image, targetLayout, VkImageLayout.TransferSrcOptimal);
            Barrier(commands, source.Image, sourceLayout, VkImageLayout.TransferSrcOptimal);
            Copy(commands, target.Image, 0);
            Copy(commands, source.Image, pixels);
            Barrier(commands, source.Image, VkImageLayout.TransferSrcOptimal, sourceLayout);
            Barrier(commands, target.Image, VkImageLayout.TransferSrcOptimal, targetLayout);
            _recorded = true;
        };
    }

    private float _paperWhite;

    /// <summary>
    /// Encodes the source into an offscreen HDR10 image with <paramref name="encode"/> and compares it with a CPU
    /// encode. This tests the PQ path even when the swapchain cannot use HDR10 color spaces.
    /// </summary>
    internal void VerifyPq(GameVulkanHdrEncode encode, VulkanPresentSource source, VkImageLayout sourceLayout, VkQueue queue,
        uint family, float paperWhite)
    {
        _source = source;
        _paperWhite = paperWhite;
        VkImage image = default;
        VkDeviceMemory memory = default;
        VkImageView view = default;
        VkCommandPool pool = default;
        try
        {
            var info = new VkImageCreateInfo
            {
                imageType = VkImageType.Image2D, format = VkFormat.A2B10G10R10UnormPack32,
                extent = new VkExtent3D(source.Extent.width, source.Extent.height, 1), mipLevels = 1, arrayLayers = 1,
                samples = VkSampleCountFlags.Count1, tiling = VkImageTiling.Optimal,
                usage = VkImageUsageFlags.ColorAttachment | VkImageUsageFlags.TransferSrc,
            };
            Check(Api.vkCreateImage(context.Device, &info, null, out image), "create the PQ check image");
            Api.vkGetImageMemoryRequirements(context.Device, image, out VkMemoryRequirements requirements);
            var allocation = new VkMemoryAllocateInfo
            {
                allocationSize = requirements.size,
                memoryTypeIndex = context.FindMemoryType(requirements.memoryTypeBits, VkMemoryPropertyFlags.DeviceLocal),
            };
            Check(Api.vkAllocateMemory(context.Device, &allocation, null, out memory), "allocate the PQ check image");
            Check(Api.vkBindImageMemory(context.Device, image, memory, 0), "bind the PQ check image");
            var viewInfo = new VkImageViewCreateInfo
            {
                image = image, viewType = VkImageViewType.Image2D, format = VkFormat.A2B10G10R10UnormPack32,
                subresourceRange = new VkImageSubresourceRange(VkImageAspectFlags.Color, 0, 1, 0, 1),
            };
            Check(Api.vkCreateImageView(context.Device, &viewInfo, null, out view), "create the PQ check view");
            var poolInfo = new VkCommandPoolCreateInfo { flags = VkCommandPoolCreateFlags.Transient, queueFamilyIndex = family };
            Check(Api.vkCreateCommandPool(context.Device, &poolInfo, null, out pool), "create the PQ check pool");
            var allocate = new VkCommandBufferAllocateInfo { commandPool = pool, commandBufferCount = 1 };
            VkCommandBuffer commands;
            Check(Api.vkAllocateCommandBuffers(context.Device, &allocate, &commands), "allocate the PQ check commands");
            var begin = new VkCommandBufferBeginInfo { flags = VkCommandBufferUsageFlags.OneTimeSubmit };
            Check(Api.vkBeginCommandBuffer(commands, &begin), "begin the PQ check commands");
            var target = new VulkanBackbuffer(image, view, source.Extent,
                new VkSurfaceFormatKHR { format = VkFormat.A2B10G10R10UnormPack32, colorSpace = VkColorSpaceKHR.Hdr10St2084EXT });
            Barrier(commands, image, VkImageLayout.Undefined, VkImageLayout.ColorAttachmentOptimal);
            Barrier(commands, source.Image, sourceLayout, VkImageLayout.ShaderReadOnlyOptimal);
            encode.Record(commands, target, source);
            Barrier(commands, source.Image, VkImageLayout.ShaderReadOnlyOptimal, sourceLayout);
            Arm(source, sourceLayout, VkImageLayout.ColorAttachmentOptimal, paperWhite)(commands, target);
            Check(Api.vkEndCommandBuffer(commands), "end the PQ check commands");
            var command = new VkCommandBufferSubmitInfo { commandBuffer = commands };
            var submit = new VkSubmitInfo2 { commandBufferInfoCount = 1, pCommandBufferInfos = &command };
            Check(Api.vkQueueSubmit2(queue, 1, &submit, default), "submit the PQ check");
            Finish(queue);
        }
        finally
        {
            Api.vkDestroyCommandPool(context.Device, pool, null);
            Api.vkDestroyImageView(context.Device, view, null);
            Api.vkDestroyImage(context.Device, image, null);
            Api.vkFreeMemory(context.Device, memory, null);
        }
    }

    /// <summary>Call after the frame was submitted, with the queue lock still held.</summary>
    internal void Finish(VkQueue queue)
    {
        if (!_recorded)
            return;
        _recorded = false;
        try
        {
            if (Api.vkQueueWaitIdle(queue) != VkResult.Success)
                throw new InvalidOperationException("Could not wait for the present readback.");
            void* mapped;
            if (Api.vkMapMemory(context.Device, _memory, 0, _size, 0, &mapped) != VkResult.Success)
                throw new InvalidOperationException("Could not map the present readback.");
            try { Compare((uint*)mapped, (byte*)mapped + _size / 2); }
            finally { Api.vkUnmapMemory(context.Device, _memory); }
        }
        finally
        {
            Release();
        }
    }

    private void Compare(uint* presented, byte* source)
    {
        VkFormat format = _target.Format.format;
        bool pq = _target.Format.colorSpace == VkColorSpaceKHR.Hdr10St2084EXT;
        bool bgr = format is VkFormat.B8G8R8A8Unorm or VkFormat.B8G8R8A8Srgb;
        bool sourceBgr = _source.Format is VkFormat.B8G8R8A8Unorm or VkFormat.B8G8R8A8Srgb;
        int tolerance = pq ? 2 : 1, worst = 0;
        long mismatched = 0, count = (long)_source.Extent.width * _source.Extent.height;
        for (long i = 0; i < count; i++)
        {
            byte* s = source + i * 4;
            uint p = presented[i];
            for (int c = 0; c < 3; c++)
            {
                int expected, actual;
                if (pq)
                {
                    expected = EncodePq(s, sourceBgr, c);
                    actual = (int)((p >> (10 * c)) & 0x3FF);
                }
                else
                {
                    expected = s[sourceBgr ? 2 - c : c];
                    actual = (int)((p >> (8 * (bgr ? 2 - c : c))) & 0xFF);
                }
                int difference = Math.Abs(expected - actual);
                worst = Math.Max(worst, difference);
                if (difference > tolerance)
                    mismatched++;
            }
        }
        log($"Present readback {_target.Extent.width}×{_target.Extent.height} {format}/{_target.Format.colorSpace} " +
            $"from {_source.Format}: {count * 3 - mismatched} of {count * 3} channels within {tolerance}, largest difference {worst}" +
            (mismatched == 0 ? "." : $", {mismatched} channels outside. FAILED."));
    }

    private int EncodePq(byte* s, bool bgr, int channel)
    {
        Span<double> linear = stackalloc double[3];
        for (int c = 0; c < 3; c++)
        {
            double v = s[bgr ? 2 - c : c] / 255.0;
            linear[c] = v <= 0.04045 ? v / 12.92 : Math.Pow((v + 0.055) / 1.055, 2.4);
        }
        ReadOnlySpan<double> row = channel switch
        {
            0 => [0.6274, 0.3293, 0.0433],
            1 => [0.0691, 0.9195, 0.0114],
            _ => [0.0164, 0.0880, 0.8956],
        };
        double l = Math.Clamp((row[0] * linear[0] + row[1] * linear[1] + row[2] * linear[2]) * _paperWhite / 10000, 0, 1);
        double y = Math.Pow(l, 0.1593017578125);
        return (int)Math.Round(Math.Pow((0.8359375 + 18.8515625 * y) / (1 + 18.6875 * y), 78.84375) * 1023);
    }

    private void Copy(VkCommandBuffer commands, VkImage image, ulong offset)
    {
        var region = new VkBufferImageCopy2
        {
            bufferOffset = offset, imageSubresource = new VkImageSubresourceLayers(VkImageAspectFlags.Color, 0, 0, 1),
            imageExtent = new VkExtent3D(_source.Extent.width, _source.Extent.height, 1),
        };
        var info = new VkCopyImageToBufferInfo2
        {
            srcImage = image, srcImageLayout = VkImageLayout.TransferSrcOptimal, dstBuffer = _buffer,
            regionCount = 1, pRegions = &region,
        };
        Api.vkCmdCopyImageToBuffer2(commands, &info);
    }

    private void Barrier(VkCommandBuffer commands, VkImage image, VkImageLayout from, VkImageLayout to)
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
        Api.vkCmdPipelineBarrier2(commands, &dependency);
    }

    private void Allocate(ulong size)
    {
        Release();
        _size = size;
        var info = new VkBufferCreateInfo { size = size, usage = VkBufferUsageFlags.TransferDst };
        Check(Api.vkCreateBuffer(context.Device, &info, null, out _buffer), "create the present readback buffer");
        Api.vkGetBufferMemoryRequirements(context.Device, _buffer, out VkMemoryRequirements requirements);
        var allocation = new VkMemoryAllocateInfo
        {
            allocationSize = requirements.size,
            memoryTypeIndex = context.FindMemoryType(requirements.memoryTypeBits,
                VkMemoryPropertyFlags.HostVisible | VkMemoryPropertyFlags.HostCoherent),
        };
        Check(Api.vkAllocateMemory(context.Device, &allocation, null, out _memory), "allocate the present readback");
        Check(Api.vkBindBufferMemory(context.Device, _buffer, _memory, 0), "bind the present readback");
    }

    private void Release()
    {
        Api.vkDestroyBuffer(context.Device, _buffer, null);
        Api.vkFreeMemory(context.Device, _memory, null);
        _buffer = default;
        _memory = default;
    }

    private static void Check(VkResult result, string operation)
    {
        if (result != VkResult.Success)
            throw new InvalidOperationException($"Could not {operation}: {result}.");
    }
}
