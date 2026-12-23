using System;
using System.Runtime.InteropServices;
using Vortice.Direct3D12;
using Vortice.Vulkan;

namespace SE2VK;

/// <summary>
/// Command lists without a D3D12 device: recording, barriers and plain copies. Draws and dispatches are left
/// unported on purpose, so a pass that is not native yet names itself in the log.
/// </summary>
internal static unsafe partial class VkStandalone
{
    // D3D12_RESOURCE_BARRIER; a transition, an aliasing pair or a UAV resource share the union.
    [StructLayout(LayoutKind.Explicit, Size = 32)]
    private struct Barrier
    {
        [FieldOffset(0)] public ResourceBarrierType Type;
        [FieldOffset(4)] public ResourceBarrierFlags Flags;
        [FieldOffset(8)] public nint Resource;
        [FieldOffset(16)] public nint ResourceAfter;
        [FieldOffset(16)] public uint Subresource;
        [FieldOffset(20)] public ResourceStates Before;
        [FieldOffset(24)] public ResourceStates After;
    }

    private static readonly VkState Everything = new(VkPipelineStageFlags2.AllCommands,
        VkAccessFlags2.MemoryRead | VkAccessFlags2.MemoryWrite, VkImageLayout.General);

    private static VkStandIn _lists;

    static partial void ListSlots(VkStandIn device)
    {
        _lists = CommandList(Log);
        device["CreateCommandList"] = (nint)(delegate* unmanaged<nint, uint, CommandListType, nint, nint, Guid*, nint*, int>)&CreateCommandList;
    }

    static partial void RecordingSlots(VkStandIn list)
    {
        list["Reset"] = (nint)(delegate* unmanaged<nint, nint, nint, int>)&ResetList;
        list["Close"] = (nint)(delegate* unmanaged<nint, int>)&CloseList;
        list["ResourceBarrier"] = (nint)(delegate* unmanaged<nint, uint, Barrier*, void>)&ResourceBarrier;
        list["DiscardResource"] = (nint)(delegate* unmanaged<nint, nint, void*, void>)&DiscardResource;
        list["CopyBufferRegion"] = (nint)(delegate* unmanaged<nint, nint, ulong, nint, ulong, ulong, void>)&CopyBufferRegion;
        list["CopyResource"] = (nint)(delegate* unmanaged<nint, nint, nint, void>)&CopyResource;
        // Native passes bind their own state. The caller cleans up the arguments, so one function serves them all.
        foreach (string call in new[]
        {
            "SetPipelineState", "SetDescriptorHeaps", "SetComputeRootSignature", "SetGraphicsRootSignature",
            "SetComputeRootDescriptorTable", "SetGraphicsRootDescriptorTable", "SetComputeRoot32BitConstant",
            "SetGraphicsRoot32BitConstant", "SetComputeRoot32BitConstants", "SetGraphicsRoot32BitConstants",
            "SetComputeRootConstantBufferView", "SetGraphicsRootConstantBufferView", "SetComputeRootShaderResourceView",
            "SetGraphicsRootShaderResourceView", "SetComputeRootUnorderedAccessView", "SetGraphicsRootUnorderedAccessView",
            "IASetPrimitiveTopology", "IASetIndexBuffer", "IASetVertexBuffers", "RSSetViewports", "RSSetScissorRects",
            "OMSetBlendFactor", "OMSetStencilRef", "OMSetRenderTargets", "SetMarker", "BeginEvent", "EndEvent",
        })
            list[call] = (nint)(delegate* unmanaged<nint, void>)&Nothing;
    }

    [UnmanagedCallersOnly]
    private static void Nothing(nint self) { }

    [UnmanagedCallersOnly]
    private static int CreateCommandList(nint self, uint nodes, CommandListType type, nint allocator, nint pipeline, Guid* iid, nint* result)
    {
        *result = 0;
        try
        {
            var state = new VkListState { Context = VkStandIn.State<VkContext>(self), Type = type };
            state.Commands = Begin(allocator);
            *result = _lists.Create(state);
            return 0;
        }
        catch (Exception e)
        {
            return Fail("command list", e);
        }
    }

    [UnmanagedCallersOnly]
    private static int ResetList(nint self, nint allocator, nint pipeline)
    {
        try
        {
            VkStandIn.State<VkListState>(self).Commands = Begin(allocator);
            return 0;
        }
        catch (Exception e)
        {
            return Fail("command buffer", e);
        }
    }

    private static VkCommandBuffer Begin(nint allocator) => ((IVkCommandAllocator)VkStandIn.State<object>(allocator)).Begin();

    [UnmanagedCallersOnly]
    private static int CloseList(nint self)
    {
        var list = VkStandIn.State<VkListState>(self);
        var status = list.Context.DeviceApi.vkEndCommandBuffer(list.Commands);
        if (status == VkResult.Success)
            return 0;
        Log($"Could not end a command buffer: {status}.");
        return Failed;
    }

    /// <summary>Compute and copy queues do not know the graphics stages, so their barriers cover everything.</summary>
    /// <summary>
    /// Copy and shader-read states share the common layout, because D3D12 lets lists copy and sample common textures
    /// without a barrier.
    /// </summary>
    internal static VkState StateOf(ResourceStates state, bool depth)
    {
        var exact = VkState.From(state, depth);
        return exact.Layout is VkImageLayout.TransferSrcOptimal or VkImageLayout.TransferDstOptimal or VkImageLayout.ShaderReadOnlyOptimal
            ? exact with { Layout = VkImageLayout.General } : exact;
    }

