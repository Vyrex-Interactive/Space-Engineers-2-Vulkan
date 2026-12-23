using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using Keen.VRage.Render12.Core;
using Keen.VRage.Render12.Core.CommandLists;
using Keen.VRage.Render12.Core.Device;
using Keen.VRage.Render12.Core.Profiling;
using Keen.VRage.Render12.Resources.BindableTextures;
using Keen.VRage.Render12.Resources.Utilities;
using Vortice.Direct3D12;
using Vortice.DXGI;
using Vortice.Vulkan;

namespace SE2VK;

internal static class NativeFinalImagePatch
{
    private static readonly ConcurrentDictionary<ID3D12Resource, GameVulkanFinalImage> Images =
        new(ReferenceEqualityComparer.Instance);

    internal static void Apply(Harmony harmony)
    {
        var type = typeof(ResizableRWRenderTargetTexture);
        harmony.Patch(AccessTools.Method(type, nameof(ResizableRWRenderTargetTexture.Initialize)),
            transpiler: Hook(nameof(Initialize)));
        harmony.Patch(AccessTools.Method(type, nameof(ResizableRWRenderTargetTexture.Resize)),
            transpiler: Hook(nameof(Resize)));
        harmony.Patch(AccessTools.Method(type, nameof(ResizableRWRenderTargetTexture.OnGPUDispose)),
            prefix: Hook(nameof(CaptureDisposedImage)), transpiler: Hook(nameof(Dispose)),
            postfix: Hook(nameof(ReleaseDisposedImage)));
    }

    private static HarmonyMethod Hook(string name) => new(typeof(NativeFinalImagePatch), name);

    internal static bool TryGet(ID3D12Resource resource, out GameVulkanFinalImage image) =>
        Images.TryGetValue(resource, out image);

    internal static bool HasLiveImages => !Images.IsEmpty;

    private static IEnumerable<CodeInstruction> Initialize(IEnumerable<CodeInstruction> source)
    {
        var code = source.ToList();
        int sizeQuery = FindCall(code, typeof(DeviceContext), nameof(DeviceContext.GetResizableResourceTotalBytes));
        var description = code[sizeQuery - 1];
        if (description.opcode != OpCodes.Ldloca && description.opcode != OpCodes.Ldloca_S)
            throw new InvalidOperationException("Expected the texture description local before the heap size query.");
        Replace(code, typeof(ID3D12Device), nameof(ID3D12Device.CreateHeap), nameof(CreateHeap),
            new CodeInstruction(OpCodes.Ldarg_0), new CodeInstruction(description.opcode, description.operand));
        Replace(code, typeof(ID3D12Object), "set_Name", nameof(NameHeap));
        Replace(code, typeof(AllocLog), nameof(AllocLog.WriteCreateHeap), nameof(LogHeapCreation));
        return code;
    }

    private static IEnumerable<CodeInstruction> Resize(IEnumerable<CodeInstruction> source)
    {
        var code = source.ToList();
        Replace(code, typeof(ResourceUtilities), nameof(ResourceUtilities.PrepareD3DHeap), nameof(PrepareHeap));
        Replace(code, typeof(ID3D12Device), nameof(ID3D12Device.CreatePlacedResource), nameof(Create),
            new CodeInstruction(OpCodes.Ldarg_0));
        Replace(code, typeof(GPUResourcePool), nameof(GPUResourcePool.DelayedDisposeD3D), nameof(Retire));
        Replace(code, typeof(CopyCommandList), nameof(CopyCommandList.RequestAliasingBarrierD3D), nameof(RequestAliasing));
        return code;
    }

    private static IEnumerable<CodeInstruction> Dispose(IEnumerable<CodeInstruction> source)
    {
        var code = source.ToList();
        var dispose = code.Single(instruction => instruction.opcode == OpCodes.Call &&
            instruction.operand is MethodInfo method && method.DeclaringType == typeof(SharpGen.Runtime.DisposeBase) &&
            method.Name == nameof(IDisposable.Dispose));
        dispose.operand = AccessTools.Method(typeof(NativeFinalImagePatch), nameof(DisposeStockResource));
        int heapDispose = code.FindIndex(instruction => instruction.opcode == OpCodes.Callvirt &&
            instruction.operand is MethodInfo method && method.DeclaringType == typeof(SharpGen.Runtime.DisposeBase) &&
            method.Name == nameof(IDisposable.Dispose));
        if (heapDispose < 0)
            throw new InvalidOperationException("Expected the placed texture heap disposal call.");
        var call = code[heapDispose];
        call.opcode = OpCodes.Call;
        call.operand = AccessTools.Method(typeof(NativeFinalImagePatch), nameof(DisposeHeap));
        Replace(code, typeof(AllocLog), nameof(AllocLog.WriteDisposeHeap), nameof(LogHeapDisposal));
        return code;
    }

