using System;
using System.Collections.Generic;
using System.Linq;
using Keen.VRage.Render12.Core;
using Keen.VRage.Render12.Core.CommandLists;
using Keen.VRage.Render12.Core.Device;
using Keen.VRage.Render12.Resources.BindableBuffers;
using Keen.VRage.Render12.Resources.BindableTextures;
using Keen.VRage.Render12.Resources.DescriptorHeap;
using Keen.VRage.Render12.Resources.Utilities;
using Keen.VRage.Render12.Resources.Views;
using SE2VK.Shaders;
using Vortice.Direct3D12;
using Vortice.Vulkan;

namespace SE2VK;

/// <summary>One root parameter's Vulkan descriptor, filled by <see cref="VkRootBinder.TryResolve"/>.</summary>
internal struct VkRootDescriptor
{
    public VkDescriptorBufferInfo Buffer;
    /// <summary>The append/consume counter of a counted buffer root.</summary>
    public VkDescriptorBufferInfo Counter;
    public VkDescriptorImageInfo Image;
    /// <summary>Filled by the caller for push bindings of type AccelerationStructureKHR; TryResolve leaves those roots alone.</summary>
    public VkAccelerationStructureKHR Structure;
}

/// <summary>
/// Binds the values of a Render12 root signature to a Vulkan pipeline at any bind point. Set 0 holds push
/// descriptors (the caller's bindings, binding = root index after <see cref="NativeCachePass.RemapDescriptors"/>),
/// sets 1-2 the <see cref="VkBindless"/> managed table and samplers, and set <see cref="TableSet"/> the
/// Texture2DTable, CubeTextureTable, StructuredBufferTable and RWTexture2DViewTable roots (binding = root index) as a per-dispatch table set.
/// Use: TryResolve, PrepareStates (unless Render12 already resolved states), then inside the recording Bind,
/// and Restore after ending the recording.
/// </summary>
internal sealed unsafe class VkRootBinder
{
    public const uint TableSet = 3;
    private const uint VertexSize = 12; // float3 in Pass_VertexBake.hlsli
    /// <summary>Roots in this register space are not in the root signature: the caller fills their values after TryResolve.</summary>
    public const int ArgumentSpace = 100;
    private readonly VkGameDevice _core;
    private readonly RootParam[] _roots;
    private readonly SpirvBinding[] _push;
    private readonly bool[] _resolve;
    private readonly int[] _tableRoots;
    private readonly bool _vertexBias;
    private readonly VkDescriptorSetLayout _tableLayout;
    private readonly VulkanResourceBindings _resources;

    /// <summary>The bindless sets, or null when the module uses none of sets 1-3.</summary>
    internal VkBindless Bindless { get; }
    internal VkPipelineLayout Layout { get; }
    /// <summary>The root that made the last TryResolve fail.</summary>
    internal string LastFailure => _failing.Root < 0 ? _failure
        : $"root {_failing.Root} {_roots[_failing.Root].Kind} got {_failing.Value?.GetType().Name ?? "null"}{_failure}";
    private (int Root, object Value) _failing;
    private string _failure;
    private static bool _reportedArray;

