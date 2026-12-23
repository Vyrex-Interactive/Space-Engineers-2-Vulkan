using System;
using System.Threading;
using Keen.VRage.Render12.Resources.Utilities;
using Vortice.Direct3D12;
using Vortice.Vulkan;

namespace SE2VK;

internal sealed unsafe class GameVulkanFinalImage : INonpooledGPUResource
{
    private static readonly VkImageSubresourceRange Color = new(VkImageAspectFlags.Color, 0, 1, 0, 1);
    private readonly VkDeviceApi _api;
    private readonly VkDevice _device;
    private VkOwnedImage _owned;
    private VkImage _image;
    private int _owners = 1;

    internal ID3D12Resource Resource { get; private set; }
    internal VulkanPresentSource Source { get; }

    internal GameVulkanFinalImage(VkContext context, Vkd3dInterop interop, ID3D12Device d3dDevice,
        ID3D12CommandQueue directQueue, ResourceDescription desc, VkFormat format, uint[] families)
    {
        _api = context.DeviceApi;
        _device = context.Device;
        var extent = new VkExtent2D(checked((uint)desc.Width), desc.Height);
        try
        {
            var core = VkGameDevice.Current;
            _owned = new VkOwnedImage(core.Api, core.Device, core.Memory, families, "SE2VK final color",
                VkOwnedImage.Describe(format, extent.width, extent.height,
                    VkImageUsageFlags.ColorAttachment | VkImageUsageFlags.Sampled | VkImageUsageFlags.Storage |
                    VkImageUsageFlags.TransferSrc | VkImageUsageFlags.TransferDst,
                    flags: VkImageCreateFlags.MutableFormat | VkImageCreateFlags.ExtendedUsage));
            _image = _owned.Image;

            Resource = Vkd3dInterop.WrapBorrowedImage(d3dDevice, desc, _image);
            VkImageLayout common = interop.GetLayout(Resource, ResourceStates.Common);
            InitializeLayout(context, interop, directQueue, common);
            // shortcut: the state stays the initial one because Render12's barriers still go through vkd3d; core tracks it once barriers move.
            VkResourceTable.Shared.Register(Resource.NativePointer, _owned,
                new VkState(VkPipelineStageFlags2.AllCommands, VkAccessFlags2.MemoryRead | VkAccessFlags2.MemoryWrite, common));
            Source = new VulkanPresentSource(_image, extent, format);
        }
        catch
        {
            Release();
            throw;
        }
    }

    private void InitializeLayout(VkContext context, Vkd3dInterop interop, ID3D12CommandQueue queue, VkImageLayout layout)
    {
        VkCommandPool pool = default;
        VkFence fence = default;
        try
        {
            var poolInfo = new VkCommandPoolCreateInfo
            {
                flags = VkCommandPoolCreateFlags.Transient, queueFamilyIndex = context.GraphicsFamily,
            };
            Check(_api.vkCreateCommandPool(_device, &poolInfo, null, out pool), "create the image initialization command pool");
            var allocate = new VkCommandBufferAllocateInfo { commandPool = pool, commandBufferCount = 1 };
            VkCommandBuffer commands;
            Check(_api.vkAllocateCommandBuffers(_device, &allocate, &commands), "allocate image initialization commands");
            var begin = new VkCommandBufferBeginInfo { flags = VkCommandBufferUsageFlags.OneTimeSubmit };
            Check(_api.vkBeginCommandBuffer(commands, &begin), "begin image initialization commands");
            var barrier = new VkImageMemoryBarrier2
            {
                image = _image, subresourceRange = Color, oldLayout = VkImageLayout.Undefined, newLayout = layout,
                dstStageMask = VkPipelineStageFlags2.AllCommands,
                dstAccessMask = VkAccessFlags2.MemoryRead | VkAccessFlags2.MemoryWrite,
                srcQueueFamilyIndex = Vulkan.VK_QUEUE_FAMILY_IGNORED, dstQueueFamilyIndex = Vulkan.VK_QUEUE_FAMILY_IGNORED,
            };
            var dependency = new VkDependencyInfo { imageMemoryBarrierCount = 1, pImageMemoryBarriers = &barrier };
            _api.vkCmdPipelineBarrier2(commands, &dependency);
            Check(_api.vkEndCommandBuffer(commands), "end image initialization commands");
            var fenceInfo = new VkFenceCreateInfo();
            Check(_api.vkCreateFence(_device, &fenceInfo, null, out fence), "create image initialization fence");
            var command = new VkCommandBufferSubmitInfo { commandBuffer = commands };
            var submission = new VkSubmitInfo2 { commandBufferInfoCount = 1, pCommandBufferInfos = &command };
            interop.LockQueue(queue);
            try { Check(_api.vkQueueSubmit2(context.GraphicsQueue, 1, &submission, fence), "submit image initialization"); }
            finally { interop.UnlockQueue(queue); }
            Check(_api.vkWaitForFences(_device, 1, &fence, true, ulong.MaxValue), "wait for image initialization");
        }
        finally
        {
            _api.vkDestroyFence(_device, fence, null);
            _api.vkDestroyCommandPool(_device, pool, null);
        }
    }

    public void GPUDispose()
    {
        NativeGamePresentPatch.WaitForSource(_image);
        ReleaseView();
    }

    internal void RetainView() => Interlocked.Increment(ref _owners);

    internal void ReleaseView()
    {
        if (Interlocked.Decrement(ref _owners) == 0)
        {
            Release();
            Plugin.Log($"Released SE2VK final color image {Source.Extent.width}×{Source.Extent.height}.");
        }
    }

    private void Release()
    {
        // The borrowed Render12 views must be retired before SE2VK destroys the underlying image.
        if (Resource != null)
            VkResourceTable.Shared.Remove(Resource.NativePointer);
        Resource?.Dispose();
        Resource = null;
        _owned?.GPUDispose();
        _owned = null;
        _image = default;
    }

    private static void Check(VkResult result, string operation)
    {
        if (result != VkResult.Success)
            throw new InvalidOperationException($"Could not {operation}: {result}.");
    }
}
