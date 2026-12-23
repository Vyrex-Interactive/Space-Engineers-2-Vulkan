using System;
using System.Runtime.InteropServices;
using Keen.VRage.Core.Render;
using Vortice.Direct3D12;
using Vortice.DXGI;
using Vortice.Vulkan;

namespace SE2VK;

/// <summary>
/// Windows bridge: D3D12 still renders. Each frame the finished backbuffer is copied into a shared
/// D3D12 texture, and <see cref="VulkanSwapchain"/> presents it on the game window.
/// </summary>
internal sealed unsafe class PresentBridge : IDisposable
{
    private const int Slots = 3;

    private readonly VkContext _vk;
    private readonly ID3D12Device _d3d;
    private readonly ID3D12Fence _fence;
    private ulong _fenceValue;
    private readonly VkSemaphore _timeline;
    private readonly ID3D12CommandAllocator[] _allocators = new ID3D12CommandAllocator[Slots];
    private readonly ID3D12GraphicsCommandList _list;
    private readonly VkSurfaceKHR _surface;
    private readonly VulkanSwapchain _swapchain;

    private readonly ID3D12Resource[] _shared = new ID3D12Resource[Slots];
    private readonly VkImage[] _sharedImages = new VkImage[Slots];
    private readonly VkDeviceMemory[] _sharedMemory = new VkDeviceMemory[Slots];
    private readonly ulong[] _slotFenceValue = new ulong[Slots];
    private int _width, _height;
    private long _frame;

    public PresentBridge(VkContext vk, ID3D12Device d3d, nint hwnd)
    {
        _vk = vk;
        _d3d = d3d;
        try
        {
            _fence = d3d.CreateFence(0, FenceFlags.Shared);
            nint fenceHandle = d3d.CreateSharedHandle(_fence, null, null);
            try { _timeline = ImportTimeline(fenceHandle); }
            finally { CloseHandle(fenceHandle); }

            for (int i = 0; i < Slots; i++) _allocators[i] = d3d.CreateCommandAllocator(CommandListType.Direct);
            _list = d3d.CreateCommandList<ID3D12GraphicsCommandList>(0, CommandListType.Direct, _allocators[0], null);
            _list.Close();

            var surfaceInfo = new VkWin32SurfaceCreateInfoKHR { hinstance = GetModuleHandleW(null), hwnd = hwnd };
            Check(vk.InstanceApi.vkCreateWin32SurfaceKHR(vk.Instance, &surfaceInfo, out _surface), "vkCreateWin32SurfaceKHR");
            VkBool32 supported;
            vk.InstanceApi.vkGetPhysicalDeviceSurfaceSupportKHR(vk.PhysicalDevice, vk.PresentFamily, _surface, &supported);
            if (!supported) throw new InvalidOperationException("The Vulkan present queue cannot present to the game window.");
            _swapchain = new VulkanSwapchain(vk, Plugin.Log, _surface);
        }
        catch
        {
            Dispose();
            throw;
        }
        Plugin.Log("present bridge ready: Vulkan owns the game window");
    }

    /// <summary>Called right before the game presents. <paramref name="backBuffer"/> is in PRESENT state.</summary>
    public void Present(ID3D12Resource backBuffer, ID3D12CommandQueue queue, int width, int height, VSyncMode sync, bool tearing)
    {
        if (width != _width || height != _height) RecreateShared(width, height);

        int slot = (int)(_frame++ % Slots);
        // D3D12 overwrites the slot below, so the Vulkan copy that last read it must be done.
        _swapchain.WaitForSource(_sharedImages[slot]);

        _allocators[slot].Reset();
        _list.Reset(_allocators[slot], null);
        _list.ResourceBarrierTransition(backBuffer, ResourceStates.Present, ResourceStates.CopySource);
        _list.ResourceBarrierTransition(_shared[slot], ResourceStates.Common, ResourceStates.CopyDest);
        _list.CopyResource(_shared[slot], backBuffer);
        _list.ResourceBarrierTransition(_shared[slot], ResourceStates.CopyDest, ResourceStates.Common);
        _list.ResourceBarrierTransition(backBuffer, ResourceStates.CopySource, ResourceStates.Present);
        _list.Close();
        queue.ExecuteCommandList(_list);
        _slotFenceValue[slot] = ++_fenceValue;
        queue.Signal(_fence, _fenceValue);

        var pacing = sync switch
        {
            VSyncMode.VSync => PresentPacing.VSync,
            VSyncMode.VariableRefreshRate => PresentPacing.Adaptive,
            _ => tearing ? PresentPacing.Immediate : PresentPacing.Mailbox,
        };
        var source = new VulkanPresentSource(_sharedImages[slot], new VkExtent2D((uint)width, (uint)height), VkFormat.R8G8B8A8Unorm);
        // A dropped frame (out of date, minimized) leaves the timeline value unwaited, which is harmless.
        _swapchain.PresentImage(width, height, pacing, source, VkImageLayout.General,
            _timeline, _slotFenceValue[slot], Vulkan.VK_QUEUE_FAMILY_EXTERNAL);
    }

