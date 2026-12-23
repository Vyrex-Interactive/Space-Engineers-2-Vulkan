using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using Vortice.Direct3D12;
using System.Threading;
using HarmonyLib;
using Keen.VRage.Core.Render.Data;
using Keen.VRage.Render12.Core;
using Keen.VRage.Render12.Core.CommandLists;
using Keen.VRage.Render12.Resources.PipelineStates;
using Keen.VRage.Render12.Resources.Views;
using Keen.VRage.Render12.Core.Device;
using RenderRootParameterType = Keen.VRage.Render12.Resources.RootSignature.RootParameterType;
using Keen.VRage.Render12.Resources.Shaders;
using SE2VK.Shaders;
using Vortice.Vulkan;
using GameBooleanTask = Keen.VRage.Library.Threading.Task<bool>;

namespace SE2VK;

internal static class NativeComputePipelinePatch
{
    private sealed record Pipeline(NativeCachePass Program)
    {
        internal bool FirstDispatch = true;
        internal bool ReportedFallback;
        internal long ComparedFrame = -1;
        internal int ComparedInFrame;
    }

    private static readonly ConcurrentDictionary<ComputePSO, Pipeline> Pipelines = new(ReferenceEqualityComparer.Instance);
    private static readonly ConcurrentDictionary<ComputePSO, Pipeline> Pending = new(ReferenceEqualityComparer.Instance);
    private static readonly Harmony Lifetime = new(Plugin.HarmonyId + ".native-compute");
    private static volatile bool _stopping;
    private static int _created;
    // SE2VK_ROOT_COMPUTE_COMPARE(_FRAME) are the particle-path names: they compare from frame 1500 by default.
    private static readonly bool RootCompare = Environment.GetEnvironmentVariable("SE2VK_ROOT_COMPUTE_COMPARE") == "1";
    private static readonly bool Compare = RootCompare || Environment.GetEnvironmentVariable("SE2VK_COMPUTE_COMPARE") == "1";
    private static readonly long CompareFrame = long.TryParse(Environment.GetEnvironmentVariable("SE2VK_COMPUTE_COMPARE_FRAME") ??
        Environment.GetEnvironmentVariable("SE2VK_ROOT_COMPUTE_COMPARE_FRAME"), out long frame) ? frame : RootCompare ? 1500 : 0;

    // SE2VK_NATIVE_PARTICLES=1 without SE2VK_NATIVE_COMPUTE_PSOS=1 limits the path to the GPU particle passes;
    // SE2VK_NATIVE_COMPUTE_PSOS=<name,name> limits it to those PSOs.
    private static readonly string OnlyList = Environment.GetEnvironmentVariable("SE2VK_NATIVE_COMPUTE_PSOS");
    private static readonly HashSet<string> Only = OnlyList == "1" ? null :
        OnlyList is { Length: > 0 } ? OnlyList.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToHashSet(StringComparer.Ordinal) :
        new(StringComparer.Ordinal)
        {
            "PrepareParticleCountersJob", "ListEmitterProxiesJob", "PrepareParticleEmitters", "CullParticleEmittersJob",
            "WriteEmitterTransformsJob", "ParticleEmitterProcessingJob", "ParticleEmissionJob", "EmitterRestoreJob",
            "ParticlePrepareSimulationJob", "ParticleSimulationJob", "ParticleSortingJob", "PrepareParticleLighting",
            "ParticleLightingJob",
        };

    // SE2VK_COMPUTE_COMPARE_EVERY=<frames> compares again after that many frames; SE2VK_COMPUTE_COMPARE_ONLY=<name,name> limits it to those PSOs.
    private static readonly long CompareEvery = long.TryParse(Environment.GetEnvironmentVariable("SE2VK_COMPUTE_COMPARE_EVERY"), out long every) ? every : 0;
    // SE2VK_COMPUTE_COMPARE_BURST=<name,name> compares the first 16 dispatches of a compared frame, such as every mip of MipGen.
    private static readonly HashSet<string> CompareBurst =
        (Environment.GetEnvironmentVariable("SE2VK_COMPUTE_COMPARE_BURST") ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries).ToHashSet();
    private static readonly HashSet<string> CompareOnly = Environment.GetEnvironmentVariable("SE2VK_COMPUTE_COMPARE_ONLY") is { Length: > 0 } only ?
        only.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToHashSet(StringComparer.Ordinal) : null;

    private static bool CompareNow(Pipeline pipeline, string name)
    {
        long frame = CoreSystems.FrameSpan.FrameId;
        if (!Compare || frame < CompareFrame || CompareOnly?.Contains(name) == false)
            return false;
        if (pipeline.ComparedFrame == frame)
            return CompareBurst.Contains(name) && ++pipeline.ComparedInFrame < 16;
        pipeline.ComparedInFrame = 0;
        return pipeline.ComparedFrame < 0 || CompareEvery > 0 &&
            (frame - pipeline.ComparedFrame >= CompareEvery || ComputeCompareRetry.Due(name));
    }
    [ThreadStatic] private static bool _stockDispatch;
    private static readonly bool TracePsos = Environment.GetEnvironmentVariable("SE2VK_TRACE_PSOS") == "1";

