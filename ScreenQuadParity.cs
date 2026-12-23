using System;
using System.IO;
using Keen.VRage.Render12.Core;
using Keen.VRage.Render12.Resources.Utilities;
using Vortice.Vulkan;

namespace SE2VK;

// Test-only readback: Render12 draws first, the background is restored, Vulkan draws the same inputs, and the two
// outputs are compared per texel after the GPU retires them. Float formats are decoded, so packed bits do not hide errors.
internal sealed unsafe class ScreenQuadParity : INonpooledGPUResource
{
    private readonly VkDeviceApi _api;
    private readonly VkDevice _device;
    private readonly string _label;
    private readonly VkImage _image;
    private readonly VkFormat _format;
    private readonly VkExtent3D _extent;
    private readonly VkImageLayout _layout;
    private readonly int _texel, _length;
    private readonly uint _mip, _layer;
    private readonly Action _unchanged;
    private readonly VkImageAspectFlags _aspect, _barrierAspect;
    private VkBuffer _buffer;
    private VkDeviceMemory _memory;
    private bool _complete;

    internal ScreenQuadParity(VkDeviceApi api, VkDevice device, VkInstanceApi instance, VkPhysicalDevice physical,
        string label, VkImage image, VkFormat format, uint width, uint height, VkImageLayout layout, uint mip, uint layer, bool stencilOnly, Action unchanged)
    {
        _unchanged = unchanged;
        _mip = mip;
        _layer = layer;
        _api = api;
        _device = device;
        _label = label;
        _image = image;
        _format = format;
        _extent = new VkExtent3D(width, height, 1);
        _layout = layout;
        bool stencil = format is VkFormat.D32SfloatS8Uint or VkFormat.D24UnormS8Uint;
        _aspect = stencilOnly ? VkImageAspectFlags.Stencil
            : stencil || format is VkFormat.D32Sfloat or VkFormat.D16Unorm ? VkImageAspectFlags.Depth : VkImageAspectFlags.Color;
        _barrierAspect = stencil ? VkImageAspectFlags.Depth | VkImageAspectFlags.Stencil : _aspect;
        _texel = stencilOnly ? 1 : format switch
        {
            VkFormat.R16G16B16A16Sfloat or VkFormat.R16G16B16A16Unorm or VkFormat.R32G32Sfloat => 8,
            VkFormat.R32G32B32A32Sfloat => 16,
            VkFormat.R8Unorm => 1,
            VkFormat.R16Sfloat or VkFormat.R16Unorm or VkFormat.D16Unorm => 2,
            _ => 4,
        };
        _length = checked((int)(width * height) * _texel);
        try
        {
            var info = new VkBufferCreateInfo
            {
                size = (ulong)_length * 3, usage = VkBufferUsageFlags.TransferDst | VkBufferUsageFlags.TransferSrc,
            };
            Check(api.vkCreateBuffer(device, &info, null, out _buffer));
            api.vkGetBufferMemoryRequirements(device, _buffer, out VkMemoryRequirements requirements);
            var allocation = new VkMemoryAllocateInfo
            {
                allocationSize = requirements.size,
                memoryTypeIndex = VkContext.FindMemoryType(instance, physical, requirements.memoryTypeBits,
                    VkMemoryPropertyFlags.HostVisible | VkMemoryPropertyFlags.HostCoherent | VkMemoryPropertyFlags.HostCached),
            };
            Check(api.vkAllocateMemory(device, &allocation, null, out _memory));
            Check(api.vkBindBufferMemory(device, _buffer, _memory, 0));
            CoreSystems.GPUResourcePool.DelayedDisposeNonpooled(this);
        }
        catch
        {
            GPUDispose();
            throw;
        }
    }

    internal void Background(VkCommandBuffer commands, bool restore) => Transfer(commands, 2, restore);

    internal void Capture(VkCommandBuffer commands, bool afterNative)
    {
        Transfer(commands, afterNative ? 1 : 0, toImage: false);
        _complete |= afterNative;
    }