    private void RecreateShared(int width, int height)
    {
        WaitIdle();
        DestroyShared();
        _width = width;
        _height = height;
        var desc = ResourceDescription.Texture2D(Format.R8G8B8A8_UNorm, (uint)width, (uint)height, 1, 1);
        for (int i = 0; i < Slots; i++)
        {
            _shared[i] = _d3d.CreateCommittedResource(new HeapProperties(HeapType.Default), HeapFlags.Shared, desc, ResourceStates.Common, null);
            nint handle = _d3d.CreateSharedHandle(_shared[i], null, null);
            try { ImportImage(handle, width, height, out _sharedImages[i], out _sharedMemory[i]); }
            finally { CloseHandle(handle); }
        }
        InitSharedLayouts();
        Plugin.Log($"shared backbuffers {width}x{height}");
    }

    // Imported images start UNDEFINED. Put them in GENERAL and release them to D3D12 once.
    private void InitSharedLayouts()
    {
        VkCommandPool pool = default;
        try
        {
            var poolInfo = new VkCommandPoolCreateInfo { flags = VkCommandPoolCreateFlags.Transient, queueFamilyIndex = _vk.GraphicsFamily };
            Check(_vk.DeviceApi.vkCreateCommandPool(_vk.Device, &poolInfo, null, out pool), "vkCreateCommandPool");
            var alloc = new VkCommandBufferAllocateInfo { commandPool = pool, level = VkCommandBufferLevel.Primary, commandBufferCount = 1 };
            VkCommandBuffer cmd;
            Check(_vk.DeviceApi.vkAllocateCommandBuffers(_vk.Device, &alloc, &cmd), "vkAllocateCommandBuffers");
            var begin = new VkCommandBufferBeginInfo { flags = VkCommandBufferUsageFlags.OneTimeSubmit };
            _vk.DeviceApi.vkBeginCommandBuffer(cmd, &begin);
            var barriers = stackalloc VkImageMemoryBarrier2[Slots];
            for (int i = 0; i < Slots; i++)
                barriers[i] = new VkImageMemoryBarrier2
                {
                    oldLayout = VkImageLayout.Undefined, newLayout = VkImageLayout.General,
                    srcQueueFamilyIndex = _vk.GraphicsFamily, dstQueueFamilyIndex = Vulkan.VK_QUEUE_FAMILY_EXTERNAL,
                    image = _sharedImages[i], subresourceRange = new VkImageSubresourceRange(VkImageAspectFlags.Color, 0, 1, 0, 1),
                };
            var dep = new VkDependencyInfo { imageMemoryBarrierCount = Slots, pImageMemoryBarriers = barriers };
            _vk.DeviceApi.vkCmdPipelineBarrier2(cmd, &dep);
            _vk.DeviceApi.vkEndCommandBuffer(cmd);
            var cmdInfo = new VkCommandBufferSubmitInfo { commandBuffer = cmd };
            var submit = new VkSubmitInfo2 { commandBufferInfoCount = 1, pCommandBufferInfos = &cmdInfo };
            Check(_vk.DeviceApi.vkQueueSubmit2(_vk.GraphicsQueue, 1, &submit, VkFence.Null), "vkQueueSubmit2");
            Check(_vk.DeviceApi.vkQueueWaitIdle(_vk.GraphicsQueue), "vkQueueWaitIdle");
        }
        finally
        {
            _vk.DeviceApi.vkDestroyCommandPool(_vk.Device, pool, null);
        }
    }

    private VkSemaphore ImportTimeline(nint handle)
    {
        var type = new VkSemaphoreTypeCreateInfo { semaphoreType = VkSemaphoreType.Timeline, initialValue = 0 };
        var info = new VkSemaphoreCreateInfo { pNext = &type };
        Check(_vk.DeviceApi.vkCreateSemaphore(_vk.Device, &info, null, out VkSemaphore sem), "vkCreateSemaphore(timeline)");
        var import = new VkImportSemaphoreWin32HandleInfoKHR
        {
            semaphore = sem,
            handleType = VkExternalSemaphoreHandleTypeFlags.D3D12Fence,
            handle = handle,
        };
        Check(_vk.DeviceApi.vkImportSemaphoreWin32HandleKHR(_vk.Device, &import), "vkImportSemaphoreWin32HandleKHR");
        return sem;
    }

