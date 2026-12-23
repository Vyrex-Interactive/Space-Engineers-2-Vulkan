using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using Keen.Game2.Client.GameSystems.CameraSystems;
using Keen.VRage.Core.Platform;
using Keen.VRage.Core.Render;
using Keen.VRage.Render12.Core;
using Keen.VRage.Render12.Core.CommandLists;
using Keen.VRage.Render12.Core.Device;
using Keen.VRage.Render12.Core.Systems;
using Keen.VRage.Render12.EngineComponents;
using Keen.VRage.Render12.Resources.BindableTextures;
using Keen.VRage.Render12.Resources.Views;
using Keen.VRage.Render12.Utils;
using Vortice.Direct3D12;
using Vortice.DXGI;
using Vortice.Mathematics;
using Vortice.Vulkan;

namespace SE2VK;

internal static class NativeGamePresentPatch
{
    private static readonly Harmony Lifetime = new(Plugin.HarmonyId + ".wayland-present");
    private static AccessTools.FieldRef<SwapChain, nint> _windowHandle;
    private static GameVulkanPresenter _presenter;
    private static SwapChain _owner;
    private static ResizableRWRenderTargetTexture _renderedThisFrame;
    private static ICopySourceView _pendingColor;
    private static ID3D12Resource _lastRenderedFinal;
    private static GameWaylandPresentSmoke _smoke;
    private static bool _unloading;
    private static readonly Harmony ImageLifetime = new(Plugin.HarmonyId + ".final-image");
    private static bool _imageHooksInstalled;

    internal static GameVulkanPresenter ActivePresenter => _presenter;

    internal static void WaitForSource(VkImage source) => _presenter?.WaitForSource(source);

    internal static void Apply()
    {
        _unloading = false;
        _windowHandle = AccessTools.FieldRefAccess<SwapChain, nint>("_currentWindowHandle");
        var draw = typeof(Render12EngineComponent).GetMethods(BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance)
            .Single(method => method.Name.Contains("g__DrawInternal|", StringComparison.Ordinal));
        try
        {
            if (!VkStandalone.Enabled && Environment.GetEnvironmentVariable("SE2VK_NATIVE_FINAL_IMAGE") != "0")
            {
                NativeFinalImagePatch.Apply(ImageLifetime);
                _imageHooksInstalled = true;
            }
            Lifetime.Patch(draw, transpiler: new HarmonyMethod(typeof(NativeGamePresentPatch), nameof(TranspileDraw)));
            PatchPrefix(nameof(SwapChain.Dispose), nameof(DisposePrefix));
            PatchPrefix(nameof(SwapChain.Present), nameof(PresentPrefix));
            PatchPrefix(nameof(SwapChain.GetFrameStatistics), nameof(StatisticsPrefix));
            var constructor = AccessTools.Constructor(typeof(SwapChain),
                new[] { typeof(RenderDisplaySettings).MakeByRefType(), typeof(IPlatformWindows) });
            Lifetime.Patch(constructor, prefix: new HarmonyMethod(typeof(NativeGamePresentPatch), nameof(CreatePrefix)));
            foreach (string update in new[] { "Init", "OnRenderOptionsChanged" })
                Lifetime.Patch(AccessTools.Method(typeof(CameraComponent), update),
                    postfix: new HarmonyMethod(typeof(NativeGamePresentPatch), nameof(CameraPostfix)));
        }
        catch
        {
            ImageLifetime.UnpatchAll(ImageLifetime.Id);
            _imageHooksInstalled = false;
            Lifetime.UnpatchAll(Lifetime.Id);
            throw;
        }
        HudSizePatch.Apply(Lifetime);
        Plugin.Log("Native Vulkan presentation hooks installed. Set SE2VK_NATIVE_PRESENT=0 to use the game's swapchain.");
    }

    private static void PatchPrefix(string original, string prefix) =>
        Lifetime.Patch(AccessTools.Method(typeof(SwapChain), original),
            prefix: new HarmonyMethod(typeof(NativeGamePresentPatch), prefix));

