using System;
using System.Collections.Generic;
using System.Collections.Concurrent;
using System.Linq;
using System.Reflection.Emit;
using HarmonyLib;
using Keen.VRage.Render12.Core;
using Keen.VRage.Render12.Core.CommandLists;
using Keen.VRage.Render12.Core.Device;
using Keen.VRage.Render12.Core.Systems;
using Keen.VRage.Render12.Resources.PipelineStates;
using Keen.VRage.Render12.Resources.Shaders;
using Keen.VRage.Render12.Resources.Views;
using Vortice.Direct3D12;
using RootSignature = Keen.VRage.Render12.Resources.RootSignature.RootSignature;

namespace SE2VK;

// Geometry passes draw through DirectCommandList.ExecuteIndirect with material PSOs. SE2VK_TRACE_GEOMETRY=1 logs them;
// SE2VK_NATIVE_GEOMETRY=proven, all or a comma list of pass names (GBuffer, Depth, DepthCascade, ...) records them in Vulkan. Off when unset.
internal static class NativeGeometryPatch
{
    /// <summary>Where the Vulkan draw arguments sit inside each command of a D3D12 command signature.</summary>
    internal sealed record DrawArguments(bool Indexed, uint Offset, uint Stride);

    internal sealed record Info(string Name, string Pass, GraphicsPSODescription Description, RootSignature Root, InputElementDescription[] InputLayout)
    {
        /// <summary>One vertex buffer at slot 0. Otherwise the layout is empty or the INSTANCE_INDEX identity stream.</summary>
        public bool PerVertex { get; } = InputLayout.Length != 0 && InputLayout.All(e => e.Slot == 0 && e.Classification == InputClassification.PerVertexData);
    }

    private static readonly DrawArguments Quad = new(false, 0, 0);
    // Passes that matched Render12 within 1/255 by readback.
    private static readonly string[] Proven = ["WaterMesh_DrawSurface", "WaterMesh_RecordThickness"];
    private static readonly ConcurrentDictionary<GraphicsPSO, GraphicsPSOManager.Key> Keys = new(ReferenceEqualityComparer.Instance);
    private static readonly ConcurrentDictionary<GraphicsPSO, Info> Infos = new(ReferenceEqualityComparer.Instance);
    private static readonly ConcurrentDictionary<GraphicsPSO, int> Traced = new(ReferenceEqualityComparer.Instance);
    private static readonly ConcurrentDictionary<CommandSignature, CommandSignatureDescription> Signatures = new(ReferenceEqualityComparer.Instance);
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<ID3D12CommandSignature, DrawArguments> DrawSignatures = new();
    private static readonly Harmony Lifetime = new(Plugin.HarmonyId + ".geometry");
    private static HashSet<string> _passes;
    private static bool _all, _trace, _failed, _stopping;
    private static volatile NativeGeometryPass _pass;
    private static readonly PassCreation Creation = new();
    private static readonly object Gate = new();

