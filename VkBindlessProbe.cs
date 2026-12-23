using System;
using System.Collections.Generic;
using System.IO;
using HarmonyLib;
using Keen.VRage.Render12.Core;
using Keen.VRage.Render12.Core.CommandLists;
using Keen.VRage.Render12.Core.Device;
using Keen.VRage.Render12.Resources.ManagedResources;
using Vortice.Direct3D12;
using Vortice.Vulkan;

namespace SE2VK;

/// <summary>
/// Part of SE2VK_CORE_PROBE. From frame 120, for 300 frames, records one compute dispatch into the first
/// direct Render12 list of the frame. It compares every texel of every mip of 8 managed textures read through
/// <see cref="VkBindless"/> and through a 288-entry <see cref="VkBindless.TryTable"/> set against directly made
/// views, plus 4 managed buffers and one sampled read through the static linear sampler, then hands the descriptor
/// heaps back with <see cref="VkBindless.Restore"/>. The first dispatch covers whole images and is read back
/// 10 frames later; later ones cover one 8x8 tile to keep the descriptor paths busy.
/// </summary>
internal static unsafe class VkBindlessProbe
{
    private const int FirstFrame = 120, Frames = 300;
    private static int _frame, _recorded, _checkAt = -1;
    private static int _lastRecordedFrame = -1;
    private const int Outputs = 18, TableSize = 288, TableFirst = 280;
    private static VkPipelineLayout _layout;
    private static VkDescriptorSetLayout _table;
    private static VkPipeline _pipeline;
    private static VkOwnedBuffer _output, _readback;
    private static List<string> _names;
    private static bool _failed;

    internal static void Apply(Harmony harmony) =>
        harmony.Patch(AccessTools.Method(typeof(ComputeCommandList), nameof(ComputeCommandList.Initialize)),
            postfix: new HarmonyMethod(typeof(VkBindlessProbe), nameof(Initialized)));

    internal static void Frame()
    {
        _frame++;
        if (_frame == _checkAt)
            Check();
    }

    private static void Initialized(ComputeCommandList __instance, CommandQueueType commandQueueType, bool bindD3DHeaps)
    {
        if (_failed || !bindD3DHeaps || commandQueueType != CommandQueueType.Direct || _frame < FirstFrame ||
            _frame >= FirstFrame + Frames || _lastRecordedFrame == _frame)
            return;
        _lastRecordedFrame = _frame;
        try
        {
            Record(__instance._d3dCommandList);
        }
        catch (Exception e)
        {
            _failed = true;
            Plugin.Log($"Bindless probe failed: {e}");
        }
    }