    private static IEnumerable<CodeInstruction> TranspileDraw(IEnumerable<CodeInstruction> source)
    {
        var instructions = source.ToList();
        var update = AccessTools.Method(typeof(SwapChain), nameof(SwapChain.Update));
        var getBackBuffer = AccessTools.Method(typeof(SwapChain), nameof(SwapChain.GetCurrentBackBuffer));
        var copy = AccessTools.Method(typeof(CopyCommandList), nameof(CopyCommandList.CopyResource));
        var transition = AccessTools.Method(typeof(CopyCommandList), nameof(CopyCommandList.ExplicitStateTransition));
        var screenBuffers = AccessTools.Field(typeof(CoreSystems), nameof(CoreSystems.ScreenBuffers));
        var swapchain = AccessTools.Field(typeof(CoreSystems), nameof(CoreSystems.SwapChain));
        var copies = instructions.Select((instruction, index) => (instruction, index))
            .Where(item => item.instruction.Calls(getBackBuffer)).Select(item => item.index).ToArray();
        if (copies.Length != 2)
            throw new InvalidOperationException("Expected two references to the DXGI backbuffer in the final render copy.");

        int first = copies[0];
        int second = copies[1];
        if (first < 2 || second != first + 6 || second + 4 >= instructions.Count ||
            !instructions[first - 2].IsLdloc() || !instructions[first - 1].LoadsField(swapchain) ||
            !instructions[first + 1].LoadsField(screenBuffers) || !instructions[first + 3].Calls(copy) ||
            !instructions[second - 1].LoadsField(swapchain) || !instructions[second + 4].Calls(transition) ||
            instructions.Skip(first - 1).Take(second + 5 - (first - 1))
                .Any(instruction => instruction.labels.Count != 0 || instruction.blocks.Count != 0))
            throw new InvalidOperationException("The game's final DXGI backbuffer copy changed.");

        instructions.RemoveRange(first - 1, second + 5 - (first - 1));
        instructions.Insert(first - 1, new CodeInstruction(OpCodes.Call,
            AccessTools.Method(typeof(NativeGamePresentPatch), nameof(PrepareFinalFrame))));

        var updates = instructions.Where(instruction => instruction.Calls(update)).ToArray();
        if (updates.Length != 1)
            throw new InvalidOperationException("Expected one display update in the draw function.");
        updates[0].opcode = OpCodes.Call;
        updates[0].operand = AccessTools.Method(typeof(NativeGamePresentPatch), nameof(UpdateSwapChain));
        ReplaceSingleCall(instructions, AccessTools.Method(typeof(SceneDrawSystem), nameof(SceneDrawSystem.Draw),
            new[] { typeof(ResizableRWRenderTargetTexture) }), nameof(DrawScene));
        ReplaceSingleCall(instructions, AccessTools.Method(typeof(DirectCommandList), nameof(DirectCommandList.ClearRenderTargetView)),
            nameof(ClearFrameTarget));
        return instructions;
    }

    private static void ReplaceSingleCall(List<CodeInstruction> instructions, MethodInfo original, string replacement)
    {
        var target = instructions.Single(instruction => instruction.Calls(original));
        target.opcode = OpCodes.Call;
        target.operand = AccessTools.Method(typeof(NativeGamePresentPatch), replacement);
    }

    private static void DrawScene(SceneDrawSystem scene, ResizableRWRenderTargetTexture target)
    {
        scene.Draw(target);
        if (_owner != null)
            _renderedThisFrame = target;
    }

    private static void ClearFrameTarget(DirectCommandList list, IRenderTargetView target, Color? color)
    {
        list.ClearRenderTargetView(target, color);
        if (_owner != null)
            _renderedThisFrame = target as ResizableRWRenderTargetTexture;
    }

