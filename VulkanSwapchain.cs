using System;
using System.Linq;
using Vortice.Vulkan;

namespace SE2VK;

internal readonly record struct VulkanBackbuffer(VkImage Image, VkImageView View, VkExtent2D Extent, VkSurfaceFormatKHR Format);
internal readonly record struct VulkanPresentSource(VkImage Image, VkExtent2D Extent, VkFormat Format);

/// <summary>How presentation waits for the display. Each value lists fallbacks in <see cref="VulkanSwapchain"/>.</summary>
internal enum PresentPacing { VSync, Adaptive, Immediate, Mailbox }

/// <summary>Owns presentation resources for a native Vulkan surface. Used on the render thread.</summary>
internal sealed unsafe class VulkanSwapchain : IDisposable
{
    private const int FramesInFlight = 2;
    private readonly VkContext _context;
    private readonly Action<string> _log;
    private readonly Frame[] _frames = new Frame[FramesInFlight];
    private VkCommandPool _pool;
    private Chain _chain;
    private int _frameIndex;
    private (int Width, int Height, PresentPacing Pacing, bool Hdr, VkFormat SourceFormat) _configuration;
    private bool _stale = true;
    private bool _faulted;
    private bool _disposed;

    internal int Generation { get; private set; }
    private int _lastScalingGeneration = -1;
    internal VkExtent2D Extent => _chain?.Extent ?? default;
    internal VkSurfaceFormatKHR Format => _chain?.Format ?? default;
    internal VkPresentModeKHR PresentMode => _chain?.PresentMode ?? VkPresentModeKHR.Fifo;
    private readonly bool _presentWait;
    private readonly VkSurfaceKHR _surface;
    private VkDeviceApi Api => _context.DeviceApi;
    private VkDevice Device => _context.Device;

