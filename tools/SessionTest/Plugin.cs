using System;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using HarmonyLib;
using Keen.Game2.Client.GameSystems.CameraSystems;
using Keen.Game2.Client.RuntimeSystems;
using Keen.Game2.Simulation.RuntimeSystems;
using Keen.Game2.Simulation.RuntimeSystems.CoreScenes;
using Keen.Game2.Simulation.RuntimeSystems.Saves;
using Keen.VRage.Core;
using Keen.VRage.Core.EngineComponents;
using Keen.VRage.Core.Plugins;
using Keen.VRage.Core.Render;
using Keen.VRage.Core.Worlds;
using Keen.VRage.Library.Filesystem.StorageManagers;
using Keen.VRage.Library.Mathematics;
using Keen.VRage.Render.EngineComponents;
using Keen.VRage.Render.Options;

namespace SessionTest;

/// <summary>
/// Test only: walks through a play session and logs each step to SessionTest.log next to this DLL. Start the game with
/// -startContent:EmptyWorld. SESSION_STEP is the number of seconds between steps (30).
/// SESSION_STEPS is a regex that picks steps by name, all without it. SESSION_RESIZES is their number (61).
/// </summary>
public class Plugin : IPlugin
{
    private static readonly string LogPath = Path.Combine(Path.GetDirectoryName(typeof(Plugin).Assembly.Location)!, "SessionTest.log");
    private static readonly long Pause = 1000 * (long.TryParse(Environment.GetEnvironmentVariable("SESSION_STEP"), out long s) ? s : 30);
    private static IGameApp? _app;
    private static SaveSessionComponent? _save;
    private static CameraSystemComponent? _camera;
    private static bool _loaded;
    private static long _nextResize, _next, _waitingSince;
    private static int _step, _resizes;
    private static bool _pictured;

    private static readonly int Resizes = int.TryParse(Environment.GetEnvironmentVariable("SESSION_RESIZES"), out int n) ? n : 61;
    private static readonly (string Name, bool NeedsWorld, Action Run)[] Steps =
    new (string, bool, Action)[]
    {
        ("third person", true, () => AccessTools.Method(typeof(CameraSystemComponent), "ToggleCameraView").Invoke(_camera, null)),
        ("save", true, () => _save!.AutosaveGame()),
        ("window 1600x900", true, () => Resize(new Vector2I(1600, 900))),
        ("window 1920x1080", true, () => Resize(new Vector2I(1920, 1080))),
        ($"{Resizes} resizes", true, () => _resizes = Resizes),
        ("ray tracing off", true, () => Options().Raytracing = RenderOptions.Raytracing.Disabled),
        ("ray tracing high", true, () => Options().Raytracing = RenderOptions.Raytracing.High),
        ("DLSS", true, () => Options().AntiAliasing = RenderOptions.AntiAliasing.DLSS),
        ("FSR", true, () => Options().AntiAliasing = RenderOptions.AntiAliasing.FSR),
        ("main menu", true, () => { _loaded = false; _app!.Disconnect(); }),
        ("second world", false, () => Load(Scene().Single<DefaultWorldsComponent>().TryFindDefaultWorldContainerId("ClassicSurvival"))),
        ("main menu again", true, () => { _loaded = false; _app!.Disconnect(); }),
        ("load the save", false, () => Load(Scene().Single<IOptions>().TryGetPart<GameOptions>()?.LatestGame)),
        ("main menu 3", true, () => { _loaded = false; _app!.Disconnect(); }),
        ("second world again", false, () => Load(Scene().Single<DefaultWorldsComponent>().TryFindDefaultWorldContainerId("ClassicSurvival"))),
        ("main menu 4", true, () => { _loaded = false; _app!.Disconnect(); }),
        ("load the save again", false, () => Load(Scene().Single<IOptions>().TryGetPart<GameOptions>()?.LatestGame)),
        ("exit", true, () => _app!.ExitGame()),
    }.Where(step => Regex.IsMatch(step.Item1, Environment.GetEnvironmentVariable("SESSION_STEPS") ?? "")).ToArray();

