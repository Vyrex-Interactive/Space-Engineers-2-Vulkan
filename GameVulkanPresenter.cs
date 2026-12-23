using System;
using System.Linq;
using Keen.VRage.Core.Platform;
using Keen.VRage.Core.Render;
using Keen.VRage.Render12.Core;
using Keen.VRage.Render12.Resources.Views;
using Vortice.Direct3D12;
using Vortice.Vulkan;

namespace SE2VK;

/// <summary>Wayland presenter sharing Render12's Vulkan queue and final color image during migration.</summary>
internal sealed class GameVulkanPresenter : IDisposable
{
    private readonly Vkd3dInterop _interop;
    private readonly ID3D12CommandQueue _queue;
    private readonly VkContext _context;
    private readonly VulkanSwapchain _swapchain;
    private readonly uint[] _resourceFamilies;
    private static ulong _presented;
    private static double _latencyWait;
    private GameVulkanHdrEncode _encode;
    private static readonly bool Hdr = Environment.GetEnvironmentVariable("SE2VK_HDR") == "1";
    private static readonly float PeakNits =
        float.TryParse(Environment.GetEnvironmentVariable("SE2VK_HDR_PEAK_NITS"), out float peak) && peak > 0 ? peak : 1000;
    private static bool FaultTest = Environment.GetEnvironmentVariable("SE2VK_PRESENT_FAULT_TEST") == "1";
    // Presentations allowed to wait for the display at once. 0 leaves queueing to the swapchain alone.
    private static readonly int MaxLatency =
        int.TryParse(Environment.GetEnvironmentVariable("SE2VK_PRESENT_LATENCY"), out int latency) ? latency : 2;
    internal ulong PresentedFrames => _presented;
    internal static ulong TotalPresented => _presented;

    internal GameVulkanPresenter(nint window)
    {
        _queue = CoreSystems.DeviceContext.DirectQueue.D3DQueue;
        _interop = new Vkd3dInterop(CoreSystems.DeviceWrap.D3DDevice);
        try
        {
            var extensions = _interop.GetInstanceExtensions();
            var required = SdlVulkanSurface.RequiredInstanceExtensions();
            if (required.Except(extensions).Any())
                throw new NotSupportedException("The game's Vulkan instance lacks the SDL window's surface extensions: " +
                    string.Join(", ", required.Except(extensions)));
            var (instance, physical, device) = _interop.GetHandles();
            var (queue, family) = _interop.GetQueue(_queue);
            var deviceContext = CoreSystems.DeviceContext;
            _resourceFamilies = new[] { deviceContext.DirectQueue, deviceContext.PresentQueue,
                deviceContext.ComputeQueue, deviceContext.CopyQueue }
                .Where(candidate => candidate != null).Select(candidate => _interop.GetQueue(candidate.D3DQueue).Family)
                .Distinct().ToArray();
            var deviceExtensions = _interop.GetDeviceExtensions();
            Plugin.Log("Presentation extensions: " + string.Join(", ", extensions.Concat(deviceExtensions)
                .Where(name => name.Contains("swapchain") || name.Contains("present") || name.Contains("hdr") ||
                    name.Contains("surface") || name.Contains("display"))));
            bool presentFences = (deviceExtensions.Contains("VK_KHR_swapchain_maintenance1") ||
                deviceExtensions.Contains("VK_EXT_swapchain_maintenance1")) && _interop.HasPresentFences();
            _context = VkContext.BorrowForSurface(instance, physical, device, queue, family, deviceExtensions,
                presentFences, CreateSurface, DestroySurface, Plugin.Log);
            _swapchain = new VulkanSwapchain(_context, Plugin.Log)
            {
                HdrColorSpaces = extensions.Contains("VK_EXT_swapchain_colorspace"),
            };
            if (Hdr && !_swapchain.HdrColorSpaces)
                Plugin.Log("SE2VK_HDR=1: the game's Vulkan instance does not enable VK_EXT_swapchain_colorspace, " +
                    "so the encode path presents SDR until SE2VK creates its own instance (phase 8).");
        }
        catch
        {
            _context?.Dispose();
            _interop.Dispose();
            throw;
        }

        VkSurfaceKHR CreateSurface(VkInstance instance)
        {
            VkSurfaceKHR surface = default;
            GameSdlThread.Invoke(() => surface = SdlVulkanSurface.Create(window, instance));
            return surface;
        }
    }

    internal GameVulkanFinalImage CreateFinalImage(ID3D12Device device, ResourceDescription desc, VkFormat format)
        => new(_context, _interop, device, _queue, desc, format, _resourceFamilies);

    internal void WaitForSource(VkImage source)
    {
        _swapchain.WaitForSource(source);
        _encode?.Forget(source);
    }

