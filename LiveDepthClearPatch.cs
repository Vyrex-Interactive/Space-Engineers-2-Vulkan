using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using HarmonyLib;
using Keen.VRage.Render12.Core;
using Keen.VRage.Render12.Core.CommandLists;
using Keen.VRage.Render12.Core.Device;
using Keen.VRage.Render12.Resources.Utilities;
using Keen.VRage.Render12.Resources.Views;
using Vortice.Direct3D12;
using Vortice.Vulkan;

namespace SE2VK;

// DirectCommandList.ClearDepthStencilView records vkCmdClearDepthStencilImage on the game's command buffer.
internal static unsafe class LiveDepthClearPatch
{
    private static Vkd3dInterop _interop;
    private static VkDeviceApi _api;
    private static VkInstanceApi _instanceApi;
    private static VkPhysicalDevice _physicalDevice;
    private static readonly ConditionalWeakTable<ID3D12Resource, DepthTarget> Targets = new();
    private static readonly HashSet<string> Compared = new();
    private static readonly bool Compare = Environment.GetEnvironmentVariable("SE2VK_DEPTH_CLEAR_COMPARE") == "1";
    private static readonly bool Trace = Environment.GetEnvironmentVariable("SE2VK_TRACE_CLEARS") == "1";
    private static bool _disabled;
    private static ulong _clearCount;
    private static int _traced;

    internal static void Apply(Harmony harmony)
    {
        var clear = AccessTools.Method(typeof(DirectCommandList), nameof(DirectCommandList.ClearDepthStencilView));
        harmony.Patch(clear, transpiler: new HarmonyMethod(typeof(LiveDepthClearPatch), nameof(Transpile)));
        harmony.Patch(AccessTools.Method(typeof(DeviceWrap), nameof(DeviceWrap.Dispose)),
            prefix: new HarmonyMethod(typeof(LiveDepthClearPatch), nameof(ReleaseDevice)));
        Plugin.Log("Linux native Vulkan depth-stencil clear hook installed.");
    }

    private static IEnumerable<CodeInstruction> Transpile(IEnumerable<CodeInstruction> input)
    {
        var instructions = input.ToList();
        var matches = instructions.Select((instruction, index) => (instruction, index)).Where(item =>
            item.instruction.operand is MethodInfo method && method.DeclaringType == typeof(ID3D12GraphicsCommandList) &&
            method.Name == nameof(ID3D12GraphicsCommandList.ClearDepthStencilView) && method.GetParameters().Length == 4).ToArray();
        if (matches.Length != 1)
            throw new InvalidOperationException($"Expected one D3D12 depth clear in the renderer, found {matches.Length}.");
        int index = matches[0].index;
        var loadView = new CodeInstruction(OpCodes.Ldarg_1);
        loadView.labels.AddRange(instructions[index].labels);
        loadView.blocks.AddRange(instructions[index].blocks);
        instructions[index] = loadView;
        instructions.Insert(index + 1, new CodeInstruction(OpCodes.Call,
            AccessTools.Method(typeof(LiveDepthClearPatch), nameof(ClearDepth))));
        return instructions;
    }

    private static void ClearDepth(ID3D12GraphicsCommandList list, CpuDescriptorHandle descriptor, ClearFlags flags,
        float depth, byte stencil, IDepthStencilView view)
    {
        if (Trace && _traced++ < 40)
            Plugin.Log($"Game depth clear: {view.Name}, format {view.Format}, {view.Resolution}, flags {flags}, " +
                $"value {depth}/{stencil}, view {view.GetType().Name}.");
        if (_disabled || !TryClear(list, descriptor, flags, depth, stencil, view))
            list.ClearDepthStencilView(descriptor, flags, depth, stencil);
    }