    /// <param name="push">Set-0 bindings; only their roots and table roots are resolved.</param>
    /// <param name="bindless">The module uses sets 1-2 (<see cref="NativeCachePass.RemapDescriptors"/> returned true).</param>
    internal VkRootBinder(VkGameDevice core, RootParam[] roots, SpirvBinding[] push, bool bindless)
    {
        _core = core;
        _roots = roots;
        _push = push;
        _resources = new VulkanResourceBindings(core.Interop, core.Api, core.Device, core.Limits);
        _tableRoots = Enumerable.Range(0, roots.Length).Where(i => IsTable(roots[i].Kind)).ToArray();
        _resolve = new bool[roots.Length];
        _vertexBias = Array.Exists(roots, r => r.Kind == RootParamKind.VertexBias);
        foreach (var binding in push)
            _resolve[binding.RootIndex] = binding.Type != VkDescriptorType.AccelerationStructureKHR && roots[binding.RootIndex].Space != ArgumentSpace;
        foreach (int root in _tableRoots)
            _resolve[root] = true;

        var (pushSet, pushLayout) = core.Pipelines.PushLayout(push.Select(b => new VkBinding((uint)b.Binding, b.Type, (uint)b.Count, b.Stages)).ToArray());
        if (!bindless && _tableRoots.Length == 0)
        {
            Layout = pushLayout;
            return;
        }
        Bindless = core.Bindless;
        var sets = new List<VkDescriptorSetLayout> { pushSet, Bindless.ResourceLayout, Bindless.SamplerLayout };
        if (_tableRoots.Length != 0)
        {
            _tableLayout = Bindless.TableLayout(_tableRoots.Select(r => new VkDescriptorSetLayoutBinding
            {
                binding = (uint)r, descriptorType = TableType(roots[r].Kind), descriptorCount = (uint)roots[r].Count,
                stageFlags = roots[r].Stages,
            }).ToArray());
            sets.Add(_tableLayout);
        }
        Layout = core.Pipelines.Layout(sets.ToArray());
    }

    internal static bool IsTable(RootParamKind kind) =>
        kind is RootParamKind.Texture2DTable or RootParamKind.CubeTextureTable or RootParamKind.StructuredBufferTable or
            RootParamKind.RWTexture2DViewTable;

    private static VkDescriptorType TableType(RootParamKind kind) => kind switch
    {
        RootParamKind.StructuredBufferTable => VkDescriptorType.StorageBuffer,
        RootParamKind.RWTexture2DViewTable => VkDescriptorType.StorageImage,
        _ => VkDescriptorType.SampledImage,
    };

    private static ResourceStates ShaderRead(ComputeCommandList commands) => commands.QueueType == CommandQueueType.Compute
        ? ResourceStates.NonPixelShaderResource : ResourceStates.AllShaderResource;

