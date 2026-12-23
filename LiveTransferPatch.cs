using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Threading;
using HarmonyLib;
using Keen.VRage.Render12.Core;
using Keen.VRage.Render12.Core.CommandLists;
using Keen.VRage.Render12.Core.Device;
using Keen.VRage.Render12.Resources.Views;
using Vortice.Direct3D12;
using Vortice.DXGI;
using Vortice.Mathematics;
using Vortice.Vulkan;

namespace SE2VK;

internal static unsafe class LiveTransferPatch
{
    private static VkGameDevice _core;
    [ThreadStatic] private static VkBarrierBatch _batch;
    [ThreadStatic] private static VkDeviceApi _batchApi;
    private static readonly VkState Common = VkState.From(ResourceStates.Common);
    private static readonly VkState CopyDest = VkState.From(ResourceStates.CopyDest);
    private static readonly VkState CopySource = VkState.From(ResourceStates.CopySource);
    private static readonly VkState ClearDest =
        new(VkPipelineStageFlags2.Clear, VkAccessFlags2.TransferWrite, VkImageLayout.TransferDstOptimal);
    private static readonly VkState HostVisible = Common with
    {
        Stage = Common.Stage | VkPipelineStageFlags2.Host, Access = Common.Access | VkAccessFlags2.HostRead,
    };
    private static readonly ConditionalWeakTable<ID3D12Resource, ColorTarget> ColorTargets = new();
    private static bool _disabled;
    private static ulong _copyCount;
    private static ulong _copiedBytes;
    private static ulong _clearCount;
    private static ulong _imageCopyCount;
    private static ulong _readbackCount;
    private static ulong _textureRegionCount;
    private static bool _comparedTextureRegion;
    private static ulong _bufferUploadCount;
    private static ulong _textureUploadCount;
    private static ulong _textureUploadBytes;
    private static long _textureUploadTicks;
    internal static ulong TextureUploads => Volatile.Read(ref _textureUploadCount);
    private static int _uploadsCompared;
    private static readonly HashSet<string> UnsupportedUploads = new();
    private static readonly bool NativeUploads = Environment.GetEnvironmentVariable("SE2VK_NATIVE_UPLOADS") != "0";
    private static readonly bool CompareUploads = Environment.GetEnvironmentVariable("SE2VK_NATIVE_UPLOAD_COMPARE") == "1";
    private const int UploadCompareLimit = 32;
    private static int _loggedColorTargets;
    private static readonly bool TraceColorTargets = Environment.GetEnvironmentVariable("SE2VK_TRACE_CLEARS") == "1";
    private static readonly bool NativeScaledReadback =
        Environment.GetEnvironmentVariable("SE2VK_NATIVE_FULLSCREEN_COPY") != "0";

    internal static void Apply(Harmony harmony)
    {
        if (Environment.GetEnvironmentVariable("SE2VK_NATIVE_TRANSFERS") == "0")
            return;
        var region = AccessTools.Method(typeof(CopyCommandList), nameof(CopyCommandList.CopyBufferRegion));
        var whole = AccessTools.Method(typeof(CopyCommandList), nameof(CopyCommandList.CopyResource));
        var subresource = AccessTools.Method(typeof(CopyCommandList), nameof(CopyCommandList.CopySubresource));
        var clear = AccessTools.Method(typeof(DirectCommandList), nameof(DirectCommandList.ClearRenderTargetView));
        var dispose = AccessTools.Method(typeof(DeviceWrap), nameof(DeviceWrap.Dispose));
        harmony.Patch(region, transpiler: new HarmonyMethod(typeof(LiveTransferPatch), nameof(TranspileRegion)));
        harmony.Patch(whole, transpiler: new HarmonyMethod(typeof(LiveTransferPatch), nameof(TranspileResource)));
        harmony.Patch(subresource, transpiler: new HarmonyMethod(typeof(LiveTransferPatch), nameof(TranspileSubresource)));
        if (Environment.GetEnvironmentVariable("SE2VK_NATIVE_TEXTURE_COPY") == "1")
        {
            var subresourceCopy = AccessTools.Method(typeof(CopyCommandList), nameof(CopyCommandList.CopyTextureSubresource));
            var regionCopy = AccessTools.Method(typeof(CopyCommandList), nameof(CopyCommandList.CopyTextureRegion));
            harmony.Patch(subresourceCopy, transpiler: new HarmonyMethod(typeof(LiveTransferPatch), nameof(TranspileTextureSubresource)));
            harmony.Patch(regionCopy, transpiler: new HarmonyMethod(typeof(LiveTransferPatch), nameof(TranspileTextureRegion)));
        }
        if (NativeUploads)
        {
            var bufferUpload = AccessTools.Method(typeof(CopyCommandList), nameof(CopyCommandList.CopyBufferRegionD3D));
            var textureUpload = AccessTools.Method(typeof(CopyCommandList), nameof(CopyCommandList.CopyTextureRegionD3D));
            harmony.Patch(bufferUpload, transpiler: new HarmonyMethod(typeof(LiveTransferPatch), nameof(TranspileBufferUpload)));
            harmony.Patch(textureUpload, transpiler: new HarmonyMethod(typeof(LiveTransferPatch), nameof(TranspileTextureUpload)));
        }
        harmony.Patch(clear, transpiler: new HarmonyMethod(typeof(LiveTransferPatch), nameof(TranspileClear)));
        harmony.Patch(dispose, prefix: new HarmonyMethod(typeof(LiveTransferPatch), nameof(ReleaseDevice)));
        Plugin.Log("Linux native Vulkan transfer and color clear hooks installed.");
    }

