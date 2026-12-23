using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;
using Keen.VRage.Render12.Core;
using Keen.VRage.Render12.Resources.Utilities;
using Vortice.Vulkan;

namespace SE2VK;

/// <summary>
/// One draw replayed both ways on the same attachments: the targets are saved, Render12 draws, its result is read
/// back, the targets are restored, the native draw runs and is read back. Compared when the GPU is done.
/// </summary>
internal sealed unsafe class GeometryParity : INonpooledGPUResource
{
    internal readonly record struct Target(string Name, VkImage Image, VkImageLayout Layout, VkFormat Format,
        VkImageAspectFlags Aspect, uint Width, uint Height, uint Layer = 0, uint UavBytes = 0, VkDescriptorBufferInfo Buffer = default);

    // A UAV compares bit for bit in elements of UavBytes.
    internal static Target Uav(VulkanComputeComparison.Output output) => output.Image.Handle != 0
        ? new($"root{output.Root}", output.Image, VkImageLayout.General, default, VkImageAspectFlags.Color,
            output.Extent.width, output.Extent.height, output.Layer, output.TexelBytes)
        : new($"root{output.Root}", default, default, default, default,
            (uint)(output.Buffer.range / output.Stride), 1, 0, output.Stride, output.Buffer);

    private readonly VkDeviceApi _api;
    private readonly string _label;
    private readonly Target[] _targets;
    private readonly ulong[] _offsets;
    private readonly ulong _snapshot;
    private readonly VkOwnedBuffer _buffer;
    private readonly Action<bool> _done;
    private static int _empty;

    internal GeometryParity(VkGameDevice core, string label, IEnumerable<Target> targets, Action<bool> done)
    {
        _done = done;
        _api = core.Api;
        _label = label;
        // Depth-stencil images copy each aspect separately.
        _targets = targets.SelectMany(t => t.Aspect == (VkImageAspectFlags.Depth | VkImageAspectFlags.Stencil)
            ? new[] { t with { Aspect = VkImageAspectFlags.Depth, Name = t.Name + ".depth" }, t with { Aspect = VkImageAspectFlags.Stencil, Name = t.Name + ".stencil" } }
            : new[] { t }).ToArray();
        _offsets = new ulong[_targets.Length];
        ulong at = 0;
        for (int i = 0; i < _targets.Length; i++)
        {
            _offsets[i] = at;
            at += ((ulong)_targets[i].Width * _targets[i].Height * (ulong)TexelBytes(_targets[i]) + 15) & ~15ul;
        }
        _snapshot = at;
        _buffer = core.CreateBuffer("Geometry parity " + label, at * 3,
            VkBufferUsageFlags.TransferSrc | VkBufferUsageFlags.TransferDst, VkMemoryUse.Readback);
    }

    /// <summary>Saves the targets before Render12's draw.</summary>
    internal void Save(VkCommandBuffer commands) => Copy(commands, 0, toBuffer: true);

    /// <summary>Reads Render12's result, then puts the saved targets back for the native draw.</summary>
    internal void CaptureStockAndRestore(VkCommandBuffer commands)
    {
        Copy(commands, 1, toBuffer: true);
        Copy(commands, 0, toBuffer: false);
    }

    internal void CaptureNative(VkCommandBuffer commands)
    {
        Copy(commands, 2, toBuffer: true);
        CoreSystems.GPUResourcePool.DelayedDisposeNonpooled(this);
    }

    private void Copy(VkCommandBuffer commands, int slot, bool toBuffer)
    {
        Transition(commands, toBuffer ? VkImageLayout.TransferSrcOptimal : VkImageLayout.TransferDstOptimal, forward: true);
        for (int i = 0; i < _targets.Length; i++)
        {
            var t = _targets[i];
            if (t.Buffer.buffer.Handle != 0)
            {
                ulong at = _snapshot * (ulong)slot + _offsets[i], size = (ulong)t.Width * t.UavBytes;
                var copy = new VkBufferCopy { srcOffset = toBuffer ? t.Buffer.offset : at, dstOffset = toBuffer ? at : t.Buffer.offset, size = size };
                _api.vkCmdCopyBuffer(commands, toBuffer ? t.Buffer.buffer : _buffer.Buffer, toBuffer ? _buffer.Buffer : t.Buffer.buffer, 1, &copy);
                continue;
            }
            var region = new VkBufferImageCopy
            {
                bufferOffset = _snapshot * (ulong)slot + _offsets[i],
                imageSubresource = new VkImageSubresourceLayers(t.Aspect, 0, t.Layer, 1),
                imageExtent = new VkExtent3D(t.Width, t.Height, 1),
            };
            if (toBuffer)
                _api.vkCmdCopyImageToBuffer(commands, t.Image, VkImageLayout.TransferSrcOptimal, _buffer.Buffer, 1, &region);
            else
                _api.vkCmdCopyBufferToImage(commands, _buffer.Buffer, t.Image, VkImageLayout.TransferDstOptimal, 1, &region);
        }
        Transition(commands, toBuffer ? VkImageLayout.TransferSrcOptimal : VkImageLayout.TransferDstOptimal, forward: false);
    }

