using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Vortice.Direct3D12;
using Vortice.Vulkan;

namespace SE2VK;

/// <summary>
/// Linux ID3D12DXVKInteropDevice1 ABI from vkd3d_device_vkd3d_ext.idl. With <see cref="VkStandalone.Enabled"/> the
/// same calls read the stand-in objects instead, so native passes work unchanged.
/// </summary>
internal sealed unsafe class Vkd3dInterop : IDisposable
{
    private static readonly Guid InterfaceId = new("902d8115-59eb-4406-9518-fe00f991ee65");
    private static readonly Guid DeviceExt1Id = new("099a73fd-2199-4f45-bf48-0eb86f6fdb65");
    private nint _handle;
    private readonly VkContext _context;

    private nint* Vtable => *(nint**)_handle;

    internal Vkd3dInterop(ID3D12Device device)
    {
        nint pointer = device.NativePointer;
        if (VkStandalone.Enabled)
        {
            _context = VkStandIn.State<VkContext>(pointer);
            return;
        }
        nint* table = *(nint**)pointer;
        Guid iid = InterfaceId;
        nint handle;
        Marshal.ThrowExceptionForHR(((delegate* unmanaged<nint, Guid*, nint*, int>)table[0])(pointer, &iid, &handle));
        _handle = handle;
    }

    internal (VkInstance, VkPhysicalDevice, VkDevice) GetHandles()
    {
        if (VkStandalone.Enabled)
            return (_context.Instance, _context.PhysicalDevice, _context.Device);
        VkInstance instance;
        VkPhysicalDevice physicalDevice;
        VkDevice device;
        Marshal.ThrowExceptionForHR(((delegate* unmanaged<nint, VkInstance*, VkPhysicalDevice*, VkDevice*, int>)Vtable[7])
            (_handle, &instance, &physicalDevice, &device));
        return (instance, physicalDevice, device);
    }

    /// <summary>The standalone device's allocator, else null.</summary>
    internal VkMemoryAllocator Memory => _context?.Memory;

    internal (bool Enabled, bool PushDescriptors) GetDescriptorBufferMode()
    {
        if (VkStandalone.Enabled)
            return (_context.DescriptorBuffer, _context.DescriptorBufferPush);
        var entry = FindFeature(VkStructureType.PhysicalDeviceDescriptorBufferFeaturesEXT);
        if (entry != null)
        {
            var buffers = (VkPhysicalDeviceDescriptorBufferFeaturesEXT*)entry;
            return (buffers->descriptorBuffer, buffers->descriptorBufferPushDescriptors);
        }
        return (false, false);
    }

    internal bool HasPresentFences()
    {
        if (VkStandalone.Enabled)
            return _context.PresentFences;
        var feature = (VkPhysicalDeviceSwapchainMaintenance1FeaturesKHR*)
            FindFeature(VkStructureType.PhysicalDeviceSwapchainMaintenance1FeaturesKHR);
        return feature != null && feature->swapchainMaintenance1;
    }

    internal bool HasBufferDeviceAddress()
    {
        if (VkStandalone.Enabled)
            return true; // VkContext requires it
        var core = (VkPhysicalDeviceVulkan12Features*)FindFeature(VkStructureType.PhysicalDeviceVulkan12Features);
        if (core != null)
            return core->bufferDeviceAddress;
        var feature = (VkPhysicalDeviceBufferDeviceAddressFeatures*)
            FindFeature(VkStructureType.PhysicalDeviceBufferDeviceAddressFeatures);
        return feature != null && feature->bufferDeviceAddress;
    }

    internal bool HasNullDescriptor()
    {
        if (VkStandalone.Enabled)
            return _context.Robustness.nullDescriptor;
        var feature = (VkPhysicalDeviceRobustness2FeaturesKHR*)FindFeature(VkStructureType.PhysicalDeviceRobustness2FeaturesKHR);
        return feature != null && feature->nullDescriptor;
    }