    private static IEnumerable<CodeInstruction> TranspileRegion(IEnumerable<CodeInstruction> input) =>
        ReplaceCopy(input, nameof(ID3D12GraphicsCommandList.CopyBufferRegion), nameof(CopyBuffer), OpCodes.Ldarg_3);

    private static IEnumerable<CodeInstruction> TranspileResource(IEnumerable<CodeInstruction> input) =>
        ReplaceCopy(input, nameof(ID3D12GraphicsCommandList.CopyResource), nameof(CopyResource), OpCodes.Ldarg_2);

    private static IEnumerable<CodeInstruction> TranspileSubresource(IEnumerable<CodeInstruction> input) =>
        ReplaceCopy(input, nameof(ID3D12GraphicsCommandList.CopyTextureRegion), nameof(CopyImageToBuffer), OpCodes.Ldarg_2);

    private static IEnumerable<CodeInstruction> TranspileTextureSubresource(IEnumerable<CodeInstruction> input) =>
        ReplaceCopy(input, nameof(ID3D12GraphicsCommandList.CopyTextureRegion), nameof(CopyTexture), OpCodes.Ldarg_3, loadList: true);

    private static IEnumerable<CodeInstruction> TranspileTextureRegion(IEnumerable<CodeInstruction> input) =>
        ReplaceCopy(input, nameof(ID3D12GraphicsCommandList.CopyTextureRegion), nameof(CopyTexture), OpCodes.Ldarg_S, loadList: true);

    private static IEnumerable<CodeInstruction> TranspileBufferUpload(IEnumerable<CodeInstruction> input) =>
        ReplaceListCall(input, nameof(ID3D12GraphicsCommandList.CopyBufferRegion), nameof(CopyBufferUpload));

    // The D3D variant's arguments are (d3dDestination = 1, ..., d3dSource = 6); the helper takes both resources last.
    private static IEnumerable<CodeInstruction> TranspileTextureUpload(IEnumerable<CodeInstruction> input) =>
        ReplaceListCall(input, nameof(ID3D12GraphicsCommandList.CopyTextureRegion), nameof(CopyTextureUpload),
            new CodeInstruction(OpCodes.Ldarg_1), new CodeInstruction(OpCodes.Ldarg_S, (byte)6));

    private static IEnumerable<CodeInstruction> ReplaceListCall(IEnumerable<CodeInstruction> input, string original,
        string replacement, params CodeInstruction[] extraArguments)
    {
        var instructions = input.ToList();
        var matches = instructions.Where(item => item.opcode == OpCodes.Callvirt &&
            item.operand is System.Reflection.MethodInfo method &&
            method.DeclaringType == typeof(ID3D12GraphicsCommandList) && method.Name == original).ToArray();
        if (matches.Length != 1)
            throw new InvalidOperationException($"Expected one renderer call to {original}, found {matches.Length}.");
        int index = instructions.IndexOf(matches[0]);
        // Keep the call's labels and blocks on its first replacement instruction.
        var call = new CodeInstruction(OpCodes.Call, AccessTools.Method(typeof(LiveTransferPatch), replacement));
        var first = extraArguments.Length > 0 ? extraArguments[0] : call;
        first.labels.AddRange(matches[0].labels);
        first.blocks.AddRange(matches[0].blocks);
        instructions.RemoveAt(index);
        instructions.InsertRange(index, extraArguments.Append(call));
        return instructions;
    }

    private static IEnumerable<CodeInstruction> TranspileClear(IEnumerable<CodeInstruction> input)
    {
        var method = AccessTools.Method(typeof(ID3D12GraphicsCommandList), nameof(ID3D12GraphicsCommandList.ClearRenderTargetView),
            new[] { typeof(CpuDescriptorHandle), typeof(Color4) });
        var instructions = input.ToList();
        int index = instructions.FindIndex(instruction => instruction.Calls(method));
        if (index < 0 || instructions.Count(instruction => instruction.Calls(method)) != 1)
            throw new InvalidOperationException("Expected one D3D12 color clear in the renderer.");
        var loadView = new CodeInstruction(OpCodes.Ldarg_1);
        loadView.labels.AddRange(instructions[index].labels);
        loadView.blocks.AddRange(instructions[index].blocks);
        instructions[index] = loadView;
        instructions.Insert(index + 1, new CodeInstruction(OpCodes.Call,
            AccessTools.Method(typeof(LiveTransferPatch), nameof(ClearColor))));
        return instructions;
    }

    private static IEnumerable<CodeInstruction> ReplaceCopy(IEnumerable<CodeInstruction> input, string original,
        string replacement, OpCode sourceArgument, bool loadList = false)
    {
        var instructions = input.ToList();
        var destination = AccessTools.Method(typeof(LiveTransferPatch), replacement);
        var matches = instructions.Select((instruction, index) => (instruction, index)).Where(item =>
            item.instruction.opcode == OpCodes.Callvirt &&
            item.instruction.operand is System.Reflection.MethodInfo method &&
            method.DeclaringType == typeof(ID3D12GraphicsCommandList) &&
            method.Name == original).ToArray();
        if (matches.Length != 1)
            throw new InvalidOperationException($"Expected one renderer call to {original}, found {matches.Length}.");
        int offset = matches[0].index;
        var loadDestination = new CodeInstruction(OpCodes.Ldarg_1);
        loadDestination.labels.AddRange(instructions[offset].labels);
        loadDestination.blocks.AddRange(instructions[offset].blocks);
        instructions[offset] = loadDestination;
        var loadSource = sourceArgument == OpCodes.Ldarg_S
            ? new CodeInstruction(sourceArgument, (byte)5) : new CodeInstruction(sourceArgument);
        instructions.Insert(offset + 1, loadSource);
        if (loadList)
            instructions.Insert(offset + 2, new CodeInstruction(OpCodes.Ldarg_0));
        instructions.Insert(offset + (loadList ? 3 : 2), new CodeInstruction(OpCodes.Call, destination));
        return instructions;
    }

