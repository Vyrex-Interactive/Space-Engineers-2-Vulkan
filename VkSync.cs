using System;
using System.Collections.Generic;
using Vortice.Direct3D12;
using Vortice.Vulkan;

namespace SE2VK;

/// <summary>Stage, access and image layout that stand for one D3D12 resource state in sync2 terms.</summary>
internal readonly record struct VkState(VkPipelineStageFlags2 Stage, VkAccessFlags2 Access, VkImageLayout Layout)
{
    public static readonly VkState Undefined = new(VkPipelineStageFlags2.None, VkAccessFlags2.None, VkImageLayout.Undefined);

    public bool Writes => (Access & WriteMask) != 0;

    internal const VkAccessFlags2 WriteMask = VkAccessFlags2.ShaderWrite | VkAccessFlags2.ShaderStorageWrite |
        VkAccessFlags2.ColorAttachmentWrite | VkAccessFlags2.DepthStencilAttachmentWrite | VkAccessFlags2.TransferWrite |
        VkAccessFlags2.HostWrite | VkAccessFlags2.MemoryWrite | VkAccessFlags2.AccelerationStructureWriteKHR;

    /// <summary>
    /// Maps a D3D12 state (including combined read states) to Vulkan. <paramref name="depth"/> selects the
    /// depth/stencil read-only layout for shader reads of depth images.
    /// </summary>
    public static VkState From(ResourceStates state, bool depth = false)
    {
        if (state == ResourceStates.Common) // also Present
            return new(VkPipelineStageFlags2.AllCommands, VkAccessFlags2.MemoryRead | VkAccessFlags2.MemoryWrite,
                VkImageLayout.General);
        // Single-meaning states first.
        switch (state)
        {
            case ResourceStates.RenderTarget:
                return new(VkPipelineStageFlags2.ColorAttachmentOutput,
                    VkAccessFlags2.ColorAttachmentRead | VkAccessFlags2.ColorAttachmentWrite, VkImageLayout.ColorAttachmentOptimal);
            case ResourceStates.UnorderedAccess:
                return new(Shaders,
                    VkAccessFlags2.ShaderStorageRead | VkAccessFlags2.ShaderStorageWrite, VkImageLayout.General);
            case ResourceStates.DepthWrite:
                return new(VkPipelineStageFlags2.EarlyFragmentTests | VkPipelineStageFlags2.LateFragmentTests,
                    VkAccessFlags2.DepthStencilAttachmentRead | VkAccessFlags2.DepthStencilAttachmentWrite,
                    VkImageLayout.DepthStencilAttachmentOptimal);
            case ResourceStates.CopyDest:
                return new(VkPipelineStageFlags2.Copy | VkPipelineStageFlags2.Resolve | VkPipelineStageFlags2.Clear,
                    VkAccessFlags2.TransferWrite, VkImageLayout.TransferDstOptimal);
            case ResourceStates.ResolveDest:
                return new(VkPipelineStageFlags2.Resolve, VkAccessFlags2.TransferWrite, VkImageLayout.TransferDstOptimal);
            case ResourceStates.RaytracingAccelerationStructure:
                return new(VkPipelineStageFlags2.AccelerationStructureBuildKHR | Shaders,
                    VkAccessFlags2.AccelerationStructureReadKHR | VkAccessFlags2.AccelerationStructureWriteKHR,
                    VkImageLayout.General);
        }

        // Read-only combinations: union stages and accesses, pick one layout that serves them all.
        VkPipelineStageFlags2 stage = 0;
        VkAccessFlags2 access = 0;
        bool sampled = false, copy = false, resolve = false, depthRead = false;
        if ((state & ResourceStates.VertexAndConstantBuffer) != 0)
        {
            stage |= VkPipelineStageFlags2.VertexAttributeInput | Shaders;
            access |= VkAccessFlags2.VertexAttributeRead | VkAccessFlags2.UniformRead;
        }
        if ((state & ResourceStates.IndexBuffer) != 0)
        {
            stage |= VkPipelineStageFlags2.IndexInput;
            access |= VkAccessFlags2.IndexRead;
        }
        if ((state & ResourceStates.NonPixelShaderResource) != 0)
        {
            stage |= Shaders & ~VkPipelineStageFlags2.FragmentShader;
            access |= VkAccessFlags2.ShaderSampledRead | VkAccessFlags2.ShaderStorageRead | VkAccessFlags2.UniformRead;
            sampled = true;
        }
        if ((state & ResourceStates.PixelShaderResource) != 0)
        {
            stage |= VkPipelineStageFlags2.FragmentShader;
            access |= VkAccessFlags2.ShaderSampledRead | VkAccessFlags2.ShaderStorageRead | VkAccessFlags2.UniformRead;
            sampled = true;
        }
        if ((state & ResourceStates.IndirectArgument) != 0)
        {
            stage |= VkPipelineStageFlags2.DrawIndirect;
            access |= VkAccessFlags2.IndirectCommandRead;
        }
        if ((state & ResourceStates.CopySource) != 0)
        {
            stage |= VkPipelineStageFlags2.Copy;
            access |= VkAccessFlags2.TransferRead;
            copy = true;
        }
        if ((state & ResourceStates.ResolveSource) != 0)
        {
            stage |= VkPipelineStageFlags2.Resolve;
            access |= VkAccessFlags2.TransferRead;
            resolve = true;
        }
        if ((state & ResourceStates.DepthRead) != 0)
        {
            stage |= VkPipelineStageFlags2.EarlyFragmentTests | VkPipelineStageFlags2.LateFragmentTests;
            access |= VkAccessFlags2.DepthStencilAttachmentRead;
            depthRead = true;
        }
        if (stage == 0)
            throw new NotSupportedException($"No Vulkan mapping for D3D12 state {state}.");

        VkImageLayout layout = (sampled ? 1 : 0) + (copy || resolve ? 1 : 0) > 1 ? VkImageLayout.General :
            depthRead || depth && sampled ? VkImageLayout.DepthStencilReadOnlyOptimal :
            sampled ? VkImageLayout.ShaderReadOnlyOptimal :
            copy || resolve ? VkImageLayout.TransferSrcOptimal : VkImageLayout.General;
        if (depthRead && copy)
            layout = VkImageLayout.General;
        return new(stage, access, layout);
    }

    /// <summary>Set when the device has ray tracing pipelines, so shader states include the ray tracing stage.</summary>
    public static bool RayTracing;

    private static VkPipelineStageFlags2 Shaders =>
        AllShaders | (RayTracing ? VkPipelineStageFlags2.RayTracingShaderKHR : 0);

    private const VkPipelineStageFlags2 AllShaders = VkPipelineStageFlags2.VertexShader |
        VkPipelineStageFlags2.TessellationControlShader | VkPipelineStageFlags2.TessellationEvaluationShader |
        VkPipelineStageFlags2.GeometryShader | VkPipelineStageFlags2.FragmentShader | VkPipelineStageFlags2.ComputeShader;
}