    private static bool TryClear(ID3D12GraphicsCommandList list, CpuDescriptorHandle descriptor, ClearFlags flags,
        float depth, byte stencil, IDepthStencilView view)
    {
        var state = view.AutoResourceState;
        if (state == null || state.CurrentState != ResourceStates.DepthWrite || !float.IsFinite(depth) ||
            (flags & (ClearFlags.Depth | ClearFlags.Stencil)) == 0)
            return false;
        ID3D12Resource resource = state.D3DResource;
        VkImage image;
        VkImageLayout layout;
        VkImageSubresourceRange range;
        VkImageAspectFlags clearAspects;
        DepthTarget target;
        try
        {
            EnsureDevice();
            if (!Targets.TryGetValue(resource, out target))
            {
                // The stock clear performs vkd3d-proton's initial layout transition for the image.
                Targets.Add(resource, Describe(resource));
                return false;
            }
            if (target.Aspects == 0 || !TryGetLayers(view, target.Layers, out uint firstLayer, out uint layerCount))
                return false;
            image = _interop.GetImage(resource, ResourceStates.DepthWrite, out layout, out VkFormat format);
            if (image.Handle == 0 || format != target.Format ||
                layout is not (VkImageLayout.DepthStencilAttachmentOptimal or VkImageLayout.DepthAttachmentOptimal or VkImageLayout.General))
                return false;
            clearAspects = ((flags & ClearFlags.Depth) != 0 ? VkImageAspectFlags.Depth : 0) |
                ((flags & ClearFlags.Stencil) != 0 ? VkImageAspectFlags.Stencil : 0);
            clearAspects &= target.Aspects;
            if (clearAspects == 0)
                return false;
            range = new VkImageSubresourceRange(target.Aspects, 0, 1, firstLayer, layerCount);
        }
        catch (Exception e)
        {
            _disabled = NoD3D12Patch.GiveUp("Native Vulkan depth clear preparation failed", e);
            return false;
        }

        var value = new VkClearDepthStencilValue(depth, stencil);
        string key = $"{view.Name} {flags} {range.baseArrayLayer}+{range.layerCount}";
        if (Compare && Compared.Count < 24 && Compared.Add(key))
            CompareWithStock(list, descriptor, flags, value, image, layout, range, clearAspects, target, view, key);
        else
        {
            var commands = _interop.Begin(list);
            Record(commands, image, layout, range, clearAspects, value);
            End(list);
        }
        if (++_clearCount is 1 or 100 or 10000)
            Plugin.Log($"Live Vulkan depth clears: {_clearCount} commands. Latest target: {view.Name}.");
        return true;
    }

    // Cube faces and face ranges expose their array slice through the SRV that shares the view object.
    internal static bool TryGetLayers(object view, uint layers, out uint first, out uint count)
    {
        if (view is ITexture2DView texture && texture.D3DSRVDescription.ViewDimension == ShaderResourceViewDimension.Texture2DArray)
        {
            first = texture.D3DSRVDescription.Texture2DArray.FirstArraySlice;
            count = texture.D3DSRVDescription.Texture2DArray.ArraySize;
            return count > 0 && first + count <= layers;
        }
        first = 0;
        count = 1;
        return layers == 1;
    }

    private static void Record(VkCommandBuffer commands, VkImage image, VkImageLayout layout, VkImageSubresourceRange range,
        VkImageAspectFlags aspects, VkClearDepthStencilValue value)
    {
        const VkPipelineStageFlags2 all = VkPipelineStageFlags2.AllCommands;
        const VkAccessFlags2 memory = VkAccessFlags2.MemoryRead | VkAccessFlags2.MemoryWrite;
        ImageBarrier(commands, image, range, layout, VkImageLayout.TransferDstOptimal, all, memory,
            VkPipelineStageFlags2.Clear, VkAccessFlags2.TransferWrite);
        var clearRange = range with { aspectMask = aspects };
        _api.vkCmdClearDepthStencilImage(commands, image, VkImageLayout.TransferDstOptimal, &value, 1, &clearRange);
        ImageBarrier(commands, image, range, VkImageLayout.TransferDstOptimal, layout,
            VkPipelineStageFlags2.Clear, VkAccessFlags2.TransferWrite, all, memory);
    }

