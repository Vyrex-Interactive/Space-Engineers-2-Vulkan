using System;
using System.Collections.Generic;
using System.Linq;
using Keen.VRage.Render12.Core;
using Keen.VRage.Render12.Resources.Utilities;
using Vortice.Vulkan;

namespace SE2VK;

// Runs the Render12 dispatch and the Vulkan dispatch on the same inputs and compares every writable buffer and
// storage-image mip. The outputs are saved first and restored between the two dispatches. Buffers filled through
// atomics may hold the same records in another order, so a differing buffer is also matched as a multiset of
// Stride-byte records, with a few ULP of float rounding allowed (DXIL and SPIR-V code generation differ).
internal sealed unsafe class VulkanComputeComparison : INonpooledGPUResource
{
    private const ulong Limit = 256ul << 20;
    private readonly VkDeviceApi _api;
    private readonly VkDevice _device;
    /// <summary>A writable buffer range, or (Image set) one mip of a storage image with Bytes per texel.</summary>
    internal readonly record struct Output(int Root, VkDescriptorBufferInfo Buffer, VkImage Image = default, uint Mip = 0,
        VkExtent3D Extent = default, uint TexelBytes = 0, uint Stride = 0, uint Layer = 0, uint Layers = 1)
    {
        internal ulong Size => Image.Handle != 0 ? (ulong)Extent.width * Extent.height * Layers * TexelBytes : Buffer.range;
        // Scratch offsets stay 16-byte aligned so image copies meet the texel alignment rule.
        internal ulong Slot => (Size + 15) & ~15ul;
    }

    private readonly List<Output> _outputs;
    private readonly ulong _total;
    private VkBuffer _buffer;
    private VkDeviceMemory _memory;
    private bool _complete;
    internal string Label;

    // SE2VK_COMPUTE_COMPARE_CONTROL=<name,name>: every second comparison runs Render12 twice, which shows its own atomic-order noise.
    private static readonly string[] Control =
        (Environment.GetEnvironmentVariable("SE2VK_COMPUTE_COMPARE_CONTROL") ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries);

    internal static bool IsControl(string label) => Control.Contains(Name(label));

    internal static void Skipped(string label, List<Output> outputs) =>
        Plugin.Log($"Compute parity {label} NOT COMPARED: {string.Join(", ", outputs.Select(o => $"root {o.Root} {o.Size} bytes"))}.");

    private static string Name(string label) => label.Split(' ')[0];

    private VulkanComputeComparison(Vkd3dInterop interop, VkDeviceApi api, VkDevice device,
        List<Output> outputs, ulong total)
    {
        _api = api;
        _device = device;
        _outputs = outputs;
        _total = total;
        var info = new VkBufferCreateInfo { size = total * 3, usage = VkBufferUsageFlags.TransferDst | VkBufferUsageFlags.TransferSrc };
        Check(api.vkCreateBuffer(device, &info, null, out _buffer));
        api.vkGetBufferMemoryRequirements(device, _buffer, out VkMemoryRequirements requirements);
        var (instance, physical, _) = interop.GetHandles();
        var allocation = new VkMemoryAllocateInfo
        {
            allocationSize = requirements.size,
            memoryTypeIndex = VkContext.FindMemoryType(new VkInstanceApi(instance), physical, requirements.memoryTypeBits,
                VkMemoryPropertyFlags.HostVisible | VkMemoryPropertyFlags.HostCoherent),
        };
        Check(api.vkAllocateMemory(device, &allocation, null, out _memory));
        Check(api.vkBindBufferMemory(device, _buffer, _memory, 0));
    }

    internal static VulkanComputeComparison TryCreate(Vkd3dInterop interop, VkDeviceApi api, VkDevice device,
        List<Output> outputs)
    {
        // Null descriptors and image formats without a known texel size are left out of the comparison.
        outputs.RemoveAll(o => o.Image.Handle != 0 ? o.TexelBytes == 0 : o.Buffer.buffer.Handle == 0);
        ulong total = 0;
        foreach (var output in outputs)
            total += output.Slot;
        if (outputs.Count == 0 || total == 0 || total > Limit || outputs.Any(o => o.Buffer.range == Vulkan.VK_WHOLE_SIZE))
            return null;
        var comparison = new VulkanComputeComparison(interop, api, device, outputs, total);
        CoreSystems.GPUResourcePool.DelayedDisposeNonpooled(comparison);
        return comparison;
    }

