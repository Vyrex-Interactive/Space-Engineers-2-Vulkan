using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection.Emit;
using HarmonyLib;
using Keen.VRage.Render12.Core;
using Keen.VRage.Render12.Core.CommandLists;
using Keen.VRage.Render12.Resources.BindableBuffers;
using Keen.VRage.Render12.Resources.PipelineStates;
using Keen.VRage.Render12.Resources.Views;
using Keen.VRage.Render12.UIStage;
using Keen.VRage.Render12.UIStage.Buffers;
using Keen.VRage.Render12.UIStage.Sprites;
using Keen.VRage.Render12.Utils;
using Vortice.Direct3D12;

namespace SE2VK;

internal static class LiveSpritePatch
{
    internal readonly record struct Batch(IRenderTargetView Target, UIBufferPage Page, int Color, int Mask, bool Premultiply);
    [ThreadStatic] private static Batch? _batch;
    private static AccessTools.FieldRef<BindableBufferManager, TransientUploadMemory> _upload;
    private static NativeSpritePass _pass;
    private static readonly PassCreation Creation = new();
    private static bool _enabled, _failed;
    private static bool _reported, _reportedMissing;

    internal static bool HasResources => _pass != null;

    internal static void Apply(Harmony harmony)
    {
        _upload = AccessTools.FieldRefAccess<BindableBufferManager, TransientUploadMemory>("_transientConstantBufferMemory");
        bool exercise = Environment.GetEnvironmentVariable("SE2VK_SPRITE_COMPARE") == "1";
        harmony.Patch(AccessTools.Method(typeof(SpriteRenderer), nameof(SpriteRenderer.Draw)),
            prefix: new HarmonyMethod(typeof(LiveSpritePatch), nameof(Capture)),
            transpiler: exercise ? new HarmonyMethod(typeof(LiveSpritePatch), nameof(ExerciseVariants)) : null,
            finalizer: new HarmonyMethod(typeof(LiveSpritePatch), nameof(Restore)));
        _enabled = true;
        Plugin.Log("Live Vulkan UI sprite hook installed.");
    }

    private static void Capture(SpriteRenderer __instance, ref UITargetSetup target, UIBufferPage vertexPage,
        SpriteBatch batch, out Batch? __state)
    {
        __state = _batch;
        _batch = new Batch(target.RenderTarget, vertexPage, batch.Texture.TextureIndex,
            (batch.MaskTexture ?? __instance._missingAlphaMaskTexture).TextureIndex, batch.PremultipliedAlpha);
    }

    private static void Restore(Batch? __state) => _batch = __state;

    private static IEnumerable<CodeInstruction> ExerciseVariants(IEnumerable<CodeInstruction> source)
    {
        var instructions = source.ToList();
        var getter = AccessTools.PropertyGetter(typeof(SpriteBatch), nameof(SpriteBatch.PremultipliedAlpha));
        int at = instructions.Select((instruction, index) => (instruction, index))
            .Single(item => item.instruction.Calls(getter)).index;
        instructions.Insert(at + 1, new CodeInstruction(OpCodes.Call,
            AccessTools.Method(typeof(LiveSpritePatch), nameof(SelectTestVariant))));
        return instructions;
    }

    private static bool SelectTestVariant(bool original)
    {
        if (!_failed && CoreSystems.FrameSpan.FrameId >= 1900 && _batch is { Target.Name: "FinalLDRTexture" } batch &&
            _pass is { } pass && !pass.HasCompared(false))
        {
            _batch = batch with { Premultiply = false };
            return false;
        }
        return original;
    }

    internal static bool TryDraw(ID3D12GraphicsCommandList native, DirectCommandList list, in GraphicsState state,
        uint instanceCount, uint firstInstance)
    {
        if (!_enabled || _batch is not { } batch || instanceCount == 0)
            return false;
        if (_failed)
            return UiDrawCounts.Fallback("sprite pass disabled by an error");
        if (list._requestedRootParameters[1].Item2.TransientConstantBuffer is not { } constants)
            return UiDrawCounts.Fallback("sprite constants");
        if (!_reported)
        {
            _reported = true;
            Plugin.Log($"UI sprite draw from Render12: {state.PSO.Name}, {batch.Page.Stride}-byte stride, " +
                $"color slot {batch.Color}, mask slot {batch.Mask}, {batch.Target.Name}.");
        }
        if (!ManagedVulkanTextures.TryGet(batch.Color, out var color) || !ManagedVulkanTextures.TryGet(batch.Mask, out var mask))
        {
            if (!_reportedMissing)
            {
                _reportedMissing = true;
                Plugin.Log($"Vulkan sprite texture descriptors unavailable for color slot {batch.Color}, mask slot {batch.Mask}.");
            }
            return UiDrawCounts.Fallback(ManagedVulkanTextures.TryGet(batch.Color, out _) ? "sprite mask descriptor" : "sprite color descriptor");
        }
        try
        {
            _pass ??= Creation.Try(() => new NativeSpritePass(CoreSystems.DeviceWrap.D3DDevice));
            if (_pass == null)
                return UiDrawCounts.Fallback("sprite pass disabled by an error");
            return _pass.TryDraw(native, batch, in state, _upload(CoreSystems.BindableBuffers), constants,
                color, mask, instanceCount, firstInstance) && UiDrawCounts.Native("sprite");
        }
        catch (Exception error)
        {
            _failed = NoD3D12Patch.GiveUp("Could not prepare the Vulkan UI sprite draw", error);
            return UiDrawCounts.Fallback("sprite pass disabled by an error");
        }
    }

    internal static void DisposeDevice()
    {
        _pass?.Dispose();
        _pass = null;
        _failed = false;
    }
}
