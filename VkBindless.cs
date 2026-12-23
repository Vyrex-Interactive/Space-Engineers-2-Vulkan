using System;
using System.Collections.Generic;
using Keen.VRage.Render12.Core;
using Keen.VRage.Render12.Resources.ManagedResources;
using Keen.VRage.Render12.Resources.Samplers;
using Keen.VRage.Render12.Resources.Utilities;
using Vortice.Direct3D12;
using Vortice.DXGI;
using Vortice.Vulkan;

namespace SE2VK;

/// <summary>
/// Render12's managed (bindless) SRV table and its samplers as Vulkan descriptor buffers. One copy per resource
/// span, updated like Render12's shader-visible heap: a new slot is visible at once, a replacement or free is
/// published to each span's copy at the start of that span's frame. Access through <see cref="VkGameDevice.Bindless"/>.
/// <para>Set <see cref="ResourceSet"/>: binding 0 <c>Textures[8192]</c>, 1 <c>TexturesCube[1024]</c>,
/// 2 <c>Textures3D[16384]</c>, 3 <c>Buffers[4096]</c> (storage buffers), matching <c>Common/Resources/Managed.hlsli</c>
/// at t0, t8192, t9216 and t25600 in space6. Set <see cref="SamplerSet"/>: bindings 0-9 are the static samplers
/// s0-s9 space0, bindings 10-12 the LOD-biased samplers s0-s2 space1.</para>
/// </summary>
internal sealed unsafe class VkBindless : IDisposable
{
    public const uint ResourceSet = 1, SamplerSet = 2;
    public const uint StaticSamplerBinding = 0, DynamicSamplerBinding = 10;
    private const ulong TableSpan = 2 << 20;

    private static readonly (ManagedResourceType Type, uint Count, VkDescriptorType Kind, VkImageViewType View)[] Ranges =
    {
        (ManagedResourceType.Texture, 8192, VkDescriptorType.SampledImage, VkImageViewType.Image2D),
        (ManagedResourceType.CubeTexture, 1024, VkDescriptorType.SampledImage, VkImageViewType.ImageCube),
        (ManagedResourceType.Texture3D, 16384, VkDescriptorType.SampledImage, VkImageViewType.Image3D),
        (ManagedResourceType.Buffer, 4096, VkDescriptorType.StorageBuffer, default),
    };

    /// <summary>The live mirror, or null before the first native pass asked for it.</summary>
    internal static VkBindless Mirror { get; private set; }

    public VkDescriptorSetLayout ResourceLayout { get; }
    public VkDescriptorSetLayout SamplerLayout { get; }

    private readonly VkGameDevice _core;
    private readonly VkDeviceApi _api;
    private readonly int _spans;
    private readonly VkOwnedBuffer _resources, _samplers;
    private readonly ulong _resourceStride, _samplerStride, _imageSize, _bufferSize, _samplerSize;
    private readonly ulong _storageImageSize, _uniformSize, _alignment, _tableBase;
    private readonly Dictionary<string, TableLayoutInfo> _tableLayouts = new();
    private readonly Dictionary<VkDescriptorSetLayout, TableLayoutInfo> _tableInfo = new();
    private int _tableFrame = -1;
    private ulong _tableNext;
    private readonly Dictionary<TableKey, VkTableSet> _writtenTables = new();
    private readonly ulong[] _bindingOffsets = new ulong[4], _samplerOffsets = new ulong[13];
    private readonly byte[] _nullImage, _nullBuffer;
    private readonly Dictionary<(ManagedResourceType, int), VkImageView> _views = new();
    private readonly Dictionary<(ManagedResourceType, int), Pending> _pending = new();
    private readonly ID3D12DescriptorHeap[] _dummyHeaps = new ID3D12DescriptorHeap[2];
    private readonly HashSet<string> _unsupported = new();
    private int _written, _published;

