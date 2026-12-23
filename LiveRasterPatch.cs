using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection.Emit;
using HarmonyLib;
using Keen.VRage.Library.Memory;
using Keen.VRage.Render12.Core;
using Keen.VRage.Render12.Core.CommandLists;
using Keen.VRage.Render12.Core.Device;
using Keen.VRage.Render12.Core.Systems;
using Keen.VRage.Render12.Resources.PipelineStates;
using Keen.VRage.Render12.Resources.Views;
using Vortice.Direct3D;
using Vortice.Direct3D12;
using Vortice.DXGI;

namespace SE2VK;

internal static class LiveRasterPatch
{
    private static readonly Harmony DeviceLifetime = new(Plugin.HarmonyId + ".raster-device");
    private static AccessTools.FieldRef<DirectCommandList, InlineList<IRenderTargetView, Inline8<IRenderTargetView>>> _targets;
    private static WaterThicknessDraw _draw;
    private static bool _unloading;
    private static bool _disabled;
    private static ulong _drawCount;
    private static bool _seenWaterDraw;
    private static bool _smokedLiveDraw;

    internal static void Apply(Harmony harmony)
    {
        _unloading = false;
        _targets = AccessTools.FieldRefAccess<DirectCommandList, InlineList<IRenderTargetView, Inline8<IRenderTargetView>>>
            ("_requestedRenderTargets");
        DeviceLifetime.Patch(AccessTools.Method(typeof(DeviceWrap), nameof(DeviceWrap.Dispose)),
            prefix: new HarmonyMethod(typeof(LiveRasterPatch), nameof(ReleaseDevice)));
        try
        {
            harmony.Patch(AccessTools.Method(typeof(DirectCommandList), nameof(DirectCommandList.DrawInstanced)),
                transpiler: new HarmonyMethod(typeof(LiveRasterPatch), nameof(Transpile)));
            if (Environment.GetEnvironmentVariable("SE2VK_NATIVE_VECTORS") != "0")
                harmony.Patch(AccessTools.Method(typeof(DirectCommandList), nameof(DirectCommandList.DrawIndexedInstanced)),
                    transpiler: new HarmonyMethod(typeof(LiveRasterPatch), nameof(TranspileIndexed)));
            if (Environment.GetEnvironmentVariable("SE2VK_SMOKE") == "1")
                harmony.Patch(AccessTools.Method(typeof(SceneDrawSystem), "ExecuteRaytracingPrepareAndSceneFinalize"),
                    postfix: new HarmonyMethod(typeof(LiveRasterPatch), nameof(SmokeLiveTargets)));
        }
        catch
        {
            Stop();
            throw;
        }
        Plugin.Log("Linux native Vulkan raster hook installed for WaterMesh_ClearThickness.");
    }

    private static IEnumerable<CodeInstruction> Transpile(IEnumerable<CodeInstruction> input) =>
        ReplaceDraw(input, nameof(DrawInstanced), new[] { typeof(uint), typeof(uint), typeof(uint), typeof(uint) });

    private static IEnumerable<CodeInstruction> TranspileIndexed(IEnumerable<CodeInstruction> input) =>
        ReplaceDraw(input, nameof(DrawIndexedInstanced), new[] { typeof(uint), typeof(uint), typeof(uint), typeof(int), typeof(uint) });

    private static IEnumerable<CodeInstruction> ReplaceDraw(IEnumerable<CodeInstruction> input, string method, Type[] arguments)
    {
        var original = AccessTools.Method(typeof(ID3D12GraphicsCommandList), method, arguments);
        var instructions = input.ToList();
        int position = instructions.FindIndex(instruction => instruction.Calls(original));
        if (position < 0 || instructions.Count(instruction => instruction.Calls(original)) != 1)
            throw new InvalidOperationException($"Expected one D3D12 draw in DirectCommandList.{method}.");

        var loadList = new CodeInstruction(OpCodes.Ldarg_0);
        loadList.labels.AddRange(instructions[position].labels);
        loadList.blocks.AddRange(instructions[position].blocks);
        instructions[position] = loadList;
        instructions.Insert(position + 1, new CodeInstruction(OpCodes.Ldarg_1));
        instructions.Insert(position + 2, new CodeInstruction(OpCodes.Call,
            AccessTools.Method(typeof(LiveRasterPatch), method)));
        return instructions;
    }