    /// <param name="surface">The window surface, when it is not <see cref="VkContext.Surface"/>. The caller keeps ownership.</param>
    internal VulkanSwapchain(VkContext context, Action<string> log, VkSurfaceKHR surface = default)
    {
        _surface = surface.Handle != 0 ? surface : context.Surface;
        if (_surface.Handle == 0 || !context.HasExtension("VK_KHR_swapchain"))
            throw new ArgumentException("A Vulkan presentation surface and VK_KHR_swapchain are required.", nameof(context));
        _context = context;
        _log = log ?? (_ => { });
        _presentWait = context.HasExtension("VK_KHR_present_id") && context.HasExtension("VK_KHR_present_wait");
        try
        {
            var poolInfo = new VkCommandPoolCreateInfo
            {
                flags = VkCommandPoolCreateFlags.ResetCommandBuffer,
                queueFamilyIndex = context.GraphicsFamily,
            };
            Check(Api.vkCreateCommandPool(Device, &poolInfo, null, out _pool), "create presentation command pool");
            var allocateInfo = new VkCommandBufferAllocateInfo { commandPool = _pool, commandBufferCount = FramesInFlight };
            var commands = stackalloc VkCommandBuffer[FramesInFlight];
            Check(Api.vkAllocateCommandBuffers(Device, &allocateInfo, commands), "allocate presentation commands");
            for (int i = 0; i < _frames.Length; i++)
            {
                _frames[i].Commands = commands[i];
                var semaphoreInfo = new VkSemaphoreCreateInfo();
                Check(Api.vkCreateSemaphore(Device, &semaphoreInfo, null, out _frames[i].Acquire), "create image acquisition semaphore");
                var fenceInfo = new VkFenceCreateInfo();
                Check(Api.vkCreateFence(Device, &fenceInfo, null, out _frames[i].Submitted), "create frame submission fence");
            }
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    internal bool DrawFrame(int width, int height, bool vsync, bool hdr, Action<VkCommandBuffer, VulkanBackbuffer> record)
        => RenderFrame(width, height, Pacing(vsync), hdr, VkFormat.Undefined, VkImageLayout.ColorAttachmentOptimal, record);

    /// <summary>Copies an already prepared same-format source in TRANSFER_SRC layout into the acquired image.</summary>
    internal bool CopyFrame(int width, int height, bool vsync, bool hdr, Func<VkCommandBuffer, VulkanBackbuffer, VulkanPresentSource> record)
    {
        ArgumentNullException.ThrowIfNull(record);
        return RenderFrame(width, height, Pacing(vsync), hdr, VkFormat.Undefined, VkImageLayout.TransferDstOptimal, (commands, destination) =>
        {
            var source = record(commands, destination);
            if (source.Image.Handle == 0 || source.Image == destination.Image ||
                source.Format != destination.Format.format ||
                source.Extent.width != destination.Extent.width || source.Extent.height != destination.Extent.height)
                throw new InvalidOperationException("The present source must be a separate image with the swapchain extent and format.");
            CopyImage(commands, source, destination.Image);
        });
    }

    /// <summary>
    /// Presents an SDR render result from another producer. <paramref name="wait"/> is an optional timeline
    /// semaphore value the copy waits for. <paramref name="sourceFamily"/> is
    /// <see cref="Vulkan.VK_QUEUE_FAMILY_EXTERNAL"/> for an image another API writes.
    /// </summary>
    internal bool PresentImage(int width, int height, PresentPacing pacing, VulkanPresentSource source, VkImageLayout sourceLayout,
        VkSemaphore wait = default, ulong waitValue = 0, uint sourceFamily = Vulkan.VK_QUEUE_FAMILY_IGNORED)
    {
        if (source.Image.Handle == 0 || source.Extent.width == 0 || source.Extent.height == 0 ||
            !IsSdrFrameFormat(source.Format) || sourceLayout is VkImageLayout.Undefined or VkImageLayout.PresentSrcKHR)
            throw new ArgumentException("The present source must contain an SDR render result and a usable Vulkan layout.", nameof(source));
        return RenderFrame(width, height, pacing, false, source.Format, VkImageLayout.TransferDstOptimal, (commands, destination) =>
        {
            SourceBarrier(commands, source.Image, sourceLayout, restore: false, sourceFamily);
            if (source.Format == destination.Format.format &&
                source.Extent.width == destination.Extent.width && source.Extent.height == destination.Extent.height)
                CopyImage(commands, source, destination.Image);
            else
                BlitImage(commands, source, destination);
            SourceBarrier(commands, source.Image, sourceLayout, restore: true, sourceFamily);
        }, source.Image, wait, waitValue);
    }

    /// <summary>
    /// Requests an HDR10 swapchain and lets <paramref name="draw"/> render <paramref name="source"/> into it as a color
    /// attachment. The swapchain falls back to SDR when the surface has no HDR10 format; the backbuffer passed to
    /// <paramref name="draw"/> says which one it got.
    /// </summary>
    internal bool EncodeImage(int width, int height, PresentPacing pacing, VulkanPresentSource source, VkImageLayout sourceLayout,
        Action<VkCommandBuffer, VulkanBackbuffer> draw)
    {
        if (source.Image.Handle == 0 || sourceLayout is VkImageLayout.Undefined or VkImageLayout.PresentSrcKHR)
            throw new ArgumentException("The encode source must be an image in a usable Vulkan layout.", nameof(source));
        return RenderFrame(width, height, pacing, true, VkFormat.Undefined, VkImageLayout.ColorAttachmentOptimal, (commands, destination) =>
        {
            SourceBarrier(commands, source.Image, sourceLayout, restore: false, Vulkan.VK_QUEUE_FAMILY_IGNORED, VkImageLayout.ShaderReadOnlyOptimal);
            draw(commands, destination);
            SourceBarrier(commands, source.Image, sourceLayout, restore: true, Vulkan.VK_QUEUE_FAMILY_IGNORED, VkImageLayout.ShaderReadOnlyOptimal);
        }, source.Image);
    }

    /// <summary>False when the instance lacks VK_EXT_swapchain_colorspace, so only sRGB color spaces are legal.</summary>
    internal bool HdrColorSpaces { get; init; } = true;

    /// <summary>Test hook recorded after the frame's draw, while the backbuffer is still writable and readable.</summary>
    internal Action<VkCommandBuffer, VulkanBackbuffer> AfterRecord { get; set; }

    /// <summary>Mastering metadata sent with HDR10 swapchains. Takes effect at the next swapchain creation.</summary>
    internal VkHdrMetadataEXT HdrMetadata { get; set; } = DefaultHdrMetadata(1000, 203);

    internal static VkHdrMetadataEXT DefaultHdrMetadata(float peakNits, float contentNits) => new()
    {
        // BT.2020 primaries and D65 white.
        displayPrimaryRed = Xy(0.708f, 0.292f), displayPrimaryGreen = Xy(0.170f, 0.797f),
        displayPrimaryBlue = Xy(0.131f, 0.046f), whitePoint = Xy(0.3127f, 0.3290f),
        maxLuminance = peakNits, minLuminance = 0.0001f,
        maxContentLightLevel = contentNits, maxFrameAverageLightLevel = contentNits,
    };

    private static VkXYColorEXT Xy(float x, float y) => new() { x = x, y = y };

    private static PresentPacing Pacing(bool vsync) => vsync ? PresentPacing.VSync : PresentPacing.Mailbox;

    private bool RenderFrame(int width, int height, PresentPacing pacing, bool hdr, VkFormat sourceFormat, VkImageLayout targetLayout,
        Action<VkCommandBuffer, VulkanBackbuffer> record, VkImage sourceImage = default, VkSemaphore wait = default, ulong waitValue = 0)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(record);
        hdr &= HdrColorSpaces;
        if (_faulted)
            throw new InvalidOperationException("The Vulkan presentation path faulted and must be disposed.");
        if (width <= 0 || height <= 0)
        {
            _stale = true;
            return false;
        }

        try
        {
            if ((_stale || _configuration != (width, height, pacing, hdr, sourceFormat)) &&
                !Recreate(width, height, pacing, hdr, sourceFormat))
                return false;
            bool transfer = targetLayout == VkImageLayout.TransferDstOptimal;
            if (transfer && !_chain.CanCopy)
                throw new NotSupportedException("The Vulkan surface does not support transfer writes into its swapchain.");
            VkPipelineStageFlags2 stage = transfer ? VkPipelineStageFlags2.AllTransfer : VkPipelineStageFlags2.ColorAttachmentOutput;
            VkAccessFlags2 access = transfer ? VkAccessFlags2.TransferWrite : VkAccessFlags2.ColorAttachmentWrite;

            ref Frame frame = ref _frames[_frameIndex];
            WaitSubmission(ref frame);
            uint imageIndex;
            VkResult acquire = Api.vkAcquireNextImageKHR(Device, _chain.Handle, 100_000_000, frame.Acquire, default, &imageIndex);
            if (acquire == VkResult.ErrorOutOfDateKHR)
            {
                _stale = true;
                return false;
            }
            if (acquire is VkResult.Timeout or VkResult.NotReady)
                return false;
            if (acquire == VkResult.SuboptimalKHR)
                _stale = true;
            else
                Check(acquire, "acquire swapchain image");

            ref Image image = ref _chain.Images[imageIndex];
            WaitPresent(ref image);
            Record(frame.Commands, image, targetLayout, stage, access, record);
            Submit(ref frame, image.PresentReady, stage, wait, waitValue);
            frame.Source = sourceImage;
            _frameIndex = (_frameIndex + 1) % _frames.Length;
            return Present(ref image, imageIndex);
        }
        catch
        {
            // After an aborted acquire/record/submit sequence the binary semaphores cannot be reused.
            _faulted = true;
            throw;
        }
    }

    /// <summary>
    /// Blocks until at most <paramref name="frames"/> earlier presentations are still waiting for the display.
    /// Call it outside the queue lock. A timeout just lets the frame through, because a hidden Wayland window
    /// may never be displayed.
    /// </summary>
    internal void WaitForLatency(int frames, ulong timeoutNs = 100_000_000)
    {
        var chain = _chain;
        if (!_presentWait || chain == null || frames <= 0 || chain.PresentId < (ulong)frames || _faulted || _disposed)
            return;
        VkResult result = Api.vkWaitForPresentKHR(Device, chain.Handle, chain.PresentId + 1 - (ulong)frames, timeoutNs);
        if (result is VkResult.ErrorOutOfDateKHR or VkResult.ErrorSurfaceLostKHR)
            _stale = true;
        else if (result is not (VkResult.Success or VkResult.Timeout or VkResult.SuboptimalKHR))
            Check(result, "wait for presentation");
    }

    internal void WaitForSource(VkImage source)
    {
        foreach (ref Frame frame in _frames.AsSpan())
            if (frame.Source == source)
                WaitSubmission(ref frame);
    }

    private bool Recreate(int width, int height, PresentPacing pacing, bool hdr, VkFormat sourceFormat)
    {
        var instance = _context.InstanceApi;
        var device = _context.PhysicalDevice;
        var surface = _surface;
        VkSurfaceCapabilitiesKHR caps;
        Check(instance.vkGetPhysicalDeviceSurfaceCapabilitiesKHR(device, surface, &caps), "get surface capabilities");
        VkExtent2D extent = caps.currentExtent.width != uint.MaxValue ? caps.currentExtent : new VkExtent2D(
            Math.Clamp((uint)width, caps.minImageExtent.width, caps.maxImageExtent.width),
            Math.Clamp((uint)height, caps.minImageExtent.height, caps.maxImageExtent.height));
        if (extent.width == 0 || extent.height == 0)
            return false;
        if ((caps.supportedUsageFlags & VkImageUsageFlags.ColorAttachment) == 0)
            throw new NotSupportedException("The Vulkan surface does not support color attachments.");

        var formats = GetSurfaceFormats();
        var modes = GetPresentModes();
        if (Generation == 0)
            _log($"Surface modes: {string.Join(", ", modes)}. Formats: " +
                string.Join(", ", formats.Select(item => $"{item.format}/{item.colorSpace}")));
        VkSurfaceFormatKHR format = ChooseFormat(formats, hdr, sourceFormat);
        VkPresentModeKHR mode = ChooseMode(modes, pacing);
        uint requestedImages = Math.Max(caps.minImageCount, FramesInFlight + 1);
        if (caps.maxImageCount != 0)
            requestedImages = Math.Min(requestedImages, caps.maxImageCount);
        VkCompositeAlphaFlagsKHR alphaModes = caps.supportedCompositeAlpha;
        VkCompositeAlphaFlagsKHR alpha = new[]
        {
            VkCompositeAlphaFlagsKHR.Opaque, VkCompositeAlphaFlagsKHR.PreMultiplied,
            VkCompositeAlphaFlagsKHR.PostMultiplied, VkCompositeAlphaFlagsKHR.Inherit,
        }.First(value => (alphaModes & value) != 0);
        bool splitQueues = _context.GraphicsFamily != _context.PresentFamily;
        var families = stackalloc uint[] { _context.GraphicsFamily, _context.PresentFamily };
        bool canCopy = (caps.supportedUsageFlags & VkImageUsageFlags.TransferDst) != 0;
        var createInfo = new VkSwapchainCreateInfoKHR
        {
            surface = surface, minImageCount = requestedImages,
            imageFormat = format.format, imageColorSpace = format.colorSpace, imageExtent = extent,
            imageArrayLayers = 1, imageUsage = VkImageUsageFlags.ColorAttachment | (canCopy ? VkImageUsageFlags.TransferDst : 0) |
                (caps.supportedUsageFlags & VkImageUsageFlags.TransferSrc),
            imageSharingMode = splitQueues ? VkSharingMode.Concurrent : VkSharingMode.Exclusive,
            queueFamilyIndexCount = splitQueues ? 2u : 0, pQueueFamilyIndices = splitQueues ? families : null,
            preTransform = caps.currentTransform, compositeAlpha = alpha, presentMode = mode, clipped = true,
            oldSwapchain = _chain?.Handle ?? default,
        };
        var next = new Chain { Extent = extent, Format = format, PresentMode = mode, CanCopy = canCopy };
        try
        {
            Check(Api.vkCreateSwapchainKHR(Device, &createInfo, null, out next.Handle), "create Vulkan swapchain");
            CreateImages(next);
            RetireChain();
            _chain = next;
        }
        catch
        {
            DestroyChain(next);
            throw;
        }
        if (format.colorSpace == VkColorSpaceKHR.Hdr10St2084EXT && _context.HasExtension("VK_EXT_hdr_metadata"))
        {
            VkSwapchainKHR handle = next.Handle;
            VkHdrMetadataEXT metadata = HdrMetadata;
            Api.vkSetHdrMetadataEXT(Device, 1, &handle, &metadata);
            _log($"HDR10 metadata: peak {metadata.maxLuminance} nits, content light level {metadata.maxContentLightLevel} nits.");
        }
        _configuration = (width, height, pacing, hdr, sourceFormat);
        _stale = false;
        Generation++;
        _log($"Vulkan swapchain {Generation}: {extent.width}×{extent.height}, {format.format}, {format.colorSpace}, {mode}, {next.Images.Length} images.");
        return true;
    }

    private VkPresentModeKHR ChooseMode(VkPresentModeKHR[] modes, PresentPacing pacing)
    {
        VkPresentModeKHR[] order = pacing switch
        {
            PresentPacing.Immediate => [VkPresentModeKHR.Immediate, VkPresentModeKHR.Mailbox],
            PresentPacing.Mailbox => [VkPresentModeKHR.Mailbox],
            // Latest-ready FIFO never tears and shows the newest finished frame, which suits variable refresh.
            PresentPacing.Adaptive => _context.HasExtension("VK_KHR_present_mode_fifo_latest_ready") ||
                _context.HasExtension("VK_EXT_present_mode_fifo_latest_ready")
                ? [VkPresentModeKHR.FifoLatestReady, VkPresentModeKHR.Mailbox] : [VkPresentModeKHR.Mailbox],
            _ => [],
        };
        foreach (var mode in order)
            if (modes.Contains(mode))
                return mode;
        return VkPresentModeKHR.Fifo;
    }

    private VkSurfaceFormatKHR[] GetSurfaceFormats()
    {
        uint count = 0;
        var instance = _context.InstanceApi;
        Check(instance.vkGetPhysicalDeviceSurfaceFormatsKHR(_context.PhysicalDevice, _surface, &count, null), "count surface formats");
        var formats = new VkSurfaceFormatKHR[count];
        fixed (VkSurfaceFormatKHR* p = formats)
            Check(instance.vkGetPhysicalDeviceSurfaceFormatsKHR(_context.PhysicalDevice, _surface, &count, p), "get surface formats");
        return formats;
    }

    private VkPresentModeKHR[] GetPresentModes()
    {
        uint count = 0;
        var instance = _context.InstanceApi;
        Check(instance.vkGetPhysicalDeviceSurfacePresentModesKHR(_context.PhysicalDevice, _surface, &count, null), "count surface present modes");
        var modes = new VkPresentModeKHR[count];
        fixed (VkPresentModeKHR* p = modes)
            Check(instance.vkGetPhysicalDeviceSurfacePresentModesKHR(_context.PhysicalDevice, _surface, &count, p), "get surface present modes");
        return modes;
    }

    private static VkSurfaceFormatKHR ChooseFormat(VkSurfaceFormatKHR[] formats, bool hdr, VkFormat sourceFormat)
    {
        if (formats.Length == 1 && formats[0].format == VkFormat.Undefined)
            return new VkSurfaceFormatKHR
            {
                format = sourceFormat == VkFormat.Undefined ? VkFormat.B8G8R8A8Srgb : sourceFormat,
                colorSpace = formats[0].colorSpace,
            };
        if (sourceFormat != VkFormat.Undefined)
        {
            foreach (var item in formats)
                if (item.colorSpace == VkColorSpaceKHR.SrgbNonLinear && item.format == sourceFormat)
                    return item;
            foreach (var item in formats)
                if (item.colorSpace == VkColorSpaceKHR.SrgbNonLinear &&
                    IsSdrFrameFormat(item.format) && IsSrgb(item.format) == IsSrgb(sourceFormat))
                    return item;
            throw new NotSupportedException($"The surface has no compatible SDR format for {sourceFormat}.");
        }
        if (hdr)
        {
            foreach (var item in formats)
                if (item.colorSpace == VkColorSpaceKHR.Hdr10St2084EXT &&
                    item.format is VkFormat.A2B10G10R10UnormPack32 or VkFormat.A2R10G10B10UnormPack32)
                    return item;
        }
        foreach (var item in formats)
            if (item.colorSpace == VkColorSpaceKHR.SrgbNonLinear &&
                item.format is VkFormat.B8G8R8A8Srgb or VkFormat.R8G8B8A8Srgb)
                return item;
        foreach (var item in formats)
            if (item.colorSpace == VkColorSpaceKHR.SrgbNonLinear)
                return item;
        throw new NotSupportedException("The surface has no supported SDR or requested HDR presentation format.");
    }

    internal static bool IsSdrFrameFormat(VkFormat format) =>
        format is VkFormat.R8G8B8A8Srgb or VkFormat.B8G8R8A8Srgb or VkFormat.R8G8B8A8Unorm or VkFormat.B8G8R8A8Unorm;

    private static bool IsSrgb(VkFormat format) => format is VkFormat.R8G8B8A8Srgb or VkFormat.B8G8R8A8Srgb;

    private void CopyImage(VkCommandBuffer commands, VulkanPresentSource source, VkImage destination)
    {
        var layers = new VkImageSubresourceLayers(VkImageAspectFlags.Color, 0, 0, 1);
        var region = new VkImageCopy2
        {
            srcSubresource = layers, dstSubresource = layers,
            extent = new VkExtent3D(source.Extent.width, source.Extent.height, 1),
        };
        var info = new VkCopyImageInfo2
        {
            srcImage = source.Image, dstImage = destination,
            srcImageLayout = VkImageLayout.TransferSrcOptimal, dstImageLayout = VkImageLayout.TransferDstOptimal,
            regionCount = 1, pRegions = &region,
        };
        Api.vkCmdCopyImage2(commands, &info);
    }

    private void BlitImage(VkCommandBuffer commands, VulkanPresentSource source, VulkanBackbuffer destination)
    {
        var instance = _context.InstanceApi;
        instance.vkGetPhysicalDeviceFormatProperties(_context.PhysicalDevice, source.Format, out VkFormatProperties srcProperties);
        instance.vkGetPhysicalDeviceFormatProperties(_context.PhysicalDevice, destination.Format.format, out VkFormatProperties dstProperties);
        if ((srcProperties.optimalTilingFeatures & VkFormatFeatureFlags.BlitSrc) == 0 ||
            (dstProperties.optimalTilingFeatures & VkFormatFeatureFlags.BlitDst) == 0)
            throw new NotSupportedException($"Cannot blit {source.Format} to {destination.Format.format}.");
        var layers = new VkImageSubresourceLayers(VkImageAspectFlags.Color, 0, 0, 1);
        var blit = new VkImageBlit { srcSubresource = layers, dstSubresource = layers };
        blit.srcOffsets[1] = new VkOffset3D((int)source.Extent.width, (int)source.Extent.height, 1);
        blit.dstOffsets[1] = new VkOffset3D((int)destination.Extent.width, (int)destination.Extent.height, 1);
        bool scaling = source.Extent.width != destination.Extent.width || source.Extent.height != destination.Extent.height;
        var filter = scaling && (srcProperties.optimalTilingFeatures & VkFormatFeatureFlags.SampledImageFilterLinear) != 0
            ? VkFilter.Linear : VkFilter.Nearest;
        if (scaling && _lastScalingGeneration != Generation)
        {
            _lastScalingGeneration = Generation;
            _log($"Vulkan presentation scales {source.Extent.width}×{source.Extent.height} to " +
                $"{destination.Extent.width}×{destination.Extent.height} using {filter} filtering.");
        }
        Api.vkCmdBlitImage(commands, source.Image, VkImageLayout.TransferSrcOptimal,
            destination.Image, VkImageLayout.TransferDstOptimal, 1, &blit, filter);
    }

    private void SourceBarrier(VkCommandBuffer commands, VkImage image, VkImageLayout layout, bool restore, uint family,
        VkImageLayout use = VkImageLayout.TransferSrcOptimal)
    {
        bool external = family != Vulkan.VK_QUEUE_FAMILY_IGNORED;
        bool shader = use == VkImageLayout.ShaderReadOnlyOptimal;
        VkPipelineStageFlags2 useStage = shader ? VkPipelineStageFlags2.FragmentShader : VkPipelineStageFlags2.AllTransfer;
        VkAccessFlags2 useAccess = shader ? VkAccessFlags2.ShaderSampledRead : VkAccessFlags2.TransferRead;
        var barrier = new VkImageMemoryBarrier2
        {
            image = image, subresourceRange = ColorRange,
            oldLayout = restore ? use : layout,
            newLayout = restore ? layout : use,
            srcStageMask = restore ? useStage : VkPipelineStageFlags2.AllCommands,
            srcAccessMask = restore ? useAccess : VkAccessFlags2.MemoryWrite,
            dstStageMask = restore ? VkPipelineStageFlags2.AllCommands : useStage,
            dstAccessMask = restore ? VkAccessFlags2.MemoryRead | VkAccessFlags2.MemoryWrite : useAccess,
            srcQueueFamilyIndex = !external ? Vulkan.VK_QUEUE_FAMILY_IGNORED : restore ? _context.GraphicsFamily : family,
            dstQueueFamilyIndex = !external ? Vulkan.VK_QUEUE_FAMILY_IGNORED : restore ? family : _context.GraphicsFamily,
        };
        var dependency = new VkDependencyInfo { imageMemoryBarrierCount = 1, pImageMemoryBarriers = &barrier };
        Api.vkCmdPipelineBarrier2(commands, &dependency);
    }

    private void CreateImages(Chain chain)
    {
        uint count = 0;
        Check(Api.vkGetSwapchainImagesKHR(Device, chain.Handle, &count, null), "count swapchain images");
        var images = new VkImage[count];
        fixed (VkImage* p = images)
            Check(Api.vkGetSwapchainImagesKHR(Device, chain.Handle, &count, p), "get swapchain images");
        chain.Images = new Image[count];
        for (int i = 0; i < count; i++)
        {
            ref Image image = ref chain.Images[i];
            image.Handle = images[i];
            var viewInfo = new VkImageViewCreateInfo
            {
                image = images[i], format = chain.Format.format, viewType = VkImageViewType.Image2D,
                subresourceRange = ColorRange,
            };
            Check(Api.vkCreateImageView(Device, &viewInfo, null, out image.View), "create swapchain image view");
            var semaphoreInfo = new VkSemaphoreCreateInfo();
            Check(Api.vkCreateSemaphore(Device, &semaphoreInfo, null, out image.PresentReady), "create presentation semaphore");
            if (_context.PresentFences)
            {
                var fenceInfo = new VkFenceCreateInfo();
                Check(Api.vkCreateFence(Device, &fenceInfo, null, out image.Presented), "create presentation retirement fence");
            }
        }
    }

    private void Record(VkCommandBuffer commands, Image image, VkImageLayout targetLayout,
        VkPipelineStageFlags2 stage, VkAccessFlags2 access, Action<VkCommandBuffer, VulkanBackbuffer> record)
    {
        Check(Api.vkResetCommandBuffer(commands, 0), "reset frame command buffer");
        var begin = new VkCommandBufferBeginInfo { flags = VkCommandBufferUsageFlags.OneTimeSubmit };
        Check(Api.vkBeginCommandBuffer(commands, &begin), "begin frame command buffer");
        Transition(commands, image.Handle, targetLayout, stage, access, beforeRendering: true);
        var backbuffer = new VulkanBackbuffer(image.Handle, image.View, _chain.Extent, _chain.Format);
        record(commands, backbuffer);
        AfterRecord?.Invoke(commands, backbuffer);
        Transition(commands, image.Handle, targetLayout, stage, access, beforeRendering: false);
        Check(Api.vkEndCommandBuffer(commands), "end frame command buffer");
    }

    private static VkImageSubresourceRange ColorRange => new(VkImageAspectFlags.Color, 0, 1, 0, 1);

    private void Transition(VkCommandBuffer commands, VkImage image, VkImageLayout targetLayout,
        VkPipelineStageFlags2 stage, VkAccessFlags2 access, bool beforeRendering)
    {
        var barrier = new VkImageMemoryBarrier2
        {
            image = image, subresourceRange = ColorRange,
            oldLayout = beforeRendering ? VkImageLayout.Undefined : targetLayout,
            newLayout = beforeRendering ? targetLayout : VkImageLayout.PresentSrcKHR,
            srcStageMask = stage,
            srcAccessMask = beforeRendering ? 0 : access,
            dstStageMask = beforeRendering ? stage : VkPipelineStageFlags2.None,
            dstAccessMask = beforeRendering ? access : 0,
            srcQueueFamilyIndex = Vulkan.VK_QUEUE_FAMILY_IGNORED, dstQueueFamilyIndex = Vulkan.VK_QUEUE_FAMILY_IGNORED,
        };
        var dependency = new VkDependencyInfo { imageMemoryBarrierCount = 1, pImageMemoryBarriers = &barrier };
        Api.vkCmdPipelineBarrier2(commands, &dependency);
    }

    private void Submit(ref Frame frame, VkSemaphore ready, VkPipelineStageFlags2 waitStage, VkSemaphore wait, ulong waitValue)
    {
        var waits = stackalloc VkSemaphoreSubmitInfo[2];
        waits[0] = new VkSemaphoreSubmitInfo { semaphore = frame.Acquire, stageMask = waitStage };
        waits[1] = new VkSemaphoreSubmitInfo { semaphore = wait, value = waitValue, stageMask = VkPipelineStageFlags2.AllCommands };
        var signal = new VkSemaphoreSubmitInfo { semaphore = ready, stageMask = VkPipelineStageFlags2.AllCommands };
        var command = new VkCommandBufferSubmitInfo { commandBuffer = frame.Commands };
        var info = new VkSubmitInfo2
        {
            waitSemaphoreInfoCount = wait.Handle != 0 ? 2u : 1, pWaitSemaphoreInfos = waits,
            commandBufferInfoCount = 1, pCommandBufferInfos = &command,
            signalSemaphoreInfoCount = 1, pSignalSemaphoreInfos = &signal,
        };
        Check(Api.vkQueueSubmit2(_context.GraphicsQueue, 1, &info, frame.Submitted), "submit Vulkan frame");
        frame.Pending = true;
    }

    private bool Present(ref Image image, uint index)
    {
        VkSwapchainKHR chain = _chain.Handle;
        VkSemaphore ready = image.PresentReady;
        VkFence fence = image.Presented;
        ulong id = _chain.PresentId + 1;
        var presentId = new VkPresentIdKHR { swapchainCount = 1, pPresentIds = &id };
        var retirement = new VkSwapchainPresentFenceInfoKHR { pNext = _presentWait ? &presentId : null, swapchainCount = 1, pFences = &fence };
        var info = new VkPresentInfoKHR
        {
            pNext = fence.Handle != 0 ? &retirement : _presentWait ? &presentId : null,
            waitSemaphoreCount = 1, pWaitSemaphores = &ready,
            swapchainCount = 1, pSwapchains = &chain, pImageIndices = &index,
        };
        VkResult result = Api.vkQueuePresentKHR(_context.PresentQueue, &info);
        // The id is consumed even when the presentation engine rejects the image.
        _chain.PresentId = id;
        if (result is VkResult.Success or VkResult.SuboptimalKHR)
        {
            image.PendingPresent = fence.Handle != 0;
            _stale |= result == VkResult.SuboptimalKHR;
            return true;
        }
        if (result is VkResult.ErrorOutOfDateKHR or VkResult.ErrorSurfaceLostKHR or VkResult.ErrorFullScreenExclusiveModeLostEXT)
        {
            // The presentation engine may reject the image while its queue operations still run.
            image.PendingPresent = fence.Handle != 0;
            _stale = true;
            if (result == VkResult.ErrorOutOfDateKHR)
                return false;
        }
        Check(result, "present Vulkan frame");
        return false;
    }

    private void WaitSubmission(ref Frame frame)
    {
        if (!frame.Pending)
            return;
        VkFence fence = frame.Submitted;
        Check(Api.vkWaitForFences(Device, 1, &fence, true, ulong.MaxValue), "wait for frame submission");
        Check(Api.vkResetFences(Device, 1, &fence), "reset frame fence");
        frame.Pending = false;
        frame.Source = default;
    }

    private void WaitPresent(ref Image image)
    {
        if (!image.PendingPresent)
            return;
        VkFence fence = image.Presented;
        Check(Api.vkWaitForFences(Device, 1, &fence, true, ulong.MaxValue), "wait for presentation retirement");
        Check(Api.vkResetFences(Device, 1, &fence), "reset presentation retirement fence");
        image.PendingPresent = false;
    }

    private void RetireChain()
    {
        if (_chain == null)
            return;
        foreach (ref Frame frame in _frames.AsSpan())
            WaitSubmission(ref frame);
        if (_context.PresentFences)
        {
            foreach (ref Image image in _chain.Images.AsSpan())
                WaitPresent(ref image);
        }
        else
        {
            Check(Api.vkQueueWaitIdle(_context.PresentQueue), "drain presentation queue");
        }
        DestroyChain(_chain);
        _chain = null;
    }

    private void DestroyChain(Chain chain)
    {
        foreach (Image image in chain.Images)
        {
            Api.vkDestroyImageView(Device, image.View);
            Api.vkDestroySemaphore(Device, image.PresentReady);
            Api.vkDestroyFence(Device, image.Presented);
        }
        Api.vkDestroySwapchainKHR(Device, chain.Handle);
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        try
        {
            RetireChain();
        }
        finally
        {
            foreach (Frame frame in _frames)
            {
                Api.vkDestroySemaphore(Device, frame.Acquire);
                Api.vkDestroyFence(Device, frame.Submitted);
            }
            Api.vkDestroyCommandPool(Device, _pool);
        }
    }

    private static void Check(VkResult result, string operation)
    {
        if (result != VkResult.Success)
            throw new InvalidOperationException($"Could not {operation}: {result}.");
    }

    private sealed class Chain
    {
        internal VkSwapchainKHR Handle;
        internal VkSurfaceFormatKHR Format;
        internal VkExtent2D Extent;
        internal VkPresentModeKHR PresentMode;
        internal bool CanCopy;
        internal ulong PresentId;
        internal Image[] Images = Array.Empty<Image>();
    }

    private struct Image
    {
        internal VkImage Handle;
        internal VkImageView View;
        internal VkSemaphore PresentReady;
        internal VkFence Presented;
        internal bool PendingPresent;
    }

    private struct Frame
    {
        internal VkCommandBuffer Commands;
        internal VkSemaphore Acquire;
        internal VkFence Submitted;
        internal VkImage Source;
        internal bool Pending;
    }
}
