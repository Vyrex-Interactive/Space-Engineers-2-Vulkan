using System;
using System.Runtime.InteropServices;
using Vortice.Direct3D12;

namespace SE2VK;

internal enum VkViewKind { Empty, Constant, Shader, Unordered, RenderTarget, DepthStencil, Sampler }

/// <summary>
/// One slot of a stand-in descriptor heap. It records the view instead of building a descriptor, because native
/// passes bind through SE2VK's own tables. A handle is the slot's address.
/// </summary>
internal unsafe struct VkViewSlot
{
    internal const int DescriptionSize = 56;

    internal VkViewKind Kind;
    /// <summary>False when the caller passed no description: the view then covers the whole resource.</summary>
    internal bool Described;
    internal nint Resource;
    private fixed byte _description[DescriptionSize];

    internal static ref VkViewSlot At(CpuDescriptorHandle handle) => ref *(VkViewSlot*)(nint)handle.Ptr;

    /// <summary>The D3D12 description as given; T has to match Kind.</summary>
    internal readonly T Description<T>() where T : unmanaged
    {
        fixed (byte* description = _description)
            return *(T*)description;
    }

    internal static void Write<T>(VkViewSlot* slot, VkViewKind kind, nint resource, T* description) where T : unmanaged
    {
        if (sizeof(T) > DescriptionSize)
            throw new InvalidOperationException($"{typeof(T).Name} does not fit a view slot.");
        *slot = new VkViewSlot { Kind = kind, Resource = resource, Described = description != null };
        if (description != null)
            *(T*)slot->_description = *description;
    }
}

/// <summary>State of a stand-in ID3D12DescriptorHeap.</summary>
internal sealed unsafe class VkDescriptorHeapState(DescriptorHeapDescription description) : IDisposable
{
    internal readonly DescriptorHeapDescription Description = description;
    internal readonly VkViewSlot* Slots = (VkViewSlot*)NativeMemory.AllocZeroed(description.DescriptorCount, (nuint)sizeof(VkViewSlot));
    public void Dispose() => NativeMemory.Free(Slots);
}

/// <summary>Descriptor heaps and views without a D3D12 device.</summary>
internal static unsafe partial class VkStandalone
{
    private static VkStandIn _descriptorHeaps;

    static partial void DescriptorSlots(VkStandIn device)
    {
        _descriptorHeaps = new VkStandIn("ID3D12DescriptorHeap", Log);
        _descriptorHeaps["GetDesc"] = (nint)(delegate* unmanaged<nint, DescriptorHeapDescription*, DescriptorHeapDescription*>)&HeapDescription;
        _descriptorHeaps["GetCPUDescriptorHandleForHeapStart"] = _descriptorHeaps["GetGPUDescriptorHandleForHeapStart"] =
            (nint)(delegate* unmanaged<nint, nint*, nint*>)&HeapStart;
        device["CreateDescriptorHeap"] = (nint)(delegate* unmanaged<nint, DescriptorHeapDescription*, Guid*, nint*, int>)&CreateDescriptorHeap;
        device["GetDescriptorHandleIncrementSize"] = (nint)(delegate* unmanaged<nint, DescriptorHeapType, uint>)&HandleIncrement;
        device["CreateConstantBufferView"] = (nint)(delegate* unmanaged<nint, ConstantBufferViewDescription*, VkViewSlot*, void>)&ConstantView;
        device["CreateShaderResourceView"] = (nint)(delegate* unmanaged<nint, nint, ShaderResourceViewDescription*, VkViewSlot*, void>)&ShaderView;
        device["CreateUnorderedAccessView"] = (nint)(delegate* unmanaged<nint, nint, nint, UnorderedAccessViewDescription*, VkViewSlot*, void>)&UnorderedView;
        device["CreateRenderTargetView"] = (nint)(delegate* unmanaged<nint, nint, RenderTargetViewDescription*, VkViewSlot*, void>)&RenderTargetView;
        device["CreateDepthStencilView"] = (nint)(delegate* unmanaged<nint, nint, DepthStencilViewDescription*, VkViewSlot*, void>)&DepthStencilView;
        device["CreateSampler"] = (nint)(delegate* unmanaged<nint, SamplerDescription*, VkViewSlot*, void>)&SamplerView;
        device["CopyDescriptors"] = (nint)(delegate* unmanaged<nint, uint, VkViewSlot**, uint*, uint, VkViewSlot**, uint*, DescriptorHeapType, void>)&CopyDescriptors;
        device["CopyDescriptorsSimple"] = (nint)(delegate* unmanaged<nint, uint, VkViewSlot*, VkViewSlot*, DescriptorHeapType, void>)&CopyDescriptorsSimple;
    }

