using System;
using System.Linq;
using HarmonyLib;
using Keen.Game2.Client.GameSystems.CameraSystems;
using Keen.Game2.Client.GameSystems.Weather;
using Keen.VRage.Core.Game.Components;
using Keen.VRage.Core.Game.Data;
using Keen.VRage.Core;
using Keen.VRage.DCS.Components;
using Keen.VRage.Library.Mathematics;
using Keen.VRage.Library.Utils;
using Keen.VRage.Render.Contracts;
using Keen.VRage.Render.Data;
using Keen.VRage.Render12.SceneSystem.Components;

namespace SE2VK;

// Test only: puts the scene into states some lighting passes need before their parity compares can prove anything.
// SE2VK_TEST_FLORA=1 puts a row of plant models in front of the camera (only flora and grass set the stencil bit the SSS passes test),
// SE2VK_WEATHER=1 spawns a random weather event at the camera (fog modifiers feed LocalFogJob, clouds CloudComposite),
// SE2VK_WEATHER=force also overrides every weather modifier with dense fog and full cloud cover (WeatherSettings.OverrideModifiers),
// SE2VK_TEST_SETTINGS=1 turns on god rays, screen-space reflections, constant exposure, the plain bloom prefilter and HBAO normals from
// depth, =2 does the same with the single-atmosphere mode in place of god rays (each has its own pass),
// =3 only turns off the screen-space reflections of water, to tell their effect on a compare from the rest.
// SE2VK_TEST_LIGHTS=1 puts a point, spot, area and capsule light a few meters in front of the camera (the local light passes).
internal static class TestScenePatch
{
    // From FloraDebugMenuConfiguration.def.
    private static readonly string[] FloraModels =
    [
        "5fca0092-7630-4009-a17f-b46ce0c887a3", "049ab038-6100-45a5-b8f9-dc43de1ecb7d", "354a42bf-a0f2-4bf7-94f3-5fd010c5f325",
        "c7deacf9-e4c8-4c57-9900-92ec633af9a9", "06d712b0-b982-40b4-9e43-a72e528b7929", "91107889-3e4a-4b67-8f57-b76027734e20",
        "7e66e6c6-5161-4c22-8e4e-675ec757b3f8", "e77179de-cf1d-4e65-9a23-ad45014327a3", "7ab07da2-87f5-418d-bd77-865add77cb94",
        "ace68645-174f-47f6-bc5b-e221f37aa1e6",
    ];
    private static bool _flora, _weather, _forceWeather, _lights;
    private static string _settings;

    internal static void Apply(Harmony harmony)
    {
        _flora = Environment.GetEnvironmentVariable("SE2VK_TEST_FLORA") == "1";
        var weatherEnv = Environment.GetEnvironmentVariable("SE2VK_WEATHER");
        _weather = weatherEnv is "1" or "force";
        _forceWeather = weatherEnv == "force";
        _lights = Environment.GetEnvironmentVariable("SE2VK_TEST_LIGHTS") == "1";
        _settings = Environment.GetEnvironmentVariable("SE2VK_TEST_SETTINGS");
        // A weather event takes minutes to fade in.
        if (_forceWeather)
            harmony.Patch(AccessTools.PropertyGetter(typeof(WeatherModifierEntityComponent), nameof(WeatherModifierEntityComponent.Opacity)),
                postfix: new HarmonyMethod(typeof(TestScenePatch), nameof(FullOpacity)));
        if (_flora || _weather || _lights || _settings is "1" or "2" or "3")
            harmony.Patch(AccessTools.Method(typeof(CameraSystemComponent), nameof(CameraSystemComponent.GiveCameraControlTo)),
                postfix: new HarmonyMethod(typeof(TestScenePatch), nameof(AfterCameraControl)));
    }

    private static void FullOpacity(ref float __result) => __result = 1;

