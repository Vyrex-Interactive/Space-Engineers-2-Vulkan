using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using Keen.VRage.Render.Data;
using Keen.VRage.Render12.Core;
using Keen.VRage.Render12.Core.CommandLists;
using Keen.VRage.Render12.Core.Systems.CommonResources;
using Keen.VRage.Render12.PostProcessStage;
using Keen.VRage.Render12.Primitives.Frame;
using Keen.VRage.Render12.Resources.BindableBuffers;
using Keen.VRage.Render12.Resources.PipelineStates;
using Keen.VRage.Render12.Resources.Views;
using Keen.VRage.Render12.Utils;
using Vortice.Direct3D12;

namespace SE2VK;

internal static class LiveToneMappingPatch
{
    internal enum Variant { Basic, AlphaLuminance, Disabled }

    private static AccessTools.FieldRef<ToneMappingJob, ComputePSO> _basic;
    private static AccessTools.FieldRef<ToneMappingJob, ComputePSO> _alpha;
    private static AccessTools.FieldRef<ToneMappingJob, ComputePSO> _off;
    private static AccessTools.FieldRef<BindableBufferManager, TransientUploadMemory> _uploadMemory;
    private static NativeToneMappingPass _pass;
    private static readonly PassCreation Creation = new();
    private static bool _enabled;
    private static bool _failed;
    private static readonly bool ExerciseVariants = Environment.GetEnvironmentVariable("SE2VK_TONE_MAPPING_COMPARE") == "1" &&
        Environment.GetEnvironmentVariable("SE2VK_NATIVE_PRESENT_TEST") == "1";
    private static TransientConstantBuffer _frame;
    private static int _dirtIndex;
    [ThreadStatic] private static Invocation? _invocation;

    private readonly record struct Invocation(Variant Variant, ITexture2DView Source, ITexture2DView Exposure,
        ITexture2DView Bloom, IRWTexture2DView Destination);

    internal static bool HasResources => _pass != null;
    internal static bool ReadyForComparison => !ExerciseVariants || CoreSystems.FrameSpan.FrameId >= 1600;

    internal static void Apply(Harmony harmony)
    {
        _basic = AccessTools.FieldRefAccess<ToneMappingJob, ComputePSO>("_psoBasic");
        _alpha = AccessTools.FieldRefAccess<ToneMappingJob, ComputePSO>("_psoAlphaLuminance");
        _off = AccessTools.FieldRefAccess<ToneMappingJob, ComputePSO>("_psoDisableToneMapping");
        _uploadMemory = AccessTools.FieldRefAccess<BindableBufferManager, TransientUploadMemory>("_transientConstantBufferMemory");
        harmony.Patch(AccessTools.Method(typeof(SettingsGroup), "CreateFrameSettings"),
            transpiler: new HarmonyMethod(typeof(LiveToneMappingPatch), nameof(CaptureFrameSettings)));
        harmony.Patch(AccessTools.Method(typeof(ToneMappingJob), nameof(ToneMappingJob.DoWork)),
            transpiler: new HarmonyMethod(typeof(LiveToneMappingPatch), nameof(CaptureInputs)));
        _enabled = true;
        Plugin.Log("Live Vulkan tone-mapping hooks installed.");
    }

    private static IEnumerable<CodeInstruction> CaptureFrameSettings(IEnumerable<CodeInstruction> source)
    {
        var code = source.ToList();
        var call = code.Single(instruction => instruction.operand is MethodInfo method &&
            method.DeclaringType == typeof(BindableBufferManager) &&
            method.Name == nameof(BindableBufferManager.CreateTransientConstantBuffer) &&
            method.GetParameters()[1].ParameterType == typeof(FrameSettings).MakeByRefType());
        call.opcode = OpCodes.Call;
        call.operand = AccessTools.Method(typeof(LiveToneMappingPatch), nameof(RecordFrameSettings));
        return code;
    }

    private static TransientConstantBuffer RecordFrameSettings(BindableBufferManager buffers, string name, in FrameSettings data)
    {
        _frame = buffers.CreateTransientConstantBuffer(name, in data);
        _dirtIndex = data.Post.DirtTextureId;
        return _frame;
    }

