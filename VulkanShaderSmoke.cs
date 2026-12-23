using System;
using System.IO;
using SE2VK.Shaders;
using Vortice.Vulkan;

namespace SE2VK;

// Exercises DXC, the SE2VK binding map and a real game shader on the native device.
// The compute pass uses private buffers so it can run without changing frame rendering.
internal static unsafe class VulkanShaderSmoke
{
    private const int Threads = 16;
    private const uint Recycled = 0x08000001;
    private const string Entry = "__ComputeShader";
    private const string Shader = "Lighting/IRCache/IRCacheClearPool.hlsl";

    public static void Run(VkContext vk)
    {
        string root = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../VRage/GameData/Engine/Shaders"));
        string scratch = Directory.CreateTempSubdirectory("se2vk-spv-").FullName;
        try
        {
            var paramsForShader = new[]
            {
                new RootParam(RootParamKind.IRWStructuredBufferView, 0, 0, Stages: VkShaderStageFlags.Compute),
                new RootParam(RootParamKind.IRWStructuredBufferView, 1, 0, Stages: VkShaderStageFlags.Compute),
            };
            SpirvBindingLayout bindings = SpirvBindings.Build(paramsForShader);
            var (spirv, errors) = new SpirvCompiler(root, scratch).Compile(Path.Combine(root, Shader),
                Entry, ShaderStage.Compute, new[] { ("THREAD_BLOCK_SIZE", Threads.ToString()) }, "6_1", bindings.DxcArgs);
            if (spirv == null)
                throw new InvalidOperationException(errors);
            Dispatch(vk, bindings, spirv);
            Plugin.Log($"Native Vulkan dispatched {Shader} and verified both output buffers ({Threads} entries each).");
        }
        finally
        {
            Directory.Delete(scratch, recursive: true);
        }
    }

