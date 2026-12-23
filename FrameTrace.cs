using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using HarmonyLib;
using Keen.VRage.Render12.Core;
using Keen.VRage.Render12.Core.CommandLists;
using Keen.VRage.Render12.Core.Systems;
using Keen.VRage.Render12.Resources.BindableTextures;
using Vortice.Direct3D12;
using Vortice.Vulkan;

namespace SE2VK;

/// <summary>
/// For the frames of SE2VK_PRESENT_CAPTURE: the brightness of the scene's main targets, in drawing order, and how many
/// draws and dispatches Render12 asked for, Vulkan recorded and the stand-in list skipped.
/// </summary>
internal static unsafe class FrameTrace
{
    private static readonly List<(string Name, VkOwnedBuffer Pixels, VkFormat Format)> Targets = [];
    private static int _asked, _skipped;

    internal static void Apply(Harmony harmony)
    {
        harmony.Patch(typeof(VkDeviceApi).GetConstructors().Single(),
            postfix: new HarmonyMethod(typeof(VulkanDrawCounter), nameof(VulkanDrawCounter.Attach)));
        foreach (var method in typeof(ComputeCommandList).GetMethods().Concat(typeof(DirectCommandList).GetMethods())
            .Where(method => method.DeclaringType == method.ReflectedType && (method.Name is "DrawInstanced" or
                "DrawIndexedInstanced" or "ExecuteIndirect" or "Dispatch" or "DispatchRays")))
            harmony.Patch(method, prefix: Hook(nameof(CountAsked)));
        harmony.Patch(AccessTools.Method(typeof(VkStandalone), "CountSkipped"), prefix: Hook(nameof(CountSkipped)));
        harmony.Patch(AccessTools.Method(typeof(SceneDrawSystem), "PatchHoles"), prefix: Hook(nameof(BeforePostPasses)));
        harmony.Patch(AccessTools.Method(typeof(SceneDrawSystem), "ApplyToneMapping"),
            prefix: Hook(nameof(BeforeToneMapping)), postfix: Hook(nameof(AfterToneMapping)));
        harmony.Patch(AccessTools.Method(typeof(SceneDrawSystem), "DrawUI"),
            prefix: Hook(nameof(BeforeUi)), postfix: Hook(nameof(AfterUi)));
    }

    private static HarmonyMethod Hook(string name) => new(typeof(FrameTrace), name);

    private static void CountAsked() => Interlocked.Increment(ref _asked);

    private static void CountSkipped() => Interlocked.Increment(ref _skipped);

    /// <summary>Starts the next frame's counts and returns this frame's.</summary>
    internal static string TakeCounts() =>
        $"draws and dispatches: {Interlocked.Exchange(ref _asked, 0)} asked by Render12, " +
        $"{Interlocked.Exchange(ref VulkanDrawCounter.Recorded, 0)} recorded in Vulkan, {Interlocked.Exchange(ref _skipped, 0)} skipped";

    private static void BeforePostPasses(DirectCommandList commandList, ResizableRWRenderTargetTexture lBuffer)
    {
        if (!PresentCapture.Wanted)
            return;
        for (int i = 0; i < 3; i++)
            Copy(commandList, $"GBuffer{i}", CoreSystems.ScreenBuffers.GBuffer[i]);
        Copy(commandList, "lit scene", lBuffer);
    }

    private static void BeforeToneMapping(DirectCommandList commandList, ResizableRWRenderTargetTexture toneMappingInput) =>
        Copy(commandList, "tone mapping input", toneMappingInput);

    private static void AfterToneMapping(DirectCommandList commandList, ResizableRWRenderTargetTexture toneMappingOutput) =>
        Copy(commandList, "tone mapping output", toneMappingOutput);

    private static void BeforeUi(DirectCommandList commandList, ResizableRWRenderTargetTexture finalLDRBuffer) =>
        Copy(commandList, "final before UI", finalLDRBuffer);

    private static void AfterUi(DirectCommandList commandList, ResizableRWRenderTargetTexture finalLDRBuffer) =>
        Copy(commandList, "final after UI", finalLDRBuffer);

