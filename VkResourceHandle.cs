using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Vortice.Direct3D12;

namespace SE2VK;

/// <summary>
/// An ID3D12Resource without a D3D12 device: the COM object that Render12 keeps for a buffer or image SE2VK owns.
/// It answers the description, GPU address, heap type and mapped pointer; <see cref="VkResourceTable"/> maps its pointer to the
/// Vulkan object. Methods that need a D3D12 device return E_NOTIMPL.
/// </summary>
internal static unsafe class VkResourceHandle
{
    private struct Body
    {
        public nint* Vtable;
        public int References;
        public ResourceDescription Description;
        public ulong Address;
        public nint Mapped;
        public HeapType Heap;
    }

    private const int NotImplemented = unchecked((int)0x80004001), NoInterface = unchecked((int)0x80004002), Fail = unchecked((int)0x80004005);
    private static readonly Guid[] Interfaces =
    [
        new("00000000-0000-0000-c000-000000000046"), typeof(ID3D12Object).GUID, typeof(ID3D12DeviceChild).GUID,
        typeof(ID3D12Pageable).GUID, typeof(ID3D12Resource).GUID,
    ];
    private static readonly nint* Vtable = CreateVtable();

    /// <summary>Runs with the COM pointer when Render12 drops its last reference, before the pointer can be reused.</summary>
    internal static Action<nint> Released = pointer => VkResourceTable.Shared.Retire(pointer);

    /// <param name="mapped">CPU pointer of an upload or readback buffer, else 0: Map then fails.</param>
    internal static ID3D12Resource Create(in ResourceDescription description, HeapType heap, ulong address = 0, nint mapped = 0)
    {
        var body = (Body*)NativeMemory.AllocZeroed((nuint)sizeof(Body));
        *body = new Body { Vtable = Vtable, References = 1, Description = description, Address = address, Mapped = mapped, Heap = heap };
        return new ID3D12Resource((nint)body);
    }

    private static nint* CreateVtable()
    {
        var table = (nint*)RuntimeHelpers.AllocateTypeAssociatedMemory(typeof(VkResourceHandle), 15 * sizeof(nint));
        table[0] = (nint)(delegate* unmanaged<Body*, Guid*, nint*, int>)&QueryInterface;
        table[1] = (nint)(delegate* unmanaged<Body*, uint>)&AddRef;
        table[2] = (nint)(delegate* unmanaged<Body*, uint>)&Release;
        table[3] = (nint)(delegate* unmanaged<Body*, Guid*, uint*, void*, int>)&GetPrivateData;
        table[4] = (nint)(delegate* unmanaged<Body*, Guid*, uint, void*, int>)&SetPrivateData;
        table[5] = (nint)(delegate* unmanaged<Body*, Guid*, void*, int>)&SetPrivateDataInterface;
        table[6] = (nint)(delegate* unmanaged<Body*, void*, int>)&SetName;
        table[7] = (nint)(delegate* unmanaged<Body*, Guid*, nint*, int>)&GetDevice;
        table[8] = (nint)(delegate* unmanaged<Body*, uint, void*, nint*, int>)&Map;
        table[9] = (nint)(delegate* unmanaged<Body*, uint, void*, void>)&Unmap;
        table[10] = (nint)(delegate* unmanaged<Body*, ResourceDescription*, ResourceDescription*>)&GetDesc;
        table[11] = (nint)(delegate* unmanaged<Body*, ulong>)&GetGpuVirtualAddress;
        table[12] = (nint)(delegate* unmanaged<Body*, uint, void*, void*, uint, uint, int>)&WriteToSubresource;
        table[13] = (nint)(delegate* unmanaged<Body*, void*, uint, uint, uint, void*, int>)&ReadFromSubresource;
        table[14] = (nint)(delegate* unmanaged<Body*, HeapProperties*, HeapFlags*, int>)&GetHeapProperties;
        return table;
    }

    [UnmanagedCallersOnly]
    private static int QueryInterface(Body* self, Guid* iid, nint* result)
    {
        bool known = Array.IndexOf(Interfaces, *iid) >= 0;
        *result = known ? (nint)self : 0;
        if (known)
            System.Threading.Interlocked.Increment(ref self->References);
        return known ? 0 : NoInterface;
    }

    [UnmanagedCallersOnly]
    private static uint AddRef(Body* self) => (uint)System.Threading.Interlocked.Increment(ref self->References);

    [UnmanagedCallersOnly]
    private static uint Release(Body* self)
    {
        int left = System.Threading.Interlocked.Decrement(ref self->References);
        if (left == 0)
        {
            Released((nint)self);
            NativeMemory.Free(self);
        }
        return (uint)left;
    }

    [UnmanagedCallersOnly] private static int GetPrivateData(Body* self, Guid* id, uint* size, void* data) => NotImplemented;
    [UnmanagedCallersOnly] private static int SetPrivateData(Body* self, Guid* id, uint size, void* data) => 0;
    [UnmanagedCallersOnly] private static int SetPrivateDataInterface(Body* self, Guid* id, void* data) => 0;
    [UnmanagedCallersOnly] private static int SetName(Body* self, void* name) => 0;
    [UnmanagedCallersOnly] private static int WriteToSubresource(Body* self, uint subresource, void* box, void* data, uint row, uint depth) =>
        box == null && VkStandalone.WriteTexture((nint)self, self->Description.Format, subresource, data, row) ? 0 : NotImplemented;
    [UnmanagedCallersOnly] private static int ReadFromSubresource(Body* self, void* data, uint row, uint depth, uint subresource, void* box) => NotImplemented;
    [UnmanagedCallersOnly] private static ulong GetGpuVirtualAddress(Body* self) => self->Address;
    [UnmanagedCallersOnly] private static void Unmap(Body* self, uint subresource, void* written) { }

    [UnmanagedCallersOnly]
    private static int GetDevice(Body* self, Guid* iid, nint* device)
    {
        *device = 0;
        return NotImplemented;
    }

    [UnmanagedCallersOnly]
    private static int Map(Body* self, uint subresource, void* read, nint* data)
    {
        if (data != null)
            *data = self->Mapped;
        return self->Mapped != 0 && subresource == 0 ? 0 : Fail;
    }

    // The Linux loader patches Vortice to pass the return buffer after `this`, as vkd3d expects.
    [UnmanagedCallersOnly]
    private static ResourceDescription* GetDesc(Body* self, ResourceDescription* result)
    {
        *result = self->Description;
        return result;
    }

    [UnmanagedCallersOnly]
    private static int GetHeapProperties(Body* self, HeapProperties* properties, HeapFlags* flags)
    {
        if (properties != null)
            *properties = new HeapProperties(self->Heap);
        if (flags != null)
            *flags = HeapFlags.None;
        return 0;
    }
}
