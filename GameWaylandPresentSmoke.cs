using System;
using System.Runtime.InteropServices;
using HarmonyLib;
using Keen.VRage.Core.Render;
using Keen.VRage.Library.Filesystem;
using Keen.VRage.Library.Mathematics;
using Keen.VRage.Library.Threading;
using Keen.VRage.Render12.Core;
using Keen.VRage.Render12.Core.Device;
using Keen.VRage.Render12.Core.CommandLists;
using Keen.VRage.Render12.PostProcessStage;
using Keen.VRage.Render12.Resources.BindableTextures;
using Vortice.DXGI;

namespace SE2VK;

/// <summary>Runs display changes and sends a normal close event in an isolated game smoke launch.</summary>
internal sealed unsafe class GameWaylandPresentSmoke(RenderDisplaySettings original)
{
    private const string Sdl = "libSDL3.so.0";
    private ulong _lastMilestone;
    private static GameWaylandPresentSmoke _stock;
    private static ulong _stockFrames;
    private bool _testedNormalization;

    internal void TestNormalization(DirectCommandList commands, ulong presented, ResizableRWRenderTargetTexture source)
    {
        if (_testedNormalization || presented < 2200 ||
            Environment.GetEnvironmentVariable("SE2VK_FULLSCREEN_COPY_TEST") != "1")
            return;
        _testedNormalization = true;
        var target = CoreSystems.BindableTexturePool.BorrowRenderTargetTexture("SE2VK normalized copy check",
            Format.R8G8B8A8_UNorm_SRgb, new Vector2I(320, 180));
        try
        {
            CoreSystems.CopyLDRJob.DoWork(commands, target.Resource, source, postProcess: CopyJob.PostProcess.Normalize);
        }
        finally
        {
            CoreSystems.BindableTexturePool.Return(target);
        }
    }

    private static readonly System.Collections.Generic.List<double> Intervals = new(), Calls = new();
    private static long _lastPresent, _callStart;
    private static int _pacingFrames;

    /// <summary>
    /// SE2VK_PACING_TEST=1: times SwapChain.Present on either path. Frames 600-2100 run with VSync, then after 300
    /// frames of warmup 1500 frames without it. Logs p50/p99 of the frame interval and of the Present call, then closes.
    /// </summary>
    internal static void ApplyPacing(Harmony harmony)
    {
        harmony.Patch(AccessTools.Method(typeof(SwapChain), nameof(SwapChain.Present)),
            prefix: new HarmonyMethod(typeof(GameWaylandPresentSmoke), nameof(PacingStart)) { priority = Priority.First },
            postfix: new HarmonyMethod(typeof(GameWaylandPresentSmoke), nameof(PacingEnd)) { priority = Priority.Last });
        Plugin.Log("Presentation pacing test installed.");
    }

    private static void PacingStart() => _callStart = System.Diagnostics.Stopwatch.GetTimestamp();

    private static void PacingEnd(SwapChain __instance)
    {
        long now = System.Diagnostics.Stopwatch.GetTimestamp();
        int frame = ++_pacingFrames;
        bool measuring = frame is > 600 and <= 2100 or > 2400 and <= 3900;
        if (measuring)
        {
            double interval = System.Diagnostics.Stopwatch.GetElapsedTime(_lastPresent, now).TotalMilliseconds;
            double call = System.Diagnostics.Stopwatch.GetElapsedTime(_callStart, now).TotalMilliseconds;
            Intervals.Add(interval);
            Calls.Add(call);
            if (interval > 30 && frame != 601 && frame != 2401)
                Plugin.Log($"Pacing hitch at frame {frame}: interval {interval:F1} ms, Present call {call:F1} ms, gen0 {GC.CollectionCount(0)} gen2 {GC.CollectionCount(2)}.");
        }
        _lastPresent = now;
        if (frame % 300 == 0)
            Plugin.Log($"Pacing progress: frame {frame}.");
        if (frame is 2100 or 3900)
        {
            var settings = __instance._currentDisplaySettings;
            Plugin.Log($"Pacing {settings.VSync} {settings.Resolution.X}×{settings.Resolution.Y}: frame interval " +
                $"p50 {Percentile(Intervals, 0.5):F2} ms, p99 {Percentile(Intervals, 0.99):F2} ms; Present call " +
                $"p50 {Percentile(Calls, 0.5):F3} ms, p99 {Percentile(Calls, 0.99):F3} ms, {Intervals.Count} frames.");
            Intervals.Clear();
            Calls.Clear();
            if (frame == 2100)
            {
                settings.VSync = VSyncMode.None;
                __instance.DisplaySettings = settings;
            }
            else
            {
                nint window = __instance._windows.WindowHandle;
                GameSdlThread.Invoke(() => CloseWindow(window));
            }
        }
    }

    private static double Percentile(System.Collections.Generic.List<double> values, double p)
    {
        if (values.Count == 0)
            return 0;
        var sorted = values.ToArray();
        Array.Sort(sorted);
        return sorted[Math.Min(sorted.Length - 1, (int)(p * sorted.Length))];
    }

    internal static void ApplyStock(Harmony harmony)
    {
        harmony.Patch(AccessTools.Method(typeof(SwapChain), nameof(SwapChain.Present)),
            postfix: new HarmonyMethod(typeof(GameWaylandPresentSmoke), nameof(StockPresent)));
        harmony.Patch(AccessTools.Method(typeof(SwapChain), nameof(SwapChain.Dispose)),
            postfix: new HarmonyMethod(typeof(GameWaylandPresentSmoke), nameof(StockDispose)));
        Plugin.Log("Stock Wayland presentation smoke installed.");
    }