    internal static bool IsNative(ComputePSO pso) => pso != null && Pipelines.ContainsKey(pso);

    internal static void Stop()
    {
        _stopping = true;
        if (Pipelines.IsEmpty)
            Lifetime.UnpatchAll(Lifetime.Id);
    }

    private static void ReleaseDevice()
    {
        foreach (var table in new[] { Pipelines, Pending })
            foreach (var entry in table)
                if (table.TryRemove(entry.Key, out var pipeline))
                    pipeline.Program.Dispose();
        if (_stopping)
            Lifetime.UnpatchAll(Lifetime.Id);
    }

    internal static void Apply(MethodInfo dispatch)
    {
        _stopping = false;
        try
        {
            Lifetime.Patch(AccessTools.Method(typeof(DeviceWrap), nameof(DeviceWrap.Dispose)),
                prefix: Hook(nameof(ReleaseDevice)));
            Lifetime.Patch(AccessTools.Method(typeof(ComputePSO), nameof(ComputePSO.GPUDispose)),
                prefix: Hook(nameof(Retire)));
            Lifetime.Patch(AccessTools.Method(typeof(ComputePSO), nameof(ComputePSO.Initialize)),
                postfix: Hook(nameof(Activate)));
            Lifetime.Patch(dispatch, prefix: Hook(nameof(Dispatch)));
            Lifetime.Patch(AccessTools.Method(typeof(ComputeCommandList), nameof(ComputeCommandList.ExecuteIndirect)),
                prefix: Hook(nameof(ExecuteIndirect)));
            Lifetime.Patch(AccessTools.Method(typeof(CommandSignature), nameof(CommandSignature.Initialize)),
                postfix: Hook(nameof(SignatureCreated)));
            // Postfix: the reload disposes the PSO synchronously before its first await. Render12 still
            // builds its own PSO so a dispatch whose bindings the Vulkan path cannot express falls back.
            Lifetime.Patch(AccessTools.Method(typeof(ComputePSOManager), "ReloadInternalPSOAsync"),
                postfix: Hook(nameof(Create)));
        }
        catch
        {
            Stop();
            throw;
        }
        Plugin.Log("Native Vulkan compute pipeline creation hook installed.");
    }

    private static readonly HashSet<RootParamKind> Supported =
    [
        RootParamKind.IRWStructuredBufferView, RootParamKind.IStructuredBufferView, RootParamKind.IConstantBufferView,
        RootParamKind.Constant32Bit, RootParamKind.SRVManaged, RootParamKind.ITexture2DView, RootParamKind.ITextureCubeView,
        RootParamKind.IRWTexture2DView, RootParamKind.Texture2DTable, RootParamKind.CubeTextureTable, RootParamKind.StructuredBufferTable,
        RootParamKind.RWTexture2DViewTable, RootParamKind.IRWCountedStructuredBufferView, RootParamKind.IRWTexture2DArrayView,
    ];

    private static readonly HashSet<string> Excluded =
        (Environment.GetEnvironmentVariable("SE2VK_NATIVE_COMPUTE_EXCLUDE") ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries).ToHashSet();
    // shortcut: one of the RTGI_/ReSTIR_ pipelines loses the device in ClassicSurvival (2026-12-19), opt in until bisected.
    private static readonly bool RayTracedGi = Environment.GetEnvironmentVariable("SE2VK_NATIVE_RTGI") == "1";
    // SE2VK_NATIVE_SRV_MANAGED=0 keeps PSOs that read the bindless mirror (SRVManaged) on Render12. Loss B was ArmorGlobal's function memory, not the mirror (see SpirvFunctionMemory).
    private static readonly bool NativeManaged = Environment.GetEnvironmentVariable("SE2VK_NATIVE_SRV_MANAGED") != "0";
    private static Dictionary<string, string> _shaderFiles;

    // The game lowercases shader paths. Linux file names keep their case.
    internal static string ResolveShader(string relative)
    {
        if (_shaderFiles == null)
        {
            string root = System.IO.Path.GetFullPath(System.IO.Path.Combine(AppContext.BaseDirectory, "../VRage/GameData/Engine/Shaders"));
            _shaderFiles = System.IO.Directory.EnumerateFiles(root, "*.hlsl", System.IO.SearchOption.AllDirectories)
                .Select(path => System.IO.Path.GetRelativePath(root, path))
                .ToDictionary(path => path.Replace('\\', '/').ToLowerInvariant(), StringComparer.Ordinal);
        }
        return _shaderFiles.GetValueOrDefault(relative.Replace('\\', '/').ToLowerInvariant());
    }