    private static void CopyBuffer(ID3D12GraphicsCommandList list, ID3D12Resource destination, ulong destinationOffset,
        ID3D12Resource source, ulong sourceOffset, ulong byteCount, ICopyDestinationView destinationView, ICopySourceView sourceView)
    {
        if (!TryCopy(list, destination, destinationOffset, source, sourceOffset, byteCount,
            destinationView.D3DResourceDescription, sourceView.D3DResourceDescription))
            list.CopyBufferRegion(destination, destinationOffset, source, sourceOffset, byteCount);
    }

    private static void CopyResource(ID3D12GraphicsCommandList list, ID3D12Resource destination, ID3D12Resource source,
        ICopyDestinationView destinationView, ICopySourceView sourceView)
    {
        ResourceDescription src = sourceView.D3DResourceDescription;
        ResourceDescription dst = destinationView.D3DResourceDescription;
        if (dst.Width == src.Width && (src.Dimension == ResourceDimension.Buffer
            ? TryCopy(list, destination, 0, source, 0, src.Width, dst, src)
            : TryCopyColorImage(list, destination, source, dst, src)))
            return;
        list.CopyResource(destination, source);
    }

    private static bool TryCopy(ID3D12GraphicsCommandList list, ID3D12Resource destination, ulong destinationOffset,
        ID3D12Resource source, ulong sourceOffset, ulong byteCount, ResourceDescription dst, ResourceDescription src)
    {
        if (_disabled)
            return false;
        if (src.Dimension != ResourceDimension.Buffer || dst.Dimension != ResourceDimension.Buffer ||
            byteCount == 0 || sourceOffset > src.Width || byteCount > src.Width - sourceOffset ||
            destinationOffset > dst.Width || byteCount > dst.Width - destinationOffset)
            return false;

        VkBuffer srcBuffer, dstBuffer;
        VkBufferCopy2 region;
        VkRecording rec;
        try
        {
            EnsureDevice();
            srcBuffer = _core.Interop.GetBuffer(source, out ulong baseSource);
            dstBuffer = _core.Interop.GetBuffer(destination, out ulong baseDestination);
            region = new VkBufferCopy2
            {
                srcOffset = checked(baseSource + sourceOffset),
                dstOffset = checked(baseDestination + destinationOffset),
                size = byteCount,
            };
            if (srcBuffer.Handle == 0 || dstBuffer.Handle == 0 ||
                (srcBuffer == dstBuffer && Overlap(region.srcOffset, region.dstOffset, byteCount)))
                return false;
            rec = _core.Record(list);
        }
        catch (Exception e)
        {
            _disabled = NoD3D12Patch.GiveUp("Native Vulkan buffer transfer preparation failed", e);
            return false;
        }

        var copy = new VkCopyBufferInfo2
        {
            srcBuffer = srcBuffer, dstBuffer = dstBuffer, regionCount = 1, pRegions = &region,
        };
        using (rec)
        {
            var batch = Batch();
            batch.Memory(Common, CopyDest).Memory(Common, CopySource).Flush(rec.Commands);
            rec.Api.vkCmdCopyBuffer2(rec.Commands, &copy);
            batch.Memory(CopyDest, Common).Memory(CopySource, Common).Flush(rec.Commands);
        }

        _copiedBytes += byteCount;
        if (++_copyCount is 1 or 100 or 10000)
            Plugin.Log($"Live Vulkan buffer transfers: {_copyCount} commands, {_copiedBytes} bytes.");
        return true;
    }

    private static bool Overlap(ulong a, ulong b, ulong size) => (a >= b ? a - b : b - a) < size;

    private static void CopyImageToBuffer(ID3D12GraphicsCommandList list, TextureCopyLocation destination,
        uint x, uint y, uint z, TextureCopyLocation source, Box? box, ICopyDestinationView destinationView,
        ICopySourceView sourceView)
    {
        if (!_disabled && x == 0 && y == 0 && z == 0 && !box.HasValue &&
            destination.CopyType == TextureCopyType.PlacedFootPrint && source.CopyType == TextureCopyType.SubresourceIndex &&
            source.SubresourceIndex == 0 && TryReadback(list, sourceView, destinationView, destination.PlacedFootPrint))
            return;
        list.CopyTextureRegion(destination, x, y, z, source, box);
    }