    private sealed class TableLayoutInfo
    {
        public VkDescriptorSetLayout Layout;
        public ulong Size;
        public (VkDescriptorType Type, uint Count, ulong Offset)[] Bindings;
    }

    private sealed class Pending
    {
        public byte[] Descriptor;
        public int Remaining;
        public readonly List<VkImageView> Retiring = new(1);
    }

    private sealed class ViewRetirement(VkDeviceApi api, VkDevice device, List<VkImageView> views) : INonpooledGPUResource
    {
        public void GPUDispose()
        {
            foreach (var view in views)
                api.vkDestroyImageView(device, view, null);
        }
    }

    internal VkBindless(VkGameDevice core)
    {
        _core = core;
        _api = core.Api;
        // shortcut: descriptor-buffer devices only (vkd3d-proton on NVIDIA and RADV); add classic sets for phase 8 on others.
        if (!core.DescriptorBuffer || !core.Interop.HasNullDescriptor())
            throw new NotSupportedException("The bindless mirror needs descriptor buffers and null descriptors.");
        _spans = CoreSystems.FrameSpan.ResourceSpanCount;
        var properties = new VkPhysicalDeviceDescriptorBufferPropertiesEXT();
        var properties2 = new VkPhysicalDeviceProperties2 { pNext = &properties };
        core.InstanceApi.vkGetPhysicalDeviceProperties2(core.Physical, &properties2);
        _imageSize = properties.sampledImageDescriptorSize;
        _bufferSize = properties.storageBufferDescriptorSize;
        _samplerSize = properties.samplerDescriptorSize;
        _storageImageSize = properties.storageImageDescriptorSize;
        _uniformSize = properties.uniformBufferDescriptorSize;
        ulong alignment = _alignment = properties.descriptorBufferOffsetAlignment;

        var bindings = stackalloc VkDescriptorSetLayoutBinding[13];
        for (int i = 0; i < Ranges.Length; i++)
            bindings[i] = new VkDescriptorSetLayoutBinding
            {
                binding = (uint)i, descriptorType = Ranges[i].Kind, descriptorCount = Ranges[i].Count,
                stageFlags = VkShaderStageFlags.All,
            };
        ResourceLayout = CreateLayout(bindings, Ranges.Length);
        for (int i = 0; i < 13; i++)
            bindings[i] = new VkDescriptorSetLayoutBinding
            {
                binding = (uint)i, descriptorType = VkDescriptorType.Sampler, descriptorCount = 1,
                stageFlags = VkShaderStageFlags.All,
            };
        SamplerLayout = CreateLayout(bindings, 13);

        ulong size;
        _api.vkGetDescriptorSetLayoutSizeEXT(core.Device, ResourceLayout, &size);
        _resourceStride = Align(size, alignment);
        _api.vkGetDescriptorSetLayoutSizeEXT(core.Device, SamplerLayout, &size);
        _samplerStride = Align(size, alignment);
        for (uint i = 0; i < 4; i++)
            fixed (ulong* offset = &_bindingOffsets[i])
                _api.vkGetDescriptorSetLayoutBindingOffsetEXT(core.Device, ResourceLayout, i, offset);
        for (uint i = 0; i < 13; i++)
            fixed (ulong* offset = &_samplerOffsets[i])
                _api.vkGetDescriptorSetLayoutBindingOffsetEXT(core.Device, SamplerLayout, i, offset);

        // Per-frame table sets (TryTable) follow the span copies in the same buffer, so one binding serves both.
        _tableBase = _resourceStride * (ulong)_spans;
        _resources = core.CreateBuffer("Bindless resources", _tableBase + TableSpan * (ulong)_spans,
            VkBufferUsageFlags.ResourceDescriptorBufferEXT | VkBufferUsageFlags.ShaderDeviceAddress, VkMemoryUse.Upload);
        _samplers = core.CreateBuffer("Bindless samplers", _samplerStride * (ulong)_spans,
            VkBufferUsageFlags.SamplerDescriptorBufferEXT | VkBufferUsageFlags.ShaderDeviceAddress, VkMemoryUse.Upload);

        _nullImage = Descriptor(VkDescriptorType.SampledImage, null, null);
        _nullBuffer = Descriptor(VkDescriptorType.StorageBuffer, null, null);
        for (int span = 0; span < _spans; span++)
            for (int range = 0; range < Ranges.Length; range++)
                for (int index = 0; index < Ranges[range].Count; index++)
                    Write(span, range, index, Ranges[range].Kind == VkDescriptorType.StorageBuffer ? _nullBuffer : _nullImage);

        _written = 0;
        var statics = CoreSystems.Samplers.D3DStaticSamplers;
        for (int i = 0; i < statics.Length && i < 10; i++)
            WriteSampler(-1, (int)StaticSamplerBinding + i, core.Pipelines.Sampler(statics[i]));
        SetDynamicSamplers(0, allSpans: true);

        var device = CoreSystems.DeviceWrap.D3DDevice;
        _dummyHeaps[0] = device.CreateDescriptorHeap<ID3D12DescriptorHeap>(new DescriptorHeapDescription(
            DescriptorHeapType.ConstantBufferViewShaderResourceViewUnorderedAccessView, 1, DescriptorHeapFlags.ShaderVisible));
        _dummyHeaps[1] = device.CreateDescriptorHeap<ID3D12DescriptorHeap>(new DescriptorHeapDescription(
            DescriptorHeapType.Sampler, 1, DescriptorHeapFlags.ShaderVisible));

        Mirror = this;
        ManagedVulkanTextures.Snapshot((type, index, texture, visible) => Set(type, index, texture, visible));
        Plugin.Log($"Bindless mirror ready: {_resourceStride >> 10} KiB resource and {_samplerStride} B sampler " +
            $"descriptors per span x{_spans}, {_written} managed descriptors written from the current table.");
    }

