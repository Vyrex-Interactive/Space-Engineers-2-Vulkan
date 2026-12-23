using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using HarmonyLib;
using Keen.VRage.Library.Mathematics;
using Keen.VRage.Render12.Core;
using Keen.VRage.Render12.Core.CommandLists;
using Keen.VRage.Render12.Core.Systems;
using Keen.VRage.Render12.PostProcessStage.Upsampling.FSR4;
using Keen.VRage.Render12.Resources.Views;
using Vortice.Direct3D12;
using Vortice.Vulkan;

namespace SE2VK.Vendor;

/// <summary>
/// The game's FSR upscaler context runs as the FidelityFX
/// SDK 1.1.4 FSR 3.1 upscaler on its Vulkan backend (native/SE2VKFfx) instead of the D3D12 FidelityFX loader.
/// Without libSE2VKFfx.so the patches step aside and the game's own path runs.
/// </summary>
internal static unsafe class FsrNativePatch
{
    private const string Dll = "SE2VKFfx";

    [StructLayout(LayoutKind.Sequential)]
    private struct Image
    {
        public VkImage Handle;
        public VkFormat Format;
        public uint Width, Height, MipCount;
        public VkImageLayout Layout;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DispatchParams
    {
        public Image Color, Depth, MotionVectors, Exposure, Reactive, TransparencyAndComposition, Output;
        public float JitterX, JitterY, MotionVectorScaleX, MotionVectorScaleY;
        public uint RenderWidth, RenderHeight, UpscaleWidth, UpscaleHeight;
        public int EnableSharpening;
        public float Sharpness, FrameTimeDeltaMs, PreExposure;
        public int Reset;
        public float CameraNear, CameraFar, CameraFovAngleVertical, ViewSpaceToMetersFactor;
        public uint Flags;
    }

    [DllImport(Dll)] private static extern uint SE2VKFfx_DispatchParamsSize();
    [DllImport(Dll)] private static extern nint SE2VKFfx_Version();
    [DllImport(Dll)] private static extern uint SE2VKFfx_Create(VkInstance instance, VkPhysicalDevice physicalDevice, VkDevice device,
        uint descriptorBuffers, uint flags, uint maxRenderWidth, uint maxRenderHeight, uint maxUpscaleWidth, uint maxUpscaleHeight, out nint context);
    [DllImport(Dll)] private static extern uint SE2VKFfx_Dispatch(nint context, VkCommandBuffer commands, DispatchParams* parameters);
    [DllImport(Dll)] private static extern uint SE2VKFfx_Destroy(nint context);

    private static readonly AccessTools.FieldRef<FSR4_1Context, nint> ContextHandle = AccessTools.FieldRefAccess<FSR4_1Context, nint>("_resourcePtr");
    [ThreadStatic] private static ITexture2DView[] _inputs;
    [ThreadStatic] private static IRWTexture2DView _output;
    private static VkGameDevice Core => VkGameDevice.Current;
    private static long _dispatches;
    // Destroyed contexts wait until the GPU is past their last dispatch: the game's pool can dispose a context one
    // frame after its last use (resize), and the backend frees its images and pipelines at once.
    private const int RetireFrames = 8;
    private static readonly List<(nint Context, int Frame)> _retired = [];
    private static bool _dispatchedSinceFlush;
    private static int _loggedFailures;