    private static void CompareWithStock(ID3D12GraphicsCommandList list, CpuDescriptorHandle descriptor, ClearFlags flags,
        VkClearDepthStencilValue value, VkImage image, VkImageLayout layout, VkImageSubresourceRange range,
        VkImageAspectFlags aspects, DepthTarget target, IDepthStencilView view, string key)
    {
        DepthReadback readback;
        try
        {
            var (_, _, device) = _interop.GetHandles();
            readback = new DepthReadback(_api, device, _instanceApi, _physicalDevice, key, image, layout, range, target,
                (uint)view.Resolution.X, (uint)view.Resolution.Y, value);
        }
        catch (Exception e)
        {
            Plugin.Log($"Depth clear comparison setup failed for {key}: {e.Message}");
            var plain = _interop.Begin(list);
            Record(plain, image, layout, range, aspects, value);
            End(list);
            return;
        }
        // A marker that differs from the clear value in every aspect, so a skipped clear cannot match.
        var marker = new VkClearDepthStencilValue(value.depth == 0.25f ? 0.75f : 0.25f, (uint)(value.stencil ^ 0xA5));
        var commands = _interop.Begin(list);
        Record(commands, image, layout, range, target.Aspects, marker);
        End(list);
        list.ClearDepthStencilView(descriptor, flags, value.depth, (byte)value.stencil);
        commands = _interop.Begin(list);
        readback.Copy(commands, 0);
        Record(commands, image, layout, range, target.Aspects, marker);
        Record(commands, image, layout, range, aspects, value);
        readback.Copy(commands, 1);
        End(list);
    }

    private static DepthTarget Describe(ID3D12Resource resource)
    {
        ResourceDescription desc = Vkd3dInterop.GetDescription(resource);
        if (desc.Dimension != ResourceDimension.Texture2D || desc.SampleDescription.Count != 1 ||
            (desc.Flags & ResourceFlags.AllowDepthStencil) == 0 || desc.Width > uint.MaxValue)
            return new DepthTarget();
        _interop.GetImage(resource, ResourceStates.DepthWrite, out _, out VkFormat format);
        VkImageAspectFlags aspects = format switch
        {
            VkFormat.D16Unorm or VkFormat.D32Sfloat or VkFormat.X8D24UnormPack32 => VkImageAspectFlags.Depth,
            VkFormat.D24UnormS8Uint or VkFormat.D32SfloatS8Uint => VkImageAspectFlags.Depth | VkImageAspectFlags.Stencil,
            _ => 0,
        };
        _instanceApi.vkGetPhysicalDeviceFormatProperties(_physicalDevice, format, out VkFormatProperties properties);
        if ((properties.optimalTilingFeatures & VkFormatFeatureFlags.TransferDst) == 0)
            aspects = 0;
        return new DepthTarget
        {
            Format = format, Aspects = aspects, Layers = desc.DepthOrArraySize,
            DepthBytes = format == VkFormat.D16Unorm ? 2u : 4u,
        };
    }

    private static void ImageBarrier(VkCommandBuffer commands, VkImage image, VkImageSubresourceRange range,
        VkImageLayout oldLayout, VkImageLayout newLayout, VkPipelineStageFlags2 before, VkAccessFlags2 beforeAccess,
        VkPipelineStageFlags2 after, VkAccessFlags2 afterAccess)
    {
        var barrier = new VkImageMemoryBarrier2
        {
            image = image, subresourceRange = range, oldLayout = oldLayout, newLayout = newLayout,
            srcQueueFamilyIndex = Vulkan.VK_QUEUE_FAMILY_IGNORED, dstQueueFamilyIndex = Vulkan.VK_QUEUE_FAMILY_IGNORED,
            srcStageMask = before, srcAccessMask = beforeAccess, dstStageMask = after, dstAccessMask = afterAccess,
        };
        var dependency = new VkDependencyInfo { imageMemoryBarrierCount = 1, pImageMemoryBarriers = &barrier };
        _api.vkCmdPipelineBarrier2(commands, &dependency);
    }

    private static void End(ID3D12GraphicsCommandList list)
    {
        int end = _interop.End(list);
        if (end < 0)
        {
            _disabled = true;
            Plugin.Log($"Ending native Vulkan depth clear interop returned 0x{end:X8}.");
        }
    }