    /// <summary>
    /// Binds both sets at <see cref="ResourceSet"/> and <see cref="SamplerSet"/> of <paramref name="layout"/> for the
    /// current frame. Inside a Render12 list, call <see cref="Restore"/> after ending the Vulkan recording.
    /// </summary>
    public void Bind(VkCommandBuffer commands, VkPipelineBindPoint bindPoint, VkPipelineLayout layout)
    {
        BindBuffers(commands);
        ulong span = (ulong)CoreSystems.FrameSpan.CurrentResourceSpan;
        var indices = stackalloc uint[] { 0, 1 };
        var offsets = stackalloc ulong[] { span * _resourceStride, span * _samplerStride };
        _api.vkCmdSetDescriptorBufferOffsetsEXT(commands, bindPoint, layout, ResourceSet, 2, indices, offsets);
    }

    /// <summary>
    /// Binds the resource (index 0) and sampler (index 1) descriptor buffers without setting any set offsets, for a
    /// layout that uses only <see cref="BindTable"/> sets. Call <see cref="Restore"/> afterwards like for Bind.
    /// </summary>
    public void BindBuffers(VkCommandBuffer commands)
    {
        var buffers = stackalloc VkDescriptorBufferBindingInfoEXT[2];
        buffers[0] = new VkDescriptorBufferBindingInfoEXT
        {
            address = _resources.Address, usage = VkBufferUsageFlags.ResourceDescriptorBufferEXT | VkBufferUsageFlags.ShaderDeviceAddress,
        };
        buffers[1] = new VkDescriptorBufferBindingInfoEXT
        {
            address = _samplers.Address, usage = VkBufferUsageFlags.SamplerDescriptorBufferEXT | VkBufferUsageFlags.ShaderDeviceAddress,
        };
        _api.vkCmdBindDescriptorBuffersEXT(commands, 2, buffers);
    }