    internal void Save(VkCommandBuffer commands) => Copy(commands, toScratch: true, 0);

    internal void CaptureStockAndRestore(VkCommandBuffer commands)
    {
        Copy(commands, toScratch: true, _total);
        Copy(commands, toScratch: false, 0);
    }

    internal void CaptureNative(VkCommandBuffer commands)
    {
        Copy(commands, toScratch: true, _total * 2);
        _complete = true;
    }

    private void Copy(VkCommandBuffer commands, bool toScratch, ulong scratchBase)
    {
        Barrier(commands);
        ulong offset = scratchBase;
        foreach (var output in _outputs)
        {
            if (output.Image.Handle != 0)
            {
                var copy = new VkBufferImageCopy2
                {
                    bufferOffset = offset, imageExtent = output.Extent,
                    imageSubresource = new VkImageSubresourceLayers(VkImageAspectFlags.Color, output.Mip, output.Layer, output.Layers),
                };
                // Storage images are in GENERAL while the dispatch runs, which allows both copy directions.
                if (toScratch)
                {
                    var info = new VkCopyImageToBufferInfo2
                    {
                        srcImage = output.Image, srcImageLayout = VkImageLayout.General, dstBuffer = _buffer,
                        regionCount = 1, pRegions = &copy,
                    };
                    _api.vkCmdCopyImageToBuffer2(commands, &info);
                }
                else
                {
                    var info = new VkCopyBufferToImageInfo2
                    {
                        srcBuffer = _buffer, dstImage = output.Image, dstImageLayout = VkImageLayout.General,
                        regionCount = 1, pRegions = &copy,
                    };
                    _api.vkCmdCopyBufferToImage2(commands, &info);
                }
                offset += output.Slot;
                continue;
            }
            var buffer = output.Buffer;
            var region = toScratch
                ? new VkBufferCopy2 { srcOffset = buffer.offset, dstOffset = offset, size = buffer.range }
                : new VkBufferCopy2 { srcOffset = offset, dstOffset = buffer.offset, size = buffer.range };
            var bufferInfo = new VkCopyBufferInfo2
            {
                srcBuffer = toScratch ? buffer.buffer : _buffer, dstBuffer = toScratch ? _buffer : buffer.buffer,
                regionCount = 1, pRegions = &region,
            };
            _api.vkCmdCopyBuffer2(commands, &bufferInfo);
            offset += output.Slot;
        }
        Barrier(commands);
    }

    private void Barrier(VkCommandBuffer commands)
    {
        var barrier = new VkMemoryBarrier2
        {
            srcStageMask = VkPipelineStageFlags2.AllCommands, srcAccessMask = VkAccessFlags2.MemoryRead | VkAccessFlags2.MemoryWrite,
            dstStageMask = VkPipelineStageFlags2.AllCommands | VkPipelineStageFlags2.Host,
            dstAccessMask = VkAccessFlags2.MemoryRead | VkAccessFlags2.MemoryWrite | VkAccessFlags2.HostRead,
        };
        var dependency = new VkDependencyInfo { memoryBarrierCount = 1, pMemoryBarriers = &barrier };
        _api.vkCmdPipelineBarrier2(commands, &dependency);
    }