    private static bool TryReadback(ID3D12GraphicsCommandList list, ICopySourceView sourceView,
        ICopyDestinationView destination, PlacedSubresourceFootPrint placement)
    {
        const uint bytesPerPixel = 4;
        var sourceResource = sourceView.D3DResource;
        bool owned = NativeFinalImagePatch.TryGet(sourceResource, out var owner);
        if (!owned && !NativeScaledReadback)
            return false;
        var source = sourceView.D3DResourceDescription;
        var footprint = placement.Footprint;
        var desc = destination.D3DResourceDescription;
        if (desc.Dimension != ResourceDimension.Buffer || source.Dimension != ResourceDimension.Texture2D ||
            source.DepthOrArraySize != 1 || source.SampleDescription.Count != 1 ||
            source.Format is not (Format.R8G8B8A8_Typeless or Format.R8G8B8A8_UNorm or Format.R8G8B8A8_UNorm_SRgb) ||
            footprint.Format is not (Format.R8G8B8A8_Typeless or Format.R8G8B8A8_UNorm or Format.R8G8B8A8_UNorm_SRgb) ||
            footprint.Width == 0 || footprint.Height == 0 ||
            footprint.Width != source.Width || footprint.Height != source.Height || footprint.Depth != 1 ||
            footprint.RowPitch % bytesPerPixel != 0 || footprint.RowPitch / bytesPerPixel < footprint.Width ||
            placement.Offset > desc.Width ||
            (ulong)footprint.RowPitch * (footprint.Height - 1) + (ulong)footprint.Width * bytesPerPixel > desc.Width - placement.Offset)
            return false;

        VkBuffer buffer;
        VkImage image;
        VkImageLayout layout;
        VkRecording rec;
        ulong offset;
        try
        {
            EnsureDevice();
            buffer = _core.Interop.GetBuffer(destination.D3DResource, out ulong baseOffset);
            offset = checked(baseOffset + placement.Offset);
            if (owned)
            {
                image = owner.Source.Image;
                layout = _core.Interop.GetLayout(sourceResource, ResourceStates.CopySource);
            }
            else
            {
                image = _core.Interop.GetImage(sourceResource, ResourceStates.CopySource, out layout, out var format);
                if (format is not (VkFormat.R8G8B8A8Unorm or VkFormat.R8G8B8A8Srgb))
                    return false;
            }
            if (image.Handle == 0 || buffer.Handle == 0 || offset % bytesPerPixel != 0 || !CanTransitionColor(layout))
                return false;
            rec = _core.Record(list);
        }
        catch (Exception e)
        {
            _disabled = NoD3D12Patch.GiveUp("Native Vulkan image readback preparation failed", e);
            return false;
        }

        var range = new VkImageSubresourceRange(VkImageAspectFlags.Color, 0, 1, 0, 1);
        var region = new VkBufferImageCopy2
        {
            bufferOffset = offset, bufferRowLength = footprint.RowPitch / bytesPerPixel,
            imageSubresource = new VkImageSubresourceLayers(VkImageAspectFlags.Color, 0, 0, 1),
            imageExtent = new VkExtent3D(footprint.Width, footprint.Height, 1),
        };
        var info = new VkCopyImageToBufferInfo2
        {
            srcImage = image, srcImageLayout = CopySource.Layout, dstBuffer = buffer, regionCount = 1, pRegions = &region,
        };
        using (rec)
        {
            var batch = Batch();
            batch.Image(image, Common with { Layout = layout }, CopySource, range).Memory(Common, CopyDest)
                .Flush(rec.Commands);
            rec.Api.vkCmdCopyImageToBuffer2(rec.Commands, &info);
            batch.Memory(CopyDest, HostVisible).Image(image, CopySource, Common with { Layout = layout }, range)
                .Flush(rec.Commands);
        }
        if (++_readbackCount is <= 8 or 100)
            Plugin.Log($"Live Vulkan final image readback {_readbackCount}: {footprint.Width}×{footprint.Height}, " +
                $"row pitch {footprint.RowPitch} bytes, source {sourceView.Name}.");
        return true;
    }

    private static void CopyTexture(ID3D12GraphicsCommandList list, TextureCopyLocation destination,
        uint x, uint y, uint z, TextureCopyLocation source, Box? box, ICopyDestinationView destinationView,
        ICopySourceView sourceView, CopyCommandList wrapper)
    {
        var src = sourceView.D3DResourceDescription;
        var dst = destinationView.D3DResourceDescription;
        if (!_disabled && wrapper is DirectCommandList && z == 0 && !box.HasValue &&
            destination.CopyType == TextureCopyType.SubresourceIndex && source.CopyType == TextureCopyType.SubresourceIndex &&
            IsRgba8Texture(src) && IsRgba8Texture(dst) &&
            sourceView.AutoResourceState is { _autoPromotionState: false } &&
            destinationView.AutoResourceState is { _autoPromotionState: false } &&
            TryCopyTextureRegion(list, destination, x, y, source, destinationView, sourceView, dst, src))
            return;
        list.CopyTextureRegion(destination, x, y, z, source, box);
    }

    private static void CopyBufferUpload(ID3D12GraphicsCommandList list, ID3D12Resource destination, ulong destinationOffset,
        ID3D12Resource source, ulong sourceOffset, ulong byteCount)
    {
        if (_disabled || !TryCopy(list, destination, destinationOffset, source, sourceOffset, byteCount,
            Vkd3dInterop.GetDescription(destination), Vkd3dInterop.GetDescription(source)))
            list.CopyBufferRegion(destination, destinationOffset, source, sourceOffset, byteCount);
        else if (++_bufferUploadCount is 1 or 100 or 10000)
            Plugin.Log($"Live Vulkan buffer uploads: {_bufferUploadCount} commands (last {byteCount} bytes).");
    }

    private static void CopyTextureUpload(ID3D12GraphicsCommandList list, TextureCopyLocation destination, uint x, uint y,
        uint z, TextureCopyLocation source, Box? box, ID3D12Resource destinationResource, ID3D12Resource sourceResource)
    {
        if (_disabled || !TryUploadTexture(list, destination, x, y, z, source, box, destinationResource, sourceResource))
            list.CopyTextureRegion(destination, x, y, z, source, box);
    }