    /// <summary>
    /// A descriptor-buffer set layout for <see cref="TryTable"/> (large SRV tables that do not fit push descriptors).
    /// Resource types only: sampled and storage images, uniform and storage buffers. Deduplicated and owned here.
    /// </summary>
    public VkDescriptorSetLayout TableLayout(ReadOnlySpan<VkDescriptorSetLayoutBinding> bindings)
    {
        var key = new System.Text.StringBuilder();
        foreach (var b in bindings)
            key.Append($"{b.binding}:{b.descriptorType}:{b.descriptorCount}:{b.stageFlags};");
        lock (_tableLayouts)
        {
            if (_tableLayouts.TryGetValue(key.ToString(), out var known))
                return known.Layout;
            var info = new TableLayoutInfo { Bindings = new (VkDescriptorType, uint, ulong)[bindings.Length] };
            fixed (VkDescriptorSetLayoutBinding* p = bindings)
                info.Layout = CreateLayout(p, bindings.Length);
            ulong size;
            _api.vkGetDescriptorSetLayoutSizeEXT(_core.Device, info.Layout, &size);
            info.Size = Align(size, _alignment);
            for (int i = 0; i < bindings.Length; i++)
            {
                if (DescriptorSize(bindings[i].descriptorType) == 0)
                    throw new NotSupportedException($"Table sets hold resource descriptors, not {bindings[i].descriptorType}.");
                ulong offset;
                _api.vkGetDescriptorSetLayoutBindingOffsetEXT(_core.Device, info.Layout, bindings[i].binding, &offset);
                info.Bindings[i] = (bindings[i].descriptorType, bindings[i].descriptorCount, offset);
            }
            _tableLayouts[key.ToString()] = info;
            _tableInfo[info.Layout] = info;
            return info.Layout;
        }
    }

    /// <summary>
    /// Allocates one set of <paramref name="layout"/> (from <see cref="TableLayout"/>) for the current frame, every
    /// entry a null descriptor until written. False when this frame's 2 MiB of table space is full.
    /// </summary>
    public bool TryTable(VkDescriptorSetLayout layout, out VkTableSet table)
    {
        table = default;
        TableLayoutInfo info;
        lock (_tableLayouts)
            if (!_tableInfo.TryGetValue(layout, out info))
                throw new ArgumentException("The layout was not made by TableLayout.", nameof(layout));
        ulong offset;
        lock (_tableLayouts)
        {
            if (_tableFrame != CoreSystems.FrameSpan.FrameId)
            {
                _tableFrame = CoreSystems.FrameSpan.FrameId;
                _tableNext = 0;
                _writtenTables.Clear();
            }
            if (_tableNext + info.Size > TableSpan)
            {
                Vendor.FrameCounters.Add(Vendor.FrameCounters.Kind.TableFull);
                return false;
            }
            offset = _tableBase + (ulong)CoreSystems.FrameSpan.CurrentResourceSpan * TableSpan + _tableNext;
            _tableNext += info.Size;
            Vendor.FrameCounters.Add(Vendor.FrameCounters.Kind.Tables);
            Vendor.FrameCounters.Add(Vendor.FrameCounters.Kind.TableBytes, (long)info.Size);
        }
        table = new VkTableSet(this, info.Bindings, offset);
        foreach (var (type, count, at) in info.Bindings)
        {
            byte[] none = NullDescriptor(type);
            for (uint i = 0; i < count; i++)
                none.AsSpan().CopyTo(new Span<byte>(_resources.Mapped + offset + at + i * (ulong)none.Length, none.Length));
        }
        return true;
    }

    /// <summary>Render12's handles of up to four bound tables. A changed table gets a new handle, and old ones are not
    /// handed out again for some frames.</summary>
    internal readonly record struct TableKey(VkDescriptorSetLayout Layout, ResourceStates State,
        ulong A, ulong B, ulong C, ulong D);