    /// <summary>
    /// Fills <paramref name="values"/> (one per root) from the list's bound root values and writes this dispatch's
    /// table set. Views go into <paramref name="views"/>; UAV outputs into <paramref name="outputs"/> when not null.
    /// </summary>
    internal bool TryResolve(ComputeCommandList commands, VkRootDescriptor* values, VulkanResourceBindings.ViewLifetime views,
        List<VulkanComputeComparison.Output> outputs, out VkTableSet table)
    {
        table = default;
        var requested = commands._requestedRootParameters;
        var shaderRead = ShaderRead(commands);
        var key = default(VkBindless.TableKey);
        bool reusable = outputs == null && TryTableKey(commands, shaderRead, out key);
        bool written = reusable && Bindless.TryWrittenTable(key, out table);
        var tableViews = views;
        if (_tableRoots.Length != 0 && !written)
        {
            if (!Bindless.TryTable(_tableLayout, out table))
            {
                (_failing, _failure) = ((-1, null), "this frame's table space is full");
                return false;
            }
            // Later draws of this frame reuse the set, also when this draw is rejected and disposes its views.
            if (reusable)
                CoreSystems.GPUResourcePool.DelayedDisposeNonpooled(
                    tableViews = new VulkanResourceBindings.ViewLifetime(_core.Api, _core.Device));
        }
        uint vertexBias = 0;
        for (int i = 0; i < _roots.Length; i++)
        {
            if (!_resolve[i])
                continue;
            var value = requested[i].Item2;
            (_failing, _failure) = ((i, value.Object), null);
            ref var buffer = ref values[i].Buffer;
            ref var image = ref values[i].Image;
            buffer = default;
            image = default;
            if (value.Object is GameVulkanStorageBuffer native &&
                _roots[i].Kind is RootParamKind.IRWStructuredBufferView or RootParamKind.IStructuredBufferView)
            {
                buffer = native.Descriptor;
                continue;
            }
            switch (_roots[i].Kind)
            {
                case RootParamKind.SRVManaged:
                    break;
                case RootParamKind.Constant32Bit:
                    int constant = value.Constant;
                    if (!_core.TryConstants(new ReadOnlySpan<byte>(&constant, 4), out buffer))
                        return false;
                    break;
                case RootParamKind.VertexBias: // after the output root, see NativeComputePipelinePatch.Create
                    if (!_core.TryConstants(new ReadOnlySpan<byte>(&vertexBias, 4), out buffer))
                        return false;
                    break;
                // A nullable root left unbound reads as a null descriptor, like Render12's null SRV/UAV/CBV.
                case RootParamKind.IConstantBufferView when value.Object == null && value.TransientConstantBuffer == null:
                case RootParamKind.IStructuredBufferView or RootParamKind.IRWStructuredBufferView when value.Object == null:
                    buffer = new VkDescriptorBufferInfo { range = Vulkan.VK_WHOLE_SIZE };
                    break;
                case RootParamKind.IRWCountedStructuredBufferView when value.Object == null:
                    buffer = values[i].Counter = new VkDescriptorBufferInfo { range = Vulkan.VK_WHOLE_SIZE };
                    break;
                case RootParamKind.IRWCountedStructuredBufferView when value.Object is RWCountedBuffer counted:
                    if (!_resources.TryStorage(counted.D3DResource, 0, (ulong)counted.Stride * (ulong)counted.ElementCount, out buffer) ||
                        !_resources.TryStorage(counted.D3DResource, (ulong)counted.CounterOffset, 4, out values[i].Counter))
                        return false;
                    outputs?.Add(new(i, buffer, Stride: (uint)counted.Stride));
                    outputs?.Add(new(i, values[i].Counter, Stride: 4));
                    break;
                case RootParamKind.ITexture2DView or RootParamKind.ITexture2DArrayView or RootParamKind.ITextureCubeView or RootParamKind.IRWTexture2DView
                    when value.Object == null:
                    image = new VkDescriptorImageInfo { imageLayout = _roots[i].Kind == RootParamKind.IRWTexture2DView
                        ? VkImageLayout.General : VkImageLayout.ShaderReadOnlyOptimal };
                    break;
                case RootParamKind.IRWStructuredBufferView when value.Object is IRWStructuredBufferView rw:
                    ulong start = rw.ByteOffset;
                    for (; _vertexBias && start % _core.Limits.minStorageBufferOffsetAlignment != 0 && start >= VertexSize; vertexBias++)
                        start -= VertexSize;
                    if (!_resources.TryStorage(rw.D3DResource, start, rw.ByteOffset - start + (ulong)rw.Stride * (ulong)rw.ElementCount,
                            out buffer))
                        return false;
                    outputs?.Add(new(i, buffer, Stride: (uint)rw.Stride));
                    break;
                case RootParamKind.IStructuredBufferView when value.Object is IStructuredBufferView ro:
                    if (!TryStorage(ro, out buffer))
                        return false;
                    break;
                case RootParamKind.IConstantBufferView when value.TransientConstantBuffer is { } transient:
                    if (!_resources.TryUniform(CoreSystems.BindableBuffers._transientConstantBufferMemory, transient, out buffer))
                        return false;
                    break;
                case RootParamKind.IConstantBufferView when value.Object is PersistentConstantBuffer constantBuffer:
                    if (!_resources.TryUniform(constantBuffer, out buffer))
                        return false;
                    break;
                case RootParamKind.IConstantBufferView when value.Object is IRWStructuredBufferView gpuWritten:
                    // A GPU-written buffer bound as a CBV (cluster and decal sorting).
                    ulong cbSize = Math.Min((ulong)gpuWritten.Stride * (ulong)gpuWritten.ElementCount, _core.Limits.maxUniformBufferRange);
                    if (!_resources.TryStorage(gpuWritten.D3DResource, gpuWritten.ByteOffset, cbSize, out buffer) ||
                        buffer.offset % _core.Limits.minUniformBufferOffsetAlignment != 0)
                        return false;
                    break;
                case RootParamKind.ITexture2DView when value.Object is ITexture2DView texture:
                    if (!_resources.TrySample(views, texture.D3DResource, texture.D3DSRVDescription, shaderRead, out image))
                    {
                        var d = texture.D3DSRVDescription;
                        _failure = $" ({d.ViewDimension} {d.Format}, resource {texture.D3DResourceDescription.DepthOrArraySize} layers, " +
                            $"array slice {d.Texture2DArray.FirstArraySlice}+{d.Texture2DArray.ArraySize})";
                        return false;
                    }
                    break;
                case RootParamKind.ITexture2DArrayView when value.Object is ITexture2DArrayView { AutoResourceState: { } state } array:
                    if (!_resources.TryImage(views, state.D3DResource, array.Format, shaderRead, 0, uint.MaxValue, VkImageUsageFlags.Sampled, out image, array: true))
                        return false;
                    if (!_reportedArray)
                    {
                        _reportedArray = true;
                        Plugin.Log($"Bound texture array {array.Name} {array.Format} {array.Resolution}, {Vkd3dInterop.GetDescription(state.D3DResource).DepthOrArraySize} layers, at root {i}.");
                    }
                    break;
                case RootParamKind.ITextureCubeView when value.Object is ITextureCubeView cube:
                    if (!TryCube(views, cube, shaderRead, out image))
                        return false;
                    break;
                case RootParamKind.IRWTexture2DView when value.Object is IRWTexture2DView target:
                    if (!TryTarget(views, target, i, outputs, out image))
                        return false;
                    break;
                case RootParamKind.IRWTexture2DArrayView when value.Object is RWTexture2DArray array:
                    if (!TryTarget(views, array.D3DResource, array.Format, 0, 0, i, outputs, out image, (uint)array.ArraySize))
                        return false;
                    break;
                case RootParamKind.Texture2DTable or RootParamKind.CubeTextureTable or RootParamKind.StructuredBufferTable or
                    RootParamKind.RWTexture2DViewTable when value.Object is IResourceTable bound:
                    if (!written && !TryWriteTable(table, i, bound, tableViews, shaderRead, outputs))
                        return false;
                    break;
                default:
                    return false;
            }
        }
        if (reusable && !written)
            Bindless.KeepWrittenTable(key, table);
        return true;
    }