    private static bool Unsupported(string reason, string key = null)
    {
        if (UnsupportedUploads.Count < 64 && UnsupportedUploads.Add(key ?? reason))
            Plugin.Log($"Texture upload stays on D3D12: {reason}.");
        return false;
    }

    private static bool TryUploadTexture(ID3D12GraphicsCommandList list, TextureCopyLocation destination, uint x, uint y,
        uint z, TextureCopyLocation source, Box? box, ID3D12Resource destinationResource, ID3D12Resource sourceResource)
    {
        long start = Stopwatch.GetTimestamp();
        if (z != 0 || box.HasValue || destination.CopyType != TextureCopyType.SubresourceIndex ||
            source.CopyType != TextureCopyType.PlacedFootPrint)
            return Unsupported("3D offset, source box or not a footprint copy");
        var dst = Vkd3dInterop.GetDescription(destinationResource);
        var placed = source.PlacedFootPrint;
        var footprint = placed.Footprint;
        if (dst.Dimension != ResourceDimension.Texture2D || dst.SampleDescription.Count != 1 || dst.MipLevels == 0)
            return Unsupported($"{dst.Dimension} samples {dst.SampleDescription.Count}");
        if (!TexelBlock(dst.Format, out uint blockBytes, out uint blockSize) ||
            !TexelBlock(footprint.Format, out uint footprintBytes, out uint footprintBlock) ||
            blockBytes != footprintBytes || blockSize != footprintBlock)
            return Unsupported($"format {dst.Format} from footprint {footprint.Format}");
        uint mip = destination.SubresourceIndex % dst.MipLevels, layer = destination.SubresourceIndex / dst.MipLevels;
        uint mipWidth = Math.Max(1, (uint)(dst.Width >> (int)mip)), mipHeight = Math.Max(1, dst.Height >> (int)mip);
        if (layer >= dst.DepthOrArraySize || footprint.Depth != 1 || x % blockSize != 0 || y % blockSize != 0 ||
            x >= mipWidth || y >= mipHeight || footprint.RowPitch % blockBytes != 0)
            return Unsupported($"{dst.Format} subresource {destination.SubresourceIndex}, footprint " +
                $"{footprint.Width}x{footprint.Height}x{footprint.Depth} at ({x}, {y}), pitch {footprint.RowPitch}");
        uint width = Math.Min(footprint.Width, mipWidth - x), height = Math.Min(footprint.Height, mipHeight - y);
        // Whole subresources only: they may be written from UNDEFINED, because vkd3d has not always moved a fresh image to its common layout yet.
        if (x != 0 || y != 0 || width != mipWidth || height != mipHeight)
            return Unsupported($"{dst.Format} partial upload {width}x{height} at ({x}, {y}) of {mipWidth}x{mipHeight}",
                $"partial {dst.Format}");
        uint rows = (height + blockSize - 1) / blockSize, rowBytes = (width + blockSize - 1) / blockSize * blockBytes;
        uint rowLength = footprint.RowPitch / blockBytes * blockSize;
        ulong sourceSize = Vkd3dInterop.GetDescription(sourceResource).Width;
        if (rowLength < width || footprint.RowPitch < rowBytes || placed.Offset > sourceSize ||
            (ulong)footprint.RowPitch * (rows - 1) + rowBytes > sourceSize - placed.Offset)
            return Unsupported($"{dst.Format} footprint outside the upload buffer or row pitch {footprint.RowPitch} too small");

        VkImage image;
        VkBuffer buffer;
        VkImageLayout common;
        VkRecording rec;
        VkBufferImageCopy2 region;
        UploadCompare compare = null;
        try
        {
            EnsureDevice();
            buffer = _core.Interop.GetBuffer(sourceResource, out ulong baseOffset);
            image = _core.Interop.GetImage(destinationResource, ResourceStates.CopyDest, out _, out _);
            common = _core.Interop.GetLayout(destinationResource, ResourceStates.Common);
            if (buffer.Handle == 0 || image.Handle == 0 || common == VkImageLayout.Undefined)
                return Unsupported($"{dst.Format} has no Vulkan image or buffer");
            region = new VkBufferImageCopy2
            {
                bufferOffset = checked(baseOffset + placed.Offset), bufferRowLength = rowLength,
                imageSubresource = new VkImageSubresourceLayers(VkImageAspectFlags.Color, mip, layer, 1),
                imageOffset = new VkOffset3D((int)x, (int)y, 0), imageExtent = new VkExtent3D(width, height, 1),
            };
            if (CompareUploads && _uploadsCompared < UploadCompareLimit)
            {
                _uploadsCompared++;
                compare = new UploadCompare(_core, $"Texture upload {dst.Format} {width}x{height}", image,
                    Common with { Layout = common }, mip, layer, region.imageExtent, checked((int)(rows * rowBytes)));
                list.CopyTextureRegion(destination, x, y, z, source, box); // Render12 result first
            }
            rec = _core.Record(list);
        }
        catch (Exception e)
        {
            _disabled = NoD3D12Patch.GiveUp("Native Vulkan texture upload preparation failed", e);
            return false;
        }

        var range = new VkImageSubresourceRange(VkImageAspectFlags.Color, mip, 1, layer, 1);
        var idle = Common with { Layout = common };
        var discard = Common with { Layout = VkImageLayout.Undefined };
        var info = new VkCopyBufferToImageInfo2
        {
            srcBuffer = buffer, dstImage = image, dstImageLayout = CopyDest.Layout, regionCount = 1, pRegions = &region,
        };
        using (rec)
        {
            compare?.Read(rec.Commands, afterNative: false);
            compare?.Overwrite(rec.Commands);
            var batch = Batch();
            // The source is CPU-written upload memory, which the submit makes visible, so only the image needs barriers.
            batch.Image(image, discard, CopyDest, range).Flush(rec.Commands);
            rec.Api.vkCmdCopyBufferToImage2(rec.Commands, &info);
            batch.Image(image, CopyDest, idle, range).Flush(rec.Commands);
            compare?.Read(rec.Commands, afterNative: true);
        }
        _textureUploadBytes += (ulong)footprint.RowPitch * (rows - 1) + rowBytes;
        _textureUploadTicks += Stopwatch.GetTimestamp() - start;
        if (++_textureUploadCount is <= 8 or 100 || _textureUploadCount % 10000 == 0)
            Plugin.Log($"Live Vulkan texture uploads: {_textureUploadCount}, {dst.Format} {width}x{height} mip {mip} " +
                $"layer {layer}, {_textureUploadBytes} bytes and " +
                $"{Stopwatch.GetElapsedTime(0, _textureUploadTicks).TotalMilliseconds:F0} ms of recording so far.");
        return true;
    }

