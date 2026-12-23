using System;
using System.IO;
using Keen.VRage.Render12.Resources.Views;
using SE2VK.Shaders;
using Vortice.Vulkan;

namespace SE2VK;

/// <summary>What <see cref="VkIndirectArguments"/> reads: the game's argument and count buffers.</summary>
internal sealed record VkIndirectSource(VkDescriptorBufferInfo Arguments, VkDescriptorBufferInfo Counts, IStructuredBufferView CountResource,
    uint First, uint Stride, uint CountOffset, bool Constant);

/// <summary>
/// Rewrites ExecuteIndirect arguments that vkCmdDispatchIndirect cannot express. Commands at or past the count buffer's value get
/// 0 workgroups, and a leading root constant moves to an offset that a uniform buffer descriptor can point at.
/// </summary>
internal sealed unsafe class VkIndirectArguments
{
    /// <summary>Per command: the root constant at 0 and the workgroup counts at <see cref="Groups"/>.</summary>
    internal const uint Slot = 256, Groups = 16; // 256 is the largest minUniformBufferOffsetAlignment Vulkan allows

    private const string Source = """
        [[vk::binding(0, 0)]] ByteAddressBuffer Arguments;
        [[vk::binding(1, 0)]] ByteAddressBuffer Counts;
        [[vk::binding(2, 0)]] RWByteAddressBuffer Output;
        struct Constants { uint Max; uint First; uint Stride; uint CountOffset; uint HasCount; uint HasConstant; };
        [[vk::push_constant]] Constants C;

        [numthreads(64, 1, 1)]
        void main(uint index : SV_DispatchThreadID)
        {
            if (index >= C.Max)
                return;
            uint count = C.HasCount != 0 ? Counts.Load(C.CountOffset) : C.Max;
            uint at = C.First + index * C.Stride;
            if (C.HasConstant != 0)
            {
                Output.Store(index * 256, Arguments.Load(at));
                at += 4;
            }
            Output.Store3(index * 256 + 16, index < count ? Arguments.Load3(at) : uint3(0, 0, 0));
        }
        """;

    private readonly VkGameDevice _core;
    private readonly VulkanResourceBindings _resources;
    private readonly VkPipelineLayout _layout;
    private readonly VkPipeline _pipeline;

    internal VkIndirectArguments(VkGameDevice core)
    {
        _core = core;
        _resources = new VulkanResourceBindings(core.Interop, core.Api, core.Device, core.Limits);
        var bindings = new VkBinding[3];
        for (uint i = 0; i < 3; i++)
            bindings[i] = new VkBinding(i, VkDescriptorType.StorageBuffer, 1, VkShaderStageFlags.Compute);
        (_, _layout) = core.Pipelines.PushLayout(bindings, 24, VkShaderStageFlags.Compute);
        string scratch = Directory.CreateTempSubdirectory("se2vk-indirect-").FullName;
        try
        {
            string path = Path.Combine(scratch, "IndirectArguments.hlsl");
            File.WriteAllText(path, Source);
            var (spirv, errors) = new SpirvCompiler(scratch, scratch).Compile(path, "main", ShaderStage.Compute, [], "6_0",
                ["-spirv", "-fspv-target-env=vulkan1.2"]);
            if (spirv == null)
                throw new InvalidOperationException($"Could not compile the indirect argument shader: {errors}");
            _pipeline = core.Pipelines.Compute(_layout, spirv);
        }
        finally
        {
            Directory.Delete(scratch, recursive: true);
        }
    }

    internal bool TryPrepare(IStructuredBufferView arguments, int offset, uint stride, uint count, bool constant,
        IStructuredBufferView countBuffer, int countOffset, out VkIndirectDispatch indirect)
    {
        indirect = default;
        ulong size = (count - 1ul) * stride + (constant ? 16u : 12u);
        if (!TryBind(arguments, offset, size, out var source, out uint first))
            return false;
        VkDescriptorBufferInfo counts = source;
        uint countFirst = 0;
        if (countBuffer != null && !TryBind(countBuffer, countOffset, 4, out counts, out countFirst))
            return false;
        // shortcut: a new buffer per call, retired after the frames that may use it; pool them if a profile shows it.
        var output = _core.CreateBuffer("Indirect arguments", (ulong)count * Slot,
            VkBufferUsageFlags.StorageBuffer | VkBufferUsageFlags.UniformBuffer | VkBufferUsageFlags.IndirectBuffer, VkMemoryUse.Device);
        output.Retire();
        indirect = new VkIndirectDispatch(output.Buffer, Groups, Slot, count, arguments,
            new VkIndirectSource(source, counts, countBuffer, first, stride, countFirst, constant));
        return true;
    }

    // Storage descriptors need an aligned offset, so the shader adds what is left over.
    private bool TryBind(IStructuredBufferView view, int offset, ulong size, out VkDescriptorBufferInfo info, out uint rest)
    {
        var (resource, start) = view.D3DResourceExt;
        info = default;
        rest = 0;
        if (start < 0 || offset < 0 || (start + offset) % 4 != 0)
            return false;
        ulong at = (ulong)start + (ulong)offset;
        rest = (uint)(at % _core.Limits.minStorageBufferOffsetAlignment);
        return _resources.TryStorage(resource, at - rest, size + rest, out info);
    }

    /// <summary>The caller's barrier before its own dispatch makes the result visible.</summary>
    internal void Record(VkCommandBuffer commands, in VkIndirectDispatch indirect)
    {
        var source = indirect.Source;
        var api = _core.Api;
        var barrier = new VkMemoryBarrier2
        {
            srcStageMask = VkPipelineStageFlags2.AllCommands,
            srcAccessMask = VkAccessFlags2.MemoryWrite,
            dstStageMask = VkPipelineStageFlags2.ComputeShader,
            dstAccessMask = VkAccessFlags2.ShaderStorageRead | VkAccessFlags2.ShaderStorageWrite,
        };
        var dependency = new VkDependencyInfo { memoryBarrierCount = 1, pMemoryBarriers = &barrier };
        api.vkCmdPipelineBarrier2(commands, &dependency);
        api.vkCmdBindPipeline(commands, VkPipelineBindPoint.Compute, _pipeline);
        var buffers = stackalloc VkDescriptorBufferInfo[]
        {
            source.Arguments, source.Counts, new VkDescriptorBufferInfo { buffer = indirect.Buffer, range = Vulkan.VK_WHOLE_SIZE },
        };
        var writes = stackalloc VkWriteDescriptorSet[3];
        for (uint i = 0; i < 3; i++)
            writes[i] = new VkWriteDescriptorSet
            {
                dstBinding = i, descriptorCount = 1, descriptorType = VkDescriptorType.StorageBuffer, pBufferInfo = &buffers[i],
            };
        _core.PushDescriptors(commands, VkPipelineBindPoint.Compute, _layout, new ReadOnlySpan<VkWriteDescriptorSet>(writes, 3));
        var constants = stackalloc uint[]
        {
            indirect.Count, source.First, source.Stride, source.CountOffset, source.CountResource != null ? 1u : 0u, source.Constant ? 1u : 0u,
        };
        api.vkCmdPushConstants(commands, _layout, VkShaderStageFlags.Compute, 0, 24, constants);
        api.vkCmdDispatch(commands, (indirect.Count + 63) / 64, 1, 1);
    }
}