    internal static void Apply(Harmony harmony)
    {
        _trace = Environment.GetEnvironmentVariable("SE2VK_TRACE_GEOMETRY") == "1";
        string selection = Environment.GetEnvironmentVariable("SE2VK_NATIVE_GEOMETRY");
        _all = selection == "all";
        _passes = new HashSet<string>(selection == "proven" ? Proven
            : (selection ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
        _stopping = false;
        bool native = _all || _passes.Count > 0;
        if (!native && !_trace)
            return;
        harmony.Patch(AccessTools.Method(typeof(CommandSignature), nameof(CommandSignature.Initialize)),
            postfix: new HarmonyMethod(typeof(NativeGeometryPatch), nameof(Signature)));
        harmony.Patch(AccessTools.Method(typeof(GraphicsPSOManager), "ReloadInternalPSOAsync"),
            prefix: new HarmonyMethod(typeof(NativeGeometryPatch), nameof(Created)));
        var execute = AccessTools.Method(typeof(DirectCommandList), nameof(DirectCommandList.ExecuteIndirect),
            [typeof(GraphicsState).MakeByRefType(), typeof(CommandSignature), typeof(int), typeof(IStructuredBufferView), typeof(int),
                typeof(IStructuredBufferView), typeof(int)]);
        if (_trace)
            harmony.Patch(execute, prefix: new HarmonyMethod(typeof(NativeGeometryPatch), nameof(Indirect)));
        if (native)
        {
            harmony.Patch(execute, transpiler: new HarmonyMethod(typeof(NativeGeometryPatch), nameof(Transpile)));
            if (_all || _passes.Contains("DepthShadowCube") || _passes.Contains("DepthShadowMask"))
                harmony.Patch(AccessTools.Method(typeof(SceneDrawSystem), "RenderCubeShadows"),
                    prefix: new HarmonyMethod(typeof(NativeGeometryPatch), nameof(SingleFaceCubes)));
            Lifetime.Patch(AccessTools.Method(typeof(DeviceWrap), nameof(DeviceWrap.Dispose)),
                prefix: new HarmonyMethod(typeof(NativeGeometryPatch), nameof(ReleaseDevice)));
        }
        Plugin.Log($"Geometry hooks installed: trace {_trace}, native {(native ? _all ? "all passes" : string.Join(", ", _passes) : "off")}.");
    }

    internal static void Stop()
    {
        _stopping = true;
        Lifetime.UnpatchAll(Lifetime.Id);
    }

    private static void ReleaseDevice()
    {
        lock (Gate)
            _pass = null;
        _failed = false;
    }

    // Render12's own 6-draw fallback replaces its view-instanced PSOs, so cube shadows use the native depth path.
    private static void SingleFaceCubes() => CoreSystems.Settings._shadow.ForceCubeShadowFallback = true;

    private static IEnumerable<CodeInstruction> Transpile(IEnumerable<CodeInstruction> input)
    {
        var instructions = input.ToList();
        int index = instructions.FindIndex(i => (i.opcode == OpCodes.Callvirt || i.opcode == OpCodes.Call) &&
            i.operand is System.Reflection.MethodInfo m && m.Name == nameof(ID3D12GraphicsCommandList.ExecuteIndirect) &&
            typeof(ID3D12GraphicsCommandList).IsAssignableFrom(m.DeclaringType));
        if (index < 0)
            throw new InvalidOperationException("DirectCommandList.ExecuteIndirect has no ID3D12GraphicsCommandList.ExecuteIndirect call.");
        instructions[index] = new CodeInstruction(OpCodes.Call, AccessTools.Method(typeof(NativeGeometryPatch), nameof(Execute)))
        {
            labels = instructions[index].labels, blocks = instructions[index].blocks,
        };
        instructions.InsertRange(index, [new CodeInstruction(OpCodes.Ldarg_0), new CodeInstruction(OpCodes.Ldarg_1)]);
        return instructions;
    }

    // Replaces the D3D12 call at the end of DirectCommandList.ExecuteIndirect, after PrepareDraw and the resource transitions.
    private static void Execute(ID3D12GraphicsCommandList native, ID3D12CommandSignature signature, uint maxCount,
        ID3D12Resource arguments, ulong argumentOffset, ID3D12Resource count, ulong countOffset, DirectCommandList list, in GraphicsState state)
    {
        if (!DrawSignatures.TryGetValue(signature, out var layout) ||
            !TryDraw(native, signature, maxCount, arguments, argumentOffset, count, countOffset, list, in state, layout))
            native.ExecuteIndirect(signature, maxCount, arguments, argumentOffset, count, countOffset);
    }

    // The material step of deferred texturing, DrawInstanced(4, 1, 0, 0) in GeometryPassJob.DrawFullScreenQuad.
    internal static bool TryDrawQuad(ID3D12GraphicsCommandList native, DirectCommandList list, in GraphicsState state) =>
        TryDraw(native, null, 1, null, 0, null, 0, list, in state, Quad);

    private static bool TryDraw(ID3D12GraphicsCommandList native, ID3D12CommandSignature signature, uint maxCount,
        ID3D12Resource arguments, ulong argumentOffset, ID3D12Resource count, ulong countOffset, DirectCommandList list,
        in GraphicsState state, DrawArguments layout)
    {
        if (_failed || _stopping || _passes == null || state.PSO == null || !Infos.TryGetValue(state.PSO, out var info) ||
            !_all && !_passes.Contains(info.Pass))
            return false;
        try
        {
            var pass = _pass;
            if (pass == null)
                lock (Gate)
                    pass = _pass ??= Creation.Try(() => new NativeGeometryPass());
            if (pass == null)
                return false;
            return pass.TryDraw(native, list, in state, info, signature, maxCount, arguments, argumentOffset, count, countOffset, layout);
        }
        catch (Exception error)
        {
            _failed = NoD3D12Patch.GiveUp("Native Vulkan geometry failed", error);
            return false;
        }
    }

    private static void Signature(CommandSignature __instance, CommandSignatureDescription desc)
    {
        if (_trace)
            Signatures[__instance] = desc;
        DrawArguments layout = (desc.IndirectArguments, desc.ByteStride) switch
        {
            ([{ Type: IndirectArgumentType.DrawIndexed }], var stride) => new(true, 0, (uint)stride),
            // Flora impostors and volumes draw without indices from commands of indexed size.
            ([{ Type: IndirectArgumentType.Draw }], var stride) => new(false, 0, (uint)stride),
            // Water and flares: a root constant per draw, which the patched shaders read from the argument buffer (SpirvSourcePatches).
            ([{ Type: IndirectArgumentType.Constant, Constant.Num32BitValuesToSet: 1 }, { Type: IndirectArgumentType.DrawIndexed }], 24) => new(true, 4, 24),
            ([{ Type: IndirectArgumentType.Constant, Constant.Num32BitValuesToSet: 1 }, { Type: IndirectArgumentType.Draw }], 20) => new(false, 4, 20),
            _ => null,
        };
        if (__instance.D3DCommandSignature != null && layout != null)
            DrawSignatures.AddOrUpdate(__instance.D3DCommandSignature, layout);
    }

    private static void Created(GraphicsPSOManager.Key key, GraphicsPSO graphicsPSO)
    {
        if (_trace)
            Keys[graphicsPSO] = key;
        string name = key.DebugName ?? "";
        int open = name.LastIndexOf('[');
        // Internal PSOs (ParticleRenderingJob) carry the bare pass name with no "[pass]" suffix.
        string pass = open < 0 ? name : name[(open + 1)..].Split(',', ']')[0].Trim();
        Infos[graphicsPSO] = new Info(name, pass, key.PSODescription, key.RootSignature, key.InputLayoutDescription.GetD3DElements().ToArray());
    }

    private static void Indirect(in GraphicsState state, CommandSignature commandSignature, int maxCommandCount,
        IStructuredBufferView argumentBuffer, int argumentBufferOffset, IStructuredBufferView countBuffer)
    {
        var pso = state.PSO;
        if (pso == null || Traced.Count >= 80 || !Traced.TryAdd(pso, 0))
            return;
        if (!Keys.TryGetValue(pso, out var key))
        {
            Plugin.Log($"Indirect PSO without a captured key: {pso.Name}");
            return;
        }
        var d = key.PSODescription;
        Signatures.TryGetValue(commandSignature, out var sig);
        string Shader(ShaderDescription s) => s.Equals(default(ShaderDescription)) ? "-" :
            $"{s.Handle.RelativePath}[{string.Join(" ", s.Defines.Select(x => x.Name + "=" + x.Value))}]";
        var ds = CoreSystems.DepthStencilStates.GetD3D(d.DepthStencilState);
        var rs = CoreSystems.RasterizerStates.GetD3D(d.RasterizerState);
        var bs = CoreSystems.BlendStates.GetD3D(in d.BlendState);
        Plugin.Log($"Indirect PSO {key.DebugName}: topology {state.PrimitiveTopology}/{d.PrimitiveTopologyType}, views {d.ViewInstanceCount}, " +
            $"RT [{string.Join(",", d.RenderTargetFormats)}] DS {d.DepthStencilFormat}, sig stride {sig.ByteStride} " +
            $"args [{string.Join(",", sig.IndirectArguments?.Select(a => a.Type) ?? [])}], max {maxCommandCount}, count {countBuffer != null}\n" +
            $"  VS {Shader(d.VertexShader)}\n  PS {Shader(d.PixelShader)}\n  HS {Shader(d.HullShader)} DS {Shader(d.DomainShader)} GS {Shader(d.GeometryShader)}\n" +
            $"  depth {ds.DepthEnable}/{ds.DepthWriteMask}/{ds.DepthFunc} stencil {ds.StencilEnable} r{ds.StencilReadMask:X} w{ds.StencilWriteMask:X} " +
            $"front {ds.FrontFace.StencilFunc}/{ds.FrontFace.StencilPassOp}/{ds.FrontFace.StencilFailOp}/{ds.FrontFace.StencilDepthFailOp} " +
            $"back {ds.BackFace.StencilFunc}/{ds.BackFace.StencilPassOp}\n" +
            $"  raster {rs.FillMode}/{rs.CullMode}/ccw {rs.FrontCounterClockwise} bias {rs.DepthBias}/{rs.SlopeScaledDepthBias}/{rs.DepthBiasClamp} clip {rs.DepthClipEnable} " +
            $"blend a2c {bs.AlphaToCoverageEnable} independent {bs.IndependentBlendEnable} rt0 {bs.RenderTarget[0].BlendEnable}/{bs.RenderTarget[0].RenderTargetWriteMask}\n" +
            $"  input [{string.Join(", ", key.InputLayoutDescription.GetD3DElements().Select(e => $"{e.SemanticName}{e.SemanticIndex}:{e.Format}@{e.Slot}/{e.AlignedByteOffset}/{e.Classification}"))}]\n" +
            $"  roots [{string.Join(", ", key.RootSignature.RootParameters.Select(p => $"{p.Type}(r{p.InitialRegister} s{p.Space} n{p.DescriptorCount}{(p.IsNullable ? "?" : "")})"))}] flags {key.RootSignature.Flags}");
    }
}