    // Color formats only: BC (4x4 blocks) and uncompressed whole-byte texels.
    private static bool TexelBlock(Format format, out uint blockBytes, out uint blockSize)
    {
        blockBytes = blockSize = 0;
        if (!format.IsValid() || format.IsDepthStencil() || format.IsPlanar() || format.IsVideo() || format.IsPalettized())
            return false;
        uint bits = format.GetBitsPerPixel();
        bool compressed = format.IsCompressed();
        blockSize = compressed ? 4u : 1u;
        blockBytes = compressed ? bits * 2 : bits / 8;
        return blockBytes != 0 && (compressed || bits % 8 == 0);
    }

    private static bool IsRgba8Texture(ResourceDescription desc) =>
        desc.Dimension == ResourceDimension.Texture2D && desc.SampleDescription.Count == 1 &&
        desc.MipLevels > 0 && desc.DepthOrArraySize > 0 && desc.Width <= int.MaxValue &&
        desc.Format is Format.R8G8B8A8_Typeless or Format.R8G8B8A8_UNorm or Format.R8G8B8A8_UNorm_SRgb;

    private static bool TryCopyTextureRegion(ID3D12GraphicsCommandList list, TextureCopyLocation destination, uint x,
        uint y, TextureCopyLocation source, ICopyDestinationView destinationView, ICopySourceView sourceView,
        ResourceDescription dst, ResourceDescription src)
    {
        uint srcMip = source.SubresourceIndex % src.MipLevels;
        uint srcLayer = source.SubresourceIndex / src.MipLevels;
        uint dstMip = destination.SubresourceIndex % dst.MipLevels;
        uint dstLayer = destination.SubresourceIndex / dst.MipLevels;
        uint width = Math.Max(1, (uint)(src.Width >> (int)srcMip));
        uint height = Math.Max(1, src.Height >> (int)srcMip);
        if (srcLayer >= src.DepthOrArraySize || dstLayer >= dst.DepthOrArraySize ||
            (ulong)x + width > Math.Max(1, dst.Width >> (int)dstMip) ||
            (ulong)y + height > Math.Max(1, dst.Height >> (int)dstMip))
            return false;

        VkImage sourceImage, destinationImage;
        VkImageLayout sourceLayout, destinationLayout;
        try
        {
            EnsureDevice();
            sourceImage = _core.Interop.GetImage(sourceView.D3DResource, ResourceStates.CopySource, out sourceLayout, out var srcFormat);
            destinationImage = _core.Interop.GetImage(destinationView.D3DResource, ResourceStates.CopyDest, out destinationLayout, out var dstFormat);
            if (srcFormat is not (VkFormat.R8G8B8A8Unorm or VkFormat.R8G8B8A8Srgb) ||
                dstFormat is not (VkFormat.R8G8B8A8Unorm or VkFormat.R8G8B8A8Srgb) ||
                !CanCopyImages(sourceImage, destinationImage, sourceLayout, destinationLayout))
                return false;
        }
        catch (Exception e)
        {
            _disabled = NoD3D12Patch.GiveUp("Native Vulkan texture region preparation failed", e);
            return false;
        }

        var region = new VkImageCopy2
        {
            srcSubresource = new VkImageSubresourceLayers(VkImageAspectFlags.Color, srcMip, srcLayer, 1),
            dstSubresource = new VkImageSubresourceLayers(VkImageAspectFlags.Color, dstMip, dstLayer, 1),
            dstOffset = new VkOffset3D((int)x, (int)y, 0),
            extent = new VkExtent3D(width, height, 1),
        };
        VulkanOutputComparison compare = null;
        if (!_comparedTextureRegion && _textureRegionCount > 0 &&
            Environment.GetEnvironmentVariable("SE2VK_TEXTURE_COPY_COMPARE") == "1" &&
            dstLayer == 0 && x == 0 && y == 0 && width == dst.Width && height == dst.Height && dstMip == 0)
        {
            compare = new VulkanOutputComparison(_core.Api, _core.Device, _core.InstanceApi, _core.Physical, "Texture copy", destinationImage,
                dstMip, width, height, destinationLayout, VkPipelineStageFlags2.Copy, VkAccessFlags2.TransferWrite);
            list.CopyTextureRegion(destination, x, y, 0, source);
            _comparedTextureRegion = true;
        }
        using (var rec = _core.Record(list))
        {
            compare?.Copy(rec.Commands, afterNative: false);
            RecordImageCopy(rec, sourceImage, destinationImage, sourceLayout, destinationLayout, &region, testOverwrite: compare != null);
            compare?.Copy(rec.Commands, afterNative: true);
        }
        if (++_textureRegionCount is <= 8 or 100 or 10000)
            Plugin.Log($"Vulkan texture subresource copy {_textureRegionCount}: {sourceView.Name}[{source.SubresourceIndex}] → " +
                $"{destinationView.Name}[{destination.SubresourceIndex}], {width}×{height} at ({x}, {y}).");
        return true;
    }