    public void GPUDispose()
    {
        void* data = null;
        try
        {
            if (!_complete)
                return;
            Check(_api.vkMapMemory(_device, _memory, 0, _total * 3, 0, &data));
            ulong offset = 0;
            var parts = new List<string>();
            bool identical = true, reordered = false, live = false;
            foreach (var output in _outputs)
            {
                int root = output.Root, words = (int)(output.Size / 4);
                var stock = new ReadOnlySpan<uint>((byte*)data + _total + offset, words);
                var native = new ReadOnlySpan<uint>((byte*)data + _total * 2 + offset, words);
                var before = new ReadOnlySpan<uint>((byte*)data + offset, words);
                int different = 0, changed = 0;
                float worst = 0;
                for (int i = 0; i < stock.Length; i++)
                {
                    if (stock[i] != before[i])
                        changed++;
                    if (stock[i] == native[i])
                        continue;
                    different++;
                    float a = BitConverter.UInt32BitsToSingle(stock[i]), b = BitConverter.UInt32BitsToSingle(native[i]);
                    if (float.IsFinite(a) && float.IsFinite(b))
                        worst = Math.Max(worst, Math.Abs(a - b) / Math.Max(1e-6f, Math.Max(Math.Abs(a), Math.Abs(b))));
                    else
                        worst = float.PositiveInfinity;
                }
                live |= changed != 0;
                string what = output.Image.Handle != 0 ? $"image mip {output.Mip} layer {output.Layer}+{output.Layers} {output.Extent.width}x{output.Extent.height}" : "buffer";
                string verdict = "";
                int stride = output.Stride % 4 == 0 && output.Stride > 0 ? (int)output.Stride / 4 : 1;
                if (different != 0 && output.Image.Handle == 0)
                {
                    var (missing, rounded, sample) = MissingRecords(stock, native, stride);
                    reordered |= missing == 0;
                    verdict = missing == 0
                        ? $", same {stride * 4}-byte records in another order" + (rounded > 0 ? $" ({rounded} within {MaxUlps} ULP)" : "")
                        : $", {missing} of {words / stride} Render12 records absent from Vulkan ({sample})";
                    different = missing == 0 ? 0 : different;
                }
                else if (different != 0)
                {
                    int far = 0;
                    var firstFar = new List<string>();
                    int wordsPerTexel = Math.Max(1, (int)output.TexelBytes / 4);
                    // A UAV declared with fewer components than its format has undefined values in the others.
                    var halves = new int[wordsPerTexel * 2];
                    for (int i = 0; i < stock.Length; i++)
                    {
                        if (NearWord(stock[i], native[i]) || NearHalves(stock[i], native[i]))
                            continue;
                        if (++far <= 4)
                            firstFar.Add($"word {i}: Render12 {stock[i]:X8} / Vulkan {native[i]:X8}");
                        uint bits = stock[i] ^ native[i];
                        if ((bits & 0xffff) != 0)
                            halves[i % wordsPerTexel * 2]++;
                        if (bits >> 16 != 0)
                            halves[i % wordsPerTexel * 2 + 1]++;
                    }
                    verdict = $", {different - far} within {MaxUlps} ULP per channel" + (far > 0 ? $" (far per 16 bits of a texel {string.Join('/', halves)}: {string.Join(", ", firstFar)})" : "");
                    reordered |= far == 0;
                    different = far;
                }
                identical &= different == 0;
                parts.Add($"root {root} {what}: {different}/{stock.Length} words differ (worst relative {worst:G3}), stock changed {changed}{verdict}");
                offset += output.Slot;
            }
            if (!Label.StartsWith("CONTROL "))
                ComputeCompareRetry.Finished(Name(Label), live);
            Plugin.Log($"Compute parity {Label}: {(!identical ? "DIFFERENT" : reordered ? "matched (reordered)" : "identical")}; {string.Join("; ", parts)}.");
        }
        catch (Exception e)
        {
            Plugin.Log($"Compute parity {Label} readback failed: {e}");
        }
        finally
        {
            if (data != null)
                _api.vkUnmapMemory(_device, _memory);
            _api.vkDestroyBuffer(_device, _buffer, null);
            _api.vkFreeMemory(_device, _memory, null);
        }
    }

    private const int MaxUlps = 4;

    // For images only: -0 equals +0, but in a buffer that bit can be a flag.
    private static bool NearHalves(uint a, uint b) =>
        Math.Abs(Half(a >> 16) - Half(b >> 16)) <= MaxUlps && Math.Abs(Half(a & 0xffff) - Half(b & 0xffff)) <= MaxUlps;

    private static int Half(uint bits) => (bits & 0x8000) != 0 ? -(int)(bits & 0x7fff) : (int)bits;