    private void Transfer(VkCommandBuffer commands, int slot, bool toImage)
    {
        var transfer = toImage ? VkImageLayout.TransferDstOptimal : VkImageLayout.TransferSrcOptimal;
        var barrier = new VkImageMemoryBarrier2
        {
            image = _image, subresourceRange = new VkImageSubresourceRange(_barrierAspect, _mip, 1, _layer, 1),
            oldLayout = _layout, newLayout = transfer,
            srcStageMask = VkPipelineStageFlags2.AllCommands, srcAccessMask = VkAccessFlags2.MemoryRead | VkAccessFlags2.MemoryWrite,
            dstStageMask = VkPipelineStageFlags2.AllCommands, dstAccessMask = VkAccessFlags2.MemoryRead | VkAccessFlags2.MemoryWrite,
            srcQueueFamilyIndex = Vulkan.VK_QUEUE_FAMILY_IGNORED, dstQueueFamilyIndex = Vulkan.VK_QUEUE_FAMILY_IGNORED,
        };
        var memory = new VkMemoryBarrier2
        {
            srcStageMask = VkPipelineStageFlags2.AllCommands, srcAccessMask = VkAccessFlags2.MemoryRead | VkAccessFlags2.MemoryWrite,
            dstStageMask = VkPipelineStageFlags2.AllCommands | VkPipelineStageFlags2.Host,
            dstAccessMask = VkAccessFlags2.MemoryRead | VkAccessFlags2.MemoryWrite | VkAccessFlags2.HostRead,
        };
        var dependency = new VkDependencyInfo
        {
            memoryBarrierCount = 1, pMemoryBarriers = &memory, imageMemoryBarrierCount = 1, pImageMemoryBarriers = &barrier,
        };
        _api.vkCmdPipelineBarrier2(commands, &dependency);
        var region = new VkBufferImageCopy2
        {
            bufferOffset = (ulong)_length * (ulong)slot, imageExtent = _extent,
            imageSubresource = new VkImageSubresourceLayers(_aspect, _mip, _layer, 1),
        };
        if (toImage)
        {
            var copy = new VkCopyBufferToImageInfo2
            {
                srcBuffer = _buffer, dstImage = _image, dstImageLayout = transfer, regionCount = 1, pRegions = &region,
            };
            _api.vkCmdCopyBufferToImage2(commands, &copy);
        }
        else
        {
            var copy = new VkCopyImageToBufferInfo2
            {
                srcImage = _image, srcImageLayout = transfer, dstBuffer = _buffer, regionCount = 1, pRegions = &region,
            };
            _api.vkCmdCopyImageToBuffer2(commands, &copy);
        }
        barrier.oldLayout = transfer;
        barrier.newLayout = _layout;
        _api.vkCmdPipelineBarrier2(commands, &dependency);
    }

    public void GPUDispose()
    {
        void* data = null;
        try
        {
            if (!_complete)
                return;
            Check(_api.vkMapMemory(_device, _memory, 0, (ulong)_length * 3, 0, &data));
            byte* stock = (byte*)data, native = stock + _length;
            int texels = _length / _texel, different = 0, changed = 0, worst = -1;
            string worstValues = "";
            double maxAbsolute = 0, maxRelative = 0, minimum = double.MaxValue, maximum = double.MinValue;
            // Noise averages to about zero here; a wrong binding shows a bias.
            double signed = 0, absolute = 0;
            Span<float> a = stackalloc float[4], b = stackalloc float[4], before = stackalloc float[4];
            for (int t = 0; t < texels; t++)
            {
                int offset = t * _texel;
                bool differs = !new ReadOnlySpan<byte>(stock + offset, _texel).SequenceEqual(new ReadOnlySpan<byte>(native + offset, _texel));
                int channels = Decode(stock + offset, a);
                Decode(native + offset, b);
                if (differs && different++ < 4)
                {
                    Decode(stock + 2 * (long)_length + offset, before);
                    var line = new System.Text.StringBuilder($"{_label} texel ({t % _extent.width}, {t / _extent.width}):");
                    for (int c = 0; c < channels; c++)
                        line.Append($" c{c} before {before[c]:R} Render12 {a[c]:R} native {b[c]:R};");
                    Plugin.Log(line.ToString());
                }
                for (int c = 0; c < channels; c++)
                {
                    double difference = Math.Abs((double)a[c] - b[c]);
                    if (double.IsNaN(difference))
                        difference = float.IsNaN(a[c]) && float.IsNaN(b[c]) ? 0 : double.PositiveInfinity;
                    if (difference > 0 && double.IsFinite(difference))
                    {
                        signed += (double)b[c] - a[c];
                        absolute += difference;
                    }
                    if (difference > maxAbsolute)
                    {
                        worst = t;
                        worstValues = $"{a[c]:G6} vs {b[c]:G6} in channel {c}";
                    }
                    maxAbsolute = Math.Max(maxAbsolute, difference);
                    maxRelative = Math.Max(maxRelative, difference / Math.Max(Math.Abs((double)a[c]), 1e-3));
                    if (float.IsFinite(a[c]))
                    {
                        minimum = Math.Min(minimum, a[c]);
                        maximum = Math.Max(maximum, a[c]);
                    }
                }
            }
            byte* background = stock + 2 * (long)_length;
            int stockChanged = 0;
            for (int t = 0; t < texels; t++)
            {
                if (!new ReadOnlySpan<byte>(background + t * _texel, _texel).SequenceEqual(new ReadOnlySpan<byte>(native + t * _texel, _texel)))
                    changed++;
                if (!new ReadOnlySpan<byte>(background + t * _texel, _texel).SequenceEqual(new ReadOnlySpan<byte>(stock + t * _texel, _texel)))
                    stockChanged++;
            }
            Plugin.Log($"{_label} screen-quad parity{(different == 0 && changed == 0 ? " NOT TESTED, the draw changed nothing" : "")} ({_extent.width}×{_extent.height} {_format}): {different}/{texels} texels differ, " +
                $"max absolute {maxAbsolute:G4}, max relative {maxRelative:G4}, summed native-Render12 {signed:G4} of {absolute:G4}, Render12 range {minimum:G4} to {maximum:G4}, " +
                $"native draw changed {changed} texels{(_aspect == VkImageAspectFlags.Stencil ? " (stencil)" : "")}, Render12 draw changed {stockChanged}" +
                (worst >= 0 ? $", worst at ({worst % _extent.width}, {worst / _extent.width}) Render12 {worstValues} native." : "."));
            if (worst >= 0 && Environment.GetEnvironmentVariable("SE2VK_SCREEN_QUAD_CROP") is { Length: > 0 } cropDir)
                WriteCrop(cropDir, worst, stock, native);
            // =repeat takes up to 20 samples of every pass, to tell noise from bias.
            if (changed == 0 || Environment.GetEnvironmentVariable("SE2VK_SCREEN_QUAD_COMPARE") == "repeat")
                _unchanged?.Invoke();
        }
        catch (Exception e)
        {
            Plugin.Log($"{_label} screen-quad parity readback failed: {e}");
        }
        finally
        {
            if (data != null)
                _api.vkUnmapMemory(_device, _memory);
            _api.vkDestroyBuffer(_device, _buffer, null);
            _api.vkFreeMemory(_device, _memory, null);
        }
    }