    internal static void Apply(Harmony harmony)
    {
        try
        {
            if (SE2VKFfx_DispatchParamsSize() != sizeof(DispatchParams))
            {
                Plugin.Log("Native FSR: libSE2VKFfx.so does not match Vendor/FsrNativePatch.cs; the game's FSR path stays in use.");
                return;
            }
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
        {
            Plugin.Log("Native FSR: libSE2VKFfx.so is missing; the game's FSR path stays in use.");
            return;
        }
        Patch(harmony, AccessTools.Method(typeof(ComputeCommandList), nameof(ComputeCommandList.DispatchFFX)), nameof(CaptureViews));
        Patch(harmony, AccessTools.Method(typeof(FSR4_1Context), nameof(FSR4_1Context.Initialize)), nameof(Create));
        // FSR4_1Context.Dispatch is a one-line forwarder the JIT inlines into DispatchFFX; patch the static it calls.
        Patch(harmony, AccessTools.Method(AccessTools.Inner(typeof(FSR4_1Context), "Native"), "Dispatch"), nameof(Dispatch));
        Patch(harmony, typeof(FSR4_1Context).GetMethods(AccessTools.all).Single(m => m.Name.EndsWith(".OnGPUDispose")), nameof(Destroy));
        harmony.Patch(AccessTools.Method(typeof(FrameDispatcher), nameof(FrameDispatcher.FlushAllQueuesAndWaitCpu), [typeof(ulong)]),
            postfix: new HarmonyMethod(typeof(FsrNativePatch), nameof(GpuIdle)));
        Plugin.Log($"Native FSR hooks installed ({Marshal.PtrToStringUTF8(SE2VKFfx_Version())}).");
    }

    private static void Patch(Harmony harmony, System.Reflection.MethodBase original, string prefix) =>
        harmony.Patch(original, prefix: new HarmonyMethod(typeof(FsrNativePatch), prefix));

    // The game's view objects own their D3D12 wrappers; FSR4_1Context.Dispatch below only gets raw pointers.
    private static void CaptureViews(IRWTexture2DView output, ITexture2DView color, ITexture2DView depth, ITexture2DView motionVectors,
        ITexture2DView exposure, ITexture2DView reactiveMask, ITexture2DView transparencyCompositionMask)
    {
        _output = output;
        _inputs = [color, depth, motionVectors, exposure, reactiveMask, transparencyCompositionMask];
    }

    private static bool Create(FSR4_1Context __instance, uint flags, Vector2I maxRenderResolution, Vector2I displayResolution)
    {
        DestroyRetired();
        uint result = SE2VKFfx_Create(Core.Instance, Core.Physical, Core.Device, Core.DescriptorBuffer ? 1u : 0u, flags, (uint)maxRenderResolution.X, (uint)maxRenderResolution.Y,
            (uint)displayResolution.X, (uint)displayResolution.Y, out nint context);
        ContextHandle(__instance) = result == 0 ? context : 0;
        Plugin.Log($"Native FSR create {maxRenderResolution} -> {displayResolution} flags 0x{flags:X}: {result}");
        return false;
    }

    private static bool Destroy(FSR4_1Context __instance)
    {
        ref nint context = ref ContextHandle(__instance);
        if (context != 0)
        {
            lock (_retired)
            {
                if (_dispatchedSinceFlush)
                    _retired.Add((context, CoreSystems.FrameSpan.FrameId));
                else
                    DestroyNow(context);
            }
            context = 0;
        }
        return false;
    }

    private static void GpuIdle()
    {
        lock (_retired)
        {
            _dispatchedSinceFlush = false;
            foreach (var (context, _) in _retired)
                DestroyNow(context);
            _retired.Clear();
        }
    }

    private static void DestroyRetired()
    {
        lock (_retired)
        {
            int frame = CoreSystems.FrameSpan.FrameId;
            for (int i = _retired.Count - 1; i >= 0; i--)
            {
                if (frame - _retired[i].Frame < RetireFrames)
                    continue;
                DestroyNow(_retired[i].Context);
                _retired.RemoveAt(i);
            }
        }
    }

    private static void DestroyNow(nint context) =>
        Plugin.Log($"Native FSR destroy after {_dispatches} dispatches: {SE2VKFfx_Destroy(context)}");

    private static bool Dispatch(ref nint resource, ID3D12GraphicsCommandList commandList, FSR4_1Resources.FfxApiResource output,
        FSR4_1Resources.FfxApiResource color, FSR4_1.DispatchSetup setup)
    {
        nint context = resource;
        ITexture2DView[] inputs = _inputs;
        IRWTexture2DView outputView = _output;
        _inputs = null;
        _output = null;
        if (context == 0)
            return false;
        if (inputs == null || outputView?.D3DResource.NativePointer != (nint)output.resource ||
            inputs[0]?.D3DResource.NativePointer != (nint)color.resource)
        {
            Plugin.Log("Native FSR: dispatch without the views captured from ComputeCommandList.DispatchFFX; skipped.");
            return false;
        }
        var parameters = new DispatchParams
        {
            Color = Wrap(inputs[0], false),
            Depth = Wrap(inputs[1], false),
            MotionVectors = Wrap(inputs[2], false),
            Exposure = Wrap(inputs[3], false),
            Reactive = Wrap(inputs[4], false),
            TransparencyAndComposition = Wrap(inputs[5], false),
            Output = Wrap(outputView, true),
            JitterX = setup.JitterPixelOffset.X,
            JitterY = setup.JitterPixelOffset.Y,
            MotionVectorScaleX = 1,
            MotionVectorScaleY = 1,
            RenderWidth = (uint)setup.RenderSize.X,
            RenderHeight = (uint)setup.RenderSize.Y,
            UpscaleWidth = (uint)setup.DisplaySize.X,
            UpscaleHeight = (uint)setup.DisplaySize.Y,
            EnableSharpening = setup.EnableSharpening ? 1 : 0,
            Sharpness = setup.SharpeningStrength,
            FrameTimeDeltaMs = setup.FrameTimeDelta,
            PreExposure = setup.PreExposure,
            Reset = setup.LastUpdateWasSmooth ? 0 : 1,
            CameraNear = setup.CameraNear,
            CameraFar = setup.CameraFar,
            CameraFovAngleVertical = setup.CameraFovV,
            ViewSpaceToMetersFactor = 1,
            Flags = setup.Debug ? 1u : 0u,
        };
        DestroyRetired();
        _dispatchedSinceFlush = true;
        uint result;
        using (var rec = Core.Record(commandList))
            result = SE2VKFfx_Dispatch(context, rec.Commands, &parameters);
        if (_dispatches++ == 0 || result != 0 && _loggedFailures++ < 8)
            Plugin.Log($"Native FSR dispatch {setup.RenderSize} -> {setup.DisplaySize}: {result} (color {parameters.Color.Format} " +
                $"layout {parameters.Color.Layout}, depth {parameters.Depth.Format}, output {parameters.Output.Format} layout {parameters.Output.Layout})");
        return false;
    }

    private static Image Wrap(ITexture2DView view, bool storage) => view == null ? default : Wrap(view.D3DResource, storage);

    private static Image Wrap(IRWTexture2DView view, bool storage) => view == null ? default : Wrap(view.D3DResource, storage);

    private static Image Wrap(ID3D12Resource resource, bool storage)
    {
        if (resource == null || resource.NativePointer == 0)
            return default;
        VkImage image = VendorImages.Resolve(Core.Interop, resource, storage, out VkImageLayout layout, out VkFormat format, out var desc);
        return new Image
        {
            Handle = image, Format = format, Width = (uint)desc.Width, Height = desc.Height, MipCount = desc.MipLevels, Layout = layout,
        };
    }
}