    [UnmanagedCallersOnly]
    private static int CreateDescriptorHeap(nint self, DescriptorHeapDescription* description, Guid* iid, nint* result)
    {
        *result = _descriptorHeaps.Create(new VkDescriptorHeapState(*description));
        return 0;
    }

    [UnmanagedCallersOnly]
    private static DescriptorHeapDescription* HeapDescription(nint self, DescriptorHeapDescription* result)
    {
        *result = VkStandIn.State<VkDescriptorHeapState>(self).Description;
        return result;
    }

    [UnmanagedCallersOnly]
    private static nint* HeapStart(nint self, nint* result)
    {
        *result = (nint)VkStandIn.State<VkDescriptorHeapState>(self).Slots;
        return result;
    }

    [UnmanagedCallersOnly]
    private static uint HandleIncrement(nint self, DescriptorHeapType type) => (uint)sizeof(VkViewSlot);

    [UnmanagedCallersOnly]
    private static void ConstantView(nint self, ConstantBufferViewDescription* description, VkViewSlot* slot) =>
        VkViewSlot.Write(slot, VkViewKind.Constant, 0, description);

    [UnmanagedCallersOnly]
    private static void ShaderView(nint self, nint resource, ShaderResourceViewDescription* description, VkViewSlot* slot) =>
        VkViewSlot.Write(slot, VkViewKind.Shader, resource, description);

    [UnmanagedCallersOnly]
    private static void UnorderedView(nint self, nint resource, nint counter, UnorderedAccessViewDescription* description, VkViewSlot* slot) =>
        VkViewSlot.Write(slot, VkViewKind.Unordered, resource, description);

    [UnmanagedCallersOnly]
    private static void RenderTargetView(nint self, nint resource, RenderTargetViewDescription* description, VkViewSlot* slot) =>
        VkViewSlot.Write(slot, VkViewKind.RenderTarget, resource, description);

    [UnmanagedCallersOnly]
    private static void DepthStencilView(nint self, nint resource, DepthStencilViewDescription* description, VkViewSlot* slot) =>
        VkViewSlot.Write(slot, VkViewKind.DepthStencil, resource, description);

    [UnmanagedCallersOnly]
    private static void SamplerView(nint self, SamplerDescription* description, VkViewSlot* slot) =>
        VkViewSlot.Write(slot, VkViewKind.Sampler, 0, description);

    [UnmanagedCallersOnly]
    private static void CopyDescriptorsSimple(nint self, uint count, VkViewSlot* to, VkViewSlot* from, DescriptorHeapType type) =>
        new ReadOnlySpan<VkViewSlot>(from, (int)count).CopyTo(new Span<VkViewSlot>(to, (int)count));

    // Ranges on both sides hold the same total; null sizes mean one descriptor each.
    [UnmanagedCallersOnly]
    private static void CopyDescriptors(nint self, uint toRanges, VkViewSlot** to, uint* toSizes, uint fromRanges, VkViewSlot** from,
        uint* fromSizes, DescriptorHeapType type)
    {
        uint source = 0, read = 0;
        for (uint range = 0; range < toRanges; range++)
            for (uint i = 0; i < (toSizes == null ? 1 : toSizes[range]); i++)
            {
                while (source < fromRanges && read == (fromSizes == null ? 1 : fromSizes[source]))
                    (source, read) = (source + 1, 0);
                if (source == fromRanges)
                    return;
                to[range][i] = from[source][read++];
            }
    }
}