    private bool TryTableKey(ComputeCommandList commands, ResourceStates state, out VkBindless.TableKey key)
    {
        key = default;
        if (_tableRoots.Length is 0 or > 4)
            return false;
        var handles = stackalloc ulong[4];
        for (int i = 0; i < _tableRoots.Length; i++)
        {
            if (commands._requestedRootParameters[_tableRoots[i]].Item2.Object is not IResourceTable bound)
                return false;
            handles[i] = bound.GetD3DGpuDescriptorHandle().Ptr;
        }
        key = new(_tableLayout, state, handles[0], handles[1], handles[2], handles[3]);
        return true;
    }

    private bool TryWriteTable(in VkTableSet table, int root, IResourceTable bound, VulkanResourceBindings.ViewLifetime views,
        ResourceStates shaderRead, List<VulkanComputeComparison.Output> outputs)
    {
        uint slot = (uint)Array.IndexOf(_tableRoots, root);
        for (int k = 0; k < bound.DescriptorCount; k++)
        {
            VkDescriptorImageInfo image;
            switch (bound)
            {
                case Texture2DTable textures when textures[k] is { } texture:
                    if (!_resources.TrySample(views, texture.D3DResource, texture.D3DSRVDescription, shaderRead, out image))
                        return Fail(k);
                    table.Write(slot, (uint)k, image);
                    break;
                case RWTexture2DTable targets when targets[k] is { } target:
                    if (!TryTarget(views, target, root, outputs, out image))
                        return Fail(k);
                    table.Write(slot, (uint)k, image);
                    break;
                case TextureCubeTable cubes when cubes[k] is { } cube:
                    if (!TryCube(views, cube, shaderRead, out image))
                        return Fail(k);
                    table.Write(slot, (uint)k, image);
                    break;
                case StructuredBufferTable buffers when buffers[k] is { } view:
                    if (!TryStorage(view, out var buffer))
                        return Fail(k);
                    table.Write(slot, (uint)k, buffer.buffer, buffer.offset, buffer.range);
                    break;
            }
        }
        return true;

        bool Fail(int k)
        {
            _failure += $" (entry {k})";
            return false;
        }
    }

