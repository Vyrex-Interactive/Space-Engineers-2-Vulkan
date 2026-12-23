using HarmonyLib;
using Keen.VRage.Render.Data;
using Keen.VRage.Render12.Core.Systems;

namespace SE2VK;

// Test hook: SE2VK_FORCE_NIGHT_VISION=1 keeps night vision on, so its compute pass runs without player input.
internal static class ForceNightVisionPatch
{
    internal static void Apply(Harmony harmony)
    {
        harmony.Patch(AccessTools.PropertyGetter(typeof(SettingsManager), nameof(SettingsManager.NightVision)),
            postfix: new HarmonyMethod(typeof(ForceNightVisionPatch), nameof(Enable)));
        Plugin.Log("Test hook: night vision forced on.");
    }

    private static void Enable(ref NightVisionSettings __result) => __result.Enabled = true;
}