    private static void Copy(DirectCommandList list, string name, ResizableRWRenderTargetTexture texture)
    {
        if (!PresentCapture.Wanted)
            return;
        var core = VkGameDevice.Current;
        list.ExplicitStateTransition(texture.AutoResourceState, ResourceStates.CopySource, discardResource: false);
        list.ResolveResourceStates();
        var image = core.Interop.GetImage(texture.D3DResource, ResourceStates.CopySource, out var layout, out VkFormat format);
        var size = texture.Resolution;
        // Every traced format has 4 bytes per pixel.
        var pixels = core.CreateBuffer(name, (ulong)size.X * (ulong)size.Y * 4, VkBufferUsageFlags.TransferDst, VkMemoryUse.Readback);
        Targets.Add((name, pixels, format));
        var range = new VkImageSubresourceRange(VkImageAspectFlags.Color, 0, 1, 0, 1);
        var game = new VkState(VkPipelineStageFlags2.AllCommands, VkAccessFlags2.MemoryRead | VkAccessFlags2.MemoryWrite, layout);
        var read = new VkState(VkPipelineStageFlags2.AllTransfer, VkAccessFlags2.TransferRead, VkImageLayout.TransferSrcOptimal);
        var region = new VkBufferImageCopy
        {
            imageSubresource = new VkImageSubresourceLayers(VkImageAspectFlags.Color, 0, 0, 1),
            imageExtent = new VkExtent3D(size.X, size.Y, 1),
        };
        using var recording = core.Record(list._d3dCommandList);
        var barriers = new VkBarrierBatch(core.Api);
        barriers.Image(image, game, read, range).Flush(recording.Commands);
        core.Api.vkCmdCopyImageToBuffer(recording.Commands, image, VkImageLayout.TransferSrcOptimal, pixels.Buffer, 1, &region);
        barriers.Image(image, read, game, range)
            .Memory(new VkState(VkPipelineStageFlags2.AllTransfer, VkAccessFlags2.TransferWrite, VkImageLayout.Undefined),
                new VkState(VkPipelineStageFlags2.Host, VkAccessFlags2.HostRead, VkImageLayout.Undefined))
            .Flush(recording.Commands);
    }

    /// <summary>Logs and frees the copies. Call it once the GPU has finished their frame.</summary>
    internal static void Report(ulong frame)
    {
        if (Targets.Count == 0)
            Plugin.Log($"Frame {frame}: Render12 did not draw the scene.");
        foreach (var (name, pixels, format) in Targets)
        {
            Plugin.Log($"Frame {frame}, {name} ({format}): {Brightness(new ReadOnlySpan<uint>(pixels.Mapped, (int)(pixels.Size / 4)), format)}");
            pixels.GPUDispose();
        }
        Targets.Clear();
    }

    internal static string Brightness(ReadOnlySpan<uint> pixels, VkFormat format)
    {
        double sum = 0;
        float brightest = 0;
        int lit = 0, broken = 0;
        foreach (uint pixel in pixels)
        {
            var (r, g, b) = format switch
            {
                VkFormat.R8G8B8A8Unorm or VkFormat.R8G8B8A8Srgb =>
                    ((pixel & 255) / 255f, (pixel >> 8 & 255) / 255f, (pixel >> 16 & 255) / 255f),
                VkFormat.R16G16Unorm => ((pixel & 65535) / 65535f, (pixel >> 16) / 65535f, 0f),
                // The small floats are halves without a sign and with fewer mantissa bits.
                VkFormat.B10G11R11UfloatPack32 => (SmallFloat((pixel & 2047) << 4), SmallFloat((pixel >> 11 & 2047) << 4),
                    SmallFloat((pixel >> 22) << 5)),
                _ => throw new NotSupportedException($"No brightness for {format}."),
            };
            float max = MathF.Max(r, MathF.Max(g, b));
            if (!float.IsFinite(max))
            {
                broken++;
                continue;
            }
            sum += (r + g + b) / 3;
            brightest = MathF.Max(brightest, max);
            if (max > 0)
                lit++;
        }
        return $"average {sum / pixels.Length:0.#####}, brightest {brightest:0.####}, " +
            $"{100.0 * lit / pixels.Length:0.##}% not black, {broken} NaN or infinite";
    }

    private static float SmallFloat(uint half) => (float)BitConverter.UInt16BitsToHalf((ushort)half);
}