    /// <summary>A set that this frame already wrote for the same tables.</summary>
    internal bool TryWrittenTable(in TableKey key, out VkTableSet table)
    {
        table = default;
        lock (_tableLayouts)
            return _tableFrame == CoreSystems.FrameSpan.FrameId && _writtenTables.TryGetValue(key, out table);
    }

    internal void KeepWrittenTable(in TableKey key, in VkTableSet table)
    {
        lock (_tableLayouts)
            _writtenTables[key] = table;
    }

    /// <summary>Points set <paramref name="set"/> of <paramref name="layout"/> at <paramref name="table"/>. Call after Bind or BindBuffers.</summary>
    public void BindTable(VkCommandBuffer commands, VkPipelineBindPoint bindPoint, VkPipelineLayout layout, uint set, in VkTableSet table)
    {
        uint index = 0;
        ulong offset = table.Offset;
        _api.vkCmdSetDescriptorBufferOffsetsEXT(commands, bindPoint, layout, set, 1, &index, &offset);
    }

    internal void WriteTable(ulong offset, VkDescriptorType type, VkDescriptorImageInfo* image, VkDescriptorAddressInfoEXT* buffer)
    {
        ulong size = DescriptorSize(type);
        var info = new VkDescriptorGetInfoEXT { type = type };
        switch (type)
        {
            case VkDescriptorType.SampledImage: info.data.pSampledImage = image; break;
            case VkDescriptorType.StorageImage: info.data.pStorageImage = image; break;
            case VkDescriptorType.UniformBuffer: info.data.pUniformBuffer = buffer; break;
            default: info.data.pStorageBuffer = buffer; break;
        }
        _api.vkGetDescriptorEXT(_core.Device, &info, size, _resources.Mapped + offset);
    }

    internal ulong Address(VkBuffer buffer)
    {
        var info = new VkBufferDeviceAddressInfo { buffer = buffer };
        return _api.vkGetBufferDeviceAddress(_core.Device, &info);
    }

    internal ulong DescriptorSize(VkDescriptorType type) => type switch
    {
        VkDescriptorType.SampledImage => _imageSize,
        VkDescriptorType.StorageImage => _storageImageSize,
        VkDescriptorType.UniformBuffer => _uniformSize,
        VkDescriptorType.StorageBuffer => _bufferSize,
        _ => 0,
    };

    private readonly Dictionary<VkDescriptorType, byte[]> _nulls = new();

    private byte[] NullDescriptor(VkDescriptorType type)
    {
        lock (_nulls)
        {
            if (_nulls.TryGetValue(type, out var known))
                return known;
            var bytes = new byte[DescriptorSize(type)];
            var info = new VkDescriptorGetInfoEXT { type = type };
            fixed (byte* p = bytes)
                _api.vkGetDescriptorEXT(_core.Device, &info, (nuint)bytes.Length, p);
            return _nulls[type] = bytes;
        }
    }

    /// <summary>
    /// Makes vkd3d-proton bind its own descriptor heaps again on <paramref name="list"/>. Binding SE2VK's descriptor
    /// buffers replaced them, and vkd3d-proton rebinds only when the D3D12 heaps change.
    /// </summary>
    public void Restore(ID3D12GraphicsCommandList list)
    {
        list.SetDescriptorHeaps(2, _dummyHeaps);
        list.SetDescriptorHeaps(2, new[] { CoreSystems.DescriptorHeap.GetD3DHeap(), CoreSystems.Samplers.GetD3DHeap() });
    }

