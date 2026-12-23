using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using HarmonyLib;
using Keen.VRage.Render12.Core;
using Keen.VRage.Render12.Core.CommandLists;
using Keen.VRage.Render12.Core.Device;
using Keen.VRage.Render12.Resources.PipelineStates;
using Keen.VRage.Render12.Resources.Shaders;
using RootSignature = Keen.VRage.Render12.Resources.RootSignature.RootSignature;
using Vortice.Direct3D12;

namespace SE2VK;

// Fullscreen ScreenQuadJob draws (deferred lights, atmosphere, sky) recorded natively from the PSO description and root signature.
internal static class NativeScreenQuadPatch
{
    internal sealed record Info(string Name, GraphicsPSODescription Description, RootSignature Root);

    // Proven against Render12 by readback; SE2VK_NATIVE_SCREEN_QUADS=all or a comma list overrides it for testing.
    // Entries are exact pass names, so a pass nobody compared can't come along with its job.
    // HBAOJob.BlurX, AmbientLightJob, MultiAtmosphereAdditiveJob, SkyboxMotionVectorsJob, IndirectAtmosphereJob and DirectionalLightJob
    // differ by at most one step of the target format, DirectionalLightShadowJob and IndirectCloudsJob by under 0.0005 (DXC SPIR-V
    // vs DXIL codegen). Lighting passes were proven in daylight (SE2VK_TIME_OF_DAY=0.25 at the ClassicSurvival spawn).
    // Local lights, SSS, cloud and fog passes were proven in the TestScenePatch scenes, with ray tracing on and off (docs/PLAN.md).
    private static readonly string[] Proven =
    [
        "BloomJob.PreFilterAntiFlicker", "BloomJob.DownsampleBlur", "BloomJob.UpsampleBlur",
        "MergeShadowCascades", "HBAOJob.LinearizeDepth", "HBAOJob.DeinterleaveDepth", "HBAOJob.CoarseAO", "HBAOJob.ReinterleaveAO", "HBAOJob.BlurX", "HBAOJob.BlurY",
        "DirectionalLightShadowJob.BlurHorizontal", "DirectionalLightShadowJob.BlurVertical", "AmbientLightJob",
        "MultiAtmosphereAdditiveJob", "CloudWeatherMapJob", "CopyJob", "CubeTextureMipMapGenerationJob", "DepthCopyJob",
        "EyeAdaptation.DownSample", "EyeAdaptation.EyeAdaptation", "FSR4_1_2GetLinearExposure", "DirectionalLightShadowJob", "DirectionalLightShadowAnisotropyJob",
        "SkyboxMotionVectorsJob", "IndirectAtmosphereJob", "DirectionalLightJob", "AtmosphereMultiplyJob", "IndirectCloudsJob",
        "StencilCopyJob", "FXAAJob", "HighlightBlurYps", "OutlineBlend",
        "PointLightsJob", "AreaLightsJob", "CaspuleLightsJob", "LightLocalSSSJob", "DirectionalSSSLightJob",
        "DirectionalLightSSSShadowJob", "AmbientLightJobSSS", "CloudComposite", "LocalFogJob", "SRVMipMapPrefilterJob", "ResolveOITJob",
        "WaterMesh_ClearThickness", "WaterTracing.WaterThicknessCorrectionJob", "WaterJob.DepthBlurX", "WaterJob.DepthBlurY",
        "WaterJob.ThicknessBlurX", "WaterJob.ThicknessBlurY", "WaterJob.NormalsBlurX", "WaterJob.NormalsBlurY",
        "WaterEffects_UpdateHeightmap", "WaterEffects_RecordSolidsVelocity", "WaterEffects_VelocityUpdate_Unification",
        "WaterEffects_VelocityUpdate_Diffusion", "WaterEffects_VelocityUpdate_Divergence", "WaterEffects_VelocityUpdate_Pressure",
        "WaterEffects_VelocityUpdate_Output",
    ];
    private static readonly ConditionalWeakTable<GraphicsPSO, Info> Infos = new();
    private static readonly Harmony Lifetime = new(Plugin.HarmonyId + ".screen-quads");
    private static readonly HashSet<string> Seen = new();
    private static readonly bool Survey = Environment.GetEnvironmentVariable("SE2VK_SCREEN_QUAD_SURVEY") == "1";
    private static HashSet<string> _names;
    private static bool _all, _failed, _stopping;
    private static NativeScreenQuadPass _pass;
    private static readonly PassCreation Creation = new();

    internal static bool HasResources => _pass != null;

