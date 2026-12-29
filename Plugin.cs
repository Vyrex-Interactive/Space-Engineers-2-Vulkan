using System;
using System.IO;
using System.Reflection;
using HarmonyLib;
using Keen.VRage.Core.Plugins;

namespace SE2VK;

public class Plugin : IPlugin, IDisposable
{
    public const string HarmonyId = "yellow51.se2vk";

    private Harmony _harmony;

    public Plugin(PluginHost host) : this() { }

    public Plugin()
    {
        if (!OperatingSystem.IsLinux() && Environment.GetEnvironmentVariable("SE2VK_WINDOWS") != "1")
        {
            Log("SE2VK runs on Linux only for now. The game's own renderer stays in use.");
            return;
        }
        try
        {
            // Render12 is not loaded yet when plugins are constructed; load it so its types can be patched.
            Assembly.Load("VRage.Render12");
            _harmony = new Harmony(HarmonyId);
            SteamSaveDeadlockPatch.Apply(_harmony);
            if (OperatingSystem.IsLinux() && Environment.GetEnvironmentVariable("SE2VK_COUNT_D3D12") is { Length: > 0 })
                D3D12CallCounter.Apply(_harmony);
            if (OperatingSystem.IsWindows())
            {
                DevicePatch.Apply(_harmony);
                SwapChainPatch.Apply(_harmony);
            }
            else if (OperatingSystem.IsLinux())
            {
                if (VkStandalone.Enabled)
                    NoD3D12Patch.Apply(_harmony);
                if (Environment.GetEnvironmentVariable("SE2VK_SMOKE") == "1")
                    DevicePatch.Apply(_harmony);
                VkGameDevice.Apply();
                if (Environment.GetEnvironmentVariable("SE2VK_CORE_PROBE") == "1")
                    VkCoreProbe.Apply(_harmony);
                LiveComputePatch.Apply(_harmony);
                if (Environment.GetEnvironmentVariable("SE2VK_NATIVE_RT_AS") != "0")
                    RayTracingAccelerationPatch.Apply(_harmony);
                if (Environment.GetEnvironmentVariable("SE2VK_NATIVE_RT_TRACE") != "0")
                    RayTracingDispatchPatch.Apply(_harmony);
                bool toneMapping = Environment.GetEnvironmentVariable("SE2VK_NATIVE_TONE_MAPPING") != "0";
                bool sprites = Environment.GetEnvironmentVariable("SE2VK_NATIVE_SPRITES") != "0";
                ManagedVulkanTextures.Apply(_harmony);
                if (toneMapping)
                    LiveToneMappingPatch.Apply(_harmony);
                if (Environment.GetEnvironmentVariable("SE2VK_NATIVE_DLSS") != "0")
                    Vendor.DlssNativePatch.Apply(_harmony);
                if (Environment.GetEnvironmentVariable("SE2VK_NATIVE_FSR") != "0")
                    Vendor.FsrNativePatch.Apply(_harmony);
                LiveTransferPatch.Apply(_harmony);
                Vendor.GpuCheckpoints.Apply(_harmony);
                LiveRasterPatch.Apply(_harmony);
                // LiveTransferPatch has an older single-layer depth clear behind SE2VK_NATIVE_DEPTH_CLEARS; both cannot transpile the method.
                if (Environment.GetEnvironmentVariable("SE2VK_NATIVE_DEPTH_CLEAR") != "0" &&
                    Environment.GetEnvironmentVariable("SE2VK_NATIVE_DEPTH_CLEARS") != "1")
                    LiveDepthClearPatch.Apply(_harmony);
                NativeGeometryPatch.Apply(_harmony);
                if (Environment.GetEnvironmentVariable("SE2VK_NATIVE_LIGHTING") != "0")
                    NativeScreenQuadPatch.Apply(_harmony);
                if (Environment.GetEnvironmentVariable("SE2VK_FORCE_HIGHLIGHT") == "1")
                    ForceHighlightPatch.Apply(_harmony);
                if (Environment.GetEnvironmentVariable("SE2VK_FORCE_NIGHT_VISION") == "1")
                    ForceNightVisionPatch.Apply(_harmony);
                TestScenePatch.Apply(_harmony);
                if (Environment.GetEnvironmentVariable("SE2VK_NATIVE_VECTORS") != "0")
                    LiveVectorPatch.Apply(_harmony);
                if (sprites)
                    LiveSpritePatch.Apply(_harmony);
                if (Environment.GetEnvironmentVariable("SE2VK_NATIVE_FULLSCREEN_COPY") != "0")
                    LiveFullscreenCopyPatch.Apply(_harmony);
                if (Environment.GetEnvironmentVariable("SE2VK_NATIVE_PRESENT") != "0")
                {
                    NativeGamePresentPatch.Apply();
                    PresentCapture.Apply(_harmony);
                    FrameWatch.Apply();
                }
                else if (Environment.GetEnvironmentVariable("SE2VK_NATIVE_PRESENT_TEST") == "1")
                    GameWaylandPresentSmoke.ApplyStock(_harmony);
                if (Environment.GetEnvironmentVariable("SE2VK_FRAME_STATS") == "1")
                    RtFrameStats.Apply(_harmony);
                GpuPassTimes.Apply(_harmony);
                if (Environment.GetEnvironmentVariable("SE2VK_PACING_TEST") == "1")
                    GameWaylandPresentSmoke.ApplyPacing(_harmony);
            }
            else
                Log("No platform presentation bridge is available.");
        }
        catch (Exception e)
        {
            Log($"init failed: {e}");
        }
    }

    public void Dispose()
    {
        if (OperatingSystem.IsLinux())
        {
            NativeGamePresentPatch.Stop();
            LiveRasterPatch.Stop();
            LiveDepthClearPatch.Stop();
            NativeScreenQuadPatch.Stop();
            NativeGeometryPatch.Stop();
            LiveTransferPatch.Stop();
            LiveComputePatch.Stop();
            VkGameDevice.Stop();
        }
        try { _harmony?.UnpatchAll(HarmonyId); } catch (Exception e) { Log($"unpatch failed: {e}"); }
        VkContext.Current?.Dispose();
    }

    private static readonly string LogPath =
        Path.Combine(Path.GetDirectoryName(typeof(Plugin).Assembly.Location)!, "SE2VK.log");
    private static bool _logStarted;
    private static readonly object LogLock = new();

    // The game's own log is not reliably flushed, so SE2VK keeps its own file next to the DLL.
    internal static void Log(string message)
    {
        string line = $"{DateTime.Now:HH:mm:ss.fff} {message}{Environment.NewLine}";
        lock (LogLock)
        {
            try
            {
                if (_logStarted) File.AppendAllText(LogPath, line);
                else { File.WriteAllText(LogPath, line); _logStarted = true; }
            }
            catch { }
        }
        try { Keen.VRage.Library.Diagnostics.Log.Default.WriteLine("[SE2VK] " + message); } catch { }
    }
}
