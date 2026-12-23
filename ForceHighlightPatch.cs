using System;
using HarmonyLib;
using Keen.VRage.Core.Render;
using Keen.VRage.Library.Mathematics;
using Keen.VRage.Render.Contracts;
using Keen.VRage.Render.Data;
using Keen.VRage.Library.Utils;
using Keen.VRage.Render12.Core;
using Keen.VRage.Render12.SceneSystem.Components;

namespace SE2VK;

// Test hook: SE2VK_FORCE_HIGHLIGHT=1 highlights every model entity, so the highlight blur and blend
// screen quads run without player input and can be compared against Render12.
internal static class ForceHighlightPatch
{
    internal static void Apply(Harmony harmony)
    {
        harmony.Patch(AccessTools.Method(typeof(RenderContracts), nameof(RenderContracts.CreateModelEntity)),
            postfix: new HarmonyMethod(typeof(ForceHighlightPatch), nameof(Highlight)));
        harmony.Patch(AccessTools.Method(typeof(MeshEffectSystemComponent), nameof(MeshEffectSystemComponent.CreateMeshEffect)),
            prefix: new HarmonyMethod(typeof(ForceHighlightPatch), nameof(Exists)));
        Plugin.Log("Test hook: every model entity gets a highlight.");
    }

    private static void Highlight(RenderContracts __instance, ModelEntity __result)
    {
        try { __instance.GetMeshEffectSystem().CreateHighlight(__result, new HighlightProperties(new ColorSRGB(1f, 0.5f, 0f), 0f)); }
        catch (Exception e) { Plugin.Log($"Forced highlight failed: {e.Message}"); }
    }

    // Entities destroyed before the render thread replays the command, or without a model, crash Render12's CreateMeshEffect.
    private static bool Exists(RenderId modelEntity)
    {
        try { return CoreSystems.Scene.TryGetEntity(modelEntity, out var entity) && entity.Get<ModelEntityComponent>() != null; }
        catch { return false; }
    }
}