    internal static void Apply(Harmony harmony)
    {
        string selection = Environment.GetEnvironmentVariable("SE2VK_NATIVE_SCREEN_QUADS");
        _all = selection == "all";
        _names = new HashSet<string>(selection is { Length: > 0 } && !_all
            ? selection.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries) : Proven);
        _stopping = false;
        harmony.Patch(AccessTools.Method(typeof(GraphicsPSOManager), "ReloadInternalPSOAsync"),
            prefix: new HarmonyMethod(typeof(NativeScreenQuadPatch), nameof(Record)));
        Lifetime.Patch(AccessTools.Method(typeof(DeviceWrap), nameof(DeviceWrap.Dispose)),
            prefix: new HarmonyMethod(typeof(NativeScreenQuadPatch), nameof(ReleaseDevice)));
        if (float.TryParse(Environment.GetEnvironmentVariable("SE2VK_TIME_OF_DAY"), System.Globalization.CultureInfo.InvariantCulture,
                out _timeOfDay) && AccessTools.TypeByName("Keen.Game2.Simulation.GameSystems.Sun.SunSessionComponent") is { } sun)
            Lifetime.Patch(AccessTools.Method(sun, "GetSunDirection"), prefix: new HarmonyMethod(typeof(NativeScreenQuadPatch), nameof(FixSun)));
        Plugin.Log($"Native Vulkan screen-quad hook installed for {(_all ? "all passes" : string.Join(", ", _names))}.");
    }

    private static float _timeOfDay;

    // Test only: SE2VK_TIME_OF_DAY (fraction of a day) pins the sun, so lighting compares run in daylight.
    private static void FixSun(object __instance)
    {
        var traverse = Traverse.Create(__instance);
        if (traverse.Property<bool>("SunRotation").Value)
            traverse.Property<bool>("SunRotation").Value = false;
        if (traverse.Property<float>("TimeOfDayOffset").Value != _timeOfDay)
            traverse.Property<float>("TimeOfDayOffset").Value = _timeOfDay;
    }

    private static void Record(GraphicsPSOManager.Key key, GraphicsPSO graphicsPSO)
    {
        var description = key.PSODescription;
        if (!description.VertexShader.Handle.Equals(ShaderHandles.ScreenSpaceVertexShader) ||
            description.PixelShader.Handle.RelativePath.Length == 0 || description.ViewInstanceCount != 0 ||
            description.HullShader.Handle.RelativePath.Length != 0 || description.DomainShader.Handle.RelativePath.Length != 0 ||
            description.GeometryShader.Handle.RelativePath.Length != 0)
            return;
        Infos.AddOrUpdate(graphicsPSO, new Info(key.DebugName, description, key.RootSignature));
    }

    internal static bool TryDraw(ID3D12GraphicsCommandList native, DirectCommandList list, in GraphicsState state)
    {
        if (_failed || _stopping || !Infos.TryGetValue(state.PSO, out var info))
            return false;
        if (Survey && Seen.Add(info.Name))
            Plugin.Log($"Screen quad {info.Name}: {info.Description.PixelShader.Handle.RelativePath}, " +
                $"{info.Root.RootParameters.Length} root parameters, blend {info.Description.BlendState}, " +
                $"depth-stencil {info.Description.DepthStencilState}, targets [{string.Join(", ", info.Description.RenderTargetFormats)}].");
        if (!_all && !_names.Contains(info.Name))
        {
            // Nothing draws these in game version 4.1.1.97. The water ones need ENABLE_STOCHASTIC_TRANSPARENCY, a constant that is false.
            if ((info.Name is "LightLocalJob" or "EnvironmentProbeFactorBlendingJob" || info.Name.StartsWith("Water Stochastic ") ||
                info.Name.StartsWith("Water Write Occlusion Depth")) && Seen.Add(info.Name))
                Plugin.Log($"Screen quad {info.Name} was drawn on Render12, but it was thought to be unused.");
            return false;
        }
        try
        {
            _pass ??= Creation.Try(() => new NativeScreenQuadPass(CoreSystems.DeviceWrap.D3DDevice));
            if (_pass == null)
                return false;
            return _pass.TryDraw(native, list, in state, info);
        }
        catch (Exception error)
        {
            _failed = NoD3D12Patch.GiveUp($"Native Vulkan screen quad {info.Name} failed", error);
            return false;
        }
    }

    private static void ReleaseDevice()
    {
        // Renderer shutdown drains the queues before disposing DeviceWrap.
        _pass?.Dispose();
        _pass = null;
        _failed = false;
        if (_stopping)
            Lifetime.UnpatchAll(Lifetime.Id);
    }

    internal static void Stop()
    {
        _stopping = true;
        if (_pass == null)
            Lifetime.UnpatchAll(Lifetime.Id);
    }
}
