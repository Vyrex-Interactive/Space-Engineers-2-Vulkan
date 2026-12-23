using System;
using System.Threading;

namespace SE2VK;

/// <summary>SE2VK_FRAME_WATCH=1: logs the presented frame count every 5 s, and the queues and fences when it stops.</summary>
internal static class FrameWatch
{
    private static Timer _timer;
    private static ulong _last;
    private static int _still;

    internal static void Apply()
    {
        if (Environment.GetEnvironmentVariable("SE2VK_FRAME_WATCH") == "1")
            _timer = new Timer(_ => Check(), null, 5000, 5000);
    }

    private static void Check()
    {
        ulong frames = GameVulkanPresenter.TotalPresented;
        _still = frames == _last ? _still + 1 : 0;
        _last = frames;
        Plugin.Log($"Presented frames: {frames}, texture uploads: {LiveTransferPatch.TextureUploads}.");
        if (VkStandalone.Enabled && frames != 0 && _still is (2 or 6))
            Plugin.Log(VkQueueState.Describe());
    }
}