    public Plugin(PluginHost host)
    {
        File.WriteAllText(LogPath, "");
        var harmony = new Harmony("yellow51.sessiontest");
        harmony.Patch(AccessTools.Method("Keen.Game2.GameAppComponent:PostInit"), postfix: new HarmonyMethod(typeof(Plugin), nameof(OnApp)));
        harmony.Patch(AccessTools.GetDeclaredMethods(typeof(SaveSessionComponent)).Find(m => m.Name.EndsWith(".OnWorldLoaded")),
            postfix: new HarmonyMethod(typeof(Plugin), nameof(OnLoaded)));
        harmony.Patch(AccessTools.Method(typeof(CameraSystemComponent), "PrepareInputContext"), postfix: new HarmonyMethod(typeof(Plugin), nameof(OnCamera)));
        harmony.Patch(AccessTools.Method(typeof(VRageCore), nameof(VRageCore.Update)), postfix: new HarmonyMethod(typeof(Plugin), nameof(OnUpdate)));
    }

    private static void OnApp(object __instance) => _app = (IGameApp)__instance;

    private static void OnCamera(CameraSystemComponent __instance) => _camera = __instance;

    private static void OnLoaded(SaveSessionComponent __instance)
    {
        _save = __instance;
        _loaded = true;
        _next = Environment.TickCount64 + Pause;
        Log("world loaded");
    }

    private static void OnUpdate()
    {
        long now = Environment.TickCount64;
        if (_resizes > 0)
        {
            _next = now + Pause;
            if (now >= _nextResize)
            {
                _nextResize = now + 400;
                Resize(--_resizes % 2 == 1 ? new Vector2I(1600, 900) : new Vector2I(1920, 1080));
            }
        }
        if (_app == null || _step == Steps.Length || now < _next)
            return;
        var (name, needsWorld, run) = Steps[_step];
        if (needsWorld && !_loaded)
        {
            if (_waitingSince == 0)
                _waitingSince = now;
            if (now - _waitingSince < 180_000)
                return;
            Log($"FAIL {name}: no world after 180 s");
            _step = Steps.Length;
            return;
        }
        if (!_pictured)
        {
            _pictured = true;
            _next = now + 2000;
            Picture($"before {name}");
            return;
        }
        _pictured = false;
        _waitingSince = 0;
        _step++;
        _next = now + Pause;
        Log($"step {_step}/{Steps.Length}: {name}");
        try { run(); }
        catch (Exception e) { Log($"FAIL {name}: {e}"); }
        Picture($"right after {name}");
    }

    private static GameCoreScene Scene() => Traverse.Create(_app).Property("Scene").GetValue<GameCoreScene>();

    private static RenderOptionsPart2 Options()
    {
        var options = Scene().Single<IOptions>().TryGetPart<RenderOptionsPart2>()!;
        // Any other preset overrides the single options, and setting an option to its stored value does not leave the preset.
        options.Preset = RenderOptions.Preset.Custom;
        return options;
    }

    private static void Resize(Vector2I size)
    {
        var system = RenderEngineComponent.Instance.RenderContracts.GetRenderSystem();
        var settings = system.DisplaySettings;
        settings.Resolution = size;
        system.SetDisplaySettings(in settings);
    }

    private static void Load(ContainerId? save)
    {
        if (save == null)
            throw new InvalidOperationException("No such save.");
        _loaded = false;
        _app!.LoadGame(new WorldLoadArgs { SaveId = save, SkipDebugMenuWarning = true, SkipNewerSaveWarning = true });
    }

    // With SE2VK_PRESENT_CAPTURE set, adds a frame to the ones that SE2VK writes.
    private static void Picture(string when)
    {
        var capture = AccessTools.TypeByName("SE2VK.PresentCapture");
        if (AccessTools.Field(capture, "_frames") is not { } field || field.GetValue(null) is not ulong[] { Length: > 0 } frames)
            return;
        ulong frame = (ulong)AccessTools.Field(capture, "_next").GetValue(null)! + 5;
        field.SetValue(null, (ulong[])[.. frames, frame]);
        Log($"picture present-{frame} {when}");
    }

    private static void Log(string text) => File.AppendAllText(LogPath, $"{DateTime.Now:HH:mm:ss.fff} {text}\n");
}