    // Render12 records that have no equal Vulkan record, and how many of the rest match a spare one within MaxUlps.
    internal static (int Missing, int Rounded, string Sample) MissingRecords(ReadOnlySpan<uint> stock, ReadOnlySpan<uint> native, int stride)
    {
        if (stock.Length % stride != 0)
            stride = 1;
        var counts = new Dictionary<string, List<int>>();
        for (int i = 0; i < native.Length; i += stride)
        {
            string key = Convert.ToHexString(System.Runtime.InteropServices.MemoryMarshal.AsBytes(native.Slice(i, stride)));
            if (!counts.TryGetValue(key, out var at))
                counts[key] = at = new List<int>();
            at.Add(i);
        }
        var unmatched = new List<int>();
        for (int i = 0; i < stock.Length; i += stride)
        {
            if (counts.TryGetValue(Convert.ToHexString(System.Runtime.InteropServices.MemoryMarshal.AsBytes(stock.Slice(i, stride))), out var at) &&
                at.Count > 0)
                at.RemoveAt(at.Count - 1);
            else
                unmatched.Add(i);
        }
        var spare = counts.Values.Where(at => at.Count is > 0 and < 64).SelectMany(at => at).ToList();
        int rounded = 0;
        var samples = new List<int>();
        foreach (int i in unmatched)
        {
            int match = -1;
            for (int k = 0; k < spare.Count && match < 0; k++)
                if (Near(stock.Slice(i, stride), native.Slice(spare[k], stride)))
                    match = k;
            if (match < 0)
            {
                if (samples.Count < 3)
                    samples.Add(i);
                continue;
            }
            spare.RemoveAt(match);
            rounded++;
        }
        var sample = new List<string>();
        foreach (int i in samples)
        {
            // The leftover Vulkan record that shares the most words, not the one at the same index.
            int best = -1, bestEqual = -1;
            foreach (int k in spare)
            {
                int equal = 0;
                for (int w = 0; w < stride; w++)
                    equal += NearWord(stock[i + w], native[k + w]) ? 1 : 0;
                if (equal > bestEqual)
                    (best, bestEqual) = (k, equal);
            }
            sample.Add($"record {i / stride}: Render12 {Hex(stock.Slice(i, stride))} / nearest Vulkan {(best < 0 ? "none" : Hex(native.Slice(best, stride)))}");
        }
        return (unmatched.Count - rounded, rounded, string.Join(", ", sample));

        static string Hex(ReadOnlySpan<uint> words) => string.Join(' ', words.ToArray().Select(w => w.ToString("X8")));
    }

    // Words also pack halves and bytes, so a rounding step can be one unit of either part.
    private static bool Near(ReadOnlySpan<uint> a, ReadOnlySpan<uint> b)
    {
        for (int i = 0; i < a.Length; i++)
            if (!NearWord(a[i], b[i]))
                return false;
        return true;
    }

    private static bool NearWord(uint a, uint b) =>
        Math.Abs((long)(int)a - (int)b) <= MaxUlps ||
        (Math.Abs((int)(a >> 16) - (int)(b >> 16)) <= MaxUlps && Math.Abs((int)(a & 0xffff) - (int)(b & 0xffff)) <= MaxUlps) ||
        // R11G11B10 floats: unsigned, so each field's bit pattern counts ULPs.
        (Math.Abs((int)(a & 0x7ff) - (int)(b & 0x7ff)) <= MaxUlps && Math.Abs((int)((a >> 11) & 0x7ff) - (int)((b >> 11) & 0x7ff)) <= MaxUlps &&
            Math.Abs((int)(a >> 22) - (int)(b >> 22)) <= MaxUlps) ||
        Enumerable.Range(0, 4).All(k => Math.Abs((int)((a >> (8 * k)) & 0xff) - (int)((b >> (8 * k)) & 0xff)) <= 1);

    // shortcut: uncompressed formats that compute shaders write; others are left out of the comparison.
    internal static uint TexelBytes(VkFormat format) => format switch
    {
        VkFormat.R8Unorm or VkFormat.R8Uint or VkFormat.R8Snorm => 1,
        VkFormat.R8G8Unorm or VkFormat.R16Sfloat or VkFormat.R16Unorm or VkFormat.R16Uint => 2,
        VkFormat.R8G8B8A8Unorm or VkFormat.R8G8B8A8Srgb or VkFormat.B8G8R8A8Unorm or VkFormat.R8G8B8A8Uint or
            VkFormat.A2B10G10R10UnormPack32 or VkFormat.B10G11R11UfloatPack32 or VkFormat.R16G16Sfloat or
            VkFormat.R16G16Unorm or VkFormat.R32Sfloat or VkFormat.R32Uint or VkFormat.R32Sint => 4,
        VkFormat.R16G16B16A16Sfloat or VkFormat.R16G16B16A16Unorm or VkFormat.R32G32Sfloat or VkFormat.R32G32Uint => 8,
        VkFormat.R32G32B32A32Sfloat or VkFormat.R32G32B32A32Uint => 16,
        _ => 0,
    };

    private static void Check(VkResult result)
    {
        if (result != VkResult.Success)
            throw new InvalidOperationException($"Vulkan compute parity operation failed: {result}.");
    }
}
