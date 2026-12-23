using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;
using SE2VK;
using Vortice.Vulkan;

internal static unsafe class Program
{
    private const string Sdl = "libSDL3.so.0";
    private const uint InitVideo = 0x20;
    private const ulong WindowResizable = 0x20;
    private const ulong WindowHighPixelDensity = 0x2000;
    private const ulong WindowVulkan = 0x10000000;
    private const ulong WindowNotFocusable = 0x80000000;
    private const uint QuitEvent = 0x100;
    private const uint WindowCloseRequestedEvent = 0x210;

    private static int Main()
    {
        nint window = 0;
        try
        {
            if (!SDL_Init(InitVideo))
                throw SdlVulkanSurface.Error("initialize SDL video");
            string driver = Marshal.PtrToStringUTF8(SDL_GetCurrentVideoDriver());
            if (driver != "wayland")
                throw new InvalidOperationException($"Expected an SDL Wayland session, got '{driver}'.");
            window = SDL_CreateWindow("SE2VK native presentation check", 480, 270, WindowResizable | WindowHighPixelDensity | WindowVulkan | WindowNotFocusable);
            if (window == 0)
                throw SdlVulkanSurface.Error("create the test window");

            using var context = SdlVulkanSurface.CreateContext(window, Console.WriteLine);
            using var source = new RenderedFrame(context);
            using var swapchain = new VulkanSwapchain(context, Console.WriteLine);
            Console.WriteLine($"SDL video driver: {driver}. Present fences: {context.PresentFences}.");
            var original = SdlVulkanSurface.GetDrawableSize(window);
            int frames = 0;
            int copied = 0;
            ShowFrames("Initial SDR", true, false);
            ShowFrames("VSync off", false, false);
            ShowFrames("HDR negotiation", true, true);
            Console.WriteLine($"HDR request selected {swapchain.Format.colorSpace}.");

            int beforeResize = swapchain.Generation;
            if (!SDL_SetWindowSize(window, 700, 400))
                throw SdlVulkanSurface.Error("resize the test window");
            var resized = WaitForChange(window, original);
            ShowFrames("Resized SDR", true, false);
            if (swapchain.Generation <= beforeResize || swapchain.Extent.width == (uint)original.Width)
                throw new InvalidOperationException("The swapchain did not adopt the resized window.");

            int beforePause = swapchain.Generation;
            if (swapchain.DrawFrame(0, 0, true, false, (_, _) => throw new InvalidOperationException("Rendered while drawable size was zero.")))
                throw new InvalidOperationException("A frame was presented with no drawable size.");
            ShowFrames("After zero drawable size", true, false);
            if (swapchain.Generation <= beforePause)
                throw new InvalidOperationException("The swapchain was not restored after skipping presentation.");

            if (!SDL_SetWindowFullscreen(window, true))
                throw SdlVulkanSurface.Error("enter fullscreen");
            var fullscreen = WaitForChange(window, resized);
            ShowFrames("Fullscreen SDR", true, false);
            if (!SDL_SetWindowFullscreen(window, false))
                throw SdlVulkanSurface.Error("leave fullscreen");
            WaitForChange(window, fullscreen);
            ShowFrames("Windowed again", true, false);
            using (var encode = new GameVulkanHdrEncode(context))
                if (!GameVulkanHdrCompositeCheck.Run(context, encode, GameVulkanHdrEncode.PaperWhite, Console.WriteLine))
                    throw new InvalidOperationException("The HDR composite did not match the CPU reference.");
            Console.WriteLine($"PASS: {frames} native Vulkan presentations through {swapchain.Generation} swapchain generations, {copied} copied from renderer-owned images.");
            return 0;

            void ShowFrames(string phase, bool vsync, bool hdr)
            {
                int presented = 0;
                var deadline = Stopwatch.StartNew();
                while (presented < 6 && deadline.Elapsed < TimeSpan.FromSeconds(5))
                {
                    Pump();
                    var (width, height) = SdlVulkanSurface.GetDrawableSize(window);
                    bool copy = frames % 2 == 1;
                    swapchain.WaitForLatency(2);
                    source.Color = new VkClearColorValue(0.02f, 0.10f + frames * 0.004f, 0.24f, 1f);
                    bool frame = copy ? swapchain.CopyFrame(width, height, vsync, hdr, source.Record) :
                        swapchain.DrawFrame(width, height, vsync, hdr, Draw);
                    if (frame)
                    {
                        frames++;
                        if (copy) copied++;
                        presented++;
                    }
                    else
                    {
                        Thread.Sleep(5);
                    }
                }
                if (presented < 6)
                    throw new InvalidOperationException($"{phase} presented only {presented} frames.");
                Console.WriteLine($"{phase}: {presented} frames at {swapchain.Extent.width}×{swapchain.Extent.height}.");
            }

            void Draw(VkCommandBuffer commands, VulkanBackbuffer backbuffer) =>
                Clear(context.DeviceApi, commands, backbuffer.View, backbuffer.Extent, source.Color);
        }
        catch (Exception error)
        {
            Console.Error.WriteLine(error);
            return 1;
        }
        finally
        {
            if (window != 0)
                SDL_DestroyWindow(window);
            SDL_Quit();
        }
    }