    private static void EnsureDevice()
    {
        if (_interop != null)
            return;
        VkResult result = Vulkan.vkInitialize();
        if (result != VkResult.Success)
            throw new InvalidOperationException($"Vulkan loader initialization failed: {result}.");
        var interop = new Vkd3dInterop(CoreSystems.DeviceWrap.D3DDevice);
        try
        {
            var (instance, physicalDevice, device) = interop.GetHandles();
            _instanceApi = new VkInstanceApi(instance);
            _physicalDevice = physicalDevice;
            _api = new VkDeviceApi(_instanceApi, device);
            _interop = interop;
        }
        catch
        {
            interop.Dispose();
            throw;
        }
    }

    private static void ReleaseDevice()
    {
        Stop();
        _disabled = false;
    }

    internal static void Stop()
    {
        _disabled = true;
        _interop?.Dispose();
        _interop = null;
        _api = null;
        _instanceApi = null;
        Targets.Clear();
        Compared.Clear();
        _clearCount = 0;
    }

    private sealed class DepthTarget
    {
        internal VkFormat Format { get; init; }
        internal VkImageAspectFlags Aspects { get; init; }
        internal uint Layers { get; init; }
        internal uint DepthBytes { get; init; }
    }

    // Two host-visible copies (Render12 clear, Vulkan clear) of every cleared aspect and layer, checked at retirement.
    private sealed class DepthReadback : INonpooledGPUResource
    {
        private readonly VkDeviceApi _api;
        private readonly VkDevice _device;
        private readonly string _label;
        private readonly VkImage _image;
        private readonly VkImageLayout _layout;
        private readonly VkImageSubresourceRange _range;
        private readonly DepthTarget _target;
        private readonly uint _width, _height;
        private readonly VkClearDepthStencilValue _value;
        private readonly ulong _depthLength, _stencilLength, _half;
        private VkBuffer _buffer;
        private VkDeviceMemory _memory;
        private bool _complete;

