using System;
using System.Linq;
using System.Threading;
using HarmonyLib;

namespace SE2VK;

// Game bug: a world load blocks the main thread until this save ends, and the save's next step waits in the main thread's queue.
internal static class SteamSaveDeadlockPatch
{
    private const string Signature = "Keen.VRage.Library.Threading.Task SaveSteamData(Keen.VRage.Library.Filesystem.IFileSystem, " +
        "Keen.VRage.Steam.Data.SteamUgcMetadata, System.Object)";

    internal static void Apply(Harmony harmony)
    {
        var method = Type.GetType("Keen.VRage.Steam.Extensions.SteamHelperExtensions, VRage.Steam")?
            .GetMethods(AccessTools.all).FirstOrDefault(m => m.ToString() == Signature);
        if (method == null)
        {
            Plugin.Log("SaveSteamData fix is off: this game version has no matching method.");
            return;
        }
        harmony.Patch(method, prefix: new HarmonyMethod(typeof(SteamSaveDeadlockPatch), nameof(LeaveMainThread)),
            finalizer: new HarmonyMethod(typeof(SteamSaveDeadlockPatch), nameof(Restore)));
        Plugin.Log("SaveSteamData fix is on.");
    }

    // Without a context the game continues the save on its workers.
    private static void LeaveMainThread(out SynchronizationContext __state)
    {
        __state = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(null);
        if (__state != null)
            Plugin.Log("SaveSteamData moved off the main thread.");
    }

    private static void Restore(SynchronizationContext __state) => SynchronizationContext.SetSynchronizationContext(__state);
}
