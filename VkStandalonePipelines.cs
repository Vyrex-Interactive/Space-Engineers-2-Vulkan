using System;
using System.Runtime.InteropServices;

namespace SE2VK;

/// <summary>
/// Pipeline slots. Native passes build their own Vulkan pipelines from the shader source, so Render12 only needs objects to keep.
/// A draw or dispatch that still reaches the stand-in list has no native pass: it is skipped, and the log names its pipeline.
/// </summary>
internal static unsafe partial class VkStandalone
{
    private static VkStandIn _rootSignatures, _pipelines, _commandSignatures;

    static partial void PipelineSlots(VkStandIn device)
    {
        _rootSignatures = new VkStandIn("ID3D12RootSignature", Log);
        _pipelines = new VkStandIn("ID3D12PipelineState", Log);
        _commandSignatures = new VkStandIn("ID3D12CommandSignature", Log);
        device["CreateRootSignature"] = (nint)(delegate* unmanaged<nint, uint, void*, nuint, Guid*, nint*, int>)&CreateRootSignature;
        device["CreateGraphicsPipelineState"] = device["CreateComputePipelineState"] = device["CreatePipelineState"] =
            (nint)(delegate* unmanaged<nint, void*, Guid*, nint*, int>)&CreatePipelineState;
        device["CreateCommandSignature"] = (nint)(delegate* unmanaged<nint, void*, nint, Guid*, nint*, int>)&CreateCommandSignature;
    }

    static partial void PipelineRecordingSlots(VkStandIn list)
    {
        list["SetPipelineState"] = (nint)(delegate* unmanaged<nint, nint, void>)&SetPipelineState;
        // The caller cleans up the arguments, so one function serves them all.
        foreach (string call in new[] { "DrawInstanced", "DrawIndexedInstanced", "Dispatch", "ExecuteIndirect" })
            list[call] = (nint)(delegate* unmanaged<nint, void>)&SkipPipeline;
    }

    [UnmanagedCallersOnly]
    private static void SetPipelineState(nint self, nint pipeline) =>
        VkStandIn.State<VkListState>(self).Pipeline = VkStandIn.Name(pipeline);

    [UnmanagedCallersOnly]
    private static void SkipPipeline(nint self) => CountSkipped(VkStandIn.State<VkListState>(self));

    private static void CountSkipped(VkListState list) => VkStandIn.CountUnported($"pipeline {list.Pipeline}", Log);

    [UnmanagedCallersOnly]
    private static int CreateRootSignature(nint self, uint nodes, void* blob, nuint size, Guid* iid, nint* result)
    {
        *result = _rootSignatures.Create(new VkRootSignature());
        return 0;
    }

    [UnmanagedCallersOnly]
    private static int CreatePipelineState(nint self, void* description, Guid* iid, nint* result)
    {
        *result = _pipelines.Create(new object());
        return 0;
    }

    [UnmanagedCallersOnly]
    private static int CreateCommandSignature(nint self, void* description, nint rootSignature, Guid* iid, nint* result)
    {
        *result = _commandSignatures.Create(new object());
        return 0;
    }
}