    private static void Clear(VkDeviceApi api, VkCommandBuffer commands, VkImageView view, VkExtent2D extent, VkClearColorValue color)
    {
        var attachment = new VkRenderingAttachmentInfo
        {
            imageView = view, imageLayout = VkImageLayout.ColorAttachmentOptimal,
            loadOp = VkAttachmentLoadOp.Clear, storeOp = VkAttachmentStoreOp.Store, clearValue = new VkClearValue(color),
        };
        var rendering = new VkRenderingInfo
        {
            renderArea = new VkRect2D(default(VkOffset2D), extent), layerCount = 1,
            colorAttachmentCount = 1, pColorAttachments = &attachment,
        };
        api.vkCmdBeginRendering(commands, &rendering);
        api.vkCmdEndRendering(commands);
    }

    private sealed class RenderedFrame(VkContext context) : IDisposable
    {
        private VulkanColorTarget _target;
        private VkFormat _format;
        private VkExtent2D _extent;
        private bool _initialized;
        internal VkClearColorValue Color;

        internal VulkanPresentSource Record(VkCommandBuffer commands, VulkanBackbuffer backbuffer)
        {
            var format = backbuffer.Format.format;
            var extent = backbuffer.Extent;
            if (_target == null || _format != format || _extent.width != extent.width || _extent.height != extent.height)
            {
                // Swapchain recreation has drained frames that used the old source.
                _target?.Dispose();
                _target = new VulkanColorTarget(context, format, extent.width, extent.height,
                    VkImageUsageFlags.ColorAttachment | VkImageUsageFlags.TransferSrc);
                _format = format;
                _extent = extent;
                _initialized = false;
            }
            Transition(commands, before: true);
            Clear(context.DeviceApi, commands, _target.View, extent, Color);
            Transition(commands, before: false);
            _initialized = true;
            return new VulkanPresentSource(_target.Image, extent, format);
        }

        private void Transition(VkCommandBuffer commands, bool before)
        {
            var barrier = new VkImageMemoryBarrier2
            {
                image = _target.Image, subresourceRange = new VkImageSubresourceRange(VkImageAspectFlags.Color, 0, 1, 0, 1),
                oldLayout = !before ? VkImageLayout.ColorAttachmentOptimal :
                    _initialized ? VkImageLayout.TransferSrcOptimal : VkImageLayout.Undefined,
                newLayout = before ? VkImageLayout.ColorAttachmentOptimal : VkImageLayout.TransferSrcOptimal,
                srcStageMask = !before ? VkPipelineStageFlags2.ColorAttachmentOutput :
                    _initialized ? VkPipelineStageFlags2.Copy : VkPipelineStageFlags2.None,
                srcAccessMask = !before ? VkAccessFlags2.ColorAttachmentWrite : _initialized ? VkAccessFlags2.TransferRead : 0,
                dstStageMask = before ? VkPipelineStageFlags2.ColorAttachmentOutput : VkPipelineStageFlags2.Copy,
                dstAccessMask = before ? VkAccessFlags2.ColorAttachmentWrite : VkAccessFlags2.TransferRead,
                srcQueueFamilyIndex = Vulkan.VK_QUEUE_FAMILY_IGNORED, dstQueueFamilyIndex = Vulkan.VK_QUEUE_FAMILY_IGNORED,
            };
            var dependency = new VkDependencyInfo { imageMemoryBarrierCount = 1, pImageMemoryBarriers = &barrier };
            context.DeviceApi.vkCmdPipelineBarrier2(commands, &dependency);
        }

        public void Dispose() => _target?.Dispose();
    }

    private static (int Width, int Height) WaitForChange(nint window, (int Width, int Height) oldSize)
    {
        var deadline = Stopwatch.StartNew();
        while (deadline.Elapsed < TimeSpan.FromSeconds(5))
        {
            Pump();
            var size = SdlVulkanSurface.GetDrawableSize(window);
            if (size != oldSize && size.Width > 0 && size.Height > 0)
                return size;
            Thread.Sleep(5);
        }
        throw new InvalidOperationException($"The drawable extent stayed at {oldSize}.");
    }

    private static void Pump()
    {
        var evt = stackalloc ulong[16];
        while (SDL_PollEvent(evt))
            if (*(uint*)evt is QuitEvent or WindowCloseRequestedEvent)
                throw new OperationCanceledException("The presentation check window was closed.");
    }

    [DllImport(Sdl)]
    [return: MarshalAs(UnmanagedType.I1)]
    private static extern bool SDL_Init(uint flags);

    [DllImport(Sdl)]
    private static extern void SDL_Quit();

    [DllImport(Sdl)]
    private static extern nint SDL_GetCurrentVideoDriver();

    [DllImport(Sdl)]
    private static extern nint SDL_CreateWindow([MarshalAs(UnmanagedType.LPUTF8Str)] string title, int width, int height, ulong flags);

    [DllImport(Sdl)]
    private static extern void SDL_DestroyWindow(nint window);

    [DllImport(Sdl)]
    [return: MarshalAs(UnmanagedType.I1)]
    private static extern bool SDL_SetWindowSize(nint window, int width, int height);

    [DllImport(Sdl)]
    [return: MarshalAs(UnmanagedType.I1)]
    private static extern bool SDL_SetWindowFullscreen(nint window, [MarshalAs(UnmanagedType.I1)] bool fullscreen);

    [DllImport(Sdl)]
    [return: MarshalAs(UnmanagedType.I1)]
    private static extern bool SDL_PollEvent(void* evt);
}