    private static void StockPresent(SwapChain __instance)
    {
        _stock ??= new GameWaylandPresentSmoke(__instance.DisplaySettings);
        _stock.OnFrame(__instance, ++_stockFrames);
    }

    private static void StockDispose()
    {
        _stock = null;
        _stockFrames = 0;
    }

    internal void OnFrame(SwapChain chain, ulong frames)
    {
        if (frames == _lastMilestone)
            return;
        var settings = original;
        string operation;
        switch (frames)
        {
            case 200:
            case 380:
            case 2250:
                _lastMilestone = frames;
                var file = new FileHandleWritable(RootPath.AppData, $"SE2VK-Smoke-{frames}.png");
                bool scaled = frames == 380 && Environment.GetEnvironmentVariable("SE2VK_FULLSCREEN_COPY_TEST") == "1";
                CoreSystems.ScreenshotsManager.RequestScreenshot(file, new TaskCompletionSource("SE2VK smoke screenshot"),
                    scaled ? new Vector2I(640, 360) : null,
                    scaled ? new System.Drawing.Rectangle(160, 90, 800, 450) : null,
                    withoutUi: false, awaitWrite: false);
                if (scaled)
                    RequestOversized("SE2VK-Smoke-ResizeWithUi.png", new Vector2I(1920, 1080), withoutUi: false);
                if (frames == 2250 && Environment.GetEnvironmentVariable("SE2VK_FULLSCREEN_COPY_TEST") == "1")
                    RequestOversized("SE2VK-Smoke-ResizeWithoutUi.png", new Vector2I(3840, 2160), withoutUi: true);
                if (frames is 380 or 2250 && Environment.GetEnvironmentVariable("SE2VK_TEXTURE_COPY_TEST") == "1")
                {
                    var noHud = new FileHandleWritable(RootPath.AppData, $"SE2VK-Smoke-Scene-{frames}.png");
                    CoreSystems.ScreenshotsManager.RequestScreenshot(noHud, new TaskCompletionSource("SE2VK scene capture"),
                        null, null, withoutUi: true, awaitWrite: false);
                }
                Plugin.Log($"Wayland presentation smoke requested screenshot at frame {frames}.");
                return;
            case 240:
                settings.FullscreenMode = false;
                settings.Resolution = new Vector2I(1120, 630);
                settings.VSync = VSyncMode.VSync;
                operation = "resize to windowed 1120×630";
                break;
            case 480:
                settings.FullscreenMode = true;
                settings.VSync = VSyncMode.VSync;
                operation = "enter fullscreen";
                break;
            case 720:
                settings.FullscreenMode = false;
                settings.Resolution = new Vector2I(1440, 810);
                settings.VSync = VSyncMode.None;
                operation = "leave fullscreen at 1440×810 with VSync off";
                break;
            case 960:
            case 1200:
                operation = "restore the original display settings";
                break;
            case 1000:
                settings.VSync = VSyncMode.VariableRefreshRate;
                operation = "variable refresh rate pacing";
                break;
            case 1100:
                settings.VSync = VSyncMode.None;
                operation = "unsynchronized pacing";
                break;
            case 2300:
                // A Wayland client cannot restore itself, so the smoke closes the minimized window instead.
                _lastMilestone = frames;
                nint minimized = chain._windows.WindowHandle;
                GameSdlThread.Invoke(() => SDL_MinimizeWindow(minimized));
                System.Threading.Tasks.Task.Delay(5000).ContinueWith(_ =>
                {
                    Plugin.Log("Wayland presentation smoke closes the minimized window.");
                    GameSdlThread.Invoke(() => CloseWindow(minimized));
                });
                Plugin.Log("Wayland presentation smoke minimized the window.");
                return;
            case 2400:
                _lastMilestone = frames;
                nint window = chain._windows.WindowHandle;
                GameSdlThread.Invoke(() => CloseWindow(window));
                Plugin.Log("Wayland presentation smoke requested the game's normal window shutdown.");
                return;
            default:
                return;
        }
        _lastMilestone = frames;
        chain.DisplaySettings = settings;
        Plugin.Log($"Wayland presentation smoke requested display change at frame {frames}: {operation}.");
    }

    private static void RequestOversized(string name, Vector2I dimensions, bool withoutUi)
    {
        var file = new FileHandleWritable(RootPath.AppData, name);
        CoreSystems.ScreenshotsManager.RequestScreenshot(file, new TaskCompletionSource("SE2VK resize screenshot"),
            dimensions, null, withoutUi, awaitWrite: false);
    }

    private static void CloseWindow(nint window)
    {
        uint id = SDL_GetWindowID(window);
        if (id == 0)
            throw SdlVulkanSurface.Error("get the smoke test window ID");
        var evt = new WindowEvent { Type = 0x210, WindowId = id };
        if (!SDL_PushEvent(&evt))
            throw SdlVulkanSurface.Error("request smoke test window shutdown");
    }

    [StructLayout(LayoutKind.Explicit, Size = 128)]
    private struct WindowEvent
    {
        [FieldOffset(0)] internal uint Type;
        [FieldOffset(16)] internal uint WindowId;
    }

    [DllImport(Sdl)]
    private static extern uint SDL_GetWindowID(nint window);

    [DllImport(Sdl)]
    [return: MarshalAs(UnmanagedType.I1)]
    private static extern bool SDL_MinimizeWindow(nint window);


    [DllImport(Sdl)]
    [return: MarshalAs(UnmanagedType.I1)]
    private static extern bool SDL_PushEvent(WindowEvent* evt);
}