    private bool TryTarget(VulkanResourceBindings.ViewLifetime views, IRWTexture2DView target, int root,
        List<VulkanComputeComparison.Output> outputs, out VkDescriptorImageInfo image)
    {
        image = default;
        var uav = target.D3DUAVDescription;
        // Render12 binds one slice of an array texture to RWTexture2D and to RWTexture2DArray declarations.
        var slice = uav.Texture2DArray;
        return uav.ViewDimension switch
        {
            UnorderedAccessViewDimension.Texture2D => uav.Texture2D.PlaneSlice == 0 &&
                TryTarget(views, target.D3DResource, uav.Format, uav.Texture2D.MipSlice, 0, root, outputs, out image),
            UnorderedAccessViewDimension.Texture2DArray => slice.PlaneSlice == 0 && slice.ArraySize == 1 &&
                TryTarget(views, target.D3DResource, uav.Format, slice.MipSlice, slice.FirstArraySlice, root, outputs, out image),
            _ => false,
        };
    }

    private bool TryTarget(VulkanResourceBindings.ViewLifetime views, ID3D12Resource resource, Vortice.DXGI.Format format, uint mip,
        uint layer, int root, List<VulkanComputeComparison.Output> outputs, out VkDescriptorImageInfo image, uint layers = 1)
    {
        // A shader that never uses the image leaves no declaration to read Arrayed from.
        if (!_resources.TryImage(views, resource, format, ResourceStates.UnorderedAccess, mip, 1, VkImageUsageFlags.Storage,
                out image, layer: layer, array: _roots[root].Arrayed || layers > 1, layers: layers))
            return false;
        if (outputs != null)
        {
            var vkImage = _core.Interop.GetImage(resource, ResourceStates.UnorderedAccess, out _, out var native);
            var size = Vkd3dInterop.GetDescription(resource);
            outputs.Add(new(root, default, vkImage, mip, new VkExtent3D(Math.Max(1u, (uint)size.Width >> (int)mip),
                Math.Max(1u, size.Height >> (int)mip), 1), VulkanComputeComparison.TexelBytes(native), Layer: layer, Layers: layers));
        }
        return true;
    }

    private bool TryStorage(IStructuredBufferView view, out VkDescriptorBufferInfo buffer)
    {
        buffer = default;
        var (resource, offset) = view.D3DResourceExt;
        return offset >= 0 && _resources.TryStorage(resource, (ulong)offset, (ulong)view.Stride * (ulong)view.ElementCount, out buffer);
    }

    private bool TryCube(VulkanResourceBindings.ViewLifetime views, ITextureCubeView cube, ResourceStates shaderRead,
        out VkDescriptorImageInfo image)
    {
        image = default;
        var srv = cube.D3DSRVDescription;
        return srv.ViewDimension == ShaderResourceViewDimension.TextureCube && srv.TextureCube.ResourceMinLODClamp == 0 &&
            srv.Shader4ComponentMapping == ShaderComponentMapping.Default &&
            _resources.TryImage(views, cube.D3DResource, srv.Format, shaderRead, srv.TextureCube.MostDetailedMip,
                srv.TextureCube.MipLevels, VkImageUsageFlags.Sampled, out image, cube: true);
    }