    private static void Record(ID3D12GraphicsCommandList list)
    {
        var core = VkGameDevice.Current;
        var bindless = core.Bindless;
        var api = core.Api;
        if (_pipeline.Handle == 0)
            Create(core, bindless);

        var resources = new VulkanResourceBindings(core.Interop, api, core.Device, core.Limits);
        var views = new VulkanResourceBindings.ViewLifetime(api, core.Device);
        var images = stackalloc VkDescriptorImageInfo[8];
        var buffers = stackalloc VkDescriptorBufferInfo[4];
        var slots = stackalloc uint[12];
        int textures = 0, bufferCount = 0;
        uint extent = 1;
        var names = new List<string>();
        ManagedVulkanTextures.Snapshot((type, index, texture, visible) =>
        {
            if (!visible || texture is not { } t)
                return;
            var srv = t.Description;
            if (type == ManagedResourceType.Texture && textures < 8 && srv.ViewDimension == ShaderResourceViewDimension.Texture2D &&
                resources.TryImage(views, t.Resource, srv.Format, ResourceStates.AllShaderResource, srv.Texture2D.MostDetailedMip,
                    srv.Texture2D.MipLevels, VkImageUsageFlags.Sampled, out images[textures]))
            {
                var desc = Vkd3dInterop.GetDescription(t.Resource);
                extent = Math.Max(extent, Math.Max((uint)desc.Width, desc.Height) >> (int)srv.Texture2D.MostDetailedMip);
                slots[textures++] = (uint)index;
                names.Add($"texture {index} {srv.Format} {desc.Width}x{desc.Height}");
            }
            else if (type == ManagedResourceType.Buffer && bufferCount < 4 && srv.ViewDimension == ShaderResourceViewDimension.Buffer)
            {
                ulong stride = srv.Buffer.StructureByteStride != 0 ? srv.Buffer.StructureByteStride : 4;
                if (srv.Buffer.NumElements * stride >= 16 && resources.TryStorage(t.Resource, srv.Buffer.FirstElement * stride,
                        srv.Buffer.NumElements * stride, out buffers[bufferCount]))
                {
                    slots[8 + bufferCount++] = (uint)index;
                    names.Add($"buffer {index}");
                }
            }
        });
        if (textures == 0 || bufferCount == 0)
        {
            views.GPUDispose();
            return;
        }
        for (int i = textures; i < 8; i++)
        {
            images[i] = images[0];
            slots[i] = slots[0];
        }
        for (int i = bufferCount; i < 4; i++)
        {
            buffers[i] = buffers[0];
            slots[8 + i] = slots[8];
        }
        CoreSystems.GPUResourcePool.DelayedDisposeNonpooled(views);
        if (!bindless.TryTable(_table, out var table))
            throw new InvalidOperationException("The per-frame table space is full.");
        for (uint i = 0; i < 8; i++)
            table.Write(0, TableFirst + i, images[i]);

        var output = _output.Descriptor();
        Span<VkWriteDescriptorSet> writes = stackalloc VkWriteDescriptorSet[3];
        writes[0] = new VkWriteDescriptorSet { dstBinding = 0, descriptorCount = 1, descriptorType = VkDescriptorType.StorageBuffer, pBufferInfo = &output };
        writes[1] = new VkWriteDescriptorSet { dstBinding = 1, descriptorCount = 8, descriptorType = VkDescriptorType.SampledImage, pImageInfo = images };
        writes[2] = new VkWriteDescriptorSet { dstBinding = 2, descriptorCount = 4, descriptorType = VkDescriptorType.StorageBuffer, pBufferInfo = buffers };

        bool readback = _recorded == 0;
        uint groups = readback ? (extent + 7) / 8 : 1;
        using (var recording = core.Record(list))
        {
            var commands = recording.Commands;
            new VkBarrierBatch(api).Memory(VkState.From(ResourceStates.CopySource), VkState.From(ResourceStates.CopyDest))
                .Flush(commands);
            api.vkCmdFillBuffer(commands, _output.Buffer, 0, Outputs * 16, 0);
            new VkBarrierBatch(api).Memory(VkState.From(ResourceStates.CopyDest), VkState.From(ResourceStates.UnorderedAccess))
                .Flush(commands);
            api.vkCmdBindPipeline(commands, VkPipelineBindPoint.Compute, _pipeline);
            core.PushDescriptors(commands, VkPipelineBindPoint.Compute, _layout, writes);
            bindless.Bind(commands, VkPipelineBindPoint.Compute, _layout);
            bindless.BindTable(commands, VkPipelineBindPoint.Compute, _layout, 3, table);
            api.vkCmdPushConstants(commands, _layout, VkShaderStageFlags.Compute, 0, 48, slots);
            api.vkCmdDispatch(commands, groups, groups, 8);
            new VkBarrierBatch(api).Buffer(_output.Buffer, VkState.From(ResourceStates.UnorderedAccess), VkState.From(ResourceStates.CopySource))
                .Flush(commands);
            if (readback)
            {
                var region = new VkBufferCopy { size = Outputs * 16 };
                api.vkCmdCopyBuffer(commands, _output.Buffer, _readback.Buffer, 1, &region);
            }
        }
        bindless.Restore(list);
        if (readback)
        {
            _names = names;
            _checkAt = _frame + 10;
        }
        if (++_recorded is 1 or Frames)
            Plugin.Log($"Bindless probe recorded {_recorded} dispatches into Render12 direct lists.");
    }

    private static void Check()
    {
        var values = (uint*)_readback.Mapped;
        int textureMatches = 0, tableMatches = 0, bufferMatches = 0;
        ulong texels = 0;
        for (int i = 0; i < 8; i++)
        {
            texels += values[i * 4 + 2];
            textureMatches += values[i * 4] == 0 && values[i * 4 + 2] != 0 ? 1 : 0;
            tableMatches += values[i * 4 + 1] == 0 && values[i * 4 + 2] != 0 ? 1 : 0;
        }
        for (int i = 0; i < 4; i++)
            bufferMatches += Same(values, 8 + i * 2, 9 + i * 2) ? 1 : 0;
        bool sampled = Same(values, 16, 17);
        bool pass = textureMatches == 8 && tableMatches == 8 && bufferMatches == 4 && sampled;
        Plugin.Log($"Bindless probe {(pass ? "PASS" : "FAIL")}: {textureMatches}/8 managed textures and {tableMatches}/8 " +
            $"{TableSize}-entry table entries match direct views on all {texels} texels of every mip, {bufferMatches}/4 " +
            $"managed buffers match, sampled read {(sampled ? "matches" : "differs")} ({string.Join(", ", _names)}).");
    }

