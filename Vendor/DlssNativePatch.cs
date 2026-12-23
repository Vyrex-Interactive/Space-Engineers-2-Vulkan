using System;
using System.Linq;
using HarmonyLib;
using Keen.VRage.Library.Mathematics;
using Keen.VRage.Render.Data;
using Keen.VRage.Render12.Core;
using Keen.VRage.Render12.Core.CommandLists;
using Keen.VRage.Render12.Core.Device;
using Keen.VRage.Render12.Resources.Views;
using Keen.VRage.Render12.PostProcessStage.Upsampling.DLSS;
using Vortice.Direct3D12;
using Vortice.DXGI;
using Vortice.Vulkan;

namespace SE2VK.Vendor;

/// <summary>
/// On by default on Linux (SE2VK_NATIVE_DLSS=0 turns it off): the game's DLSS session, optimal-settings query and feature create, evaluate and release run through
/// SE2VKNgx on Vulkan images instead of the game's NvNgxWrapper. The game's NGX is never initialized, so there is one NGX
/// instance. Without the shim (no NVIDIA, missing library) the patches step aside and the game's own path runs.
/// </summary>
internal static unsafe class DlssNativePatch
{
    // NgxWrapper.PROJECT_ID / ENGINE_VERSION, the values the game passes to NGX.
    private const string ProjectId = "2c471ea9-be1c-4a56-9188-1abdf09ac0b8";
    private const string EngineVersion = "1.0";

    private static readonly AccessTools.FieldRef<NgxSession, nint> SessionDevice = AccessTools.FieldRefAccess<NgxSession, nint>("_device");
    private static readonly AccessTools.FieldRef<DLSSContext, nint> FeatureHandle = AccessTools.FieldRefAccess<DLSSContext, nint>("_handle");

    private static ID3D12Device _gameDevice;
    [ThreadStatic] private static (ITexture2DView Color, ITexture2DView Depth, ITexture2DView MotionVectors, ITexture2DView Exposure, IRWTexture2DView Output) _views;
    private static VkGameDevice Core => VkGameDevice.Current;
    private static VkDeviceApi _api;
    private static VkDevice _device;
    private static long _evaluations;
    private static bool _loggedEvaluate;

    internal static void Apply(Harmony harmony)
    {
        if (!DlssVulkan.TryLoad())
        {
            Plugin.Log("Native DLSS: SE2VKNgx is missing or does not match Vendor/DlssVulkan.cs; the game's DLSS path stays in use.");
            return;
        }
        Patch(harmony, AccessTools.Method(typeof(DeviceWrap), "StartNgxInit"), nameof(CaptureDevice));
        Patch(harmony, AccessTools.Method(typeof(DLSSEligibility), nameof(DLSSEligibility.TryOpenSession)), nameof(TryOpenSession));
        Patch(harmony, AccessTools.Method(typeof(ComputeCommandList), nameof(ComputeCommandList.DispatchDLSS)), nameof(CaptureViews));
        Patch(harmony, AccessTools.Method(typeof(NgxSession), nameof(NgxSession.Shutdown)), nameof(Shutdown));
        Patch(harmony, AccessTools.Method(typeof(DLSSOptimalSettings), "QueryNgx"), nameof(QueryNgx));
        Patch(harmony, AccessTools.Method(typeof(DLSSContext), nameof(DLSSContext.Initialize)), nameof(Create));
        Patch(harmony, AccessTools.Method(typeof(DLSSContext), nameof(DLSSContext.Dispatch)), nameof(Evaluate));
        Patch(harmony, typeof(DLSSContext).GetMethods(AccessTools.all).Single(m => m.Name.EndsWith(".OnGPUDispose")), nameof(Release));
        // Render12 waits for the DLSS start only when it shuts down.
        harmony.Patch(AccessTools.Method(typeof(DeviceWrap), nameof(DeviceWrap.WaitNgxInit)),
            prefix: new HarmonyMethod(typeof(DlssDownload), nameof(DlssDownload.Cancel)));
        DlssDownload.Start(System.IO.Path.GetDirectoryName(typeof(Plugin).Assembly.Location)!);
        Plugin.Log("Native DLSS hooks installed (SE2VKNgx on Vulkan).");
    }

    private static void Patch(Harmony harmony, System.Reflection.MethodBase original, string prefix) =>
        harmony.Patch(original, prefix: new HarmonyMethod(typeof(DlssNativePatch), prefix));