        internal DepthReadback(VkDeviceApi api, VkDevice device, VkInstanceApi instance, VkPhysicalDevice physical, string label,
            VkImage image, VkImageLayout layout, VkImageSubresourceRange range, DepthTarget target, uint width, uint height,
            VkClearDepthStencilValue value)
        {
            _api = api; _device = device; _label = label; _image = image; _layout = layout; _range = range;
            _target = target; _width = width; _height = height; _value = value;
            ulong texels = (ulong)width * height * range.layerCount;
            _depthLength = texels * target.DepthBytes;
            _stencilLength = (target.Aspects & VkImageAspectFlags.Stencil) != 0 ? (texels + 3) & ~3ul : 0;
            _half = _depthLength + _stencilLength;
            try
            {
                var info = new VkBufferCreateInfo { size = _half * 2, usage = VkBufferUsageFlags.TransferDst };
                Check(api.vkCreateBuffer(device, &info, null, out _buffer));
                api.vkGetBufferMemoryRequirements(device, _buffer, out VkMemoryRequirements requirements);
                var allocation = new VkMemoryAllocateInfo
                {
                    allocationSize = requirements.size,
                    memoryTypeIndex = VkContext.FindMemoryType(instance, physical, requirements.memoryTypeBits,
                        VkMemoryPropertyFlags.HostVisible | VkMemoryPropertyFlags.HostCoherent),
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

        internal void Copy(VkCommandBuffer commands, int slot)
        {
            const VkImageLayout transfer = VkImageLayout.TransferSrcOptimal;
            var barrier = new VkImageMemoryBarrier2
            {
                image = _image, subresourceRange = _range, oldLayout = _layout, newLayout = transfer,
                srcStageMask = VkPipelineStageFlags2.AllCommands, srcAccessMask = VkAccessFlags2.MemoryWrite,
                dstStageMask = VkPipelineStageFlags2.Copy, dstAccessMask = VkAccessFlags2.TransferRead,
                srcQueueFamilyIndex = Vulkan.VK_QUEUE_FAMILY_IGNORED, dstQueueFamilyIndex = Vulkan.VK_QUEUE_FAMILY_IGNORED,
            };
            var dependency = new VkDependencyInfo { imageMemoryBarrierCount = 1, pImageMemoryBarriers = &barrier };
            _api.vkCmdPipelineBarrier2(commands, &dependency);
            var regions = stackalloc VkBufferImageCopy2[2];
            var extent = new VkExtent3D(_width, _height, 1);
            ulong offset = _half * (ulong)slot;
            regions[0] = new VkBufferImageCopy2
            {
                bufferOffset = offset, imageExtent = extent,
                imageSubresource = new VkImageSubresourceLayers(VkImageAspectFlags.Depth, 0, _range.baseArrayLayer, _range.layerCount),
            };
            regions[1] = regions[0] with
            {
                bufferOffset = offset + _depthLength,
                imageSubresource = regions[0].imageSubresource with { aspectMask = VkImageAspectFlags.Stencil },
            };
            var info = new VkCopyImageToBufferInfo2
            {
                srcImage = _image, srcImageLayout = transfer, dstBuffer = _buffer,
                regionCount = _stencilLength != 0 ? 2u : 1u, pRegions = regions,
            };
            _api.vkCmdCopyImageToBuffer2(commands, &info);
            barrier.oldLayout = transfer;
            barrier.newLayout = _layout;
            barrier.srcStageMask = VkPipelineStageFlags2.Copy;
            barrier.srcAccessMask = 0;
            barrier.dstStageMask = VkPipelineStageFlags2.AllCommands;
            barrier.dstAccessMask = VkAccessFlags2.MemoryRead | VkAccessFlags2.MemoryWrite;
            var host = new VkMemoryBarrier2
            {
                srcStageMask = VkPipelineStageFlags2.Copy, srcAccessMask = VkAccessFlags2.TransferWrite,
                dstStageMask = VkPipelineStageFlags2.Host, dstAccessMask = VkAccessFlags2.HostRead,
            };
            dependency.memoryBarrierCount = 1;
            dependency.pMemoryBarriers = &host;
            _api.vkCmdPipelineBarrier2(commands, &dependency);
            _complete = slot == 1;
        }

        public void GPUDispose()
        {
            void* data = null;
            try
            {
                if (!_complete)
                    return;
                Check(_api.vkMapMemory(_device, _memory, 0, _half * 2, 0, &data));
                byte* stock = (byte*)data, native = stock + _half;
                int depthDifferent = 0, stencilDifferent = 0, nativeOff = 0;
                uint size = _target.DepthBytes;
                ulong texels = _depthLength / size;
                // D24 depth copies leave the 8 high bits undefined.
                uint mask = _target.Format is VkFormat.D24UnormS8Uint or VkFormat.X8D24UnormPack32 ? 0xFFFFFFu : uint.MaxValue;
                for (ulong i = 0; i < texels; i++)
                {
                    uint a = size == 2 ? ((ushort*)stock)[i] : ((uint*)stock)[i] & mask;
                    uint b = size == 2 ? ((ushort*)native)[i] : ((uint*)native)[i] & mask;
                    if (a != b) depthDifferent++;
                    if (size == 4 && mask == uint.MaxValue && ((float*)native)[i] != _value.depth) nativeOff++;
                }
                ulong stencilTexels = (ulong)_width * _height * _range.layerCount;
                for (ulong i = 0; _stencilLength != 0 && i < stencilTexels; i++)
                    if (stock[_depthLength + i] != native[_depthLength + i]) stencilDifferent++;
                float first = size == 4 && mask == uint.MaxValue ? ((float*)stock)[0] : float.NaN;
                Plugin.Log($"Depth clear parity {_label} ({_width}×{_height}×{_range.layerCount}, {_target.Format}): " +
                    $"{depthDifferent}/{texels} depth texels differ, {stencilDifferent}/{(_stencilLength != 0 ? stencilTexels : 0)} " +
                    $"stencil texels differ, {nativeOff} native depth texels not {_value.depth}, Render12 first depth {first}, " +
                    $"stencil value {_value.stencil}.");
            }
            catch (Exception e)
            {
                Plugin.Log($"Depth clear parity readback failed for {_label}: {e}");
            }
            finally
            {
                if (data != null)
                    _api.vkUnmapMemory(_device, _memory);
                _api.vkDestroyBuffer(_device, _buffer, null);
                _api.vkFreeMemory(_device, _memory, null);
            }
        }

        private static void Check(VkResult result)
        {
            if (result != VkResult.Success)
                throw new InvalidOperationException($"Vulkan depth readback operation failed: {result}.");
        }
    }
}
