using System;
using Keen.VRage.Render12.Resources.StateResolver;
using Keen.VRage.Render12.Resources.Views;
using Vortice.Direct3D12;
using Vortice.Vulkan;

namespace SE2VK;

internal sealed unsafe class GameVulkanStorageBuffer : IRWStructuredBufferView, IStructuredBufferView, IDisposable
{
    private readonly VkDeviceApi _api;
    private readonly VkDevice _device;
    private VkBuffer _buffer;
    private VkDeviceMemory _memory;

    public string Name { get; }
    public int Stride => sizeof(uint);
    public int ElementCount { get; }
    public AutoResourceState AutoResourceState => null;
    public ulong ByteOffset => 0;

    // These scratch views are available only to the Vulkan compute pipeline.
    ID3D12Resource IRWStructuredBufferView.D3DResource => throw RequiresVulkan();
    ResourceDescription IRWStructuredBufferView.D3DResourceDescription => throw RequiresVulkan();
    (ID3D12Resource, int) IStructuredBufferView.D3DResourceExt => throw RequiresVulkan();
    public ulong GPUVirtualAddress => throw RequiresVulkan();

    internal VkDescriptorBufferInfo Descriptor => new() { buffer = _buffer, range = Size };
    private ulong Size => (ulong)Stride * (ulong)ElementCount;

    internal GameVulkanStorageBuffer(VkDeviceApi api, VkDevice device, VkInstanceApi instance, VkPhysicalDevice physical,
        uint[] families, string name, int count)
    {
        _api = api;
        _device = device;
        Name = name;
        ElementCount = count;
        try
        {
            fixed (uint* familyIndices = families)
            {
                bool concurrent = families.Length > 1;
                var info = new VkBufferCreateInfo
                {
                    size = Size, usage = VkBufferUsageFlags.StorageBuffer,
                    sharingMode = concurrent ? VkSharingMode.Concurrent : VkSharingMode.Exclusive,
                    queueFamilyIndexCount = concurrent ? (uint)families.Length : 0,
                    pQueueFamilyIndices = concurrent ? familyIndices : null,
                };
                Check(api.vkCreateBuffer(device, &info, null, out _buffer), "create");
            }
            api.vkGetBufferMemoryRequirements(device, _buffer, out var requirements);
            var allocation = new VkMemoryAllocateInfo
            {
                allocationSize = requirements.size,
                memoryTypeIndex = VkContext.FindMemoryType(instance, physical, requirements.memoryTypeBits, VkMemoryPropertyFlags.DeviceLocal),
            };
            Check(api.vkAllocateMemory(device, &allocation, null, out _memory), "allocate memory for");
            Check(api.vkBindBufferMemory(device, _buffer, _memory, 0), "bind memory for");
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    private InvalidOperationException RequiresVulkan() => new($"{Name} is available only through Vulkan.");

    private void Check(VkResult status, string operation)
    {
        if (status != VkResult.Success)
            throw new InvalidOperationException($"Could not {operation} {Name}: {status}.");
    }

    public void Dispose()
    {
        _api.vkDestroyBuffer(_device, _buffer, null);
        _api.vkFreeMemory(_device, _memory, null);
        _buffer = default;
        _memory = default;
    }
}
