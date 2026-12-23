using System;
using System.IO;
using System.Linq;
using HarmonyLib;
using Vortice.Vulkan;

namespace SE2VK;

/// <summary>
/// SE2VK_PRESENT_CAPTURE=60,600: writes those presented swapchain images next to the DLL as PPM files, with the log lines of <see cref="FrameTrace"/>. It works without the
/// game's own screenshots, which need a readback that is not ported yet.
/// </summary>
internal static unsafe class PresentCapture
{
    // The swapchain has finished a frame long before this many more were presented.
    private const ulong Delay = 8;
    private static ulong[] _frames;
    private static VkOwnedBuffer _pixels;
    private static VulkanBackbuffer _target;
    private static ulong _recorded, _next = 1;

    /// <summary>True while Render12 draws a frame that will be captured.</summary>
    internal static bool Wanted => _pixels == null && _frames.Contains(_next);

    internal static void Apply(Harmony harmony)
    {
        _frames = (Environment.GetEnvironmentVariable("SE2VK_PRESENT_CAPTURE") ?? "")
            .Split(',', StringSplitOptions.RemoveEmptyEntries).Select(ulong.Parse).ToArray();
        if (_frames.Length == 0)
            return;
        FrameTrace.Apply(harmony);
        harmony.Patch(AccessTools.Method(typeof(GameVulkanPresenter), nameof(GameVulkanPresenter.Present)),
                prefix: new HarmonyMethod(typeof(PresentCapture), nameof(BeforePresent)));
    }

    private static void BeforePresent(GameVulkanPresenter __instance, VulkanSwapchain ____swapchain)
    {
        ulong frame = __instance.PresentedFrames;
        string counts = FrameTrace.TakeCounts();
        if (_pixels != null && frame >= _recorded + Delay)
            Save();
        else if (_pixels == null && _frames.Contains(frame + 1))
        {
            Plugin.Log($"Frame {frame + 1}, {counts}.");
            ____swapchain.AfterRecord = (commands, target) =>
            {
                ____swapchain.AfterRecord = null;
                Record(commands, target);
                _recorded = frame;
            };
        }
        _next = frame + 2;
    }

    private static void Record(VkCommandBuffer commands, VulkanBackbuffer target)
    {
        var core = VkGameDevice.Current;
        _target = target;
        _pixels = core.CreateBuffer("present capture", (ulong)target.Extent.width * target.Extent.height * 4,
            VkBufferUsageFlags.TransferDst, VkMemoryUse.Readback);
        var range = new VkImageSubresourceRange(VkImageAspectFlags.Color, 0, 1, 0, 1);
        var written = new VkState(VkPipelineStageFlags2.AllTransfer, VkAccessFlags2.TransferWrite, VkImageLayout.TransferDstOptimal);
        var read = new VkState(VkPipelineStageFlags2.AllTransfer, VkAccessFlags2.TransferRead, VkImageLayout.TransferSrcOptimal);
        var barriers = new VkBarrierBatch(core.Api);
        barriers.Image(target.Image, written, read, range).Flush(commands);
        var region = new VkBufferImageCopy
        {
            imageSubresource = new VkImageSubresourceLayers(VkImageAspectFlags.Color, 0, 0, 1),
            imageExtent = new VkExtent3D(target.Extent.width, target.Extent.height, 1),
        };
        core.Api.vkCmdCopyImageToBuffer(commands, target.Image, VkImageLayout.TransferSrcOptimal, _pixels.Buffer, 1, &region);
        barriers.Image(target.Image, read, written, range)
            .Memory(written, new VkState(VkPipelineStageFlags2.Host, VkAccessFlags2.HostRead, VkImageLayout.Undefined)).Flush(commands);
    }

    private static void Save()
    {
        int count = (int)(_target.Extent.width * _target.Extent.height);
        bool bgr = _target.Format.format is VkFormat.B8G8R8A8Unorm or VkFormat.B8G8R8A8Srgb;
        var rgb = new byte[count * 3];
        for (int i = 0; i < count; i++)
            for (int c = 0; c < 3; c++)
                rgb[i * 3 + c] = _pixels.Mapped[i * 4 + (bgr ? 2 - c : c)];
        string path = Path.Combine(Path.GetDirectoryName(typeof(PresentCapture).Assembly.Location)!, $"present-{_recorded + 1}.ppm");
        using (var file = File.Create(path))
        {
            file.Write(System.Text.Encoding.ASCII.GetBytes($"P6\n{_target.Extent.width} {_target.Extent.height}\n255\n"));
            file.Write(rgb);
        }
        FrameTrace.Report(_recorded + 1);
        _pixels.GPUDispose();
        _pixels = null;
        Plugin.Log($"Captured presented frame {_recorded + 1}: {_target.Extent.width}x{_target.Extent.height} " +
            $"{_target.Format.format}, brightest channel {rgb.Max()}, {path}");
    }
}