    private void Transition(VkCommandBuffer commands, VkImageLayout transfer, bool forward)
    {
        var barriers = stackalloc VkImageMemoryBarrier2[_targets.Length];
        int count = 0;
        foreach (var t in _targets.Where(t => t.Image.Handle != 0).DistinctBy(t => t.Image.Handle))
        {
            var aspect = _targets.Where(x => x.Image.Handle == t.Image.Handle).Aggregate((VkImageAspectFlags)0, (a, x) => a | x.Aspect);
            barriers[count++] = new VkImageMemoryBarrier2
            {
                srcStageMask = VkPipelineStageFlags2.AllCommands, dstStageMask = VkPipelineStageFlags2.AllCommands,
                srcAccessMask = VkAccessFlags2.MemoryRead | VkAccessFlags2.MemoryWrite,
                dstAccessMask = VkAccessFlags2.MemoryRead | VkAccessFlags2.MemoryWrite,
                oldLayout = forward ? t.Layout : transfer, newLayout = forward ? transfer : t.Layout,
                srcQueueFamilyIndex = Vulkan.VK_QUEUE_FAMILY_IGNORED, dstQueueFamilyIndex = Vulkan.VK_QUEUE_FAMILY_IGNORED,
                image = t.Image, subresourceRange = new VkImageSubresourceRange(aspect, 0, 1, t.Layer, 1),
            };
        }
        var buffers = new VkMemoryBarrier2
        {
            srcStageMask = VkPipelineStageFlags2.AllCommands, dstStageMask = VkPipelineStageFlags2.AllCommands,
            srcAccessMask = VkAccessFlags2.MemoryRead | VkAccessFlags2.MemoryWrite,
            dstAccessMask = VkAccessFlags2.MemoryRead | VkAccessFlags2.MemoryWrite,
        };
        var dependency = new VkDependencyInfo { memoryBarrierCount = 1, pMemoryBarriers = &buffers, imageMemoryBarrierCount = (uint)count, pImageMemoryBarriers = barriers };
        _api.vkCmdPipelineBarrier2(commands, &dependency);
    }

    public void GPUDispose()
    {
        bool drawn = false;
        try
        {
            var report = new StringBuilder($"Geometry parity {_label}:");
            bool match = true, close = true;
            int most = 0;
            byte* data = _buffer.Mapped;
            for (int i = 0; i < _targets.Length; i++)
            {
                var t = _targets[i];
                int bytes = TexelBytes(t), texels = (int)(t.Width * t.Height);
                byte* before = data + _offsets[i], stock = before + _snapshot, native = stock + _snapshot;
                int written = 0, differing = 0, uncovered = 0, far = 0;
                double worst = 0, both = 0;
                var outliers = new StringBuilder();
                for (int p = 0; p < texels; p++)
                {
                    int o = p * bytes;
                    if (!Same(before + o, stock + o, bytes))
                        written++;
                    if (Same(stock + o, native + o, bytes))
                        continue;
                    differing++;
                    double delta = t.UavBytes != 0 ? 1 : Delta(t.Format, t.Aspect, stock + o, native + o);
                    worst = Math.Max(worst, delta);
                    if (Same(before + o, stock + o, bytes) || Same(before + o, native + o, bytes))
                        uncovered++;
                    else
                        both = Math.Max(both, delta);
                    if (delta > Tolerance(t) && ++far <= 4)
                        outliers.Append($" ({p % t.Width},{p / t.Width}) {Convert.ToHexString(new ReadOnlySpan<byte>(stock + o, bytes))}/{Convert.ToHexString(new ReadOnlySpan<byte>(native + o, bytes))}");
                }
                match &= differing == 0;
                close &= worst <= Tolerance(t);
                most = Math.Max(most, written);
                report.Append($" {t.Name} {t.Format}/{t.Aspect} {t.Width}x{t.Height}: stock wrote {written}, {differing} differ (max {worst:G4}, {far} over {Tolerance(t):G2}" +
                    $"{(uncovered == 0 ? "" : $", {uncovered} written by one draw only, max {both:G4} elsewhere")}{(far == 0 ? "" : ", stock/native at" + outliers)});");
            }
            // Culled bins write nothing and prove nothing; a later draw of this PSO compares instead.
            if (most == 0)
            {
                // Diagnostic: shows whether the gate cycles on culled bins or stalls.
                int empty = Interlocked.Increment(ref _empty);
                if (empty <= 100 || empty % 500 == 0)
                    Plugin.Log($"Geometry parity {_label}: nothing written ({empty} empty so far).");
                return;
            }
            report.Append(match ? " MATCH." : close ? " MATCH within tolerance." : " DIFFERENT.");
            Plugin.Log(report.ToString());
            // A handful of texels is weak proof; keep looking for a draw that covers more.
            drawn = most >= 1000 || !close;
        }
        catch (Exception error)
        {
            Plugin.Log($"Geometry parity {_label} could not compare: {error.Message}");
            drawn = true;
        }
        finally
        {
            _done(drawn);
            _buffer.GPUDispose();
        }
    }

