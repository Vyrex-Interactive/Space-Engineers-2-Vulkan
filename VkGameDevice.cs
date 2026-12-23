using System;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using HarmonyLib;
using Keen.VRage.Render12.Core;
using Keen.VRage.Render12.Core.Device;
using Vortice.Direct3D12;
using Vortice.Vulkan;

namespace SE2VK;

/// <summary>
/// The shared Vulkan view of the game's device (vkd3d-proton) for every native pass: handles, limits, the
/// memory suballocator, the pipeline factory and command recording into Render12 command lists. Created on
/// first use after Render12 made its device, released when <see cref="DeviceWrap"/> is disposed.
/// </summary>
internal sealed unsafe class VkGameDevice : IDisposable
{
    private static readonly Harmony Lifetime = new(Plugin.HarmonyId + ".core");
    private static readonly object Gate = new();
    private static VkGameDevice _current;
    private static bool _hooked;

    public readonly Vkd3dInterop Interop;
    public readonly VkInstance Instance;
    public readonly VkInstanceApi InstanceApi;
    public readonly VkPhysicalDevice Physical;
    public readonly VkDevice Device;
    public readonly VkDeviceApi Api;
    public readonly VkPhysicalDeviceLimits Limits;
    /// <summary>The game binds through descriptor buffers; layouts and pipelines need the descriptor-buffer flag.</summary>
    public readonly bool DescriptorBuffer;
    public readonly bool BufferDeviceAddress, RayTracing;
    /// <summary>Distinct queue families of Render12's direct, compute and copy queues, for concurrent sharing.</summary>
    public readonly uint[] Families;
    public readonly VkMemoryAllocator Memory;
    public readonly VkPipelineFactory Pipelines;
    private readonly delegate* unmanaged<VkCommandBuffer, VkPipelineBindPoint, VkPipelineLayout, uint, uint,
        VkWriteDescriptorSet*, void> _pushDescriptors;
    private VkBindless _bindless;
    internal readonly Lazy<VkIndirectArguments> IndirectArguments;

    /// <summary>Render12's managed SRV table and samplers as descriptor buffers; created on first use.</summary>
    public VkBindless Bindless
    {
        get
        {
            var bindless = _bindless;
            if (bindless != null)
                return bindless;
            lock (Gate)
                return _bindless ??= new VkBindless(this);
        }
    }

    /// <summary>The shared device; creates it on first use. Call only after Render12 created its D3D12 device.</summary>
    public static VkGameDevice Current
    {
        get
        {
            var current = _current;
            if (current != null)
                return current;
            lock (Gate)
                return _current ??= new VkGameDevice(CoreSystems.DeviceWrap.D3DDevice);
        }
    }

    internal static void Apply()
    {
        if (_hooked)
            return;
        _hooked = true;
        Lifetime.Patch(AccessTools.Method(typeof(DeviceWrap), nameof(DeviceWrap.Dispose)),
            prefix: new HarmonyMethod(typeof(VkGameDevice), nameof(Release)));
    }

    internal static void Stop()
    {
        if (_current == null)
            Lifetime.UnpatchAll(Lifetime.Id);
    }

    private static void Release()
    {
        lock (Gate)
        {
            _current?.Dispose();
            _current = null;
        }
    }