    private static HarmonyMethod Hook(string name) => new(typeof(NativeComputePipelinePatch), name);

    private static void Create(ComputePSOManager.Key key, ComputePSO computePSO)
    {
        string name = key.DebugName;
        if (TracePsos)
            Plugin.Log($"Compute PSO {name}: {key.ComputeShader.Handle.RelativePath} [{string.Join(" ", key.ComputeShader.Defines.Select(d => d.Name + "=" + d.Value))}] {key.ComputeShader.CustomOptions} roots " + string.Join(", ",
                key.RootSignature.RootParameters.Select(p => $"{p.Type}(r{p.InitialRegister} s{p.Space} n{p.DescriptorCount}{(p.IsNullable ? "?" : "")})")));
        if (_stopping || CoreSystems.EarlyTaskExit || Excluded.Contains(name) || Only?.Contains(name) == false ||
            (!RayTracedGi && (name.StartsWith("RTGI_", StringComparison.Ordinal) || name.StartsWith("ReSTIR_", StringComparison.Ordinal))))
            return;
        var description = key.ComputeShader;
        string file = ResolveShader(description.Handle.RelativePath);
        var parameters = key.RootSignature.RootParameters;
        if (file == null || parameters.Length == 0)
            return;

        var roots = new RootParam[parameters.Length];
        for (int i = 0; i < parameters.Length; i++)
        {
            var parameter = parameters[i];
            if (!Enum.TryParse(parameter.Type.ToString(), out RootParamKind kind) || !Supported.Contains(kind) ||
                (kind == RootParamKind.SRVManaged && !NativeManaged) ||
                (parameter.DescriptorCount != 1 && kind != RootParamKind.SRVManaged && !VkRootBinder.IsTable(kind)) ||
                (parameter.IsNullable && kind is RootParamKind.SRVManaged or RootParamKind.Constant32Bit))
                return;
            roots[i] = new RootParam(kind, parameter.InitialRegister, parameter.Space, parameter.DescriptorCount, VkShaderStageFlags.Compute);
        }

        if (description.Defines.Any(define => define.Name == "PASS_VERTEX_BAKING"))
            roots = [.. roots, new RootParam(RootParamKind.VertexBias, 9, 0, Stages: VkShaderStageFlags.Compute)];
        var defines = description.Defines.Select(define => (define.Name, string.IsNullOrEmpty(define.Value) ? null : define.Value)).ToArray();
        var options = description.CustomOptions;
        string entry = options?.EntryFunction ?? "__ComputeShader";
        string model = options is { } custom ? $"{custom.ShaderModel.Major}_{custom.ShaderModel.Minor}" : "6_1";
        NativeCachePass program;
        try
        {
            program = new NativeCachePass(file, roots, defines, entry, model);
        }
        catch (Exception error)
        {
            Plugin.Log($"Vulkan compute pipeline {key.DebugName} ({file}) stays on Render12: " +
                (error is NotSupportedException ? error.Message : error.ToString()));
            return;
        }

        // ComputePSO.Initialize disposes the old state first, so the pipeline activates after it.
        lock (Pending)
        {
            if (Pending.TryGetValue(computePSO, out var stale))
                stale.Program.Dispose();
            Pending[computePSO] = new Pipeline(program);
        }
        // With a cold SPIR-V cache Render12 can finish its PSO first; Initialize has then already run and will not activate this one.
        if (computePSO.IsValid())
            Activate(computePSO);
        if (Interlocked.Increment(ref _created) is <= 12 or 50 or 100 or 200)
            Plugin.Log($"Created Vulkan compute pipeline {key.DebugName} ({file}), {_created} so far.");
    }

    private static void Activate(ComputePSO __instance)
    {
        lock (Pending)
            if (Pending.TryRemove(__instance, out var pipeline))
                Pipelines[__instance] = pipeline;
    }

    private static void Retire(ComputePSO __instance)
    {
        if (Pipelines.TryRemove(__instance, out var pipeline))
            CoreSystems.GPUResourcePool.DelayedDisposeNonpooled(pipeline.Program);
    }

    // Signatures of [Dispatch] or [root constant 0, Dispatch]: (int stride, bool constant).
    private static readonly ConditionalWeakTable<CommandSignature, object> DispatchSignatures = new();

    private static void SignatureCreated(CommandSignature __instance, CommandSignatureDescription desc)
    {
        var arguments = desc.IndirectArguments;
        bool constant = arguments is { Length: 2 } && arguments[0].Type == IndirectArgumentType.Constant && desc.ByteStride >= 16 &&
            arguments[0].Constant is { RootParameterIndex: 0, DestOffsetIn32BitValues: 0, Num32BitValuesToSet: 1 };
        if (constant && arguments[1].Type == IndirectArgumentType.Dispatch ||
            arguments is { Length: 1 } && arguments[0].Type == IndirectArgumentType.Dispatch && desc.ByteStride >= 12)
            DispatchSignatures.AddOrUpdate(__instance, (desc.ByteStride, constant));
        else
            DispatchSignatures.Remove(__instance);
    }