    private static VkState StateOn(VkListState list, ResourceStates state, bool depth)
    {
        var exact = StateOf(state, depth);
        return list.Type == CommandListType.Direct ? exact : Everything with { Layout = exact.Layout };
    }

    private static VkImageSubresourceRange Range(VkOwnedImage image, uint subresource)
    {
        if (subresource == uint.MaxValue)
            return image.All;
        uint mips = image.Info.mipLevels, layers = image.Info.arrayLayers;
        var aspect = subresource / (mips * layers) == 1 ? VkImageAspectFlags.Stencil : image.Aspect & ~VkImageAspectFlags.Stencil;
        return new(aspect, subresource % mips, 1, subresource / mips % layers, 1);
    }

    [UnmanagedCallersOnly]
    private static void ResourceBarrier(nint self, uint count, Barrier* barriers)
    {
        var list = VkStandIn.State<VkListState>(self);
        var batch = list.Barriers ??= new VkBarrierBatch(list.Context.DeviceApi);
        for (uint i = 0; i < count; i++)
        {
            ref var barrier = ref barriers[i];
            if (barrier.Type != ResourceBarrierType.Transition)
            {
                var write = barrier.Type == ResourceBarrierType.UnorderedAccessView ? StateOn(list, ResourceStates.UnorderedAccess, false) : Everything;
                batch.Memory(write, write);
                // The first transition of a texture in reused memory has to wait for the old one's last use.
                if (barrier.Type == ResourceBarrierType.Aliasing && VkResourceTable.Shared.TryImage(barrier.ResourceAfter, out var next, out var first))
                {
                    InitialWork.TryRemove(barrier.ResourceAfter, out _);
                    // Flushed alone: the same call may go on to transition this image.
                    batch.Image(next.Image, Everything with { Layout = VkImageLayout.Undefined }, Everything with { Layout = first.Layout }, next.All)
                        .Flush(list.Commands);
                }
            }
            // A split barrier does all its work at the end half.
            else if ((barrier.Flags & ResourceBarrierFlags.BeginOnly) == 0)
            {
                bool isImage = VkResourceTable.Shared.TryImage(barrier.Resource, out var image, out _);
                bool depth = isImage && (image.Aspect & VkImageAspectFlags.Depth) != 0;
                VkState before = StateOn(list, barrier.Before, depth), after = StateOn(list, barrier.After, depth);
                if (isImage)
                    batch.Image(image.Image, before, after, Range(image, barrier.Subresource));
                else
                    batch.Memory(before, after);
            }
        }
        batch.Flush(list.Commands);
    }

    [UnmanagedCallersOnly]
    private static void DiscardResource(nint self, nint resource, void* region)
    {
        // shortcut: a discard of single rectangles or mips keeps the contents, which D3D12 allows.
        if (region != null || !VkResourceTable.Shared.TryImage(resource, out var image, out _))
            return;
        var list = VkStandIn.State<VkListState>(self);
        // D3D12 fixes the state a resource has to be in here by what it can be used for.
        bool depth = (image.Info.usage & VkImageUsageFlags.DepthStencilAttachment) != 0;
        var state = StateOn(list, depth ? ResourceStates.DepthWrite : (image.Info.usage & VkImageUsageFlags.ColorAttachment) != 0 &&
            list.Type == CommandListType.Direct ? ResourceStates.RenderTarget : ResourceStates.UnorderedAccess, depth);
        new VkBarrierBatch(list.Context.DeviceApi).Image(image.Image, state with { Layout = VkImageLayout.Undefined }, state, image.All)
            .Flush(list.Commands);
    }

    [UnmanagedCallersOnly]
    private static void CopyBufferRegion(nint self, nint to, ulong toOffset, nint from, ulong fromOffset, ulong size)
    {
        if (size == 0 || !VkResourceTable.Shared.TryBuffer(to, out var target, out _) || !VkResourceTable.Shared.TryBuffer(from, out var source, out _))
            return;
        var list = VkStandIn.State<VkListState>(self);
        var region = new VkBufferCopy { srcOffset = fromOffset, dstOffset = toOffset, size = size };
        list.Context.DeviceApi.vkCmdCopyBuffer(list.Commands, source.Buffer, target.Buffer, 1, &region);
    }

    [UnmanagedCallersOnly]
    private static void CopyResource(nint self, nint to, nint from)
    {
        var list = VkStandIn.State<VkListState>(self);
        var api = list.Context.DeviceApi;
        if (VkResourceTable.Shared.TryBuffer(to, out var target, out _) && VkResourceTable.Shared.TryBuffer(from, out var source, out _))
        {
            var region = new VkBufferCopy { size = Math.Min(source.Size, target.Size) };
            api.vkCmdCopyBuffer(list.Commands, source.Buffer, target.Buffer, 1, &region);
            return;
        }
        if (!VkResourceTable.Shared.TryImage(to, out var image, out _) || !VkResourceTable.Shared.TryImage(from, out var original, out _))
            return;
        uint mips = image.Info.mipLevels;
        var regions = stackalloc VkImageCopy[(int)mips];
        for (uint mip = 0; mip < mips; mip++)
        {
            var extent = image.Info.extent;
            regions[mip] = new VkImageCopy
            {
                srcSubresource = new(original.Aspect, mip, 0, image.Info.arrayLayers),
                dstSubresource = new(image.Aspect, mip, 0, image.Info.arrayLayers),
                extent = new(Math.Max(1, extent.width >> (int)mip), Math.Max(1, extent.height >> (int)mip), Math.Max(1, extent.depth >> (int)mip)),
            };
        }
        api.vkCmdCopyImage(list.Commands, original.Image, VkImageLayout.General, image.Image, VkImageLayout.General, mips, regions);
    }
}