    private static bool CreatePrefix(SwapChain __instance, in RenderDisplaySettings settings, IPlatformWindows windows)
    {
        if (_unloading || _owner != null)
            return true;
        GameVulkanPresenter presenter = null;
        try
        {
            var current = ClampSettings(settings);
            GameSdlThread.PrepareWindow(windows.WindowHandle, current.Resolution);
            presenter = new GameVulkanPresenter(windows.WindowHandle);
            __instance._windows = windows;
            __instance._currentDisplaySettings = current;
            _windowHandle(__instance) = windows.WindowHandle;
            ChangeMode(__instance, current);
            _presenter = presenter;
            _owner = __instance;
            if (Environment.GetEnvironmentVariable("SE2VK_NATIVE_PRESENT_TEST") == "1")
                _smoke = new GameWaylandPresentSmoke(current);
            Plugin.Log("SE2VK owns the game window's presentation. DXGI swapchain creation skipped.");
            return false;
        }
        catch (Exception error)
        {
            presenter?.Dispose();
            Plugin.Log($"Could not start native Wayland presentation; using the game's swapchain: {error}");
            return true;
        }
    }

    private static void PrepareFinalFrame(DirectCommandList list)
    {
        var swapchain = CoreSystems.SwapChain;
        var finalColor = CoreSystems.ScreenBuffers.FinalLDRTexture;
        if (swapchain == _owner)
        {
            if (_renderedThisFrame == finalColor)
                _lastRenderedFinal = finalColor.D3DResource;

            // Camera and capture transitions can render into a placeholder. Keep displaying an
            // initialized final image, or use the rendered placeholder until the first final image.
            var source = ReferenceEquals(_lastRenderedFinal, finalColor.D3DResource) ? finalColor : _renderedThisFrame;
            _renderedThisFrame = null;
            _pendingColor = source;
            if (source != null)
            {
                _smoke?.TestNormalization(list, _presenter?.PresentedFrames ?? 0, source);
                list.ExplicitStateTransition(source.AutoResourceState, ResourceStates.CopySource, discardResource: false);
            }
            return;
        }
        var destination = swapchain.GetCurrentBackBuffer();
        list.CopyResource(destination, finalColor);
        list.ExplicitStateTransition(destination.AutoResourceState, ResourceStates.Common);
    }

    private static void UpdateSwapChain(SwapChain swapchain)
    {
        if (swapchain != _owner)
        {
            swapchain.Update();
            return;
        }
        var current = swapchain._currentDisplaySettings;
        var requested = ClampSettings(swapchain._requestedDisplaySettings ?? current);
        nint handle = swapchain._windows.WindowHandle;
        if (handle != _windowHandle(swapchain))
        {
            if (handle == 0)
                return;
            var replacement = new GameVulkanPresenter(handle);
            try { _presenter?.Dispose(); }
            catch
            {
                replacement.Dispose();
                throw;
            }
            _presenter = replacement;
            _windowHandle(swapchain) = handle;
            ChangeMode(swapchain, requested);
        }
        else if (!current.Equals(in requested))
        {
            ChangeMode(swapchain, requested);
        }
        var drawable = MatchDrawable(swapchain, requested);
        if (!drawable.Equals(in requested))
        {
            Plugin.Log($"Render resolution follows the window's {drawable.Resolution.X}×{drawable.Resolution.Y} pixels " +
                $"instead of {requested.Resolution.X}×{requested.Resolution.Y}.");
            ChangeMode(swapchain, drawable);
            requested = drawable;
        }
        swapchain._currentDisplaySettings = requested;
        swapchain._requestedDisplaySettings = null;
    }

    private static RenderDisplaySettings ClampSettings(RenderDisplaySettings settings)
    {
        settings.Resolution.X = Math.Max(settings.Resolution.X, 64);
        settings.Resolution.Y = Math.Max(settings.Resolution.Y, 64);
        return settings;
    }

    // Wayland fractional scaling reports the logical desktop size, so the game would render below the
    // window's pixel size and the presenter would resample the UI. Replaces Linux Compat's
    // SwapChain.Update prefix, which the draw transpiler bypasses.
    // SE2VK_WINDOW_PIXELS=0 keeps the stock logical size, so A/B runs render the same pixels as DXGI.
    private static readonly bool KeepLogicalSize = Environment.GetEnvironmentVariable("SE2VK_WINDOW_PIXELS") == "0";