    private static void AfterCameraControl(CameraSystemComponent __instance)
    {
        if (_settings is "1" or "2" or "3")
        {
            var settings = __instance.Entity.GetSession().Get<RenderContracts>().GetSettings();
            if (_settings == "3")
                settings.WaterSettings = settings.WaterSettings with { SSRMaxDepth = 0 };
            else
            {
                settings.AtmosphereSettings = settings.AtmosphereSettings with { GodRaysEnabled = true, SingleAtmosphereModeOptimization = _settings == "2" };
                settings.SSSRSettings = settings.SSSRSettings with { EnableOpaqueReflections = true };
                settings.PostProcessSettings = settings.PostProcessSettings with { EyeAdaptation = false, BloomAntiFlickerFilter = false };
                settings.HBAOSettings = settings.HBAOSettings with { UseGBufferNormals = false };
            }
            Plugin.Log($"Test scene: settings {_settings} applied.");
            _settings = null;
        }
        if (_flora)
        {
            _flora = false;
            var render = __instance.Entity.GetSession().Get<RenderContracts>();
            var root = render.CreateRootEntity("SE2VK test flora", __instance.RenderCameraEntity.Data.GetWorldTransform());
            for (int i = 0; i < FloraModels.Length; i++)
                render.CreateModelEntity($"SE2VK test flora {i}", new ResourceHandle(new Guid(FloraModels[i])),
                    new RelativeTransform(new Vector3(4 * i - 18, -2, -12)), root);
            Plugin.Log($"Test scene: {FloraModels.Length} flora models created in front of the camera.");
        }
        if (_weather && __instance.Entity.GetSession().Entities
                .Select(e => e.TryGet<PlanetWeatherClientComponent>()).FirstOrDefault(w => w != null) is { } weather)
        {
            _weather = false;
            var position = __instance.RenderCameraEntity.Data.GetWorldTransform().Position;
            weather.SpawnRandomWeatherEventAt(position);
            if (_forceWeather)
            {
                var settings = __instance.Entity.GetSession().Get<RenderContracts>().GetSettings();
                var forced = settings.WeatherSettings;
                forced.OverrideModifiers = true;
                forced.Tint = new ColorSRGB(200, 200, 210, 255); // the fog's opacity scales with the tint's alpha
                forced.CloudModifier = new CloudModifier { Density = 1f, Coverage = 1f, Hardness = 0.7f };
                forced.FogModifier = new FogModifier
                {
                    Density = 0.05f, Hardness = 0.1f, FalloffSize = 0.2f, ExtraRadiusExpansion = 0.35f, Brightness = 0.6f,
                    BrightnessNight = 0.5f, SunsetRatio = 0.2f, ForegroundOcclusion = 0.007f, ForegroundOcclusionNight = 0.02f,
                    InsideTransitionSoftness = 1f, NearbyBrightness = 0.03f, InternalDensity = 1.5f,
                };
                settings.WeatherSettings = forced;
            }
            Plugin.Log($"Test scene: weather event spawned at {position}.");
        }
        if (_lights)
        {
            _lights = false;
            var render = __instance.Entity.GetSession().Get<RenderContracts>();
            var camera = __instance.RenderCameraEntity.Data.GetWorldTransform();
            var root = render.CreateRootEntity("SE2VK test lights", camera);
            var color = new ColorLinear(40, 30, 20);
            render.CreatePointLightEntity("SE2VK test point", color, new RelativeTransform(new Vector3(-2, 0, -6)), root);
            render.CreateSpotLightEntity("SE2VK test spot", color, 0.8f, new RelativeTransform(new Vector3(0, 1, -2),
                Quaternion.CreateFromYawPitchRoll(0, -0.7f, 0)), root);
            render.CreateAreaLightEntity("SE2VK test area", color, new Vector2(1, 1), 1f, 0.5f, new RelativeTransform(new Vector3(2, 0, -6)), root);
            render.CreateCapsuleLightEntity("SE2VK test capsule", color, 2f, new RelativeTransform(new Vector3(0, 0.5f, -5)), 1f, root); // reach grows with the radius
            Plugin.Log($"Test scene: point, spot, area and capsule lights created in front of the camera at {camera.Position}.");
        }
    }
}