    internal string DescribeRobustness()
    {
        if (VkStandalone.Enabled)
            return $"standalone, robustBufferAccess2 {(bool)_context.Robustness.robustBufferAccess2}, nullDescriptor {(bool)_context.Robustness.nullDescriptor}";
        var core = (VkPhysicalDeviceFeatures2*)null;
        Marshal.ThrowExceptionForHR(((delegate* unmanaged<nint, VkPhysicalDeviceFeatures2**, int>)Vtable[6])(_handle, &core));
        var r2 = (VkPhysicalDeviceRobustness2FeaturesKHR*)FindFeature(VkStructureType.PhysicalDeviceRobustness2FeaturesKHR);
        return $"robustBufferAccess {(bool)core->features.robustBufferAccess}, " + (r2 == null ? "no robustness2" :
            $"robustBufferAccess2 {(bool)r2->robustBufferAccess2}, robustImageAccess2 {(bool)r2->robustImageAccess2}, nullDescriptor {(bool)r2->nullDescriptor}");
    }

    private VkBaseOutStructure* FindFeature(VkStructureType type)
    {
        VkPhysicalDeviceFeatures2* features;
        Marshal.ThrowExceptionForHR(((delegate* unmanaged<nint, VkPhysicalDeviceFeatures2**, int>)Vtable[6])
            (_handle, &features));
        if (features == null)
            throw new InvalidOperationException("vkd3d-proton returned no Vulkan device features.");
        for (var entry = (VkBaseOutStructure*)features->pNext; entry != null; entry = entry->pNext)
            if (entry->sType == type)
                return entry;
        return null;
    }

    internal string[] GetInstanceExtensions() =>
        VkStandalone.Enabled ? _context.InstanceExtensions : GetExtensions(4);

    internal string[] GetDeviceExtensions() =>
        VkStandalone.Enabled ? [.. _context.EnabledDeviceExtensions] : GetExtensions(5);

    private string[] GetExtensions(int slot)
    {
        var get = (delegate* unmanaged<nint, uint*, byte**, int>)Vtable[slot];
        uint count;
        Marshal.ThrowExceptionForHR(get(_handle, &count, null));
        var names = new nint[count];
        fixed (nint* p = names)
            Marshal.ThrowExceptionForHR(get(_handle, &count, (byte**)p));
        var extensions = new string[count];
        for (int i = 0; i < count; i++)
            extensions[i] = Marshal.PtrToStringUTF8(names[i]);
        return extensions;
    }

    internal (VkQueue Queue, uint Family) GetQueue(ID3D12CommandQueue queue)
    {
        if (VkStandalone.Enabled)
        {
            var state = VkStandIn.State<VkQueueState>(queue.NativePointer);
            return (state.Queue, state.Family);
        }
        VkQueue nativeQueue;
        uint family;
        Marshal.ThrowExceptionForHR(((delegate* unmanaged<nint, nint, VkQueue*, uint*, int>)Vtable[8])
            (_handle, queue.NativePointer, &nativeQueue, &family));
        return (nativeQueue, family);
    }

    internal void LockQueue(ID3D12CommandQueue queue)
    {
        if (VkStandalone.Enabled)
            System.Threading.Monitor.Enter(VkStandIn.State<VkQueueState>(queue.NativePointer).Gate);
        else
            Marshal.ThrowExceptionForHR(((delegate* unmanaged<nint, nint, int>)Vtable[11])(_handle, queue.NativePointer));
    }

    internal void UnlockQueue(ID3D12CommandQueue queue)
    {
        if (VkStandalone.Enabled)
            System.Threading.Monitor.Exit(VkStandIn.State<VkQueueState>(queue.NativePointer).Gate);
        else
            Marshal.ThrowExceptionForHR(((delegate* unmanaged<nint, nint, int>)Vtable[12])(_handle, queue.NativePointer));
    }

    internal VkBuffer GetBuffer(ID3D12Resource resource, out ulong offset)
    {
        if (VkResourceTable.Shared.TryBuffer(resource.NativePointer, out var owned, out _))
        {
            offset = 0;
            return owned.Buffer;
        }
        if (VkStandalone.Enabled)
            throw new InvalidOperationException("The resource table has no buffer for this resource.");
        ulong buffer, baseOffset;
        Marshal.ThrowExceptionForHR(((delegate* unmanaged<nint, nint, ulong*, ulong*, int>)Vtable[10])
            (_handle, resource.NativePointer, &buffer, &baseOffset));
        offset = baseOffset;
        return new VkBuffer(buffer);
    }