    private static bool ExecuteIndirect(ComputeCommandList __instance, ComputePSO pso, CommandSignature commandSignature,
        int maxCommandCount, IStructuredBufferView argumentBuffer, int argumentBufferOffset, IStructuredBufferView countBuffer,
        int countBufferOffset)
    {
        if (_stockDispatch || !Pipelines.TryGetValue(pso, out var pipeline))
            return true;
        if (maxCommandCount <= 0 || argumentBuffer == null || !DispatchSignatures.TryGetValue(commandSignature, out var signature) ||
            signature is not (int stride, bool constant) || !pipeline.Program.TryIndirect(argumentBuffer, argumentBufferOffset, (uint)stride,
                (uint)maxCommandCount, constant, countBuffer, countBufferOffset, out var indirect))
            return Fallback(pipeline, pso, "its indirect arguments use an unsupported signature or buffer");
        Action stock = null;
        if (CompareNow(pipeline, pso.Name) && !UsesNativeBuffers(__instance))
        {
            pipeline.ComparedFrame = CoreSystems.FrameSpan.FrameId;
            stock = () =>
            {
                _stockDispatch = true;
                try { __instance.ExecuteIndirect(pso, commandSignature, maxCommandCount, argumentBuffer, argumentBufferOffset, countBuffer, countBufferOffset); }
                finally { _stockDispatch = false; }
            };
        }
        if (!pipeline.Program.TryRecord(__instance, 0, 0, 0, stock, $"{pso.Name} (indirect x{maxCommandCount})", indirect))
            return Fallback(pipeline, pso, $"its bound resources do not fit Vulkan descriptors ({pipeline.Program.LastFailure})");
        CoreSystems.Stats.FrameStats.ExecuteIndirectCount++;
        if (pipeline.FirstDispatch)
        {
            pipeline.FirstDispatch = false;
            Plugin.Log($"Dispatched {pso.Name} indirectly with its Vulkan pipeline ({maxCommandCount} commands).");
        }
        return false;
    }

    private static bool UsesNativeBuffers(ComputeCommandList commands) =>
        commands._requestedRootParameters.Any(parameter => parameter.Item2.Object is GameVulkanStorageBuffer);

    private static bool Fallback(Pipeline pipeline, ComputePSO pso, string reason)
    {
        if (!pipeline.ReportedFallback)
        {
            pipeline.ReportedFallback = true;
            Plugin.Log($"{pso.Name} dispatched through Render12: {reason}.");
        }
        return true;
    }

    private static bool Dispatch(ComputeCommandList __instance, ComputePSO pso, int threadGroupCountX,
        int threadGroupCountY, int threadGroupCountZ)
    {
        if (_stockDispatch || !Pipelines.TryGetValue(pso, out var pipeline))
            return true;
        Action stock = null;
        if (CompareNow(pipeline, pso.Name) &&
            !__instance._requestedRootParameters.Any(parameter => parameter.Item2.Object is GameVulkanStorageBuffer))
        {
            pipeline.ComparedFrame = CoreSystems.FrameSpan.FrameId;
            stock = () =>
            {
                _stockDispatch = true;
                try { __instance.Dispatch(pso, threadGroupCountX, threadGroupCountY, threadGroupCountZ); }
                finally { _stockDispatch = false; }
            };
        }
        if (!pipeline.Program.TryRecord(__instance, checked((uint)threadGroupCountX), checked((uint)threadGroupCountY),
            checked((uint)threadGroupCountZ), stock, $"{pso.Name} ({threadGroupCountX}×{threadGroupCountY}×{threadGroupCountZ})"))
        {
            if (__instance._requestedRootParameters.Any(parameter => parameter.Item2.Object is GameVulkanStorageBuffer))
                throw new InvalidOperationException($"Vulkan dispatch buffers for {pso.Name} do not match its layout.");
            if (!pipeline.ReportedFallback)
            {
                pipeline.ReportedFallback = true;
                Plugin.Log($"{pso.Name} dispatched through Render12: its bound resources do not fit Vulkan descriptors ({pipeline.Program.LastFailure}).");
            }
            return true;
        }
        CoreSystems.Stats.FrameStats.DispatchCount++;
        if (pipeline.FirstDispatch)
        {
            pipeline.FirstDispatch = false;
            Plugin.Log($"Dispatched {pso.Name} with its Vulkan pipeline and {threadGroupCountX} workgroups.");
        }
        return false;
    }
}