    // Render12 | native | difference x8, 96×96 around the worst texel, as a PPM for a visual check.
    private void WriteCrop(string directory, int worst, byte* stock, byte* native)
    {
        const int size = 96;
        int width = (int)_extent.width, height = (int)_extent.height;
        int x0 = Math.Clamp(worst % width - size / 2, 0, Math.Max(width - size, 0));
        int y0 = Math.Clamp(worst / width - size / 2, 0, Math.Max(height - size, 0));
        int w = Math.Min(size, width), h = Math.Min(size, height);
        var pixels = new byte[w * 3 * h * 3];
        Span<float> a = stackalloc float[4], b = stackalloc float[4];
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
            {
                int offset = ((y0 + y) * width + x0 + x) * _texel;
                int channels = Math.Min(Decode(stock + offset, a), 3);
                Decode(native + offset, b);
                for (int c = 0; c < 3; c++)
                {
                    int k = c < channels ? c : 0;
                    int row = (y * w * 3 + x) * 3 + c;
                    pixels[row] = (byte)Math.Clamp(a[k] * 255, 0, 255);
                    pixels[row + w * 3] = (byte)Math.Clamp(b[k] * 255, 0, 255);
                    pixels[row + w * 6] = (byte)Math.Clamp(Math.Abs(a[k] - b[k]) * 8 * 255, 0, 255);
                }
            }
        Directory.CreateDirectory(directory);
        string path = Path.Combine(directory, $"{_label}-{x0 + w / 2}-{y0 + h / 2}.ppm");
        using var file = File.Create(path);
        file.Write(System.Text.Encoding.ASCII.GetBytes($"P6\n{w * 3} {h}\n255\n"));
        file.Write(pixels);
        Plugin.Log($"{_label} parity crop written to {path}.");
    }

    private int Decode(byte* texel, Span<float> values)
    {
        if (_aspect == VkImageAspectFlags.Stencil)
        {
            values[0] = texel[0];
            return 1;
        }
        switch (_format)
        {
            case VkFormat.B10G11R11UfloatPack32 or VkFormat.A2B10G10R10UnormPack32:
                return VkFormats.Unpack(_format, *(uint*)texel, values);
            case VkFormat.R16G16B16A16Sfloat:
                for (int i = 0; i < 4; i++) values[i] = (float)((Half*)texel)[i];
                return 4;
            case VkFormat.R16G16Sfloat:
                for (int i = 0; i < 2; i++) values[i] = (float)((Half*)texel)[i];
                return 2;
            case VkFormat.R16Sfloat:
                values[0] = (float)*(Half*)texel;
                return 1;
            case VkFormat.R32Sfloat or VkFormat.D32Sfloat or VkFormat.D32SfloatS8Uint:
                values[0] = *(float*)texel;
                return 1;
            case VkFormat.R16Unorm or VkFormat.R16G16Unorm or VkFormat.R16G16B16A16Unorm:
                int units = _texel / 2;
                for (int i = 0; i < units; i++) values[i] = ((ushort*)texel)[i] / 65535f;
                return units;
            case VkFormat.R8G8B8A8Snorm:
                for (int i = 0; i < 4; i++) values[i] = Math.Max(((sbyte*)texel)[i] / 127f, -1f);
                return 4;
            case VkFormat.R32G32Sfloat:
                values[0] = ((float*)texel)[0];
                values[1] = ((float*)texel)[1];
                return 2;
            default:
                int n = Math.Min(_texel, 4);
                for (int i = 0; i < n; i++) values[i] = texel[i] / 255f;
                return n;
        }
    }

    private static void Check(VkResult result)
    {
        if (result != VkResult.Success)
            throw new InvalidOperationException($"Vulkan screen-quad parity operation failed: {result}.");
    }
}