    private static bool TryCopyColorImage(ID3D12GraphicsCommandList list, ID3D12Resource destination, ID3D12Resource source,
        ResourceDescription dst, ResourceDescription src)
    {
        if (_disabled || src.Height != dst.Height || src.Width > int.MaxValue ||
            !ColorTargets.TryGetValue(source, out var sourceTarget) || !sourceTarget.CanRead ||
            !ColorTargets.TryGetValue(destination, out var destinationTarget) ||
            sourceTarget.Format != destinationTarget.Format)
            return false;

        VkImage sourceImage, destinationImage;
        VkImageLayout sourceLayout, destinationLayout;
        VkRecording rec;
        try
        {
            sourceImage = _core.Interop.GetImage(source, ResourceStates.CopySource, out sourceLayout, out _);
            destinationImage = _core.Interop.GetImage(destination, ResourceStates.CopyDest, out destinationLayout, out _);
            if (!CanCopyImages(sourceImage, destinationImage, sourceLayout, destinationLayout))
                return false;
            rec = _core.Record(list);
        }
        catch (Exception e)
        {
            _disabled = NoD3D12Patch.GiveUp("Native Vulkan image copy preparation failed", e);
            return false;
        }

        var subresource = new VkImageSubresourceLayers(VkImageAspectFlags.Color, 0, 0, 1);
        var region = new VkImageCopy2
        {
            srcSubresource = subresource, dstSubresource = subresource,
            extent = new VkExtent3D((uint)src.Width, src.Height, 1),
        };
        using (rec)
            RecordImageCopy(rec, sourceImage, destinationImage, sourceLayout, destinationLayout, &region);
        if (++_imageCopyCount is 1 or 100 or 10000)
            Plugin.Log($"Live Vulkan image copies: {_imageCopyCount} commands.");
        return true;
    }

    private static bool CanCopyImages(VkImage source, VkImage destination, VkImageLayout sourceLayout,
        VkImageLayout destinationLayout) =>
        source.Handle != 0 && destination.Handle != 0 && source != destination &&
        CanTransitionColor(sourceLayout) && CanTransitionColor(destinationLayout);

    private static void RecordImageCopy(VkRecording rec, VkImage source, VkImage destination,
        VkImageLayout sourceLayout, VkImageLayout destinationLayout, VkImageCopy2* region, bool testOverwrite = false)
    {
        var srcRange = new VkImageSubresourceRange(VkImageAspectFlags.Color, region->srcSubresource.mipLevel, 1,
            region->srcSubresource.baseArrayLayer, 1);
        var dstRange = new VkImageSubresourceRange(VkImageAspectFlags.Color, region->dstSubresource.mipLevel, 1,
            region->dstSubresource.baseArrayLayer, 1);
        var batch = Batch();
        batch.Image(source, Common with { Layout = sourceLayout }, CopySource, srcRange)
            .Image(destination, Common with { Layout = destinationLayout }, CopyDest, dstRange).Flush(rec.Commands);
        if (testOverwrite)
        {
            // A stale stock result must not pass the Vulkan comparison.
            var marker = new VkClearColorValue(1f, 0f, 1f, 0f);
            rec.Api.vkCmdClearColorImage(rec.Commands, destination, CopyDest.Layout, &marker, 1, &dstRange);
            batch.Image(destination, ClearDest, CopyDest, dstRange).Flush(rec.Commands);
        }
        var info = new VkCopyImageInfo2
        {
            srcImage = source, dstImage = destination, srcImageLayout = CopySource.Layout,
            dstImageLayout = CopyDest.Layout, regionCount = 1, pRegions = region,
        };
        rec.Api.vkCmdCopyImage2(rec.Commands, &info);
        batch.Image(destination, CopyDest, Common with { Layout = destinationLayout }, dstRange)
            .Image(source, CopySource, Common with { Layout = sourceLayout }, srcRange).Flush(rec.Commands);
    }

    private static bool CanTransitionColor(VkImageLayout layout) =>
        layout is VkImageLayout.General or VkImageLayout.ColorAttachmentOptimal or VkImageLayout.ShaderReadOnlyOptimal
            or VkImageLayout.TransferSrcOptimal or VkImageLayout.TransferDstOptimal;

    private static void ClearColor(ID3D12GraphicsCommandList list, CpuDescriptorHandle descriptor, Color4 color,
        IRenderTargetView view)
    {
        if (TraceColorTargets && _loggedColorTargets++ < 20)
            Plugin.Log($"Game color clear: {view.Name}, format {view.Format}, {view.Resolution}, state {view.AutoResourceState?.CurrentState}.");
        if (_disabled || !TryClearColor(list, view, color))
            list.ClearRenderTargetView(descriptor, color);
    }