    private static void Dispatch(VkContext vk, SpirvBindingLayout bindings, byte[] spirv)
    {
        VkDeviceApi api = vk.DeviceApi;
        VkDevice device = vk.Device;
        VkBuffer buffer = default;
        VkDeviceMemory memory = default;
        VkDescriptorSetLayout layout = default;
        VkDescriptorPool descriptors = default;
        VkPipelineLayout pipelineLayout = default;
        VkShaderModule module = default;
        VkPipeline pipeline = default;
        VkCommandPool commands = default;
        void* mapped = null;
        try
        {
            VkPhysicalDeviceProperties2 properties = new();
            vk.InstanceApi.vkGetPhysicalDeviceProperties2(vk.PhysicalDevice, &properties);
            const ulong range = Threads * sizeof(uint);
            ulong offset = Math.Max(range, properties.properties.limits.minStorageBufferOffsetAlignment);
            var bufferInfo = new VkBufferCreateInfo { size = offset + range, usage = VkBufferUsageFlags.StorageBuffer };
            Check(api.vkCreateBuffer(device, &bufferInfo, null, out buffer), "create storage buffer");
            api.vkGetBufferMemoryRequirements(device, buffer, out VkMemoryRequirements requirements);
            const VkMemoryPropertyFlags coherent = VkMemoryPropertyFlags.HostVisible | VkMemoryPropertyFlags.HostCoherent;
            var alloc = new VkMemoryAllocateInfo
            {
                allocationSize = requirements.size,
                memoryTypeIndex = vk.FindMemoryType(requirements.memoryTypeBits, coherent),
            };
            Check(api.vkAllocateMemory(device, &alloc, null, out memory), "allocate storage memory");
            Check(api.vkBindBufferMemory(device, buffer, memory, 0), "bind storage memory");
            Check(api.vkMapMemory(device, memory, 0, requirements.size, 0, &mapped), "map storage memory");
            new Span<uint>(mapped, Threads).Fill(uint.MaxValue);
            new Span<uint>((byte*)mapped + offset, Threads).Fill(uint.MaxValue);

            var slots = stackalloc VkDescriptorSetLayoutBinding[2];
            for (int i = 0; i < 2; i++)
            {
                SpirvBinding binding = bindings.Bindings[i];
                slots[i] = new VkDescriptorSetLayoutBinding
                {
                    binding = (uint)binding.Binding, descriptorType = binding.Type,
                    descriptorCount = 1, stageFlags = binding.Stages,
                };
            }
            var layoutInfo = new VkDescriptorSetLayoutCreateInfo { bindingCount = 2, pBindings = slots };
            Check(api.vkCreateDescriptorSetLayout(device, &layoutInfo, null, out layout), "create descriptor layout");
            var poolSize = new VkDescriptorPoolSize { type = VkDescriptorType.StorageBuffer, descriptorCount = 2 };
            var poolInfo = new VkDescriptorPoolCreateInfo { maxSets = 1, poolSizeCount = 1, pPoolSizes = &poolSize };
            Check(api.vkCreateDescriptorPool(device, &poolInfo, null, out descriptors), "create descriptor pool");
            var setInfo = new VkDescriptorSetAllocateInfo { descriptorPool = descriptors, descriptorSetCount = 1, pSetLayouts = &layout };
            VkDescriptorSet set;
            Check(api.vkAllocateDescriptorSets(device, &setInfo, &set), "allocate descriptor set");
            var bufferSlots = stackalloc VkDescriptorBufferInfo[2];
            var writes = stackalloc VkWriteDescriptorSet[2];
            for (int i = 0; i < 2; i++)
            {
                bufferSlots[i] = new VkDescriptorBufferInfo { buffer = buffer, offset = i == 0 ? 0 : offset, range = range };
                writes[i] = new VkWriteDescriptorSet
                {
                    dstSet = set, dstBinding = slots[i].binding, descriptorCount = 1,
                    descriptorType = slots[i].descriptorType, pBufferInfo = &bufferSlots[i],
                };
            }
            api.vkUpdateDescriptorSets(device, 2, writes, 0, null);

            var pipelineLayoutInfo = new VkPipelineLayoutCreateInfo { setLayoutCount = 1, pSetLayouts = &layout };
            Check(api.vkCreatePipelineLayout(device, &pipelineLayoutInfo, null, out pipelineLayout), "create pipeline layout");
            fixed (byte* code = spirv)
            {
                var moduleInfo = new VkShaderModuleCreateInfo { codeSize = (nuint)spirv.Length, pCode = (uint*)code };
                Check(api.vkCreateShaderModule(device, &moduleInfo, null, out module), "create shader module");
            }
            fixed (byte* entry = "__ComputeShader\0"u8)
            {
                var stage = new VkPipelineShaderStageCreateInfo
                {
                    stage = VkShaderStageFlags.Compute, module = module, pName = entry,
                };
                var info = new VkComputePipelineCreateInfo { stage = stage, layout = pipelineLayout };
                Check(api.vkCreateComputePipelines(device, default, 1, &info, null, &pipeline), "create compute pipeline");
            }

            var commandPoolInfo = new VkCommandPoolCreateInfo { queueFamilyIndex = vk.ComputeFamily };
            Check(api.vkCreateCommandPool(device, &commandPoolInfo, null, out commands), "create command pool");
            var commandInfo = new VkCommandBufferAllocateInfo { commandPool = commands, commandBufferCount = 1 };
            VkCommandBuffer cmd;
            Check(api.vkAllocateCommandBuffers(device, &commandInfo, &cmd), "allocate command buffer");
            var begin = new VkCommandBufferBeginInfo { flags = VkCommandBufferUsageFlags.OneTimeSubmit };
            Check(api.vkBeginCommandBuffer(cmd, &begin), "begin command buffer");
            api.vkCmdBindPipeline(cmd, VkPipelineBindPoint.Compute, pipeline);
            api.vkCmdBindDescriptorSets(cmd, VkPipelineBindPoint.Compute, pipelineLayout, 0, 1, &set, 0, null);
            api.vkCmdDispatch(cmd, 1, 1, 1);
            var barrier = new VkMemoryBarrier2
            {
                srcStageMask = VkPipelineStageFlags2.ComputeShader,
                srcAccessMask = VkAccessFlags2.ShaderStorageWrite,
                dstStageMask = VkPipelineStageFlags2.Host,
                dstAccessMask = VkAccessFlags2.HostRead,
            };
            var dependency = new VkDependencyInfo { memoryBarrierCount = 1, pMemoryBarriers = &barrier };
            api.vkCmdPipelineBarrier2(cmd, &dependency);
            Check(api.vkEndCommandBuffer(cmd), "end command buffer");
            var submitBuffer = new VkCommandBufferSubmitInfo { commandBuffer = cmd };
            var submit = new VkSubmitInfo2 { commandBufferInfoCount = 1, pCommandBufferInfos = &submitBuffer };
            Check(api.vkQueueSubmit2(vk.ComputeQueue, 1, &submit, default), "submit compute command");
            Check(api.vkQueueWaitIdle(vk.ComputeQueue), "wait for compute queue");

            var indices = new ReadOnlySpan<uint>(mapped, Threads);
            var lifetime = new ReadOnlySpan<uint>((byte*)mapped + offset, Threads);
            for (uint i = 0; i < Threads; i++)
                if (indices[(int)i] != i || lifetime[(int)i] != Recycled)
                    throw new InvalidOperationException($"Unexpected Vulkan compute output at {i}: {indices[(int)i]}, {lifetime[(int)i]:X8}.");
        }
        finally
        {
            if (mapped != null) api.vkUnmapMemory(device, memory);
            api.vkDestroyCommandPool(device, commands);
            api.vkDestroyPipeline(device, pipeline);
            api.vkDestroyShaderModule(device, module);
            api.vkDestroyPipelineLayout(device, pipelineLayout);
            api.vkDestroyDescriptorPool(device, descriptors);
            api.vkDestroyDescriptorSetLayout(device, layout);
            api.vkDestroyBuffer(device, buffer);
            api.vkFreeMemory(device, memory);
        }
    }

    private static void Check(VkResult result, string operation)
    {
        if (result != VkResult.Success)
            throw new InvalidOperationException($"Vulkan failed to {operation}: {result}");
    }
}
