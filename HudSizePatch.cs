using System;
using System.Linq;
using HarmonyLib;
using Keen.VRage.Library.Mathematics;

namespace SE2VK;

// LinuxCompat fault: its first UI draw overwrites the HUD size that an earlier resize has set. Our presentation
// resizes at the start, so the HUD was too large in about a third of the starts.
internal static class HudSizePatch
{
    internal static void Apply(Harmony harmony)
    {
        try
        {
            Plugin.Log("HUD size fix is " + Patch(harmony));
        }
        catch (Exception error)
        {
            Plugin.Log($"HUD size fix is off: {error}");
        }
    }

    private static string Patch(Harmony harmony)
    {
        var type = AppDomain.CurrentDomain.GetAssemblies()
            .Select(assembly => assembly.GetType("ClientPlugin.Patches.Rendering.MainUISystemPatch"))
            .FirstOrDefault(found => found != null);
        if (type == null)
            return "off: LinuxCompat is not loaded.";
        var resolve = type.GetMethod("ResolveViewportResolution", AccessTools.all, [typeof(Vector2)]);
        var layout = type.GetField("_layoutResolution", AccessTools.all);
        var render = type.GetField("_renderResolution", AccessTools.all);
        var gate = type.GetField("ResolutionLock", AccessTools.all)?.GetValue(null);
        if (resolve?.ReturnType != typeof(Vector2) || layout?.FieldType != typeof(Vector2) ||
            render?.FieldType != typeof(Vector2) || gate == null)
            return "off: this LinuxCompat version is unknown.";

        // Tries the fault out, because a version number would not show a repaired LinuxCompat.
        lock (gate)
        {
            var (oldLayout, oldRender) = (layout.GetValue(null), render.GetValue(null));
            var resized = new Vector2(2, 2);
            layout.SetValue(null, resized);
            render.SetValue(null, default(Vector2));
            resolve.Invoke(null, [new Vector2(1, 1)]);
            bool kept = resized.Equals(layout.GetValue(null));
            layout.SetValue(null, oldLayout);
            render.SetValue(null, oldRender);
            if (kept)
                return "off: this LinuxCompat keeps the size itself.";
        }
        harmony.Patch(resolve, prefix: new HarmonyMethod(typeof(HudSizePatch), nameof(KeepLayout)));
        return "on.";
    }

    // Sets both sizes, so the original finds nothing left to overwrite.
    private static void KeepLayout(Vector2 __0, object ___ResolutionLock, ref Vector2 ____layoutResolution,
        ref Vector2 ____renderResolution)
    {
        lock (___ResolutionLock)
        {
            if (____renderResolution.X > 0 && ____renderResolution.Y > 0)
                return;
            ____renderResolution = __0;
            if (____layoutResolution == default)
                ____layoutResolution = __0;
        }
    }
}
