using System;
using System.Diagnostics;
using System.IO;
using HarmonyLib;
using Keen.VRage.Render12.Core;
using Keen.VRage.Render12.Resources.DescriptorHeap;
using Vortice.Direct3D12;
using Vortice.Vulkan;

namespace SE2VK;

/// <summary>
/// SE2VK_CORE_PROBE=1 (with SE2VK_DXC): on the 60th frame, exercises the core on the game's own device. It
/// allocates owned buffers and an image, runs a compute pipeline with push descriptors and push constants, and
/// a dynamic-rendering draw, submits on Render12's direct queue under its lock and checks the readback.
/// </summary>
internal static unsafe class VkCoreProbe
{
    private static int _frames;

    internal static void Apply(Harmony harmony)
    {
        harmony.Patch(AccessTools.Method(typeof(DescriptorHeapPool), nameof(DescriptorHeapPool.UpdateImmediateHeap)),
            postfix: new HarmonyMethod(typeof(VkCoreProbe), nameof(Frame)));
        VkBindlessProbe.Apply(harmony);
    }

    private static void Frame()
    {
        VkBindlessProbe.Frame();
        if (++_frames != 60)
            return;
        try
        {
            Run();
        }
        catch (Exception e)
        {
            Plugin.Log($"Core probe failed: {e}");
        }
    }