    private static void DrawInstanced(ID3D12GraphicsCommandList nativeList, uint vertices, uint instances,
        uint firstVertex, uint firstInstance, DirectCommandList list, in GraphicsState state)
    {
        if (!_unloading && vertices == 4 && firstVertex == 0 && state.PrimitiveTopology == PrimitiveTopology.TriangleStrip &&
            LiveSpritePatch.TryDraw(nativeList, list, in state, instances, firstInstance))
            return;
        bool screenQuad = vertices == 4 && instances == 1 && firstVertex == 0 && firstInstance == 0;
        string name = screenQuad ? state.PSO.Name : null;
        if (!_unloading && name == "CopyJob" && state.PrimitiveTopology == PrimitiveTopology.TriangleStrip &&
            LiveFullscreenCopyPatch.TryDraw(nativeList, list, in state))
            return;
        if (!_unloading && screenQuad && state.PrimitiveTopology == PrimitiveTopology.TriangleStrip &&
            (NativeScreenQuadPatch.TryDraw(nativeList, list, in state) ||
             NativeGeometryPatch.TryDrawQuad(nativeList, list, in state)))
            return;
        if (!_seenWaterDraw && name?.Contains("ClearThickness", StringComparison.Ordinal) == true)
        {
            _seenWaterDraw = true;
            ref var targets = ref _targets(list);
            Plugin.Log($"Water thickness draw from VRage: '{state.PSO.Name}', {targets.Count} targets, " +
                $"{state.PSO.RootSignature.RootParameters.Length} root bindings, " +
                $"viewport override={state.Viewport.HasValue}, scissor override={state.ScissorRect.HasValue}.");
        }
        if (!_unloading && !_disabled && name == "WaterMesh_ClearThickness" &&
            state.PrimitiveTopology == PrimitiveTopology.TriangleStrip &&
            state.PSO.RootSignature.RootParameters.Length == 0 &&
            !state.Viewport.HasValue && !state.ScissorRect.HasValue)
        {
            ref var targets = ref _targets(list);
            if (targets.Count == 2)
            {
                try
                {
                    _draw ??= new WaterThicknessDraw(CoreSystems.DeviceWrap.D3DDevice);
                    if (_draw.TryRecord(nativeList, targets[0], targets[1]))
                    {
                        if (++_drawCount is 1 or 100 or 10000)
                            Plugin.Log($"Live Vulkan WaterMesh_ClearThickness raster draws: {_drawCount}.");
                        return;
                    }
                }
                catch (Exception e)
                {
                    _disabled = NoD3D12Patch.GiveUp("Native Vulkan water thickness draw preparation failed", e);
                }
            }
        }
        nativeList.DrawInstanced(vertices, instances, firstVertex, firstInstance);
    }

    private static void DrawIndexedInstanced(ID3D12GraphicsCommandList nativeList, uint indices, uint instances,
        uint firstIndex, int vertexOffset, uint firstInstance, DirectCommandList list, in GraphicsState state)
    {
        if (!_unloading && instances == 1 && firstInstance == 0 && state.PrimitiveTopology == PrimitiveTopology.TriangleList &&
            LiveVectorPatch.TryDraw(nativeList, list, in state, indices, firstIndex, vertexOffset))
            return;
        nativeList.DrawIndexedInstanced(indices, instances, firstIndex, vertexOffset, firstInstance);
    }

    private static void SmokeLiveTargets()
    {
        if (_smokedLiveDraw || _unloading)
            return;
        _smokedLiveDraw = true;
        VulkanPresentationProbe.Run();
        try
        {
            using var commands = CoreSystems.FrameDispatcher.CreateDirectCommandList("SE2VK water raster check");
            using var max = CoreSystems.Water.BorrowDisposable(commands, Format.R32G32_Float, "SE2VK smoke max", 4);
            using var min = CoreSystems.Water.BorrowDisposable(commands, Format.R32G32_Float, "SE2VK smoke min", 4);
            commands.ExplicitStateTransition(max.Resource.AutoResourceState, ResourceStates.RenderTarget);
            commands.ExplicitStateTransition(min.Resource.AutoResourceState, ResourceStates.RenderTarget);
            commands.ResolveResourceStates();
            var nativeList = AccessTools.FieldRefAccess<CopyCommandList, ID3D12GraphicsCommandList4>("_d3dCommandList");
            _draw ??= new WaterThicknessDraw(CoreSystems.DeviceWrap.D3DDevice);
            if (!_draw.TryRecord(nativeList(commands), max.Resource, min.Resource, verifyOutputs: true))
                throw new InvalidOperationException("The pooled smoke attachments did not match the native water pass.");
            Plugin.Log("Native Vulkan raster smoke recorded the water draw on the game device with pooled render targets.");
        }
        catch (Exception e)
        {
            Plugin.Log($"Live pooled-target raster smoke failed: {e}");
        }
    }

    private static void ReleaseDevice()
    {
        // Renderer shutdown drains the queues before disposing DeviceWrap.
        _draw?.Dispose();
        _draw = null;
        LiveFullscreenCopyPatch.DisposeDevice();
        LiveSpritePatch.DisposeDevice();
        LiveVectorPatch.DisposeDevice();
        _drawCount = 0;
        _seenWaterDraw = false;
        _disabled = false;
        if (_unloading)
            DeviceLifetime.UnpatchAll(DeviceLifetime.Id);
    }

    internal static void Stop()
    {
        _unloading = true;
        if (_draw == null && !LiveFullscreenCopyPatch.HasResources && !LiveSpritePatch.HasResources && !LiveVectorPatch.HasResources)
            DeviceLifetime.UnpatchAll(DeviceLifetime.Id);
    }
}