    internal void Present(ICopySourceView finalColor, IPlatformWindow window, VSyncMode sync)
    {
        var size = window.ClientSize;
        if (!window.DrawEnabled || size.X <= 0 || size.Y <= 0)
            return;
        var desc = finalColor.D3DResourceDescription;
        if (desc.Dimension != ResourceDimension.Texture2D || desc.SampleDescription.Count != 1 ||
            desc.Width == 0 || desc.Width > int.MaxValue || desc.Height == 0)
            throw new InvalidOperationException("The game's final color is not a single-sampled 2D image.");

        if (FaultTest && _presented == 600)
        {
            FaultTest = false;
            throw new InvalidOperationException("SE2VK_PRESENT_FAULT_TEST injected a presentation fault.");
        }
        long waitStart = System.Diagnostics.Stopwatch.GetTimestamp();
        _swapchain.WaitForLatency(MaxLatency);
        _latencyWait += System.Diagnostics.Stopwatch.GetElapsedTime(waitStart).TotalMilliseconds;
        if (Hdr && _encode == null)
        {
            // DXC runs here, outside the vkd3d queue lock.
            _encode = new GameVulkanHdrEncode(_context);
            _swapchain.HdrMetadata = VulkanSwapchain.DefaultHdrMetadata(PeakNits, GameVulkanHdrEncode.PaperWhite);
        }
        _interop.LockQueue(_queue);
        try
        {
            VkImageLayout layout;
            VulkanPresentSource source;
            if (VkResourceTable.Shared.TryImage(finalColor.D3DResource.NativePointer, out var owned, out _))
            {
                source = new VulkanPresentSource(owned.Image, new VkExtent2D(owned.Info.extent.width, owned.Info.extent.height),
                    owned.Info.format);
                // Render12's barriers still run through vkd3d, so its layout for the copy state is the live one.
                layout = _interop.GetLayout(finalColor.D3DResource, ResourceStates.CopySource);
            }
            else
            {
                VkImage image = _interop.GetImage(finalColor.D3DResource, ResourceStates.CopySource, out layout, out VkFormat format);
                source = new VulkanPresentSource(image, new VkExtent2D((uint)desc.Width, desc.Height), format);
            }
            var pacing = sync switch
            {
                VSyncMode.VSync => PresentPacing.VSync,
                VSyncMode.VariableRefreshRate => PresentPacing.Adaptive,
                _ => PresentPacing.Immediate,
            };
            bool encode = _encode != null && owned != null;
            if (GameVulkanPresentCheck.Enabled && encode && _presented + 1 is 160 or 1260)
                new GameVulkanPresentCheck(_context, Plugin.Log).VerifyPq(_encode, source, layout, _context.GraphicsQueue,
                    _context.GraphicsFamily, GameVulkanHdrEncode.PaperWhite);
            GameVulkanPresentCheck check = null;
            if (GameVulkanPresentCheck.Enabled && _presented + 1 is 150 or 1250)
            {
                check = new GameVulkanPresentCheck(_context, Plugin.Log);
                _swapchain.AfterRecord = check.Arm(source, layout,
                    encode ? VkImageLayout.ColorAttachmentOptimal : VkImageLayout.TransferDstOptimal, GameVulkanHdrEncode.PaperWhite);
            }
            // Only SE2VK-owned images report their release, which the cached encode views need.
            bool presented = encode
                ? _swapchain.EncodeImage(size.X, size.Y, pacing, source, layout, (commands, target) => _encode.Record(commands, target, source))
                : _swapchain.PresentImage(size.X, size.Y, pacing, source, layout);
            if (check != null)
            {
                _swapchain.AfterRecord = null;
                check.Finish(_context.GraphicsQueue);
            }
            if (presented && ++_presented is 1 or 120 or 1200)
                Plugin.Log($"Native Wayland game presentations: {_presented}. Source {finalColor.Name}, {source.Format}, " +
                    $"{desc.Width}×{desc.Height}, {(owned != null ? "SE2VK-owned" : "Render12-owned")}, " +
                    $"{_swapchain.PresentMode}, {_swapchain.Format.colorSpace}, average latency wait {_latencyWait / _presented:F2} ms.");
        }
        finally
        {
            _interop.UnlockQueue(_queue);
        }
    }

    private static void DestroySurface(VkInstance instance, VkSurfaceKHR surface) =>
        GameSdlThread.Invoke(() => SdlVulkanSurface.Destroy(instance, surface));

    public void Dispose()
    {
        try
        {
            _interop.LockQueue(_queue);
            try
            {
                _swapchain.Dispose();
                _encode?.Dispose();
            }
            finally { _interop.UnlockQueue(_queue); }
        }
        finally
        {
            _context.Dispose();
            _interop.Dispose();
        }
    }
}