    private static IEnumerable<CodeInstruction> CaptureInputs(IEnumerable<CodeInstruction> source)
    {
        var code = source.ToList();
        if (ExerciseVariants)
        {
            if (code[0].opcode != OpCodes.Ldarg_S)
                throw new InvalidOperationException("The tone-mapping PSO selection changed.");
            code.Insert(1, new CodeInstruction(OpCodes.Call,
                AccessTools.Method(typeof(LiveToneMappingPatch), nameof(SelectAlphaForTest))));
            var toneMapping = AccessTools.Field(typeof(PostProcessSettings), nameof(PostProcessSettings.ToneMapping));
            int test = code.FindIndex(instruction => instruction.LoadsField(toneMapping));
            if (test < 0)
                throw new InvalidOperationException("The tone-mapping setting read changed.");
            code.Insert(test + 1, new CodeInstruction(OpCodes.Call,
                AccessTools.Method(typeof(LiveToneMappingPatch), nameof(EnableToneMappingForTest))));
        }
        var dispatch = AccessTools.Method(typeof(ComputeCommandList), nameof(ComputeCommandList.Dispatch),
            new[] { typeof(ComputePSO), typeof(int), typeof(int), typeof(int) });
        int index = code.Select((instruction, index) => (instruction, index))
            .Single(entry => entry.instruction.Calls(dispatch)).index;
        var call = code[index];
        var loadJob = new CodeInstruction(OpCodes.Ldarg_0);
        loadJob.labels.AddRange(call.ExtractLabels());
        loadJob.blocks.AddRange(call.ExtractBlocks());
        code.InsertRange(index, new[] { loadJob, new CodeInstruction(OpCodes.Ldarg_2),
            new CodeInstruction(OpCodes.Ldarg_3), new CodeInstruction(OpCodes.Ldarg_S, (byte)4),
            new CodeInstruction(OpCodes.Ldarg_S, (byte)5) });
        call.opcode = OpCodes.Call;
        call.operand = AccessTools.Method(typeof(LiveToneMappingPatch), nameof(Dispatch));
        return code;
    }

    private static bool SelectAlphaForTest(bool original)
    {
        if (_failed || !ReadyForComparison || _pass?.HasCompared(Variant.Disabled) == true)
            return original;
        return _pass?.HasCompared(Variant.Basic) == true;
    }

    private static bool EnableToneMappingForTest(bool original)
    {
        if (_failed || !ReadyForComparison || _pass?.HasCompared(Variant.Disabled) == true)
            return original;
        return _pass?.HasCompared(Variant.AlphaLuminance) != true;
    }

    private static void Dispatch(ComputeCommandList commands, ComputePSO pso, int x, int y, int z,
        ToneMappingJob job, ITexture2DView source, ITexture2DView exposure, ITexture2DView bloom, IRWTexture2DView destination)
    {
        Variant? variant = pso == _basic(job) ? Variant.Basic : pso == _alpha(job) ? Variant.AlphaLuminance
            : pso == _off(job) ? Variant.Disabled : null;
        var previous = _invocation;
        if (variant.HasValue)
            _invocation = new Invocation(variant.Value, source, exposure, bloom, destination);
        try { commands.Dispatch(pso, x, y, z); }
        finally { _invocation = previous; }
    }

    internal static bool TryRecord(ID3D12GraphicsCommandList list, uint x, uint y, uint z)
    {
        if (!_enabled || _failed || _invocation is not { } inputs || _frame.D3DGPUAddress == 0 ||
            !ManagedVulkanTextures.TryGet(_dirtIndex, out var dirt))
            return false;
        try
        {
            _pass ??= Creation.Try(() => new NativeToneMappingPass(CoreSystems.DeviceWrap.D3DDevice));
            if (_pass == null)
                return false;
            var upload = _uploadMemory(CoreSystems.BindableBuffers);
            return _pass.TryRecord(list, inputs.Variant, upload, _frame, inputs.Source, inputs.Exposure,
                inputs.Bloom, dirt, inputs.Destination, x, y, z);
        }
        catch (Exception error)
        {
            _failed = NoD3D12Patch.GiveUp("Could not prepare live Vulkan tone mapping", error);
            return false;
        }
    }

    internal static void DisposeDevice()
    {
        _pass?.Dispose();
        _pass = null;
        _frame = default;
        _failed = false;
    }
}