/// <summary>
/// Collects sync2 barriers and records them in one <c>vkCmdPipelineBarrier2</c>. Not thread-safe; use one per
/// recording thread. Reuse it across flushes to avoid allocation.
/// </summary>
internal sealed unsafe class VkBarrierBatch(VkDeviceApi api)
{
    private readonly List<VkImageMemoryBarrier2> _images = new();
    private readonly List<VkBufferMemoryBarrier2> _buffers = new();
    private readonly List<VkMemoryBarrier2> _memory = new();

    public bool Pending => _images.Count + _buffers.Count + _memory.Count != 0;

    /// <summary>Global execution and memory dependency, for example a UAV barrier.</summary>
    public VkBarrierBatch Memory(VkState before, VkState after)
    {
        _memory.Add(new VkMemoryBarrier2
        {
            srcStageMask = before.Stage, srcAccessMask = before.Access & VkState.WriteMask,
            dstStageMask = after.Stage, dstAccessMask = after.Access,
        });
        return this;
    }

    public VkBarrierBatch Buffer(VkBuffer buffer, VkState before, VkState after, ulong offset = 0,
        ulong size = Vulkan.VK_WHOLE_SIZE)
    {
        _buffers.Add(new VkBufferMemoryBarrier2
        {
            srcStageMask = before.Stage, srcAccessMask = before.Access & VkState.WriteMask,
            dstStageMask = after.Stage, dstAccessMask = after.Access,
            srcQueueFamilyIndex = Vulkan.VK_QUEUE_FAMILY_IGNORED, dstQueueFamilyIndex = Vulkan.VK_QUEUE_FAMILY_IGNORED,
            buffer = buffer, offset = offset, size = size,
        });
        return this;
    }

    /// <summary>
    /// Image transition. Pass <see cref="VkState.Undefined"/> as <paramref name="before"/> to discard contents
    /// (first use after aliasing, the D3D12 DiscardResource case).
    /// </summary>
    public VkBarrierBatch Image(VkImage image, VkState before, VkState after, VkImageSubresourceRange range)
    {
        _images.Add(new VkImageMemoryBarrier2
        {
            srcStageMask = before.Stage, srcAccessMask = before.Access & VkState.WriteMask,
            dstStageMask = after.Stage, dstAccessMask = after.Access,
            oldLayout = before.Layout, newLayout = after.Layout,
            srcQueueFamilyIndex = Vulkan.VK_QUEUE_FAMILY_IGNORED, dstQueueFamilyIndex = Vulkan.VK_QUEUE_FAMILY_IGNORED,
            image = image, subresourceRange = range,
        });
        return this;
    }

    public VkBarrierBatch Image(VkImage image, VkState before, VkState after,
        VkImageAspectFlags aspect = VkImageAspectFlags.Color) =>
        Image(image, before, after, new VkImageSubresourceRange(aspect, 0, Vulkan.VK_REMAINING_MIP_LEVELS, 0,
            Vulkan.VK_REMAINING_ARRAY_LAYERS));

    public void Flush(VkCommandBuffer commands)
    {
        if (!Pending)
            return;
        var images = System.Runtime.InteropServices.CollectionsMarshal.AsSpan(_images);
        var buffers = System.Runtime.InteropServices.CollectionsMarshal.AsSpan(_buffers);
        var memory = System.Runtime.InteropServices.CollectionsMarshal.AsSpan(_memory);
        fixed (VkImageMemoryBarrier2* i = images)
        fixed (VkBufferMemoryBarrier2* b = buffers)
        fixed (VkMemoryBarrier2* m = memory)
        {
            var dependency = new VkDependencyInfo
            {
                imageMemoryBarrierCount = (uint)images.Length, pImageMemoryBarriers = i,
                bufferMemoryBarrierCount = (uint)buffers.Length, pBufferMemoryBarriers = b,
                memoryBarrierCount = (uint)memory.Length, pMemoryBarriers = m,
            };
            api.vkCmdPipelineBarrier2(commands, &dependency);
        }
        _images.Clear();
        _buffers.Clear();
        _memory.Clear();
    }
}