    // Called by ManagedVulkanTextures under Render12's heap lock.
    internal void Set(ManagedResourceType type, int index, ManagedVulkanTextures.Texture? texture, bool immediate)
    {
        int range = Array.FindIndex(Ranges, r => r.Type == type);
        if (range < 0 || index < 0 || index >= Ranges[range].Count)
            return;
        var key = (type, index);
        _views.Remove(key, out var old);
        byte[] descriptor = Ranges[range].Kind == VkDescriptorType.StorageBuffer ? _nullBuffer : _nullImage;
        if (texture is { } value && TryDescribe(range, value, out var made, out var view))
        {
            descriptor = made;
            if (view.Handle != 0)
                _views[key] = view;
        }
        if (immediate)
        {
            // The slot was unused, so no in-flight frame reads any copy of it.
            for (int span = 0; span < _spans; span++)
                Write(span, range, index, descriptor);
            if (old.Handle != 0)
                Retire(new List<VkImageView> { old });
            if (_pending.Remove(key, out var stale))
                Retire(stale.Retiring);
            return;
        }
        if (!_pending.TryGetValue(key, out var pending))
            _pending[key] = pending = new Pending();
        pending.Descriptor = descriptor;
        pending.Remaining = _spans;
        if (old.Handle != 0)
            pending.Retiring.Add(old);
    }

    // Called at the start of each frame (UpdateImmediateHeap), like Render12's dirty-tile copy.
    internal void Publish()
    {
        if (_pending.Count == 0)
            return;
        int span = CoreSystems.FrameSpan.CurrentResourceSpan;
        List<(ManagedResourceType, int)> done = null;
        foreach (var (key, pending) in _pending)
        {
            Write(span, Array.FindIndex(Ranges, r => r.Type == key.Item1), key.Item2, pending.Descriptor);
            if (--pending.Remaining > 0)
                continue;
            Retire(pending.Retiring);
            (done ??= new()).Add(key);
        }
        if (done != null)
            foreach (var key in done)
                _pending.Remove(key);
        if (++_published is 1 or 1000)
            Plugin.Log($"Bindless mirror published {_published} frames, {_written} descriptor writes, " +
                $"{_views.Count} live views.");
    }

    internal void SetDynamicSamplers(float lodBias) => SetDynamicSamplers(lodBias, allSpans: false);

    private void SetDynamicSamplers(float lodBias, bool allSpans)
    {
        // Same three samplers SamplerManager.OnBeginFrame writes for each frame.
        var samplers = new[]
        {
            new SamplerDescription(Filter.Anisotropic, TextureAddressMode.Clamp, TextureAddressMode.Clamp, TextureAddressMode.Clamp, lodBias, 8u),
            new SamplerDescription(Filter.MinMagMipLinear, TextureAddressMode.Wrap, TextureAddressMode.Wrap, TextureAddressMode.Wrap, lodBias),
            new SamplerDescription(Filter.Anisotropic, TextureAddressMode.Wrap, TextureAddressMode.Wrap, TextureAddressMode.Wrap, lodBias, 8u),
        };
        for (int i = 0; i < samplers.Length; i++)
            WriteSampler(allSpans ? -1 : CoreSystems.FrameSpan.CurrentResourceSpan, (int)DynamicSamplerBinding + i,
                _core.Pipelines.Sampler(samplers[i]));
    }