    /// <summary>Requests the states Render12's SetupRootParameters requests for these roots, then resolves them.</summary>
    internal void PrepareStates(ComputeCommandList commands, IStructuredBufferView indirectArguments = null,
        IStructuredBufferView indirectCount = null)
    {
        var requested = commands._requestedRootParameters;
        commands.OnAction();
        var shaderRead = ShaderRead(commands);
        for (int i = 0; i < _roots.Length; i++)
        {
            switch (requested[i].Item2.Object)
            {
                case IRWStructuredBufferView rw when _roots[i].Kind == RootParamKind.IRWStructuredBufferView:
                    commands.RequestResourceState(rw.AutoResourceState, ResourceStates.UnorderedAccess, discardResource: true);
                    break;
                case IRWCountedStructuredBufferView counted when _roots[i].Kind == RootParamKind.IRWCountedStructuredBufferView:
                    commands.RequestResourceState(counted.AutoResourceState, ResourceStates.UnorderedAccess, discardResource: true);
                    break;
                case IStructuredBufferView ro when _roots[i].Kind == RootParamKind.IStructuredBufferView:
                    commands.RequestResourceState(ro.AutoResourceState, shaderRead, discardResource: true);
                    break;
                case IConstantBufferView cb when _roots[i].Kind == RootParamKind.IConstantBufferView:
                    commands.RequestResourceState(cb.AutoResourceState, ResourceStates.VertexAndConstantBuffer, discardResource: true);
                    break;
                case ITexture2DView texture when _roots[i].Kind == RootParamKind.ITexture2DView:
                    commands.RequestResourceState(texture.AutoResourceState, shaderRead, discardResource: true);
                    break;
                case ITextureCubeView cube when _roots[i].Kind == RootParamKind.ITextureCubeView:
                    commands.RequestResourceState(cube.AutoResourceState, shaderRead, discardResource: true);
                    break;
                case IRWTexture2DView target when _roots[i].Kind == RootParamKind.IRWTexture2DView:
                    commands.RequestResourceState(target.AutoResourceState, ResourceStates.UnorderedAccess, discardResource: true);
                    break;
                case IRWTexture2DArrayView array when _roots[i].Kind == RootParamKind.IRWTexture2DArrayView:
                    commands.RequestResourceState(array.AutoResourceState, ResourceStates.UnorderedAccess, discardResource: true);
                    break;
                case IResourceTable table when IsTable(_roots[i].Kind):
                    table.RequestResourceState(commands, _roots[i].Kind == RootParamKind.RWTexture2DViewTable
                        ? ResourceStates.UnorderedAccess : shaderRead);
                    break;
            }
        }
        if (indirectArguments != null)
            commands.RequestResourceState(indirectArguments.AutoResourceState, ResourceStates.IndirectArgument, discardResource: true);
        if (indirectCount != null)
            commands.RequestResourceState(indirectCount.AutoResourceState, ResourceStates.IndirectArgument, discardResource: true);
        commands.ResolveResourceStates();
    }

    /// <summary>Binds the bindless and table sets and pushes set 0. Call after vkCmdBindPipeline.</summary>
    internal void Bind(VkCommandBuffer commands, VkPipelineBindPoint bindPoint, VkRootDescriptor* values, in VkTableSet table)
    {
        if (Bindless != null)
        {
            Bindless.Bind(commands, bindPoint, Layout);
            if (_tableRoots.Length != 0)
                Bindless.BindTable(commands, bindPoint, Layout, TableSet, table);
        }
        if (_push.Length == 0)
            return;
        var writes = stackalloc VkWriteDescriptorSet[_push.Length];
        var structures = stackalloc VkWriteDescriptorSetAccelerationStructureKHR[_push.Length];
        for (int i = 0; i < _push.Length; i++)
        {
            int root = _push[i].RootIndex;
            var type = _push[i].Type;
            writes[i] = new VkWriteDescriptorSet { dstBinding = (uint)_push[i].Binding, descriptorCount = 1, descriptorType = type };
            switch (type)
            {
                case VkDescriptorType.SampledImage or VkDescriptorType.StorageImage:
                    writes[i].pImageInfo = &values[root].Image;
                    break;
                case VkDescriptorType.AccelerationStructureKHR:
                    structures[i] = new VkWriteDescriptorSetAccelerationStructureKHR
                    {
                        accelerationStructureCount = 1, pAccelerationStructures = &values[root].Structure,
                    };
                    writes[i].pNext = &structures[i];
                    break;
                default:
                    writes[i].pBufferInfo = _push[i].Binding == root ? &values[root].Buffer : &values[root].Counter;
                    break;
            }
        }
        Vendor.FrameCounters.Add(Vendor.FrameCounters.Kind.PushWrites, _push.Length);
        _core.PushDescriptors(commands, bindPoint, Layout, new ReadOnlySpan<VkWriteDescriptorSet>(writes, _push.Length));
    }

    /// <summary>Gives vkd3d-proton its descriptor heaps back on <paramref name="list"/> after a Bind that used the bindless sets.</summary>
    internal void Restore(ID3D12GraphicsCommandList list) => Bindless?.Restore(list);
}
