using System;
using HarmonyLib;
using Keen.VRage.Render12.Core;
using Keen.VRage.Render12.Core.CommandLists;
using Keen.VRage.Render12.Resources.BindableBuffers;
using Keen.VRage.Render12.Resources.PipelineStates;
using Keen.VRage.Render12.Resources.Views;
using Keen.VRage.Render12.UIStage;
using Keen.VRage.Render12.UIStage.Buffers;
using Keen.VRage.Render12.UIStage.Vectors;
using Vortice.Direct3D12;

namespace SE2VK;

internal static class LiveVectorPatch
{
    internal enum Variant { Font, Coverage, General, Multicolor }
    internal readonly record struct Batch(IRenderTargetView Target, UIBufferPage Vertex, UIBufferPage Index, Variant Variant);
    [ThreadStatic] private static Batch? _batch;
    private static NativeVectorPass _pass;
    private static readonly PassCreation Creation = new();
    private static bool _failed;
    internal static bool HasResources => _pass != null;

    internal static void Apply(Harmony harmony)
    {
        var type = typeof(VectorRenderer);
        foreach (var (method, prefix) in new[] { ("DrawFontInternal", nameof(CaptureFont)), (nameof(VectorRenderer.DrawVectorGraphics), nameof(CaptureGraphic)) })
            harmony.Patch(AccessTools.Method(type, method), prefix: new HarmonyMethod(typeof(LiveVectorPatch), prefix),
                finalizer: new HarmonyMethod(typeof(LiveVectorPatch), nameof(Restore)));
        Plugin.Log("Live Vulkan vector UI hooks installed.");
    }

    private static void CaptureFont(VectorRenderer __instance, ref UITargetSetup target, UIBufferPage vertexPage,
        UIBufferPage indexPage, GraphicsPSO pso, out Batch? __state)
    {
        __state = _batch;
        _batch = new Batch(target.RenderTarget, vertexPage, indexPage,
            pso == __instance._fontCoveragePSO ? Variant.Coverage : Variant.Font);
    }

    private static void CaptureGraphic(ref UITargetSetup target, UIBufferPage vertexPage, UIBufferPage indexPage,
        IVectorUIBatch batch, out Batch? __state)
    {
        __state = _batch;
        _batch = new Batch(target.RenderTarget, vertexPage, indexPage, batch.IsMulticolor ? Variant.Multicolor : Variant.General);
    }

    private static void Restore(Batch? __state) => _batch = __state;

    internal static bool TryDraw(ID3D12GraphicsCommandList native, DirectCommandList list, in GraphicsState state,
        uint indexCount, uint firstIndex, int vertexOffset)
    {
        if (_batch is not { } batch || indexCount == 0)
            return false;
        if (_failed)
            return UiDrawCounts.Fallback("vector pass disabled by an error");
        var roots = list._requestedRootParameters;
        if (roots[0].Item2.Object is not PersistentConstantBuffer constant ||
            roots[1].Item2.Object is not ITexture2DView curve || roots[2].Item2.Object is not ITexture2DView band)
            return UiDrawCounts.Fallback("vector constants, curve or band texture");
        try
        {
            _pass ??= Creation.Try(() => new NativeVectorPass(CoreSystems.DeviceWrap.D3DDevice));
            if (_pass == null)
                return UiDrawCounts.Fallback("vector pass disabled by an error");
            return _pass.TryDraw(native, batch, in state, constant, curve, band, indexCount, firstIndex, vertexOffset) && UiDrawCounts.Native("vector");
        }
        catch (Exception error)
        {
            _failed = NoD3D12Patch.GiveUp("Could not prepare the Vulkan vector UI draw", error);
            return UiDrawCounts.Fallback("vector pass disabled by an error");
        }
    }

    internal static void DisposeDevice()
    {
        _pass?.Dispose();
        _pass = null;
        _failed = false;
    }
}
