using System;
using System.Reflection;
using HarmonyLib;
using Keen.VRage.Library.Mathematics;

namespace SE2VK;

internal static class GameSdlThread
{
    private static MethodInfo _invoke;
    private static MethodInfo _prepare;

    internal static void Invoke(Action action)
    {
        if (_invoke == null)
        {
            var thread = AccessTools.TypeByName("ClientPlugin.Platform.SdlThread");
            _invoke = thread == null ? null : AccessTools.Method(thread, "Invoke", new[] { typeof(Action) });
        }
        if (_invoke == null)
            throw new NotSupportedException("Linux Compat's SDL thread dispatcher is unavailable.");
        _invoke.Invoke(null, new object[] { action });
    }

    internal static void PrepareWindow(nint window, Vector2I size)
    {
        if (_prepare == null)
        {
            var platform = AccessTools.TypeByName("ClientPlugin.Platform.SdlPlatformWindow");
            _prepare = platform == null ? null : AccessTools.Method(platform, "PrepareForSwapChain");
        }
        if (_prepare == null)
            throw new NotSupportedException("Linux Compat's SDL window preparation is unavailable.");
        _prepare.Invoke(null, new object[] { window, size });
    }
}