    private static RenderDisplaySettings MatchDrawable(SwapChain swapchain, RenderDisplaySettings settings)
    {
        var size = swapchain._windows.Window.ClientSize;
        if (KeepLogicalSize || size.X < 64 || size.Y < 64 || size == settings.Resolution)
            return settings;
        if (settings.FullscreenMode)
        {
            var desktop = CoreSystems.Adapters.GetAdapter(settings.AdapterName).DesktopBounds;
            if (settings.Resolution.X != desktop.Width || settings.Resolution.Y != desktop.Height)
                return settings;
        }
        settings.Resolution = size;
        return settings;
    }

    // The camera reads the saved option, which keeps the logical size, so HUD markers landed at 1/1.4 of their position.
    private static void CameraPostfix(CameraComponent __instance) =>
        __instance.Resolution = __instance._renderContracts.GetRenderSystem().DisplaySettings.Resolution;

    private static void ChangeMode(SwapChain swapchain, RenderDisplaySettings settings)
    {
        var adapter = CoreSystems.Adapters.GetAdapter(settings.AdapterName);
        swapchain._windows.Window.OnModeChanged(settings.FullscreenMode, settings.Resolution.X, settings.Resolution.Y,
            settings.TopMost, adapter.IsOutputAttached, adapter.DesktopBounds);
        RenderOutputContractsUtils.DisplaySettingsChanged(settings);
    }

    private static bool PresentPrefix(SwapChain __instance)
    {
        if (__instance != _owner)
            return true;
        if (_pendingColor != null)
        {
            var frame = _pendingColor;
            _pendingColor = null;
            try
            {
                _presenter ??= new GameVulkanPresenter(_windowHandle(__instance));
                _presenter.Present(frame, __instance._windows.Window, __instance._currentDisplaySettings.VSync);
                _failures = 0;
            }
            catch (Exception error) when (++_failures <= 8)
            {
                // A faulted swapchain cannot reuse its semaphores; a fresh presenter on the same window recovers.
                Plugin.Log($"Native presentation failed ({_failures}), recreating the presenter: {error}");
                if (error.Message.Contains("ErrorDeviceLost", StringComparison.Ordinal))
                    Vendor.GpuCheckpoints.OnDeviceLost("presenter: " + error.Message);
                try { _presenter?.Dispose(); }
                catch (Exception disposeError) { Plugin.Log($"Could not dispose the faulted presenter: {disposeError.Message}"); }
                _presenter = null;
            }
            if (_presenter != null)
                _smoke?.OnFrame(__instance, _presenter.PresentedFrames);
        }
        return false;
    }

    private static int _failures;

    private static bool StatisticsPrefix(SwapChain __instance, ref FrameStatistics? __result)
    {
        if (__instance != _owner)
            return true;
        // Vulkan has no refresh counters to report; the present count feeds the game's present stats.
        __result = _presenter == null ? null : new FrameStatistics { PresentCount = (uint)_presenter.PresentedFrames };
        return false;
    }

    private static bool DisposePrefix(SwapChain __instance)
    {
        if (__instance != _owner)
            return true;
        _presenter?.Dispose();
        _presenter = null;
        _owner = null;
        _pendingColor = null;
        _renderedThisFrame = null;
        _lastRenderedFinal = null;
        _smoke = null;
        Plugin.Log("Native Wayland game presenter disposed.");
        if (_unloading)
            Lifetime.UnpatchAll(Lifetime.Id);
        return false;
    }

    internal static void Stop()
    {
        _unloading = true;
        if (_owner == null)
            Lifetime.UnpatchAll(Lifetime.Id);
        StopImageHooksIfIdle();
    }

    internal static void StopImageHooksIfIdle()
    {
        if (!_unloading || !_imageHooksInstalled || NativeFinalImagePatch.HasLiveImages)
            return;
        ImageLifetime.UnpatchAll(ImageLifetime.Id);
        _imageHooksInstalled = false;
    }
}