    private VkGameDevice(ID3D12Device device)
    {
        Check(Vulkan.vkInitialize(), "initialize Vulkan");
        Interop = new Vkd3dInterop(device);
        IndirectArguments = new(() => new VkIndirectArguments(this));
        try
        {
            (Instance, Physical, Device) = Interop.GetHandles();
            InstanceApi = new VkInstanceApi(Instance);
            Api = new VkDeviceApi(InstanceApi, Device);
            var (descriptorBuffer, bufferlessPush) = Interop.GetDescriptorBufferMode();
            var descriptorProperties = new VkPhysicalDeviceDescriptorBufferPropertiesEXT();
            var properties = new VkPhysicalDeviceProperties2 { pNext = descriptorBuffer ? &descriptorProperties : null };
            InstanceApi.vkGetPhysicalDeviceProperties2(Physical, &properties);
            Limits = properties.properties.limits;
            DescriptorBuffer = descriptorBuffer;
            fixed (byte* name = "vkCmdPushDescriptorSetKHR\0"u8)
                _pushDescriptors = (delegate* unmanaged<VkCommandBuffer, VkPipelineBindPoint, VkPipelineLayout, uint,
                    uint, VkWriteDescriptorSet*, void>)InstanceApi.vkGetDeviceProcAddr(Device, name).Value;
            if (_pushDescriptors == null ||
                descriptorBuffer && (!bufferlessPush || !descriptorProperties.bufferlessPushDescriptors))
                throw new NotSupportedException("SE2VK needs bufferless Vulkan push descriptors on the game device.");
            BufferDeviceAddress = Interop.HasBufferDeviceAddress();
            RayTracing = Interop.GetDeviceExtensions().Contains("VK_KHR_ray_tracing_pipeline");
            VkState.RayTracing = RayTracing;

            var context = CoreSystems.DeviceContext;
            Families = new[] { context.DirectQueue, context.ComputeQueue, context.CopyQueue }
                .Where(queue => queue != null).Select(queue => Interop.GetQueue(queue.D3DQueue).Family).Distinct().ToArray();
            Memory = Interop.Memory ?? new VkMemoryAllocator(Api, Device, InstanceApi, Physical, BufferDeviceAddress);
            string cache = Path.Combine(Path.GetDirectoryName(typeof(Plugin).Assembly.Location)!, "SE2VK.pipelines.bin");
            Pipelines = new VkPipelineFactory(Api, Device, DescriptorBuffer, cache);
            Plugin.Log($"Vulkan core ready on the game device: families [{string.Join(", ", Families)}], " +
                $"descriptor buffers {DescriptorBuffer}, device address {BufferDeviceAddress}, ray tracing {RayTracing}, {Interop.DescribeRobustness()}.");
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    /// <summary>
    /// Records Vulkan commands into a Render12 command list. Dispose the result before the next D3D12 call on
    /// the same list. Render12 still tracks resource states and submits the list.
    /// </summary>
    public VkRecording Record(ID3D12GraphicsCommandList list, [CallerMemberName] string pass = null,
        [CallerFilePath] string file = null)
    {
        var commands = Interop.Begin(list, null);
        return new(this, list, commands, Vendor.GpuCheckpoints.Enabled
            ? Vendor.GpuCheckpoints.Begin(this, commands, $"{Path.GetFileNameWithoutExtension(file)}.{pass}") : 0);
    }

    public void PushDescriptors(VkCommandBuffer commands, VkPipelineBindPoint bindPoint, VkPipelineLayout layout,
        ReadOnlySpan<VkWriteDescriptorSet> writes, uint set = 0)
    {
        fixed (VkWriteDescriptorSet* p = writes)
            _pushDescriptors(commands, bindPoint, layout, set, (uint)writes.Length, p);
    }

    public VkOwnedBuffer CreateBuffer(string name, ulong size, VkBufferUsageFlags usage, VkMemoryUse use = VkMemoryUse.Device)
    {
        if (!BufferDeviceAddress)
            usage &= ~VkBufferUsageFlags.ShaderDeviceAddress;
        return new VkOwnedBuffer(Api, Device, Memory, Families, name, size, usage, use);
    }

    public VkOwnedImage CreateImage(string name, VkImageCreateInfo info) =>
        new(Api, Device, Memory, Families, name, info);

    private const ulong ConstantSpan = 256 << 10;
    private VkOwnedBuffer _constants;
    private int _constantFrame = -1;
    private ulong _constantNext;

    /// <summary>
    /// Writes <paramref name="data"/> to a uniform-buffer slice valid for the current frame (root constants,
    /// small per-dispatch data). False when this frame's 256 KiB slice is full.
    /// </summary>
    public bool TryConstants(ReadOnlySpan<byte> data, out VkDescriptorBufferInfo info)
    {
        info = default;
        ulong align = Math.Max(Limits.minUniformBufferOffsetAlignment, 16), size = (ulong)data.Length;
        ulong spans = (ulong)CoreSystems.FrameSpan.ResourceSpanCount;
        lock (Gate)
        {
            _constants ??= CreateBuffer("Root constants", ConstantSpan * spans, VkBufferUsageFlags.UniformBuffer, VkMemoryUse.Upload);
            if (_constantFrame != CoreSystems.FrameSpan.FrameId)
            {
                _constantFrame = CoreSystems.FrameSpan.FrameId;
                _constantNext = 0;
            }
            ulong offset = _constantNext;
            if (offset + size > ConstantSpan)
                return false;
            _constantNext = (offset + size + align - 1) / align * align;
            offset += (ulong)CoreSystems.FrameSpan.CurrentResourceSpan * ConstantSpan;
            data.CopyTo(new Span<byte>(_constants.Mapped + offset, data.Length));
            info = new VkDescriptorBufferInfo { buffer = _constants.Buffer, offset = offset, range = size };
            return true;
        }
    }

    public void Dispose()
    {
        if (Memory != null)
        {
            var (blocks, reserved, used, dedicated) = Memory.Statistics();
            Plugin.Log($"Vulkan core released: {blocks} memory blocks, {reserved >> 20} MiB reserved, " +
                $"{used >> 20} MiB still allocated ({dedicated >> 20} MiB dedicated).");
        }
        _bindless?.Dispose();
        _constants?.GPUDispose();
        Pipelines?.Dispose();
        if (!VkStandalone.Enabled) // VkContext owns it then
            Memory?.Dispose();
        Interop?.Dispose();
    }

    private static void Check(VkResult status, string operation)
    {
        if (status != VkResult.Success)
            throw new InvalidOperationException($"Could not {operation}: {status}.");
    }
}

/// <summary>Open Vulkan recording on a Render12 command list; see <see cref="VkGameDevice.Record"/>.</summary>
internal readonly ref struct VkRecording(VkGameDevice device, ID3D12GraphicsCommandList list, VkCommandBuffer commands,
    uint checkpoint = 0)
{
    public readonly VkCommandBuffer Commands = commands;
    public VkDeviceApi Api => device.Api;

    public void Dispose()
    {
        Vendor.GpuCheckpoints.End(Commands, checkpoint);
        int status = device.Interop.End(list);
        if (status < 0)
        {
            Plugin.Log($"Ending Vulkan interop recording returned 0x{status:X8}.");
            Vendor.GpuCheckpoints.OnDeviceLost($"Interop.End returned 0x{status:X8}");
        }
    }
}
