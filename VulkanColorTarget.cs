using System;
using Vortice.Vulkan;

namespace SE2VK;

/// <summary>A 2D color attachment whose Vulkan image, view and allocation are owned by SE2VK.</summary>
internal sealed unsafe class VulkanColorTarget : IDisposable
{
    private readonly VkContext _context;
    private VkDeviceMemory _memory;
    private VkImage _image;
    private VkImageView _view;

    internal VkImage Image => _image;
    internal VkImageView View => _view;

    internal VulkanColorTarget(VkContext context, VkFormat format, uint width, uint height, VkImageUsageFlags usage)
    {
        _context = context;
        var api = context.DeviceApi;
        VkDevice device = context.Device;
        try
        {
            var info = new VkImageCreateInfo
            {
                imageType = VkImageType.Image2D, format = format, extent = new VkExtent3D(width, height, 1),
                mipLevels = 1, arrayLayers = 1, samples = VkSampleCountFlags.Count1,
                tiling = VkImageTiling.Optimal, usage = usage,
            };
            Check(api.vkCreateImage(device, &info, null, out _image), "create color image");
            api.vkGetImageMemoryRequirements(device, _image, out VkMemoryRequirements requirements);
            var allocation = new VkMemoryAllocateInfo
            {
                allocationSize = requirements.size,
                memoryTypeIndex = context.FindMemoryType(requirements.memoryTypeBits, VkMemoryPropertyFlags.DeviceLocal),
            };
            Check(api.vkAllocateMemory(device, &allocation, null, out _memory), "allocate color image memory");
            Check(api.vkBindImageMemory(device, _image, _memory, 0), "bind color image memory");
            var viewInfo = new VkImageViewCreateInfo
            {
                image = _image, viewType = VkImageViewType.Image2D, format = format,
                subresourceRange = new VkImageSubresourceRange(VkImageAspectFlags.Color, 0, 1, 0, 1),
            };
            Check(api.vkCreateImageView(device, &viewInfo, null, out _view), "create color image view");
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    public void Dispose()
    {
        var api = _context.DeviceApi;
        VkDevice device = _context.Device;
        api.vkDestroyImageView(device, _view);
        api.vkDestroyImage(device, _image);
        api.vkFreeMemory(device, _memory);
        _view = default;
        _image = default;
        _memory = default;
    }

    private static void Check(VkResult result, string operation)
    {
        if (result != VkResult.Success)
            throw new InvalidOperationException($"Could not {operation}: {result}.");
    }
}