    internal VkImage GetImage(ID3D12Resource resource, ResourceStates state, out VkImageLayout layout, out VkFormat format)
    {
        // SE2VK-owned images answer from the table; Render12's barriers still run through vkd3d, so the layout does too.
        if (VkResourceTable.Shared.TryImage(resource.NativePointer, out var owned, out _))
        {
            layout = GetLayout(resource, state);
            format = owned.Info.format;
            return owned.Image;
        }
        if (VkStandalone.Enabled)
            throw new InvalidOperationException("The resource table has no image for this resource.");
        ulong image, unusedOffset;
        VkFormat nativeFormat;
        Marshal.ThrowExceptionForHR(((delegate* unmanaged<nint, nint, ulong*, ulong*, VkFormat*, int>)Vtable[13])
            (_handle, resource.NativePointer, &image, &unusedOffset, &nativeFormat));
        layout = GetLayout(resource, state);
        format = nativeFormat;
        return new VkImage(image);
    }

    internal VkImageLayout GetLayout(ID3D12Resource resource, ResourceStates state)
    {
        if (VkStandalone.Enabled)
            return VkStandalone.StateOf(state, VkResourceTable.Shared.TryImage(resource.NativePointer, out var owned, out _) && owned.Info.format is
                VkFormat.D16Unorm or VkFormat.D32Sfloat or VkFormat.D24UnormS8Uint or VkFormat.D32SfloatS8Uint).Layout;
        VkImageLayout layout;
        ((delegate* unmanaged<nint, nint, ResourceStates, VkImageLayout*, void>)Vtable[9])
            (_handle, resource.NativePointer, state, &layout);
        return layout;
    }

    internal static ID3D12Resource WrapBorrowedImage(ID3D12Device device, ResourceDescription desc, VkImage image)
    {
        var description = new ResourceDescription1(desc.Dimension, desc.Alignment, desc.Width, desc.Height,
            desc.DepthOrArraySize, desc.MipLevels, desc.Format, desc.SampleDescription.Count,
            desc.SampleDescription.Quality, desc.Layout, desc.Flags);
        nint native = device.NativePointer;
        Guid iid = DeviceExt1Id;
        nint extension;
        Marshal.ThrowExceptionForHR(((delegate* unmanaged<nint, Guid*, nint*, int>)(*(nint**)native)[0])
            (native, &iid, &extension));
        nint* table = *(nint**)extension;
        try
        {
            nint resource;
            // ID3D12DeviceExt1::CreateResourceFromBorrowedHandle. The wrapper never owns the VkImage.
            Marshal.ThrowExceptionForHR(((delegate* unmanaged<nint, ResourceDescription1*, ulong, nint*, int>)table[10])
                (extension, &description, image.Handle, &resource));
            return new ID3D12Resource(resource);
        }
        finally
        {
            ((delegate* unmanaged<nint, uint>)table[2])(extension);
        }
    }

    internal static ResourceDescription GetDescription(ID3D12Resource resource)
    {
        // Linux Compat uses an explicit return buffer for ID3D12Resource::GetDesc.
        ResourceDescription description = default;
        nint* table = *(nint**)resource.NativePointer;
        ((delegate* unmanaged<nint, ResourceDescription*, nint>)table[10])(resource.NativePointer, &description);
        return description;
    }

    /// <summary>With SE2VK_GPU_CHECKPOINTS=1 the recording starts with a checkpoint named after the caller; a null <paramref name="pass"/> skips it.</summary>
    internal VkCommandBuffer Begin(ID3D12GraphicsCommandList list, [CallerMemberName] string pass = null,
        [CallerFilePath] string file = null)
    {
        VkCommandBuffer commands;
        if (VkStandalone.Enabled)
            commands = VkStandIn.State<VkListState>(list.NativePointer).Commands;
        else
            Marshal.ThrowExceptionForHR(((delegate* unmanaged<nint, nint, VkCommandBuffer*, int>)Vtable[16])
            (_handle, list.NativePointer, &commands));
        if (SE2VK.Vendor.GpuCheckpoints.Enabled && pass != null)
            SE2VK.Vendor.GpuCheckpoints.Mark(commands, $"{System.IO.Path.GetFileNameWithoutExtension(file)}.{pass}");
        return commands;
    }

    internal int End(ID3D12GraphicsCommandList list) =>
        VkStandalone.Enabled ? 0 : ((delegate* unmanaged<nint, nint, int>)Vtable[17])(_handle, list.NativePointer);

    public void Dispose()
    {
        if (_handle == 0)
            return;
        ((delegate* unmanaged<nint, uint>)Vtable[2])(_handle);
        _handle = 0;
    }
}