    private void ImportImage(nint handle, int width, int height, out VkImage image, out VkDeviceMemory memory)
    {
        var external = new VkExternalMemoryImageCreateInfo { handleTypes = VkExternalMemoryHandleTypeFlags.D3D12Resource };
        var info = new VkImageCreateInfo
        {
            pNext = &external,
            imageType = VkImageType.Image2D,
            format = VkFormat.R8G8B8A8Unorm,
            extent = new VkExtent3D(width, height, 1),
            mipLevels = 1,
            arrayLayers = 1,
            samples = VkSampleCountFlags.Count1,
            tiling = VkImageTiling.Optimal,
            usage = VkImageUsageFlags.TransferSrc,
            sharingMode = VkSharingMode.Exclusive,
            initialLayout = VkImageLayout.Undefined,
        };
        Check(_vk.DeviceApi.vkCreateImage(_vk.Device, &info, null, out image), "vkCreateImage(shared)");

        VkMemoryRequirements req;
        _vk.DeviceApi.vkGetImageMemoryRequirements(_vk.Device, image, &req);
        var handleProps = new VkMemoryWin32HandlePropertiesKHR();
        Check(_vk.DeviceApi.vkGetMemoryWin32HandlePropertiesKHR(_vk.Device, VkExternalMemoryHandleTypeFlags.D3D12Resource, handle, &handleProps), "vkGetMemoryWin32HandlePropertiesKHR");
        uint bits = req.memoryTypeBits & handleProps.memoryTypeBits;
        if (bits == 0) throw new InvalidOperationException("no memory type can import the shared D3D12 texture");

        // D3D12 committed resources must be imported as dedicated allocations.
        var dedicated = new VkMemoryDedicatedAllocateInfo { image = image };
        var import = new VkImportMemoryWin32HandleInfoKHR
        {
            pNext = &dedicated,
            handleType = VkExternalMemoryHandleTypeFlags.D3D12Resource,
            handle = handle,
        };
        var alloc = new VkMemoryAllocateInfo
        {
            pNext = &import,
            allocationSize = req.size,
            memoryTypeIndex = (uint)System.Numerics.BitOperations.TrailingZeroCount(bits),
        };
        Check(_vk.DeviceApi.vkAllocateMemory(_vk.Device, &alloc, null, out memory), "vkAllocateMemory(import)");
        Check(_vk.DeviceApi.vkBindImageMemory(_vk.Device, image, memory, 0), "vkBindImageMemory");
    }

    private void WaitIdle()
    {
        foreach (VkImage image in _sharedImages)
            if (image != VkImage.Null)
                _swapchain?.WaitForSource(image);
        if (_fence != null && _fence.CompletedValue < _fenceValue)
            _fence.SetEventOnCompletion(_fenceValue, null);
    }

    private void DestroyShared()
    {
        for (int i = 0; i < Slots; i++)
        {
            if (_sharedImages[i] != VkImage.Null) _vk.DeviceApi.vkDestroyImage(_vk.Device, _sharedImages[i], null);
            if (_sharedMemory[i] != VkDeviceMemory.Null) _vk.DeviceApi.vkFreeMemory(_vk.Device, _sharedMemory[i], null);
            _sharedImages[i] = VkImage.Null;
            _sharedMemory[i] = VkDeviceMemory.Null;
            _shared[i]?.Dispose();
            _shared[i] = null;
        }
    }

    public void Dispose()
    {
        WaitIdle();
        _swapchain?.Dispose();
        DestroyShared();
        foreach (var allocator in _allocators) allocator?.Dispose();
        if (_surface.Handle != 0) _vk.InstanceApi.vkDestroySurfaceKHR(_vk.Instance, _surface, null);
        if (_timeline.Handle != 0) _vk.DeviceApi.vkDestroySemaphore(_vk.Device, _timeline, null);
        _list?.Dispose();
        _fence?.Dispose();
    }

    private static void Check(VkResult r, string what)
    {
        if (r != VkResult.Success) throw new InvalidOperationException($"{what} failed: {r}");
    }

    [DllImport("kernel32.dll")] private static extern bool CloseHandle(nint handle);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern nint GetModuleHandleW(string name);
}