    private static bool Same(uint* values, int a, int b) =>
        values[a * 4] == values[b * 4] && values[a * 4 + 1] == values[b * 4 + 1] &&
        values[a * 4 + 2] == values[b * 4 + 2] && values[a * 4 + 3] == values[b * 4 + 3];

    private static void Create(VkGameDevice core, VkBindless bindless)
    {
        byte[] cs = CompileProbe("""
            [[vk::binding(0, 0)]] RWStructuredBuffer<uint4> Out;
            [[vk::binding(1, 0)]] Texture2D<float4> Direct[8];
            [[vk::binding(2, 0)]] ByteAddressBuffer DirectBuffers[4];
            [[vk::binding(0, 1)]] Texture2D<float4> Textures[8192];
            [[vk::binding(3, 1)]] ByteAddressBuffer Buffers[4096];
            [[vk::binding(2, 2)]] SamplerState Linear;
            [[vk::binding(0, 3)]] Texture2D<float4> Table[288];
            struct Constants { uint4 Tex[2]; uint4 Buf; };
            [[vk::push_constant]] Constants Push;
            [numthreads(8, 8, 1)] void main(uint3 id : SV_DispatchThreadID)
            {
                uint i = id.z, slot = Push.Tex[i / 4][i % 4];
                uint width, height, levels, bindlessBad = 0, tableBad = 0, texels = 0;
                Direct[i].GetDimensions(0, width, height, levels);
                for (uint mip = 0; mip < levels; mip++)
                {
                    if (id.x >= max(width >> mip, 1) || id.y >= max(height >> mip, 1))
                        break;
                    int3 at = int3(id.xy, mip);
                    uint4 expected = asuint(Direct[i].Load(at));
                    bindlessBad += any(asuint(Textures[NonUniformResourceIndex(slot)].Load(at)) != expected) ? 1 : 0;
                    tableBad += any(asuint(Table[280 + i].Load(at)) != expected) ? 1 : 0;
                    texels++;
                }
                InterlockedAdd(Out[i].x, bindlessBad);
                InterlockedAdd(Out[i].y, tableBad);
                InterlockedAdd(Out[i].z, texels);
                if (any(id != 0))
                    return;
                [unroll] for (uint j = 0; j < 4; j++)
                {
                    Out[8 + j * 2] = Buffers[Push.Buf[j]].Load4(0);
                    Out[9 + j * 2] = DirectBuffers[j].Load4(0);
                }
                Out[16] = asuint(Textures[Push.Tex[0].x].SampleLevel(Linear, float2(0.37, 0.61), 0));
                Out[17] = asuint(Direct[0].SampleLevel(Linear, float2(0.37, 0.61), 0));
            }
            """);
        var (set, _) = core.Pipelines.PushLayout(new VkBinding[]
        {
            new(0, VkDescriptorType.StorageBuffer, Stages: VkShaderStageFlags.Compute),
            new(1, VkDescriptorType.SampledImage, 8, VkShaderStageFlags.Compute),
            new(2, VkDescriptorType.StorageBuffer, 4, VkShaderStageFlags.Compute),
        });
        _table = bindless.TableLayout(new[]
        {
            new VkDescriptorSetLayoutBinding
            {
                binding = 0, descriptorType = VkDescriptorType.SampledImage, descriptorCount = TableSize,
                stageFlags = VkShaderStageFlags.Compute,
            },
        });
        _layout = core.Pipelines.Layout(new[] { set, bindless.ResourceLayout, bindless.SamplerLayout, _table }, 48,
            VkShaderStageFlags.Compute);
        _pipeline = core.Pipelines.Compute(_layout, cs);
        _output = core.CreateBuffer("Bindless probe output", Outputs * 16,
            VkBufferUsageFlags.StorageBuffer | VkBufferUsageFlags.TransferSrc | VkBufferUsageFlags.TransferDst);
        _readback = core.CreateBuffer("Bindless probe readback", Outputs * 16, VkBufferUsageFlags.TransferDst, VkMemoryUse.Readback);
    }

    private static byte[] CompileProbe(string source)
    {
        string scratch = Directory.CreateTempSubdirectory("se2vk-bindless-probe-").FullName;
        try
        {
            return VkCoreProbe.Compile(scratch, "cs_6_1", source);
        }
        finally
        {
            Directory.Delete(scratch, true);
        }
    }
}
