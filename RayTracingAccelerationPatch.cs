using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection.Emit;
using HarmonyLib;
using Keen.VRage.Render12.Core.CommandLists;
using Keen.VRage.Render12.Core.Device;
using Keen.VRage.Render12.Resources.BindableBuffers;
using Keen.VRage.Render12.SceneSystem.RayTracing;
using Vortice.Direct3D12;

namespace SE2VK;

/// <summary>Routes DXR prebuild queries and BLAS/TLAS builds to VK_KHR_acceleration_structure (on by default, SE2VK_NATIVE_RT_AS=0 disables).</summary>
internal static class RayTracingAccelerationPatch
{
    // Separate id: the device can outlive plugin unload, and its retired structures must still be destroyed.
    private static readonly Harmony DeviceLifetime = new(Plugin.HarmonyId + ".rt-as-device");
    private static bool _reportedFallback;

    internal static void Apply(Harmony harmony)
    {
        DeviceLifetime.Patch(AccessTools.Method(typeof(DeviceWrap), nameof(DeviceWrap.Dispose)),
            prefix: new HarmonyMethod(typeof(NativeAccelerationStructures), nameof(NativeAccelerationStructures.ReleaseDevice)));
        var tlas = AccessTools.Method(typeof(ComputeCommandList), nameof(ComputeCommandList.BuildRaytracingAccelerationStructure_TLAS),
            [typeof(ResizableRWBuffer), typeof(ulong), typeof(int)]);
        harmony.Patch(AccessTools.Method(typeof(ComputeCommandList), nameof(ComputeCommandList.ProcessBlasRequest)),
            transpiler: new HarmonyMethod(typeof(RayTracingAccelerationPatch), nameof(TranspileBlas)));
        harmony.Patch(tlas, transpiler: new HarmonyMethod(typeof(RayTracingAccelerationPatch), nameof(TranspileTlas)));

        // MonoMod cannot rebuild the Vortice method itself, so the four game call sites are rewritten instead.
        var prebuild = new HarmonyMethod(typeof(RayTracingAccelerationPatch), nameof(TranspilePrebuild));
        harmony.Patch(tlas, transpiler: prebuild);
        harmony.Patch(AccessTools.Method(typeof(RayTracingSceneManager), "EnsureCapacity"), transpiler: prebuild);
        foreach (var method in typeof(ComputeCommandList).GetMethods().Where(m => m.Name == nameof(ComputeCommandList.PrepareBlasRequest)))
            foreach (var vertex in new[] { typeof(System.Numerics.Vector3), typeof(Keen.VRage.Render.Data.VertexFormat.VertexFormatBakedImpostor) })
                harmony.Patch(method.MakeGenericMethod(vertex), transpiler: prebuild);
        Plugin.Log("Native Vulkan acceleration structure hooks installed.");
    }

    private static IEnumerable<CodeInstruction> TranspilePrebuild(IEnumerable<CodeInstruction> input)
    {
        var query = AccessTools.Method(typeof(ID3D12Device5), nameof(ID3D12Device5.GetRaytracingAccelerationStructurePrebuildInfo));
        int replaced = 0;
        foreach (var instruction in input)
        {
            if (instruction.Calls(query))
            {
                instruction.opcode = OpCodes.Call;
                instruction.operand = AccessTools.Method(typeof(RayTracingAccelerationPatch), nameof(Prebuild));
                replaced++;
            }
            yield return instruction;
        }
        if (replaced != 1)
            throw new InvalidOperationException($"Expected one D3D12 acceleration structure prebuild query, found {replaced}.");
    }

    private static RaytracingAccelerationStructurePrebuildInfo Prebuild(ID3D12Device5 device, BuildRaytracingAccelerationStructureInputs desc)
    {
        var native = NativeAccelerationStructures.Current;
        return native != null && native.TryGetSizes(desc, out var info) ? info : device.GetRaytracingAccelerationStructurePrebuildInfo(desc);
    }

    private static IEnumerable<CodeInstruction> TranspileBlas(IEnumerable<CodeInstruction> input)
    {
        var instructions = input.ToList();
        var create = AccessTools.Method(typeof(RASBufferManager), nameof(RASBufferManager.CreateRASBuffer));
        int created = instructions.FindIndex(i => i.Calls(create));
        if (created < 0 || !instructions[created + 1].IsStloc())
            throw new InvalidOperationException("The game's BLAS build changed. Expected CreateRASBuffer stored in a local.");
        var loadDestination = new[]
        {
            CodeInstruction.LoadLocal(instructions[created + 1].LocalIndex()),
            new CodeInstruction(OpCodes.Callvirt, AccessTools.PropertyGetter(typeof(RASBuffer), nameof(RASBuffer.D3DResource))),
        };
        return Replace(instructions, loadDestination, "BLAS");
    }

    private static IEnumerable<CodeInstruction> TranspileTlas(IEnumerable<CodeInstruction> input) =>
        Replace(input.ToList(),
        [
            new CodeInstruction(OpCodes.Ldarg_1),
            new CodeInstruction(OpCodes.Callvirt, AccessTools.PropertyGetter(typeof(ResizableRWBuffer), nameof(ResizableRWBuffer.D3DResource))),
        ], "TLAS");

    private static List<CodeInstruction> Replace(List<CodeInstruction> instructions, CodeInstruction[] loadDestination, string what)
    {
        var build = AccessTools.Method(typeof(ID3D12GraphicsCommandList4), nameof(ID3D12GraphicsCommandList4.BuildRaytracingAccelerationStructure),
            [typeof(BuildRaytracingAccelerationStructureDescription)]);
        var matches = instructions.Select((instruction, index) => (instruction, index)).Where(item => item.instruction.Calls(build)).ToArray();
        if (matches.Length != 1)
            throw new InvalidOperationException($"The game's {what} build changed. Expected one D3D12 build call.");
        int location = matches[0].index;
        loadDestination[0].labels.AddRange(instructions[location].labels);
        loadDestination[0].blocks.AddRange(instructions[location].blocks);
        // Keep Keen's state requests and UAV barriers; only the D3D12 build instruction changes.
        instructions[location] = new CodeInstruction(OpCodes.Call, AccessTools.Method(typeof(RayTracingAccelerationPatch), nameof(Build)));
        instructions.InsertRange(location, loadDestination);
        return instructions;
    }

    private static void Build(ID3D12GraphicsCommandList4 list, BuildRaytracingAccelerationStructureDescription description,
        ID3D12Resource destination)
    {
        var native = NativeAccelerationStructures.Current;
        if (native != null && native.WantsCompare(description))
        {
            list.BuildRaytracingAccelerationStructure(description);
            native.Compare(list, description, destination);
            return;
        }
        if (native != null && native.TryBuild(list, description, destination))
            return;
        if (native != null && !_reportedFallback)
        {
            _reportedFallback = true;
            Plugin.Log($"A {description.Inputs.Type} acceleration structure build used the D3D12 path.");
        }
        list.BuildRaytracingAccelerationStructure(description);
    }
}