    private static void Run()
    {
        var core = VkGameDevice.Current;
        var api = core.Api;
        var device = core.Device;
        string scratch = Directory.CreateTempSubdirectory("se2vk-core-probe-").FullName;
        try
        {
            byte[] cs = Compile(scratch, "cs_6_1", """
                RWStructuredBuffer<uint> Output : register(u0);
                StructuredBuffer<uint> Input : register(t1);
                struct Constants { uint Add; };
                [[vk::push_constant]] Constants Push;
                [numthreads(64, 1, 1)] void main(uint id : SV_DispatchThreadID) { Output[id] = Input[id] * 3 + Push.Add; }
                """);
            byte[] vs = Compile(scratch, "vs_6_1",
                "float4 main(uint id : SV_VertexID) : SV_Position { return float4(float2((id << 1) & 2, id & 2) * 2 - 1, 0, 1); }");
            byte[] ps = Compile(scratch, "ps_6_1", "float4 main() : SV_Target0 { return float4(0.25, 0.5, 0.75, 1); }");
            var bindings = new VkBinding[]
            {
                new(0, VkDescriptorType.StorageBuffer, Stages: VkShaderStageFlags.Compute),
                new(1, VkDescriptorType.StorageBuffer, Stages: VkShaderStageFlags.Compute),
            };
            var (_, layout) = core.Pipelines.PushLayout(bindings, 4, VkShaderStageFlags.Compute);
            var compute = core.Pipelines.Compute(layout, cs);
            var (_, empty) = core.Pipelines.PushLayout(ReadOnlySpan<VkBinding>.Empty);
            var graphics = core.Pipelines.Graphics(new VkGraphicsDesc
            {
                Layout = empty, Vertex = vs, Fragment = ps, ColorFormats = new[] { VkFormat.R8G8B8A8Unorm }, Name = "core probe",
            });

            const int count = 4096, size = 128;
            var input = core.CreateBuffer("probe input", count * 4, VkBufferUsageFlags.StorageBuffer, VkMemoryUse.Upload);
            var output = core.CreateBuffer("probe output", count * 4,
                VkBufferUsageFlags.StorageBuffer | VkBufferUsageFlags.TransferSrc | VkBufferUsageFlags.ShaderDeviceAddress);
            var readback = core.CreateBuffer("probe readback", count * 4 + size * size * 4, VkBufferUsageFlags.TransferDst,
                VkMemoryUse.Readback);
            var image = core.CreateImage("probe target", VkOwnedImage.Describe(VkFormat.R8G8B8A8Unorm, size, size,
                VkImageUsageFlags.ColorAttachment | VkImageUsageFlags.TransferSrc));
            var view = image.CreateView(VkImageViewType.Image2D);
            for (uint i = 0; i < count; i++)
                ((uint*)input.Mapped)[i] = i;

            var queue = CoreSystems.DeviceContext.DirectQueue.D3DQueue;
            var (vkQueue, family) = core.Interop.GetQueue(queue);
            var poolInfo = new VkCommandPoolCreateInfo { queueFamilyIndex = family };
            VkCommandPool pool;
            VkContextChecks.Check(api.vkCreateCommandPool(device, &poolInfo, null, &pool), "create the probe command pool");
            var allocate = new VkCommandBufferAllocateInfo { commandPool = pool, level = VkCommandBufferLevel.Primary, commandBufferCount = 1 };
            VkCommandBuffer commands;
            api.vkAllocateCommandBuffers(device, &allocate, &commands);
            var begin = new VkCommandBufferBeginInfo { flags = VkCommandBufferUsageFlags.OneTimeSubmit };
            api.vkBeginCommandBuffer(commands, &begin);

            var barriers = new VkBarrierBatch(api);
            var host = new VkState(VkPipelineStageFlags2.Host, VkAccessFlags2.HostRead, VkImageLayout.Undefined);
            barriers.Memory(new VkState(VkPipelineStageFlags2.Host, VkAccessFlags2.HostWrite, VkImageLayout.Undefined),
                VkState.From(ResourceStates.NonPixelShaderResource)).Flush(commands);
            api.vkCmdBindPipeline(commands, VkPipelineBindPoint.Compute, compute);
            var outputInfo = output.Descriptor();
            var inputInfo = input.Descriptor();
            Span<VkWriteDescriptorSet> writes = stackalloc VkWriteDescriptorSet[2];
            writes[0] = new VkWriteDescriptorSet { dstBinding = 0, descriptorCount = 1, descriptorType = VkDescriptorType.StorageBuffer, pBufferInfo = &outputInfo };
            writes[1] = new VkWriteDescriptorSet { dstBinding = 1, descriptorCount = 1, descriptorType = VkDescriptorType.StorageBuffer, pBufferInfo = &inputInfo };
            core.PushDescriptors(commands, VkPipelineBindPoint.Compute, layout, writes);
            uint add = 11;
            api.vkCmdPushConstants(commands, layout, VkShaderStageFlags.Compute, 0, 4, &add);
            api.vkCmdDispatch(commands, count / 64, 1, 1);
            barriers.Buffer(output.Buffer, VkState.From(ResourceStates.UnorderedAccess), VkState.From(ResourceStates.CopySource))
                .Image(image.Image, VkState.Undefined, VkState.From(ResourceStates.RenderTarget)).Flush(commands);
            var region = new VkBufferCopy { size = count * 4 };
            api.vkCmdCopyBuffer(commands, output.Buffer, readback.Buffer, 1, &region);

            var attachment = new VkRenderingAttachmentInfo
            {
                imageView = view, imageLayout = VkImageLayout.ColorAttachmentOptimal, loadOp = VkAttachmentLoadOp.Clear,
                storeOp = VkAttachmentStoreOp.Store, clearValue = new VkClearValue(1f, 0f, 0f, 1f),
            };
            var rendering = new VkRenderingInfo
            {
                renderArea = new VkRect2D(0, 0, size, size), layerCount = 1, colorAttachmentCount = 1, pColorAttachments = &attachment,
            };
            api.vkCmdBeginRendering(commands, &rendering);
            api.vkCmdBindPipeline(commands, VkPipelineBindPoint.Graphics, graphics);
            var viewport = new VkViewport(0, 0, size, size, 0, 1);
            var scissor = new VkRect2D(0, 0, size, size);
            api.vkCmdSetViewport(commands, 0, 1, &viewport);
            api.vkCmdSetScissor(commands, 0, 1, &scissor);
            api.vkCmdSetPrimitiveTopology(commands, VkPrimitiveTopology.TriangleList);
            api.vkCmdDraw(commands, 3, 1, 0, 0);
            api.vkCmdEndRendering(commands);
            barriers.Image(image.Image, VkState.From(ResourceStates.RenderTarget), VkState.From(ResourceStates.CopySource))
                .Memory(VkState.From(ResourceStates.CopyDest), VkState.From(ResourceStates.CopyDest)).Flush(commands);
            var imageCopy = new VkBufferImageCopy
            {
                bufferOffset = count * 4, imageSubresource = new VkImageSubresourceLayers(VkImageAspectFlags.Color, 0, 0, 1),
                imageExtent = new VkExtent3D(size, size, 1),
            };
            api.vkCmdCopyImageToBuffer(commands, image.Image, VkImageLayout.TransferSrcOptimal, readback.Buffer, 1, &imageCopy);
            barriers.Memory(VkState.From(ResourceStates.CopyDest), host).Flush(commands);
            api.vkEndCommandBuffer(commands);

            var fenceInfo = new VkFenceCreateInfo();
            VkFence fence;
            api.vkCreateFence(device, &fenceInfo, null, &fence);
            var submit = new VkSubmitInfo { commandBufferCount = 1, pCommandBuffers = &commands };
            var watch = Stopwatch.StartNew();
            core.Interop.LockQueue(queue);
            VkResult status;
            try
            {
                status = api.vkQueueSubmit(vkQueue, 1, &submit, fence);
            }
            finally
            {
                core.Interop.UnlockQueue(queue);
            }
            VkContextChecks.Check(status, "submit the probe");
            VkContextChecks.Check(api.vkWaitForFences(device, 1, &fence, true, 5_000_000_000), "wait for the probe");

            var result = (uint*)readback.Mapped;
            int wrong = 0;
            for (int i = 0; i < count; i++)
                wrong += result[i] == (uint)i * 3 + 11 ? 0 : 1;
            var pixels = (byte*)readback.Mapped + count * 4;
            int off = 0;
            for (int i = 0; i < size * size; i++)
                off += Math.Abs(pixels[i * 4] - 64) <= 1 && Math.Abs(pixels[i * 4 + 1] - 128) <= 1 &&
                    Math.Abs(pixels[i * 4 + 2] - 191) <= 1 && pixels[i * 4 + 3] == 255 ? 0 : 1;
            var (blocks, reserved, used, _) = core.Memory.Statistics();
            Plugin.Log($"Core probe on the game device: compute {count - wrong}/{count} values correct, draw " +
                $"{size * size - off}/{size * size} pixels correct, device address 0x{output.Address:X}, " +
                $"{blocks} blocks {reserved >> 20} MiB reserved {used >> 10} KiB used, GPU {watch.Elapsed.TotalMilliseconds:F1} ms.");

            api.vkDestroyFence(device, fence, null);
            api.vkDestroyCommandPool(device, pool, null);
            core.Pipelines.Destroy(compute);
            core.Pipelines.Destroy(graphics);
            input.Retire();
            output.Retire();
            readback.Retire();
            image.Retire();
        }
        finally
        {
            Directory.Delete(scratch, true);
        }
    }

    internal static byte[] Compile(string scratch, string profile, string source)
    {
        string dxc = Environment.GetEnvironmentVariable("SE2VK_DXC") ??
            throw new InvalidOperationException("Set SE2VK_DXC to a Linux dxc for the core probe.");
        string input = Path.Combine(scratch, profile + ".hlsl"), output = Path.Combine(scratch, profile + ".spv");
        File.WriteAllText(input, source);
        var start = new ProcessStartInfo(dxc, new[] { "-T", profile, "-E", "main", "-spirv", "-fspv-target-env=vulkan1.3",
            "-fvk-use-dx-layout", "-Fo", output, input }) { RedirectStandardError = true };
        using var process = Process.Start(start)!;
        string errors = process.StandardError.ReadToEnd();
        process.WaitForExit();
        if (process.ExitCode != 0)
            throw new InvalidOperationException($"dxc {profile}: {errors}");
        return File.ReadAllBytes(output);
    }
}