    private static bool Same(byte* a, byte* b, int bytes) => new ReadOnlySpan<byte>(a, bytes).SequenceEqual(new ReadOnlySpan<byte>(b, bytes));

    // Depth and normals may differ by rounding, stencil and ids not at all, colors by one 8-bit step.
    private static double Tolerance(Target t) => t.UavBytes != 0 ? 0 : t.Aspect == VkImageAspectFlags.Depth ? 1e-6 :
        t.Aspect == VkImageAspectFlags.Stencil || t.Format is VkFormat.R16Uint or VkFormat.R32Uint ? 0 : t.Format == VkFormat.R16G16Unorm ? 1e-3 :
        t.Format == VkFormat.B10G11R11UfloatPack32 ? 1 / 32.0 : 1 / 255.0; // one step of its 5-bit blue mantissa

    // Floats above 1 count relative to their value, because one step of a half at 8192 is already 8.
    private static double Far(double a, double b) => Math.Abs(a - b) / Math.Max(1, Math.Abs(a));

    // Largest channel difference in the format's own units (0..1 for UNorm).
    private static double Delta(VkFormat format, VkImageAspectFlags aspect, byte* a, byte* b)
    {
        if (aspect == VkImageAspectFlags.Stencil)
            return Math.Abs(*a - *b);
        if (aspect == VkImageAspectFlags.Depth)
            return Math.Abs(*(float*)a - *(float*)b);
        double worst = 0;
        switch (format)
        {
            case VkFormat.R16G16B16A16Sfloat:
                for (int c = 0; c < 4; c++)
                    worst = Math.Max(worst, Far((double)((Half*)a)[c], (double)((Half*)b)[c]));
                break;
            case VkFormat.R16G16Unorm:
                for (int c = 0; c < 2; c++)
                    worst = Math.Max(worst, Math.Abs(((ushort*)a)[c] - ((ushort*)b)[c]) / 65535.0);
                break;
            case VkFormat.R16Sfloat:
                return Far((double)*(Half*)a, (double)*(Half*)b);
            case VkFormat.R16G16Sfloat:
                return Math.Max(Far((double)((Half*)a)[0], (double)((Half*)b)[0]), Far((double)((Half*)a)[1], (double)((Half*)b)[1]));
            case VkFormat.R32G32Sfloat:
                return Math.Max(Far(((float*)a)[0], ((float*)b)[0]), Far(((float*)a)[1], ((float*)b)[1]));
            case VkFormat.A2B10G10R10UnormPack32 or VkFormat.B10G11R11UfloatPack32:
                Span<float> x = stackalloc float[4], y = stackalloc float[4];
                int channels = VkFormats.Unpack(format, *(uint*)a, x);
                VkFormats.Unpack(format, *(uint*)b, y);
                for (int c = 0; c < channels; c++)
                    worst = Math.Max(worst, Far(x[c], y[c]));
                return worst;
            default:
                for (int c = 0; c < TexelBytes(format); c++)
                    worst = Math.Max(worst, Math.Abs(a[c] - b[c]) / 255.0);
                break;
        }
        return worst;
    }

    private static int TexelBytes(Target t) => t.UavBytes != 0 ? (int)t.UavBytes : t.Aspect switch
    {
        VkImageAspectFlags.Stencil => 1,
        VkImageAspectFlags.Depth => t.Format is VkFormat.D16Unorm ? 2 : 4,
        _ => TexelBytes(t.Format),
    };

    internal static int TexelBytes(VkFormat format) => format switch
    {
        VkFormat.R8Unorm => 1,
        VkFormat.R16Uint or VkFormat.R16Sfloat => 2,
        VkFormat.R16G16B16A16Sfloat or VkFormat.R32G32Sfloat => 8,
        VkFormat.R32G32B32A32Sfloat => 16,
        VkFormat.R8G8B8A8Unorm or VkFormat.R8G8B8A8Srgb or VkFormat.B8G8R8A8Unorm or VkFormat.B8G8R8A8Srgb or
            VkFormat.R16G16Unorm or VkFormat.R16G16Sfloat or VkFormat.R32Sfloat or VkFormat.R32Uint or
            VkFormat.A2B10G10R10UnormPack32 or VkFormat.B10G11R11UfloatPack32 => 4,
        _ => 0,
    };
}