    private bool TryDescribe(int range, ManagedVulkanTextures.Texture texture, out byte[] descriptor, out VkImageView view)
    {
        descriptor = null;
        view = default;
        var resource = texture.Resource;
        var srv = texture.Description;
        if (resource == null || resource.NativePointer == 0)
            return false;
        var desc = Vkd3dInterop.GetDescription(resource);
        if (Ranges[range].Kind == VkDescriptorType.StorageBuffer)
        {
            if (desc.Dimension != ResourceDimension.Buffer || srv.ViewDimension != ShaderResourceViewDimension.Buffer)
                return Unsupported($"buffer view {srv.ViewDimension}");
            ulong stride = srv.Buffer.StructureByteStride != 0 ? srv.Buffer.StructureByteStride : 4;
            var buffer = _core.Interop.GetBuffer(resource, out ulong baseOffset);
            var info = new VkBufferDeviceAddressInfo { buffer = buffer };
            var address = new VkDescriptorAddressInfoEXT
            {
                address = _api.vkGetBufferDeviceAddress(_core.Device, &info) + baseOffset + srv.Buffer.FirstElement * stride,
                range = srv.Buffer.NumElements * stride,
            };
            descriptor = Descriptor(VkDescriptorType.StorageBuffer, null, &address);
            return true;
        }

        (uint mip, uint mips, VkImageViewType type, uint layers) = srv.ViewDimension switch
        {
            ShaderResourceViewDimension.Texture2D => (srv.Texture2D.MostDetailedMip, srv.Texture2D.MipLevels, VkImageViewType.Image2D, 1u),
            ShaderResourceViewDimension.TextureCube => (srv.TextureCube.MostDetailedMip, srv.TextureCube.MipLevels, VkImageViewType.ImageCube, 6u),
            ShaderResourceViewDimension.Texture3D => (srv.Texture3D.MostDetailedMip, srv.Texture3D.MipLevels, VkImageViewType.Image3D, 1u),
            _ => (0u, 0u, (VkImageViewType)(-1), 0u),
        };
        if (type != Ranges[range].View)
            return Unsupported($"{Ranges[range].Type} view {srv.ViewDimension}");
        var image = _core.Interop.GetImage(resource, ResourceStates.AllShaderResource, out var layout, out var native);
        var format = VulkanResourceBindings.FormatForView(srv.Format, native);
        if (image.Handle == 0 || format == VkFormat.Undefined)
            return Unsupported($"format {srv.Format}");
        uint available = (uint)desc.MipLevels - Math.Min(mip, (uint)desc.MipLevels);
        var create = new VkImageViewCreateInfo
        {
            image = image, viewType = type, format = format,
            subresourceRange = new VkImageSubresourceRange(VkImageAspectFlags.Color, mip,
                mips == uint.MaxValue || mips == 0 ? available : Math.Min(mips, available), 0, layers),
        };
        VkImageView created;
        if (available == 0 || _api.vkCreateImageView(_core.Device, &create, null, &created) != VkResult.Success)
            return Unsupported($"view of {srv.Format} {srv.ViewDimension}");
        view = created;
        var imageInfo = new VkDescriptorImageInfo { imageView = created, imageLayout = layout };
        descriptor = Descriptor(VkDescriptorType.SampledImage, &imageInfo, null);
        return true;
    }

    private bool Unsupported(string what)
    {
        if (_unsupported.Add(what))
            Plugin.Log($"Bindless mirror leaves a null descriptor for unsupported {what}.");
        return false;
    }

    private byte[] Descriptor(VkDescriptorType type, VkDescriptorImageInfo* image, VkDescriptorAddressInfoEXT* buffer)
    {
        ulong size = type == VkDescriptorType.StorageBuffer ? _bufferSize : _imageSize;
        var bytes = new byte[size];
        var info = new VkDescriptorGetInfoEXT { type = type };
        if (type == VkDescriptorType.StorageBuffer)
            info.data.pStorageBuffer = buffer;
        else
            info.data.pSampledImage = image;
        fixed (byte* p = bytes)
            _api.vkGetDescriptorEXT(_core.Device, &info, size, p);
        return bytes;
    }

    private void Write(int span, int range, int index, byte[] descriptor)
    {
        ulong offset = (ulong)span * _resourceStride + _bindingOffsets[range] + (ulong)index * (ulong)descriptor.Length;
        descriptor.AsSpan().CopyTo(new Span<byte>(_resources.Mapped + offset, descriptor.Length));
        _written++;
    }

    private void WriteSampler(int span, int binding, VkSampler sampler)
    {
        var bytes = stackalloc byte[(int)_samplerSize];
        var info = new VkDescriptorGetInfoEXT { type = VkDescriptorType.Sampler };
        info.data.pSampler = &sampler;
        _api.vkGetDescriptorEXT(_core.Device, &info, _samplerSize, bytes);
        for (int s = span < 0 ? 0 : span; s < (span < 0 ? _spans : span + 1); s++)
            Buffer.MemoryCopy(bytes, _samplers.Mapped + (ulong)s * _samplerStride + _samplerOffsets[binding], _samplerSize, _samplerSize);
    }