    private static void CaptureDevice(DeviceWrap __instance) => _gameDevice = __instance.D3DDevice;

    // The game's view objects own their D3D12 wrappers; DLSSContext.Dispatch below only gets raw pointers.
    private static void CaptureViews(IRWTexture2DView output, ITexture2DView color, ITexture2DView depth, ITexture2DView motionVectors,
        ITexture2DView exposure) => _views = (color, depth, motionVectors, exposure, output);

    // Runs on the game's NGX init task. Replaces NgxSession.Initialize and the SuperSampling.Available probe.
    private static bool TryOpenSession(nint d3dDevice, ref NgxSession __result)
    {
        __result = null;
        try
        {
            DlssDownload.Wait();
            Check(Vulkan.vkInitialize(), "initialize Vulkan");
            // Init runs before CoreSystems.DeviceWrap is set, so VkGameDevice.Current is not usable yet.
            using var interop = new Vkd3dInterop(_gameDevice);
            var (instance, physical, device) = interop.GetHandles();
            _device = device;
            _api = new VkDeviceApi(new VkInstanceApi(instance), device);
            uint result = DlssVulkan.SE2VKNgx_Init(ProjectId, EngineVersion, null, instance, physical, device);
            if (DlssVulkan.IsFailed(result))
            {
                Plugin.Log($"Native DLSS: NGX Vulkan init failed (0x{result:X8}); DLSS disabled for this session.");
                return false;
            }
            DlssVulkan.SE2VKNgx_IsDlssAvailable(out int available, out int needsDriver);
            if (available == 0)
            {
                Plugin.Log($"Native DLSS: NGX reports Super Resolution unavailable (needs updated driver: {needsDriver}); DLSS disabled.");
                DlssVulkan.SE2VKNgx_Shutdown();
                return false;
            }
            var session = new NgxSession(d3dDevice);
            // Nonzero so the game treats the session as live; the real capability map stays inside SE2VKNgx.
            session.CapabilityParams = 1;
            session.IsInitialized = true;
            __result = session;
            Plugin.Log("Native DLSS: NGX Vulkan init succeeded on the game's Vulkan device.");
        }
        catch (Exception e)
        {
            Plugin.Log($"Native DLSS: init failed, DLSS disabled: {e.Message}");
        }
        return false;
    }

    private static bool Shutdown(NgxSession __instance)
    {
        uint result = DlssVulkan.SE2VKNgx_Shutdown();
        __instance.CapabilityParams = 0;
        __instance.IsInitialized = false;
        Plugin.Log($"Native DLSS: NGX shut down after {_evaluations} evaluations (0x{result:X8}).");
        return false;
    }

    private static bool QueryNgx(Vector2I displayResolution, DLSSQuality quality, out DLSSOptimalSettings.Entry? entry, ref NgxResult __result)
    {
        entry = null;
        uint result = DlssVulkan.SE2VKNgx_GetOptimalSettings((uint)displayResolution.X, (uint)displayResolution.Y,
            DLSSOptimalSettings.ToNgxPerfQuality(quality), out uint w, out uint h, out uint maxW, out uint maxH, out uint minW, out uint minH, out _);
        __result = (NgxResult)result;
        if (!DlssVulkan.IsFailed(result) && w != 0 && h != 0)
            entry = new DLSSOptimalSettings.Entry(new Vector2I((int)w, (int)h), new Vector2I((int)minW, (int)minH), new Vector2I((int)maxW, (int)maxH));
        return false;
    }

    private static bool Create(DLSSContext __instance, ID3D12GraphicsCommandList commandList, Vector2I maxRenderSize, Vector2I displaySize, DLSSQuality quality)
    {
        uint result;
        nint feature;
        using (var rec = Core.Record(commandList))
            // Flags 11 as the game: HDR, low-resolution motion vectors, inverted depth.
            result = DlssVulkan.SE2VKNgx_CreateDlss(rec.Commands, (uint)maxRenderSize.X, (uint)maxRenderSize.Y, (uint)displaySize.X, (uint)displaySize.Y,
                DLSSOptimalSettings.ToNgxPerfQuality(quality), DlssVulkan.FlagIsHdr | DlssVulkan.FlagMotionVectorsLowRes | DlssVulkan.FlagDepthInverted,
                out feature);
        FeatureHandle(__instance) = DlssVulkan.IsFailed(result) ? 0 : feature;
        __instance.MaxRenderSize = maxRenderSize;
        Plugin.Log($"Native DLSS create {maxRenderSize} -> {displaySize} {quality}: 0x{result:X8}");
        return false;
    }