    private static int FindCall(List<CodeInstruction> code, Type type, string name) =>
        code.Select((instruction, index) => (instruction, index))
            .Single(item => item.instruction.operand is MethodInfo method && method.DeclaringType == type &&
                method.Name == name).index;

    private static void Replace(List<CodeInstruction> code, Type type, string original, string name,
        params CodeInstruction[] arguments)
    {
        int index = FindCall(code, type, original);
        var call = code[index];
        if (arguments.Length > 0)
        {
            arguments[0].labels.AddRange(call.ExtractLabels());
            arguments[0].blocks.AddRange(call.ExtractBlocks());
            code.InsertRange(index, arguments);
        }
        call.opcode = OpCodes.Call;
        call.operand = AccessTools.Method(typeof(NativeFinalImagePatch), name);
    }

    private static VkFormat GetNativeFormat(in ResourceDescription desc) =>
        desc.Format switch
        {
            Format.R8G8B8A8_Typeless or Format.R8G8B8A8_UNorm => VkFormat.R8G8B8A8Unorm,
            Format.R8G8B8A8_UNorm_SRgb => VkFormat.R8G8B8A8Srgb,
            _ => VkFormat.Undefined,
        };

    private static ID3D12Heap CreateHeap(ID3D12Device device, in HeapDescription heapDesc,
        ResizableRWRenderTargetTexture target, in ResourceDescription desc)
    {
        if (NativeGamePresentPatch.ActivePresenter != null &&
            target.Name is "FinalLDRTexture" or "BackbufferPlaceholder" &&
            desc.Dimension == ResourceDimension.Texture2D && desc.DepthOrArraySize == 1 &&
            desc.MipLevels == 1 && desc.SampleDescription.Count == 1 && GetNativeFormat(desc) != VkFormat.Undefined)
            return null;
        return device.CreateHeap<ID3D12Heap>(in heapDesc);
    }

    private static void NameHeap(ID3D12Heap heap, string name)
    {
        if (heap != null)
            heap.Name = name;
    }

    private static void LogHeapCreation(AllocLog log, ID3D12Heap heap)
    {
        if (heap != null)
            log.WriteCreateHeap(heap);
    }

    private static void LogHeapDisposal(AllocLog log, ID3D12Heap heap)
    {
        if (heap != null)
            log.WriteDisposeHeap(heap);
    }

    private static void DisposeHeap(ID3D12Heap heap) => heap?.Dispose();

    private static void PrepareHeap(ref ID3D12Heap heap, ref AllocationRecord record, ref ResourceDescription desc,
        AllocationGroup group, HeapFlags flags)
    {
        if (heap != null)
            ResourceUtilities.PrepareD3DHeap(ref heap, ref record, ref desc, group, flags);
    }

    private static ID3D12Resource Create(ID3D12Device device, ID3D12Heap heap, ulong offset, ResourceDescription desc,
        ResourceStates state, ClearValue? clear, ResizableRWRenderTargetTexture target)
    {
        if (heap != null)
            return device.CreatePlacedResource<ID3D12Resource>(heap, offset, desc, state, clear);

        var presenter = NativeGamePresentPatch.ActivePresenter ??
            throw new InvalidOperationException("The native presenter is unavailable during final color allocation.");
        var image = presenter.CreateFinalImage(device, desc, GetNativeFormat(desc));
        Images[image.Resource] = image;
        Plugin.Log($"Allocated {target.Name} as an SE2VK-owned Vulkan image without a D3D12 heap, " +
            $"{desc.Format}, {desc.Width}×{desc.Height}.");
        return image.Resource;
    }

    private static void RequestAliasing(CopyCommandList commands, ID3D12Resource before, ID3D12Resource after, string name)
    {
#pragma warning disable CS0618 // Preserve Render12's existing behavior for its placed resources.
        if (!Images.ContainsKey(after))
            commands.RequestAliasingBarrierD3D(before, after, name);
#pragma warning restore CS0618
    }

    private static void Retire(GPUResourcePool pool, ID3D12Resource resource)
    {
        if (Images.TryRemove(resource, out var image))
            pool.DelayedDisposeNonpooled(image);
        else
            pool.DelayedDisposeD3D(resource);
    }

    private static void CaptureDisposedImage(ID3D12Resource ____d3dResource, out GameVulkanFinalImage __state)
    {
        __state = null;
        if (____d3dResource != null)
            Images.TryGetValue(____d3dResource, out __state);
    }

    private static void DisposeStockResource(ID3D12Resource resource)
    {
        if (!Images.ContainsKey(resource))
            resource.Dispose();
    }

    private static void ReleaseDisposedImage(GameVulkanFinalImage __state)
    {
        if (__state != null && Images.TryRemove(__state.Resource, out _))
        {
            // Not at once: the game's queues may still read or write the image for a few frames, as on the Resize path.
            CoreSystems.GPUResourcePool.DelayedDisposeNonpooled(__state);
            NativeGamePresentPatch.StopImageHooksIfIdle();
        }
    }
}
