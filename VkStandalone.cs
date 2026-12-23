using System;
using System.Runtime.InteropServices;
using Vortice.Direct3D12;
using Vortice.Vulkan;

namespace SE2VK;

/// <summary>
/// On by default on Linux, off with SE2VK_NO_D3D12=0: Render12 runs on stand-in COM objects over <see cref="VkContext"/>.
/// Each area fills its slots in its own file, by implementing its partial methods below.
/// </summary>
internal static unsafe partial class VkStandalone
{
    internal static readonly bool Enabled = OperatingSystem.IsLinux() && Environment.GetEnvironmentVariable("SE2VK_NO_D3D12") != "0";

    internal static Action<string> Log { get; private set; }

    /// <summary>DeviceWrap asks for ID3D12Device8 at most; its state is the <see cref="VkContext"/>, destroyed with it.</summary>
    internal static VkStandIn Device(Action<string> log)
    {
        Log = log;
        var device = new VkStandIn("ID3D12Device8", log);
        device["CheckFeatureSupport"] = (nint)(delegate* unmanaged<nint, Feature, uint*, uint, int>)&CheckFeatureSupport;
        // Until QueueSlots replaces it with one that knows about a lost submit.
        device["GetDeviceRemovedReason"] = (nint)(delegate* unmanaged<nint, int>)&DeviceRemovedReason;
        ResourceSlots(device);
        DescriptorSlots(device);
        PipelineSlots(device);
        ListSlots(device);
        QueueSlots(device);
        RayTracingSlots(device);
        return device;
    }

    /// <summary>Its state is a <see cref="VkListState"/>.</summary>
    internal static VkStandIn CommandList(Action<string> log)
    {
        var list = new VkStandIn("ID3D12GraphicsCommandList4", log);
        RecordingSlots(list);
        TransferSlots(list);
        PipelineRecordingSlots(list);
        QueryRecordingSlots(list);
        RayTracingRecordingSlots(list);
        return list;
    }

    /// <summary>
    /// What vkd3d-proton reports on NVIDIA for the features Render12 acts on. The rest are only logged by the game,
    /// which prints defaults when the query fails.
    /// </summary>
    [UnmanagedCallersOnly]
    private static int CheckFeatureSupport(nint self, Feature feature, uint* data, uint size)
    {
        var context = VkStandIn.State<VkContext>(self);
        bool rays = context.HasExtension("VK_KHR_ray_tracing_pipeline");
        var waves = new VkPhysicalDeviceVulkan13Properties();
        var properties = new VkPhysicalDeviceProperties2 { pNext = &waves };
        context.InstanceApi.vkGetPhysicalDeviceProperties2(context.PhysicalDevice, &properties);
        uint[] values = feature switch
        {
            Feature.Options => [1, 1, 2, 4, 3, 0, 1, 1, 3, 40, 0, 0, 0, 1, 2],
            Feature.Options1 => [1, waves.minSubgroupSize, waves.maxSubgroupSize, 16320, 1, 1],
            // Copy-queue timestamps are off: vkCmdCopyQueryPoolResults needs a graphics or compute queue.
            Feature.Options3 => [0, 1, 0xF, 2, 1],
            Feature.Options5 => [1, 0, rays ? 12u : 0],
            Feature.Architecture => [0, 0, 0, 0],
            _ => null,
        };
        if (values == null || size != values.Length * sizeof(uint))
            return unchecked((int)0x80070057); // E_INVALIDARG
        values.CopyTo(new Span<uint>(data, values.Length));
        return 0;
    }

    [UnmanagedCallersOnly]
    private static int DeviceRemovedReason(nint self) => 0;

    // Device slots
    static partial void ResourceSlots(VkStandIn device);
    static partial void DescriptorSlots(VkStandIn device);
    static partial void PipelineSlots(VkStandIn device);
    static partial void ListSlots(VkStandIn device);
    static partial void QueueSlots(VkStandIn device);
    static partial void RayTracingSlots(VkStandIn device);

    // Command list slots
    static partial void RecordingSlots(VkStandIn list);
    static partial void TransferSlots(VkStandIn list);
    static partial void PipelineRecordingSlots(VkStandIn list);
    static partial void QueryRecordingSlots(VkStandIn list);
    static partial void RayTracingRecordingSlots(VkStandIn list);
}

/// <summary>What a stand-in command list records into. Close ends Commands; the queue submits it.</summary>
internal sealed class VkListState
{
    internal VkContext Context;
    internal VkCommandBuffer Raw;
    /// <summary>Targets of the rendering that geometry left open in Raw, for a next draw to the same ones.</summary>
    internal (VkImage Image, uint Layer, VkFormat Format, VkImageLayout Layout)[] Rendering;
    /// <summary>For everything else that records: ends the open rendering first.</summary>
    internal VkCommandBuffer Commands
    {
        get
        {
            if (Rendering != null)
                Context.DeviceApi.vkCmdEndRendering(Raw);
            Rendering = null;
            return Raw;
        }
        set => (Raw, Rendering) = (value, null);
    }
    internal CommandListType Type;
    internal VkBarrierBatch Barriers;
    /// <summary>Name of the pipeline or state object that is set.</summary>
    internal string Pipeline;
    /// <summary>Set by SetPipelineState1 for DispatchRays.</summary>
    internal VkStateObject StateObject;
}

/// <summary>State of a stand-in ID3D12StateObject; the ray tracing slots define it.</summary>
internal sealed partial class VkStateObject;

/// <summary>State of a stand-in command allocator.</summary>
internal interface IVkCommandAllocator
{
    /// <summary>An unused primary command buffer from this allocator, already recording.</summary>
    VkCommandBuffer Begin();
}

/// <summary>State of a stand-in command queue. Lock it around every submit or present on Queue.</summary>
internal sealed partial class VkQueueState
{
    internal VkQueue Queue;
    internal uint Family;
}