    private static bool Release(DLSSContext __instance)
    {
        ref nint feature = ref FeatureHandle(__instance);
        if (feature != 0)
        {
            uint result = DlssVulkan.SE2VKNgx_ReleaseDlss(feature);
            Plugin.Log($"Native DLSS release: 0x{result:X8}");
            feature = 0;
        }
        return false;
    }

    private static bool Evaluate(DLSSContext __instance, ID3D12GraphicsCommandList commandList, nint color, nint motionVectors, nint depth,
        nint exposure, nint output, DLSSUpscaler.DispatchSetup setup)
    {
        nint feature = FeatureHandle(__instance);
        if (feature == 0)
            return false;
        var captured = _views;
        _views = default;
        if (captured.Color?.D3DResource.NativePointer != color || captured.Output?.D3DResource.NativePointer != output)
        {
            Plugin.Log("Native DLSS: evaluate without the views captured from ComputeCommandList.DispatchDLSS; skipped.");
            return false;
        }
        var views = new VulkanResourceBindings.ViewLifetime(_api, _device);
        var eval = new DlssVulkan.EvalParams
        {
            Color = Image(views, captured.Color.D3DResource, false),
            Output = Image(views, captured.Output.D3DResource, true),
            Depth = Image(views, captured.Depth?.D3DResource, false),
            MotionVectors = Image(views, captured.MotionVectors?.D3DResource, false),
            Exposure = Image(views, captured.Exposure?.D3DResource, false),
            JitterOffsetX = setup.JitterPixelOffset.X,
            JitterOffsetY = setup.JitterPixelOffset.Y,
            RenderWidth = (uint)setup.RenderSize.X,
            RenderHeight = (uint)setup.RenderSize.Y,
            FrameTimeDeltaMs = setup.FrameTimeDelta,
            Reset = setup.LastUpdateWasSmooth ? 0 : 1,
        };
        CoreSystems.GPUResourcePool.DelayedDisposeNonpooled(views);
        uint result;
        using (var rec = Core.Record(commandList))
            result = DlssVulkan.SE2VKNgx_EvaluateDlss(rec.Commands, feature, &eval);
        _evaluations++;
        if (!_loggedEvaluate || DlssVulkan.IsFailed(result) && _evaluations < 8)
        {
            _loggedEvaluate = true;
            Plugin.Log($"Native DLSS evaluate {setup.RenderSize} -> {setup.DisplaySize}: 0x{result:X8} " +
                $"(color {eval.Color.Format} layout {eval.Color.Layout}, output {eval.Output.Format}, depth {eval.Depth.Format})");
        }
        return false;
    }

    private static DlssVulkan.Image Image(VulkanResourceBindings.ViewLifetime views, ID3D12Resource resource, bool storage)
    {
        if (resource == null || resource.NativePointer == 0)
            return default;
        VkImage image = VendorImages.Resolve(Core.Interop, resource, storage, out VkImageLayout layout, out VkFormat format, out var desc);
        bool depthFormat = VendorImages.IsDepth(format);
        var usage = new VkImageViewUsageCreateInfo { usage = storage ? VkImageUsageFlags.Storage : VkImageUsageFlags.Sampled };
        var create = new VkImageViewCreateInfo
        {
            pNext = &usage, image = image, viewType = VkImageViewType.Image2D, format = format,
            subresourceRange = new VkImageSubresourceRange(depthFormat ? VkImageAspectFlags.Depth : VkImageAspectFlags.Color, 0, 1, 0, 1),
        };
        Check(_api.vkCreateImageView(_device, &create, null, out VkImageView view), "create a DLSS image view");
        views.Retain(view, resource);
        return new DlssVulkan.Image
        {
            Handle = image, View = view, Format = format, Width = (uint)desc.Width, Height = desc.Height,
            ReadWrite = storage ? 1u : 0u, Layout = layout,
        };
    }

    private static void Check(VkResult result, string operation)
    {
        if (result != VkResult.Success)
            throw new InvalidOperationException($"Could not {operation}: {result}.");
    }
}