    private void Retire(List<VkImageView> views)
    {
        if (views.Count != 0)
            CoreSystems.GPUResourcePool.DelayedDisposeNonpooled(new ViewRetirement(_api, _core.Device, new List<VkImageView>(views)));
        views.Clear();
    }

    private VkDescriptorSetLayout CreateLayout(VkDescriptorSetLayoutBinding* bindings, int count)
    {
        var info = new VkDescriptorSetLayoutCreateInfo
        {
            flags = VkDescriptorSetLayoutCreateFlags.DescriptorBufferEXT, bindingCount = (uint)count, pBindings = bindings,
        };
        VkDescriptorSetLayout layout;
        VkContextChecks.Check(_api.vkCreateDescriptorSetLayout(_core.Device, &info, null, &layout), "create a bindless set layout");
        return layout;
    }

    private static ulong Align(ulong value, ulong alignment) => (value + alignment - 1) / alignment * alignment;

    public void Dispose()
    {
        if (Mirror == this)
            Mirror = null;
        // The renderer has drained its queues before DeviceWrap disposal.
        foreach (var view in _views.Values)
            _api.vkDestroyImageView(_core.Device, view, null);
        foreach (var pending in _pending.Values)
            foreach (var view in pending.Retiring)
                _api.vkDestroyImageView(_core.Device, view, null);
        _views.Clear();
        _pending.Clear();
        _resources?.GPUDispose();
        _samplers?.GPUDispose();
        _api.vkDestroyDescriptorSetLayout(_core.Device, ResourceLayout, null);
        _api.vkDestroyDescriptorSetLayout(_core.Device, SamplerLayout, null);
        foreach (var table in _tableLayouts.Values)
            _api.vkDestroyDescriptorSetLayout(_core.Device, table.Layout, null);
        foreach (var heap in _dummyHeaps)
            heap?.Dispose();
    }
}

/// <summary>One per-frame set from <see cref="VkBindless.TryTable"/>. Write entries before the GPU reads them.</summary>
internal readonly unsafe struct VkTableSet
{
    private readonly VkBindless _owner;
    private readonly (VkDescriptorType Type, uint Count, ulong Offset)[] _bindings;
    public readonly ulong Offset;

    internal VkTableSet(VkBindless owner, (VkDescriptorType, uint, ulong)[] bindings, ulong offset)
    {
        _owner = owner;
        _bindings = bindings;
        Offset = offset;
    }

    /// <summary>Image entry <paramref name="index"/> of binding slot <paramref name="slot"/> (position in the TableLayout bindings).</summary>
    public void Write(uint slot, uint index, in VkDescriptorImageInfo image)
    {
        var (type, at) = Entry(slot, index);
        fixed (VkDescriptorImageInfo* p = &image)
            _owner.WriteTable(at, type, p, null);
    }

    /// <summary>Buffer entry: <paramref name="size"/> bytes of <paramref name="buffer"/> from <paramref name="offset"/>.</summary>
    public void Write(uint slot, uint index, VkBuffer buffer, ulong offset, ulong size)
    {
        var (type, at) = Entry(slot, index);
        var address = new VkDescriptorAddressInfoEXT { address = _owner.Address(buffer) + offset, range = size };
        _owner.WriteTable(at, type, null, &address);
    }

    private (VkDescriptorType, ulong) Entry(uint slot, uint index)
    {
        var (type, count, at) = _bindings[slot];
        if (index >= count)
            throw new ArgumentOutOfRangeException(nameof(index));
        return (type, Offset + at + index * _owner.DescriptorSize(type));
    }
}
