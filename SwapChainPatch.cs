using System;
using HarmonyLib;
using Keen.VRage.Render12.Core;
using Keen.VRage.Render12.Core.Device;
using Vortice.DXGI;

namespace SE2VK;

/// <summary>
/// Moves window ownership from DXGI to Vulkan: the game's swapchain becomes a composition swapchain
/// (no HWND), and every Present first hands the frame to <see cref="PresentBridge"/>.
/// </summary>
[HarmonyPatch]
internal static class SwapChainPatch
{
    public static PresentBridge Bridge;
    private static bool _failed;

    public static void Apply(Harmony harmony)
    {
        harmony.Patch(AccessTools.Method(typeof(SwapChain), "CreateD3DSwapChainInternal"),
            prefix: new HarmonyMethod(typeof(SwapChainPatch), nameof(CreateSwapChainPrefix)));
        harmony.Patch(AccessTools.Method(typeof(SwapChain), nameof(SwapChain.Present)),
            prefix: new HarmonyMethod(typeof(SwapChainPatch), nameof(PresentPrefix)));
        harmony.Patch(AccessTools.Method(typeof(SwapChain), nameof(SwapChain.Dispose)),
            prefix: new HarmonyMethod(typeof(SwapChainPatch), nameof(DisposePrefix)));
        // The bridge copies on the direct queue; a separate present queue would race that copy.
        harmony.Patch(AccessTools.Method(typeof(Keen.VRage.Render12.Utils.RenderUtilities), "ShouldPresentQueueBeEnabled"),
            prefix: new HarmonyMethod(typeof(SwapChainPatch), nameof(NoPresentQueue)));
        Plugin.Log("patched SwapChain (composition swapchain + Vulkan present)");
    }

    private static bool NoPresentQueue(ref bool __result)
    {
        if (VkContext.Current == null || _failed) return true;
        __result = false;
        return false;
    }

    private static bool CreateSwapChainPrefix(CommandQueue __0, nint __1, SwapChainDescription1 __2, ref IDXGISwapChain1 __result)
    {
        if (VkContext.Current == null || _failed) return true;
        try
        {
            SwapChainDescription1 desc = __2;
            desc.Scaling = Scaling.Stretch;
            desc.Flags &= ~SwapChainFlags.AllowModeSwitch;
            using IDXGIFactory4 factory = DXGI.CreateDXGIFactory1<IDXGIFactory4>();
            __result = factory.CreateSwapChainForComposition(__0.D3DQueue, desc, null);

            Bridge?.Dispose();
            Bridge = new PresentBridge(VkContext.Current, CoreSystems.DeviceWrap.D3DDevice, __1);
            return false;
        }
        catch (Exception e)
        {
            Plugin.Log($"composition swapchain / bridge failed, falling back to DXGI present: {e}");
            _failed = true;
            Bridge?.Dispose();
            Bridge = null;
            return true;
        }
    }

    private static void PresentPrefix(SwapChain __instance)
    {
        if (Bridge == null) return;
        try
        {
            var settings = __instance._currentDisplaySettings;
            Bridge.Present(
                __instance.GetCurrentBackBuffer().D3DResource,
                CoreSystems.DeviceContext.DirectQueue.D3DQueue,
                settings.Resolution.X, settings.Resolution.Y,
                settings.VSync,
                __instance._isTearingSupported);
        }
        catch (Exception e)
        {
            // The window has no DXGI owner any more, so a failed bridge means a black screen. Log once and stop.
            Plugin.Log($"Vulkan present failed, bridge disabled: {e}");
            _failed = true;
            Bridge.Dispose();
            Bridge = null;
        }
    }

    private static void DisposePrefix()
    {
        Bridge?.Dispose();
        Bridge = null;
    }
}
