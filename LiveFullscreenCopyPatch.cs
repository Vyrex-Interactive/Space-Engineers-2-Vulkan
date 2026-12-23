using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using HarmonyLib;
using Keen.VRage.Render.Data;
using Keen.VRage.Render12.Core;
using Keen.VRage.Render12.Core.CommandLists;
using Keen.VRage.Render12.Core.Systems;
using Keen.VRage.Render12.PostProcessStage;
using Keen.VRage.Render12.Resources.BindableBuffers;
using Keen.VRage.Render12.Resources.PipelineStates;
using Keen.VRage.Render12.Resources.Views;
using Keen.VRage.Render12.Utils;
using Vortice.Direct3D12;

namespace SE2VK;

internal static class LiveFullscreenCopyPatch
{
    private static readonly ConditionalWeakTable<CopyJob, Configuration> Configurations = new();
    private static AccessTools.FieldRef<BindableBufferManager, TransientUploadMemory> _uploadMemory;
    private static NativeFullscreenCopyPass _pass;
    private static readonly PassCreation Creation = new();
    private static bool _failed;
    private static bool _enabled;
    private static bool _smokeFallback;
    [ThreadStatic] private static Invocation? _invocation;

    internal readonly record struct Invocation(BlendState Blend, IRenderTargetView Destination, ITexture2DView Source,
        ITexture2DView Opacity, bool Normalize);
    private sealed record Configuration(BlendState Blend);

    internal static bool HasResources => _pass != null;

    internal static void Apply(Harmony harmony)
    {
        _uploadMemory = AccessTools.FieldRefAccess<BindableBufferManager, TransientUploadMemory>("_transientConstantBufferMemory");
        harmony.Patch(AccessTools.GetDeclaredConstructors(typeof(CopyJob))[0], postfix: Hook(nameof(InitializeJob)));
        harmony.Patch(AccessTools.Method(typeof(CopyJob), nameof(CopyJob.DoWork)), prefix: Hook(nameof(Capture)),
            finalizer: Hook(nameof(Restore)));
        ScreenshotCaptureBounds.Apply(harmony);
        if (Environment.GetEnvironmentVariable("SE2VK_FULLSCREEN_COPY_TEST") == "1")
            harmony.Patch(AccessTools.Method(typeof(SceneDrawSystem), "ApplyToneMapping"),
                transpiler: Hook(nameof(ExerciseFallback)));
        _enabled = true;
        Plugin.Log("Live Vulkan fullscreen copy hooks installed.");
    }

    private static HarmonyMethod Hook(string name) => new(typeof(LiveFullscreenCopyPatch), name);

    private static void InitializeJob(CopyJob __instance, BlendState blendState)
        => Configurations.Add(__instance, new Configuration(blendState));

    private static void Capture(CopyJob __instance, IRenderTargetView destination, ITexture2DView source,
        CopyJob.PostProcess? postProcess, ITexture2DView opacitySource, out Invocation? __state)
    {
        __state = _invocation;
        _invocation = Configurations.TryGetValue(__instance, out var config)
            ? new Invocation(config.Blend, destination, source, opacitySource, postProcess == CopyJob.PostProcess.Normalize)
            : null;
    }

    private static void Restore(Invocation? __state) => _invocation = __state;

    private static IEnumerable<CodeInstruction> ExerciseFallback(IEnumerable<CodeInstruction> source)
    {
        var code = source.ToList();
        var field = AccessTools.Field(typeof(PostProcessSettings), nameof(PostProcessSettings.Enable));
        int index = code.Select((instruction, index) => (instruction, index))
            .Single(entry => entry.instruction.LoadsField(field)).index;
        code.Insert(index + 1, new CodeInstruction(OpCodes.Call,
            AccessTools.Method(typeof(LiveFullscreenCopyPatch), nameof(PostProcessEnabled))));
        return code;
    }

    private static bool PostProcessEnabled(bool original)
    {
        if (_smokeFallback || CoreSystems.FrameSpan.FrameId < 2000)
            return original;
        _smokeFallback = true;
        Plugin.Log("Fullscreen copy smoke exercised the game's post-processing fallback.");
        return false;
    }

    internal static bool TryDraw(ID3D12GraphicsCommandList nativeList, DirectCommandList list, in GraphicsState state)
    {
        if (!_enabled || _failed || _invocation is not { } inputs)
            return false;
        var roots = list._requestedRootParameters;
        var constants = roots[0].Item2.TransientConstantBuffer;
        if (!constants.HasValue || roots[3].Item2.Object is not IStructuredBufferView data)
            return false;
        try
        {
            _pass ??= Creation.Try(() => new NativeFullscreenCopyPass(CoreSystems.DeviceWrap.D3DDevice));
            if (_pass == null)
                return false;
            return _pass.TryDraw(nativeList, inputs, state, _uploadMemory(CoreSystems.BindableBuffers),
                constants.Value, data, list._requestedBlendFactor);
        }
        catch (Exception error)
        {
            _failed = NoD3D12Patch.GiveUp("Could not prepare the Vulkan fullscreen copy", error);
            return false;
        }
    }

    internal static bool TryPreprocess(ID3D12GraphicsCommandList nativeList, ComputeCommandList list, uint x, uint y, uint z)
    {
        if (!_enabled || _failed || x != 1 || y != 1 || z != 1 || _invocation is not { Normalize: true } inputs)
            return false;
        var roots = list._requestedRootParameters;
        var constants = roots[0].Item2.TransientConstantBuffer;
        if (!constants.HasValue || roots[2].Item2.Object is not IRWStructuredBufferView data)
            return false;
        try
        {
            _pass ??= Creation.Try(() => new NativeFullscreenCopyPass(CoreSystems.DeviceWrap.D3DDevice));
            if (_pass == null)
                return false;
            return _pass.TryPreprocess(nativeList, inputs.Source, _uploadMemory(CoreSystems.BindableBuffers),
                constants.Value, data);
        }
        catch (Exception error)
        {
            _failed = NoD3D12Patch.GiveUp("Could not prepare the Vulkan copy normalization", error);
            return false;
        }
    }

    internal static void DisposeDevice()
    {
        _pass?.Dispose();
        _pass = null;
        _failed = false;
        _smokeFallback = false;
    }
}