    private static bool TryClearColor(ID3D12GraphicsCommandList list, IRenderTargetView view, Color4 color)
    {
        var state = view.AutoResourceState;
        if (state == null || state.CurrentState != ResourceStates.RenderTarget ||
            !float.IsFinite(color.R) || !float.IsFinite(color.G) || !float.IsFinite(color.B) || !float.IsFinite(color.A))
            return false;
        ID3D12Resource resource = state.D3DResource;
        VkImage image;
        VkImageLayout layout;
        VkRecording rec;
        try
        {
            EnsureDevice();
            if (!ColorTargets.TryGetValue(resource, out var target))
            {
                // Let the existing clear establish initial resource usage before its image is borrowed.
                ColorTargets.Add(resource, DescribeColorTarget(resource, view.Format));
                return false;
            }
            if (target.Format == VkFormat.Undefined || target.DxgiFormat != view.Format ||
                target.Width != (ulong)view.Resolution.X || target.Height != (uint)view.Resolution.Y)
                return false;
            image = _core.Interop.GetImage(resource, ResourceStates.RenderTarget, out layout, out VkFormat format);
            if (image.Handle == 0 || format != target.Format ||
                layout is not (VkImageLayout.ColorAttachmentOptimal or VkImageLayout.General))
                return false;
            if (target.EncodeSrgb)
                color = new Color4(ToSrgb(color.R), ToSrgb(color.G), ToSrgb(color.B), color.A);
            rec = _core.Record(list);
        }
        catch (Exception e)
        {
            _disabled = NoD3D12Patch.GiveUp("Native Vulkan color clear preparation failed", e);
            return false;
        }

        var range = new VkImageSubresourceRange(VkImageAspectFlags.Color, 0, 1, 0, 1);
        var value = new VkClearColorValue(color.R, color.G, color.B, color.A);
        using (rec)
        {
            var batch = Batch();
            batch.Image(image, Common with { Layout = layout }, ClearDest, range).Flush(rec.Commands);
            rec.Api.vkCmdClearColorImage(rec.Commands, image, ClearDest.Layout, &value, 1, &range);
            batch.Image(image, ClearDest, Common with { Layout = layout }, range).Flush(rec.Commands);
        }
        if (++_clearCount is 1 or 100 or 10000)
            Plugin.Log($"Live Vulkan color clears: {_clearCount} commands. Latest target: {view.Name}.");
        return true;
    }

    private static ColorTarget DescribeColorTarget(ID3D12Resource resource, Format viewFormat)
    {
        ResourceDescription desc = Vkd3dInterop.GetDescription(resource);
        if (desc.Dimension != ResourceDimension.Texture2D || desc.MipLevels != 1 ||
            desc.DepthOrArraySize != 1 || desc.SampleDescription.Count != 1 ||
            (desc.Flags & ResourceFlags.AllowRenderTarget) == 0)
            return new ColorTarget();

        VkFormat expectedFormat = viewFormat switch
        {
            Format.R8G8B8A8_UNorm => VkFormat.R8G8B8A8Unorm,
            Format.R8G8B8A8_UNorm_SRgb => VkFormat.R8G8B8A8Srgb,
            Format.R16G16_Float => VkFormat.R16G16Sfloat,
            Format.R16G16B16A16_Float => VkFormat.R16G16B16A16Sfloat,
            Format.R32_Float => VkFormat.R32Sfloat,
            _ => VkFormat.Undefined,
        };
        if (expectedFormat == VkFormat.Undefined)
            return new ColorTarget();
        _core.Interop.GetImage(resource, ResourceStates.RenderTarget, out _, out VkFormat format);
        bool encodeSrgb = expectedFormat == VkFormat.R8G8B8A8Srgb && format == VkFormat.R8G8B8A8Unorm;
        if (format != expectedFormat && !encodeSrgb)
            return new ColorTarget();
        _core.InstanceApi.vkGetPhysicalDeviceFormatProperties(_core.Physical, format, out VkFormatProperties properties);
        return (properties.optimalTilingFeatures & VkFormatFeatureFlags.TransferDst) == 0
            ? new ColorTarget()
            : new ColorTarget
            {
                DxgiFormat = viewFormat, Format = format, Width = desc.Width, Height = desc.Height, EncodeSrgb = encodeSrgb,
                CanRead = (properties.optimalTilingFeatures & VkFormatFeatureFlags.TransferSrc) != 0,
            };
    }

    private static float ToSrgb(float channel)
    {
        float linear = Math.Clamp(channel, 0f, 1f);
        return linear <= 0.0031308f ? 12.92f * linear : 1.055f * MathF.Pow(linear, 1f / 2.4f) - 0.055f;
    }

    private static void EnsureDevice() => _core ??= VkGameDevice.Current;

    private static VkBarrierBatch Batch()
    {
        if (_batchApi != _core.Api)
            (_batch, _batchApi) = (new VkBarrierBatch(_core.Api), _core.Api);
        return _batch;
    }

    private static void ReleaseDevice()
    {
        Stop();
        _disabled = false;
        _copyCount = 0;
        _copiedBytes = 0;
        _clearCount = 0;
        _imageCopyCount = 0;
        _readbackCount = 0;
        _textureRegionCount = 0;
        _comparedTextureRegion = false;
        _bufferUploadCount = 0;
        _textureUploadCount = 0;
        _textureUploadBytes = 0;
        _textureUploadTicks = 0;
        _uploadsCompared = 0;
    }

    internal static void Stop()
    {
        _disabled = true;
        _core = null;
        ColorTargets.Clear();
    }

    private sealed class ColorTarget
    {
        internal Format DxgiFormat { get; init; }
        internal VkFormat Format { get; init; }
        internal ulong Width { get; init; }
        internal uint Height { get; init; }
        internal bool EncodeSrgb { get; init; }
        internal bool CanRead { get; init; }
    }
}
