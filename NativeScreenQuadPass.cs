using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using Keen.VRage.Library.Mathematics;
using Keen.VRage.Render12.Core;
using Keen.VRage.Render12.Core.CommandLists;
using Keen.VRage.Render12.Resources.BindableBuffers;
using Keen.VRage.Render12.Resources.DescriptorHeap;
using Keen.VRage.Render12.Resources.PipelineStates;
using Keen.VRage.Render12.Resources.Views;
using Keen.VRage.Render12.Resources.BindableTextures;
using Keen.VRage.Render12.Utils;
using SE2VK.Shaders;
using Vortice.Direct3D12;
using Vortice.DXGI;
using Vortice.Mathematics;
using Vortice.Vulkan;
using RenderRootParameterType = Keen.VRage.Render12.Resources.RootSignature.RootParameterType;

namespace SE2VK;

internal sealed unsafe class NativeScreenQuadPass : IDisposable
{
    // DXC maps (register, space) to (binding + class shift, set = space). The shifts keep b, s, u and t apart, then
    // Remap moves every root resource the optimizer kept into push set 0, and the managed table and samplers onto VkBindless.
    private const int SamplerShift = 1000, UavShift = 2000, TextureShift = 3000;
    private const int MaxTable = 16;
    private enum Kind { Constant, Texture, Array, Cube, Buffer, Table }
    // Managed.hlsli: Textures t0, TexturesCube t8192, Textures3D t9216, Buffers t25600, all in space6.
    private static readonly int[] ManagedRegisters = [0, 8192, 9216, 25600];
    private readonly record struct Slot(Kind Kind, int Index, VkDescriptorType Type, int Count = 1);

    private sealed class Program
    {
        internal string Name;
        internal Task Compiled;
        internal string Unsupported;
        internal Slot[] Slots;
        // Tables too large for push descriptors (local shadows 288, cubes 528), in core's per-frame table set.
        // A pass that needs more push descriptors than the device has (water shading) puts all its textures there.
        internal Slot[] Tables;
        internal VkDescriptorSetLayout TableLayout;
        internal int Descriptors;
        internal VkDescriptorSetLayout Set;
        internal VkPipelineLayout Layout;
        internal VkShaderModule Fragment;
        // One per set of attachment formats: switching FSR to DLSS changes targets.
        internal readonly List<(VkFormat[] Colors, VkFormat Depth, VkPipeline Handle)> Pipelines = [];
        internal readonly PassCreation Creation = new();
        internal bool Compared, ReportedMismatch;
        internal ulong Draws, NextCompare;
        internal int Retries;
    }

    private readonly Vkd3dInterop _interop;
    private readonly VkDevice _device;
    private readonly VkDeviceApi _api;
    private readonly VkInstanceApi _instanceApi;
    private readonly VkPhysicalDevice _physical;
    private readonly VulkanResourceBindings _resources;
    private readonly bool _descriptorBuffer;
    private readonly uint _maxPushDescriptors;
    private readonly delegate* unmanaged<VkCommandBuffer, VkPipelineBindPoint, VkPipelineLayout, uint, uint,
        VkWriteDescriptorSet*, void> _push;
    private readonly Dictionary<GraphicsPSO, Program> _programs = new(ReferenceEqualityComparer.Instance);
    private readonly VkBindless _bindless;
    private readonly bool _compare = Environment.GetEnvironmentVariable("SE2VK_SCREEN_QUAD_COMPARE") is "1" or "repeat";
    // Compare once a pass has run long enough for the world to be loaded and its inputs to be steady.
    private readonly ulong _compareAfter = ulong.TryParse(Environment.GetEnvironmentVariable("SE2VK_SCREEN_QUAD_COMPARE_AFTER"), out ulong f) ? f : 1500;
    private ShaderIncludeTree _tree;
    private Dictionary<string, string> _files;
    private VkShaderModule _vertex;

    internal NativeScreenQuadPass(ID3D12Device device)
    {
        Check(Vulkan.vkInitialize(), "initialize Vulkan");
        _interop = new Vkd3dInterop(device);
        try
        {
            var (instance, physical, native) = _interop.GetHandles();
            _device = native;
            _instanceApi = new VkInstanceApi(instance);
            _physical = physical;
            _api = new VkDeviceApi(_instanceApi, native);
            fixed (byte* name = "vkCmdPushDescriptorSetKHR\0"u8)
                _push = (delegate* unmanaged<VkCommandBuffer, VkPipelineBindPoint, VkPipelineLayout, uint, uint,
                    VkWriteDescriptorSet*, void>)_instanceApi.vkGetDeviceProcAddr(native, name).Value;
            var (buffers, push) = _interop.GetDescriptorBufferMode();
            _descriptorBuffer = buffers;
            var descriptorProperties = new VkPhysicalDeviceDescriptorBufferPropertiesEXT();
            var pushProperties = new VkPhysicalDevicePushDescriptorProperties { pNext = buffers ? &descriptorProperties : null };
            var properties = new VkPhysicalDeviceProperties2 { pNext = &pushProperties };
            _instanceApi.vkGetPhysicalDeviceProperties2(physical, &properties);
            if (_push == null || (buffers && (!push || !descriptorProperties.bufferlessPushDescriptors)))
                throw new NotSupportedException("Screen quads require bufferless Vulkan push descriptors.");
            _maxPushDescriptors = pushProperties.maxPushDescriptors;
            _resources = new VulkanResourceBindings(_interop, _api, _device, properties.properties.limits);
            _bindless = VkGameDevice.Current.Bindless;
            string root = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../VRage/GameData/Engine/Shaders"));
            _tree = new ShaderIncludeTree(root);
            _files = Directory.EnumerateFiles(_tree.Root, "*.hlsl", SearchOption.AllDirectories)
                .ToDictionary(file => Path.GetRelativePath(_tree.Root, file), StringComparer.OrdinalIgnoreCase);
            _vertex = Compile("ScreenSpaceVertexShader.hlsl", "__VertexShader", ShaderStage.Vertex, [], ["-fvk-invert-y"], out _);
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    internal bool TryDraw(ID3D12GraphicsCommandList native, DirectCommandList list, in GraphicsState state,
        NativeScreenQuadPatch.Info info)
    {
        if (!_programs.TryGetValue(state.PSO, out var program))
        {
            _programs[state.PSO] = program = new Program { Name = info.Name };
            var started = program;
            program.Compiled = Task.Run(() => Build(started, info));
        }
        // Material quads take 1 to 2.5 s each and draw every frame, so skip them until they are ready.
        // The other passes wait, because some draw only once.
        if (!program.Compiled.IsCompleted && info.Name.StartsWith("Material "))
            return false;
        program.Compiled.Wait();
        if (program.Unsupported != null)
            return false;

        ref var targets = ref list._requestedRenderTargets;
        var description = info.Description;
        var depthState = CoreSystems.DepthStencilStates.GetD3D(description.DepthStencilState);
        bool useDepth = (bool)depthState.DepthEnable || (bool)depthState.StencilEnable;
        var depthView = useDepth ? list._requestedDepthStencil : null;
        if (targets.Count != description.RenderTargetFormats.Length || (useDepth && depthView == null) ||
            (targets.Count == 0 && depthView == null))
            return Reject(program, $"{targets.Count} bound targets for {description.RenderTargetFormats.Length} formats");

        var views = new VulkanResourceBindings.ViewLifetime(_api, _device);
        bool handedOff = false;
        try
        {
            int count = targets.Count;
            var colors = stackalloc VkRenderingAttachmentInfo[Math.Max(count, 1)];
            var formats = new VkFormat[count];
            var outputs = _compare ? new (VkImage Image, uint Mip, uint Layer)[count] : null;
            for (int i = 0; i < count; i++)
            {
                var target = targets[i];
                var resource = target.AutoResourceState?.D3DResource;
                if (resource == null || !TryColor(views, target, resource, out colors[i], out var image, out formats[i],
                        out uint mip, out uint layer))
                    return Reject(program, $"render target {target.Name} ({target.Format}) has no Vulkan view");
                if (outputs != null)
                    outputs[i] = (image, mip, layer);
            }

            var depth = new VkRenderingAttachmentInfo();
            VkFormat depthFormat = VkFormat.Undefined;
            bool hasStencil = false;
            VkImage depthImage = default;
            if (depthView != null && !TryDepth(views, depthView, depthState, out depth, out depthImage, out depthFormat, out hasStencil))
                return Reject(program, $"depth target {depthView.Name} ({depthView.Format}) has no Vulkan view");

            var pipeline = program.Pipelines.Find(p => p.Depth == depthFormat && p.Colors.AsSpan().SequenceEqual(formats)).Handle;
            if (pipeline.Handle == 0)
            {
                if (program.Creation.Try<object>(() => CreatePipeline(program, formats, depthFormat, description, depthState, hasStencil)) is not VkPipeline created)
                    return false;
                pipeline = created;
                program.Pipelines.Add((formats, depthFormat, pipeline));
            }

            int slots = program.Slots.Length;
            var buffers = stackalloc VkDescriptorBufferInfo[Math.Max(program.Descriptors, 1)];
            var images = stackalloc VkDescriptorImageInfo[Math.Max(program.Descriptors, 1)];
            var writes = stackalloc VkWriteDescriptorSet[Math.Max(slots, 1)];
            for (int i = 0, at = 0; i < slots; at += program.Slots[i].Count, i++)
            {
                var slot = program.Slots[i];
                writes[i] = new VkWriteDescriptorSet
                {
                    dstBinding = (uint)i, descriptorCount = (uint)slot.Count, descriptorType = slot.Type,
                    pBufferInfo = buffers + at, pImageInfo = images + at,
                };
                if (Fill(views, slot, list._requestedRootParameters[slot.Index].Item2, buffers + at, images + at) is { } error)
                    return Reject(program, error);
            }
            VkTableSet table = default;
            if (program.Tables.Length > 0 && !_bindless.TryTable(program.TableLayout, out table))
                return Reject(program, "this frame's table space is full");
            int largest = 1;
            foreach (var slot in program.Tables)
                largest = Math.Max(largest, slot.Count);
            var entries = stackalloc VkDescriptorImageInfo[largest];
            VkDescriptorBufferInfo unused;
            for (int j = 0; j < program.Tables.Length; j++)
            {
                var slot = program.Tables[j];
                if (Fill(views, slot, list._requestedRootParameters[slot.Index].Item2, &unused, entries) is { } error)
                    return Reject(program, error);
                for (int k = 0; k < slot.Count; k++)
                    if (entries[k].imageView.Handle != 0)
                        table.Write((uint)j, (uint)k, entries[k]);
            }
            CoreSystems.GPUResourcePool.DelayedDisposeNonpooled(views);
            handedOff = true;

            Vector2I size = count > 0 ? targets[0].Resolution : depthView.Resolution;
            var viewport = state.Viewport ?? new Viewport(size.X, size.Y);
            var scissor = state.ScissorRect ?? new Rectangle(0, 0, size.X, size.Y);
            var area = Rectangle.Intersect(new Rectangle(0, 0, size.X, size.Y), scissor);
            if (area.Width <= 0 || area.Height <= 0)
                return true;

            ScreenQuadParity[] parity = [];
            bool depthOutput = count == 0 && depth.storeOp == VkAttachmentStoreOp.Store;
            if (_compare && !program.Compared && (count > 0 || depthOutput) && program.Draws >= Math.Max(_compareAfter, program.NextCompare))
            {
                program.Compared = true;
                // A compare where the native draw changed nothing proves nothing, so try a later frame (up to 20 times).
                Action unchanged = () =>
                {
                    if (++program.Retries >= 20)
                        return;
                    program.NextCompare = program.Draws + 300;
                    program.Compared = false;
                };
                bool stencilOnly = hasStencil && depthState.DepthWriteMask == DepthWriteMask.Zero && depthState.StencilWriteMask != 0;
                string label = $"{program.Name} (draw {program.Draws + 1})";
                parity = new ScreenQuadParity[Math.Max(count, 1)];
                for (int i = 0; i < count; i++)
                    parity[i] = new ScreenQuadParity(_api, _device, _instanceApi, _physical, count > 1 ? $"{label} target {i}" : label,
                        outputs[i].Image, formats[i], (uint)size.X, (uint)size.Y, colors[i].imageLayout, outputs[i].Mip, outputs[i].Layer,
                        false, i == 0 ? unchanged : null);
                if (count == 0)
                    parity[0] = new ScreenQuadParity(_api, _device, _instanceApi, _physical, label, depthImage,
                        depthFormat, (uint)size.X, (uint)size.Y, depth.imageLayout, 0, 0, stencilOnly, unchanged);
                var background = _interop.Begin(native);
                foreach (var output in parity)
                    output.Background(background, restore: false);
                End(native);
                native.DrawInstanced(4, 1, 0, 0);
            }

            VkCommandBuffer commands = _interop.Begin(native);
            foreach (var output in parity)
            {
                output.Capture(commands, afterNative: false);
                output.Background(commands, restore: true);
            }
            var rendering = new VkRenderingInfo
            {
                renderArea = new VkRect2D(0, 0, (uint)size.X, (uint)size.Y), layerCount = 1,
                colorAttachmentCount = (uint)count, pColorAttachments = count > 0 ? colors : null,
                pDepthAttachment = depthView != null ? &depth : null,
                pStencilAttachment = hasStencil ? &depth : null,
            };
            var vkViewport = new VkViewport(viewport.X, viewport.Y, viewport.Width, viewport.Height, viewport.MinDepth, viewport.MaxDepth);
            var vkScissor = new VkRect2D(area.X, area.Y, (uint)area.Width, (uint)area.Height);
            var factor = list._requestedBlendFactor ?? new Color4(1, 1, 1, 1);
            var blend = stackalloc float[] { factor.R, factor.G, factor.B, factor.A };
            // Without D3D12, VkStandalone.ResourceBarrier records Render12's own state changes, which leaves only the order of draws to the same target.
            bool tracked = VkStandalone.Enabled;
            if (tracked)
                AttachmentBarrier(commands);
            else
                Barrier(commands, before: true);
            _api.vkCmdBeginRendering(commands, &rendering);
            _api.vkCmdBindPipeline(commands, VkPipelineBindPoint.Graphics, pipeline);
            if (slots > 0)
                _push(commands, VkPipelineBindPoint.Graphics, program.Layout, 0, (uint)slots, writes);
            _bindless.Bind(commands, VkPipelineBindPoint.Graphics, program.Layout);
            if (program.Tables.Length > 0)
                _bindless.BindTable(commands, VkPipelineBindPoint.Graphics, program.Layout, VkRootBinder.TableSet, table);
            _api.vkCmdSetViewport(commands, 0, 1, &vkViewport);
            _api.vkCmdSetScissor(commands, 0, 1, &vkScissor);
            _api.vkCmdSetBlendConstants(commands, blend);
            _api.vkCmdSetStencilReference(commands, VkStencilFaceFlags.FrontAndBack, (uint)list._stencilRef);
            _api.vkCmdDraw(commands, 4, 1, 0, 0);
            _api.vkCmdEndRendering(commands);
            if (!tracked || parity.Length > 0)
                Barrier(commands, before: false);
            foreach (var output in parity)
                output.Capture(commands, afterNative: true);
            End(native);
            _bindless.Restore(native);
            if (++program.Draws is 1 or 1000 or 100000)
                Plugin.Log($"Native Vulkan screen quad {program.Name}: {program.Draws} draws, {count} targets, " +
                    $"{slots} descriptors, depth {depthFormat}, {size.X}×{size.Y}.");
            return true;
        }
        finally
        {
            if (!handedOff)
                views.GPUDispose();
        }
    }

    private string Fill(VulkanResourceBindings.ViewLifetime views, Slot slot, ComputeCommandList.RootElementValue value,
        VkDescriptorBufferInfo* buffer, VkDescriptorImageInfo* image)
    {
        // vkd3d-proton requires robustness2 nullDescriptor, so empty nullable bindings stay VK_NULL_HANDLE like D3D12 null descriptors.
        *buffer = new VkDescriptorBufferInfo { range = Vulkan.VK_WHOLE_SIZE };
        *image = default;
        object bound = value.Object;
        switch (slot.Kind)
        {
            case Kind.Constant:
                if (value.TransientConstantBuffer is { } transient)
                    return _resources.TryUniform(CoreSystems.BindableBuffers._transientConstantBufferMemory, transient, out *buffer)
                        ? null : $"transient constant buffer {transient.Name} at root {slot.Index} is not addressable";
                return bound switch
                {
                    null => null,
                    PersistentConstantBuffer constant when _resources.TryUniform(constant, out *buffer) => null,
                    // A GPU-written buffer bound as a CBV (area and capsule light lists), as in VkRootBinder.
                    IRWStructuredBufferView written when _resources.TryStorage(written.D3DResource, written.ByteOffset,
                            Math.Min((ulong)written.Stride * (ulong)written.ElementCount, VkGameDevice.Current.Limits.maxUniformBufferRange), out *buffer) &&
                        buffer->offset % VkGameDevice.Current.Limits.minUniformBufferOffsetAlignment == 0 => null,
                    _ => $"constant buffer at root {slot.Index} is {bound.GetType().Name}",
                };
            case Kind.Buffer:
                switch (bound)
                {
                    case null:
                        return null;
                    case GameVulkanStorageBuffer native:
                        *buffer = native.Descriptor;
                        return null;
                    case IStructuredBufferView view:
                        var (resource, offset) = view.D3DResourceExt;
                        return offset >= 0 && _resources.TryStorage(resource, (ulong)offset, (ulong)view.Stride * (ulong)view.ElementCount, out *buffer)
                            ? null : $"structured buffer {view.Name} at root {slot.Index} is not addressable";
                    default:
                        return $"buffer at root {slot.Index} is {bound.GetType().Name}";
                }
            case Kind.Texture:
                return bound is null || bound is ITexture2DView texture && Sample(views, texture.D3DResource, texture.D3DSRVDescription,
                    texture.AutoResourceState, image) ? null : $"texture at root {slot.Index} has no Vulkan view";
            case Kind.Array:
                return bound is null || bound is ITexture2DArrayView array && SampleArray(views, array, image)
                    ? null : $"array texture at root {slot.Index} ({bound.GetType().Name}) has no Vulkan view";
            case Kind.Cube:
                return bound is null || bound is ITextureCubeView cube && Sample(views, cube.D3DResource, cube.D3DSRVDescription,
                    cube.AutoResourceState, image) ? null : $"cube texture at root {slot.Index} has no Vulkan view";
            case Kind.Table:
                new Span<VkDescriptorImageInfo>(image, slot.Count).Clear();
                int filled = bound switch { Texture2DTable t => t.DescriptorCount, TextureCubeTable t => t.DescriptorCount, _ => 0 };
                for (int k = 0; k < Math.Min(slot.Count, filled); k++)
                    if (!TableEntry(views, bound, k, image + k))
                        return $"table entry {k} at root {slot.Index} ({bound?.GetType().Name ?? "empty"}) has no Vulkan view";
                return null;
            default:
                return $"unknown binding kind {slot.Kind}";
        }
    }

    // An empty entry stays a null descriptor.
    private bool TableEntry(VulkanResourceBindings.ViewLifetime views, object bound, int k, VkDescriptorImageInfo* image) => bound switch
    {
        Texture2DTable table => table[k] is not { } entry ||
            Sample(views, entry.D3DResource, entry.D3DSRVDescription, entry.AutoResourceState, image),
        TextureCubeTable table => table[k] is not { } entry ||
            Sample(views, entry.D3DResource, entry.D3DSRVDescription, entry.AutoResourceState, image),
        _ => false,
    };

    // ITexture2DArrayView exposes no resource or SRV, so rebuild the whole-array SRV each implementation creates.
    private bool SampleArray(VulkanResourceBindings.ViewLifetime views, ITexture2DArrayView array, VkDescriptorImageInfo* info)
    {
        var resource = array switch
        {
            ResizableRenderTargetArrayTexture t => t.D3DResource,
            RWTexture2DArray t => t.D3DResource,
            RenderTargetTextureArray t => t.D3DResource,
            _ => null,
        };
        if (resource == null || resource.NativePointer == 0)
            return false;
        var srv = new ShaderResourceViewDescription
        {
            Format = array.Format, ViewDimension = ShaderResourceViewDimension.Texture2DArray,
            Shader4ComponentMapping = ShaderComponentMapping.Default,
            Texture2DArray = new Texture2DArrayShaderResourceView
            {
                MipLevels = uint.MaxValue, ArraySize = Vkd3dInterop.GetDescription(resource).DepthOrArraySize,
            },
        };
        return Sample(views, resource, srv, array.AutoResourceState, info);
    }

    // Stencil SRVs read plane 1 of a depth-stencil resource, which Vulkan exposes as the stencil aspect of the same image.
    private bool SampleStencil(VulkanResourceBindings.ViewLifetime views, ID3D12Resource resource, ShaderResourceViewDescription srv,
        ResourceStates state, VkDescriptorImageInfo* info)
    {
        if (resource == null || resource.NativePointer == 0 || srv.Texture2D.PlaneSlice != 1 ||
            srv.Shader4ComponentMapping != ShaderComponentMapping.Default)
            return false;
        var desc = Vkd3dInterop.GetDescription(resource);
        uint mip = srv.Texture2D.MostDetailedMip;
        var image = _interop.GetImage(resource, state, out var layout, out var nativeFormat);
        if (image.Handle == 0 || nativeFormat is not (VkFormat.D24UnormS8Uint or VkFormat.D32SfloatS8Uint) ||
            desc.DepthOrArraySize != 1 || mip >= desc.MipLevels || layout is not (VkImageLayout.DepthStencilReadOnlyOptimal or
                VkImageLayout.StencilReadOnlyOptimal or VkImageLayout.General))
            return false;
        var create = new VkImageViewCreateInfo
        {
            image = image, viewType = VkImageViewType.Image2D, format = nativeFormat,
            // D3D returns stencil in G of X24_G8/X32_G8X24 SRVs, Vulkan's stencil aspect returns it in R.
            components = new VkComponentMapping(VkComponentSwizzle.Zero, VkComponentSwizzle.R, VkComponentSwizzle.Zero,
                VkComponentSwizzle.One),
            subresourceRange = new VkImageSubresourceRange(VkImageAspectFlags.Stencil, mip, 1, 0, 1),
        };
        var view = views.Get(create, VkImageUsageFlags.Sampled, resource);
        *info = new VkDescriptorImageInfo { imageView = view, imageLayout = layout };
        return true;
    }

    private bool Sample(VulkanResourceBindings.ViewLifetime views, ID3D12Resource resource, ShaderResourceViewDescription srv,
        Keen.VRage.Render12.Resources.StateResolver.AutoResourceState tracked, VkDescriptorImageInfo* info)
    {
        var state = tracked?.CurrentState ?? ResourceStates.AllShaderResource;
        bool cube = srv.ViewDimension == ShaderResourceViewDimension.TextureCube;
        if (srv.ViewDimension == ShaderResourceViewDimension.Texture2D &&
            srv.Format is Format.X24_Typeless_G8_UInt or Format.X32_Typeless_G8X24_UInt)
            return SampleStencil(views, resource, srv, state, info);
        if (!cube && srv.ViewDimension != ShaderResourceViewDimension.Texture2DArray)
            return _resources.TrySample(views, resource, srv, state, out *info);
        if (resource == null || resource.NativePointer == 0 || srv.Shader4ComponentMapping != ShaderComponentMapping.Default ||
            !cube && (srv.Texture2DArray.PlaneSlice != 0 || srv.Texture2DArray.ResourceMinLODClamp != 0))
            return false;
        var desc = Vkd3dInterop.GetDescription(resource);
        var image = _interop.GetImage(resource, state, out var layout, out var nativeFormat);
        var format = VulkanResourceBindings.FormatForView(srv.Format, nativeFormat);
        var (mip, levels, first, layers) = cube
            ? (srv.TextureCube.MostDetailedMip, srv.TextureCube.MipLevels, 0u, 6u)
            : (srv.Texture2DArray.MostDetailedMip, srv.Texture2DArray.MipLevels, srv.Texture2DArray.FirstArraySlice,
                srv.Texture2DArray.ArraySize);
        if (image.Handle == 0 || format == VkFormat.Undefined || desc.Dimension != ResourceDimension.Texture2D ||
            desc.SampleDescription.Count != 1 || (cube ? desc.DepthOrArraySize != 6 : layers == 0 ||
                first + layers > desc.DepthOrArraySize) || mip >= desc.MipLevels ||
            layout is not (VkImageLayout.ShaderReadOnlyOptimal or VkImageLayout.General))
            return false;
        var create = new VkImageViewCreateInfo
        {
            image = image, viewType = cube ? VkImageViewType.ImageCube : VkImageViewType.Image2DArray,
            format = format, subresourceRange = new VkImageSubresourceRange(VkImageAspectFlags.Color, mip,
                Math.Min(levels, (uint)desc.MipLevels - mip), first, layers),
        };
        var view = views.Get(create, VkImageUsageFlags.Sampled, resource);
        *info = new VkDescriptorImageInfo { imageView = view, imageLayout = layout };
        return true;
    }

    private static bool Reject(Program program, string reason)
    {
        if (!program.ReportedMismatch)
        {
            program.ReportedMismatch = true;
            Plugin.Log($"Screen quad {program.Name} falls back to Render12: {reason}.");
        }
        return false;
    }

    private static bool IsSimple(ID3D12Resource resource)
    {
        var desc = Vkd3dInterop.GetDescription(resource);
        return desc.Dimension == ResourceDimension.Texture2D && desc.DepthOrArraySize == 1 && desc.MipLevels == 1;
    }

    // Cube faces, face mips and array slices carry their RTV subresource in the SRV of the same view object.
    private bool TryColor(VulkanResourceBindings.ViewLifetime views, IRenderTargetView target, ID3D12Resource resource,
        out VkRenderingAttachmentInfo attachment, out VkImage image, out VkFormat format, out uint mip, out uint layer)
    {
        attachment = default;
        image = default;
        format = VkFormat.Undefined;
        mip = layer = 0;
        var desc = Vkd3dInterop.GetDescription(resource);
        if (desc.Dimension != ResourceDimension.Texture2D || desc.SampleDescription.Count != 1)
            return false;
        if (!IsSimple(resource))
        {
            if (target is not ITexture2DView view)
                return false;
            var srv = view.D3DSRVDescription;
            if (srv.ViewDimension == ShaderResourceViewDimension.Texture2DArray && srv.Texture2DArray.ArraySize == 1)
                (mip, layer) = (srv.Texture2DArray.MostDetailedMip, srv.Texture2DArray.FirstArraySlice);
            else if (srv.ViewDimension == ShaderResourceViewDimension.Texture2D && desc.DepthOrArraySize == 1)
                mip = srv.Texture2D.MostDetailedMip;
            else
                return false;
            // The SRV only stands in for the RTV when it names the mip the target's resolution belongs to.
            if (mip >= desc.MipLevels || layer >= desc.DepthOrArraySize ||
                target.Resolution.X != Math.Max(1, (int)(desc.Width >> (int)mip)) ||
                target.Resolution.Y != Math.Max(1, (int)(desc.Height >> (int)mip)))
                return false;
        }
        image = _interop.GetImage(resource, ResourceStates.RenderTarget, out var layout, out var nativeFormat);
        format = VulkanResourceBindings.FormatForView(target.Format, nativeFormat);
        if (image.Handle == 0 || format == VkFormat.Undefined ||
            layout is not (VkImageLayout.ColorAttachmentOptimal or VkImageLayout.General))
            return false;
        var create = new VkImageViewCreateInfo
        {
            image = image, viewType = VkImageViewType.Image2D, format = format,
            subresourceRange = new VkImageSubresourceRange(VkImageAspectFlags.Color, mip, 1, layer, 1),
        };
        var imageView = views.Get(create, VkImageUsageFlags.ColorAttachment, resource);
        attachment = new VkRenderingAttachmentInfo
        {
            imageView = imageView, imageLayout = layout, loadOp = VkAttachmentLoadOp.Load, storeOp = VkAttachmentStoreOp.Store,
        };
        return true;
    }

    private bool TryDepth(VulkanResourceBindings.ViewLifetime views, IDepthStencilView view, DepthStencilDescription state,
        out VkRenderingAttachmentInfo attachment, out VkImage image, out VkFormat format, out bool hasStencil)
    {
        attachment = default;
        image = default;
        format = VkFormat.Undefined;
        hasStencil = false;
        var resource = view.AutoResourceState?.D3DResource;
        if (resource == null || !IsSimple(resource))
            return false;
        image = _interop.GetImage(resource, view.D3DRequiredState, out var layout, out format);
        hasStencil = format is VkFormat.D32SfloatS8Uint or VkFormat.D24UnormS8Uint or VkFormat.D16UnormS8Uint;
        if (image.Handle == 0 || format is not (VkFormat.D32Sfloat or VkFormat.D16Unorm or VkFormat.X8D24UnormPack32) && !hasStencil)
            return false;
        var create = new VkImageViewCreateInfo
        {
            image = image, viewType = VkImageViewType.Image2D, format = format,
            subresourceRange = new VkImageSubresourceRange(
                VkImageAspectFlags.Depth | (hasStencil ? VkImageAspectFlags.Stencil : 0), 0, 1, 0, 1),
        };
        var imageView = views.Get(create, VkImageUsageFlags.DepthStencilAttachment, resource);
        bool readOnly = layout is VkImageLayout.DepthStencilReadOnlyOptimal or VkImageLayout.DepthReadOnlyOptimal;
        attachment = new VkRenderingAttachmentInfo
        {
            imageView = imageView, imageLayout = layout, loadOp = VkAttachmentLoadOp.Load,
            storeOp = readOnly ? VkAttachmentStoreOp.None : VkAttachmentStoreOp.Store,
        };
        return true;
    }

    private void End(ID3D12GraphicsCommandList native)
    {
        int status = _interop.End(native);
        if (status < 0)
            Plugin.Log($"Ending Vulkan screen-quad interop returned 0x{status:X8}.");
    }

    private void Build(Program program, NativeScreenQuadPatch.Info info)
    {
        try
        {
            var pixel = info.Description.PixelShader;
            string file = pixel.Handle.RelativePath.Replace('\\', '/');
            var defines = (pixel.Defines ?? []).Select(d => (d.Name, string.IsNullOrEmpty(d.Value) ? null : d.Value)).ToArray();
            program.Fragment = Compile(file, "__PixelShader", ShaderStage.Pixel, defines, ["-fvk-use-dx-position-w"], out var spirv);
            var parameters = info.Root.RootParameters;
            var slots = new List<Slot>();
            var tables = new List<Slot>();
            string unsupported = null;
            bool managed = parameters.Any(p => p.Type == RenderRootParameterType.SRVManaged && p.Space == 6);
            bool spill = false;
            (uint, int) Assign(int space, int register, int shift)
            {
                if (shift == SamplerShift && space == 0 && register < 10)
                    return (VkBindless.SamplerSet, (int)VkBindless.StaticSamplerBinding + register);
                if (shift == SamplerShift && space == 1 && register < 3)
                    return (VkBindless.SamplerSet, (int)VkBindless.DynamicSamplerBinding + register);
                if (shift == TextureShift && space == 6 && managed && Array.IndexOf(ManagedRegisters, register) is var range and >= 0)
                    return (VkBindless.ResourceSet, range);
                Slot? slot = shift is 0 or TextureShift ? FindRoot(parameters, space, register, shift == 0) : null;
                if (slot == null)
                {
                    var match = parameters.Where(p => p.Space == space && p.InitialRegister == register &&
                            (p.Type is RenderRootParameterType.IConstantBufferView or RenderRootParameterType.Constant32Bit) == (shift == 0))
                        .Select(p => $" (root {p.Type}, {p.DescriptorCount} descriptors)").FirstOrDefault();
                    unsupported ??= $"shader resource {"bsut"[shift / 1000]}{register} space{space} has no supported root binding{match}";
                    return (0, 0);
                }
                if (slot.Value.Count > MaxTable || spill && slot.Value.Type == VkDescriptorType.SampledImage)
                {
                    tables.Add(slot.Value);
                    return (VkRootBinder.TableSet, tables.Count - 1);
                }
                slots.Add(slot.Value);
                return (0, slots.Count - 1);
            }
            var unmapped = spirv.AsSpan().ToArray();
            Remap(spirv, Assign);
            if (slots.Sum(slot => slot.Count) > _maxPushDescriptors)
            {
                spill = true;
                slots.Clear();
                tables.Clear();
                spirv = unmapped;
                Remap(spirv, Assign);
            }
            int descriptors = slots.Sum(slot => slot.Count);
            if (unsupported == null && descriptors > _maxPushDescriptors)
                unsupported = $"{descriptors} descriptors exceed {_maxPushDescriptors} push descriptors";
            if (unsupported != null)
            {
                program.Unsupported = unsupported;
                Plugin.Log($"Screen quad {info.Name} stays on Render12: {unsupported}.");
                return;
            }
            program.Slots = slots.ToArray();
            program.Tables = tables.ToArray();
            program.Descriptors = descriptors;
            fixed (uint* code = MemoryMarshal.Cast<byte, uint>(spirv))
            {
                _api.vkDestroyShaderModule(_device, program.Fragment, null);
                var module = new VkShaderModuleCreateInfo { pCode = code, codeSize = (nuint)spirv.Length };
                Check(_api.vkCreateShaderModule(_device, &module, null, out program.Fragment), "create a screen-quad fragment module");
            }
            var bindings = stackalloc VkDescriptorSetLayoutBinding[Math.Max(slots.Count, 1)];
            for (int i = 0; i < slots.Count; i++)
                bindings[i] = new VkDescriptorSetLayoutBinding
                {
                    binding = (uint)i, descriptorType = slots[i].Type, descriptorCount = (uint)slots[i].Count,
                    stageFlags = VkShaderStageFlags.Fragment,
                };
            var set = new VkDescriptorSetLayoutCreateInfo
            {
                flags = VkDescriptorSetLayoutCreateFlags.PushDescriptor |
                    (_descriptorBuffer ? VkDescriptorSetLayoutCreateFlags.DescriptorBufferEXT : 0),
                bindingCount = (uint)slots.Count, pBindings = bindings,
            };
            Check(_api.vkCreateDescriptorSetLayout(_device, &set, null, out program.Set), "create a screen-quad descriptor layout");
            if (tables.Count > 0)
                program.TableLayout = _bindless.TableLayout(tables.Select((t, i) => new VkDescriptorSetLayoutBinding
                {
                    binding = (uint)i, descriptorType = t.Type, descriptorCount = (uint)t.Count, stageFlags = VkShaderStageFlags.Fragment,
                }).ToArray());
            var layoutSets = stackalloc[] { program.Set, _bindless.ResourceLayout, _bindless.SamplerLayout, program.TableLayout };
            var layout = new VkPipelineLayoutCreateInfo { setLayoutCount = tables.Count > 0 ? 4u : 3u, pSetLayouts = layoutSets };
            Check(_api.vkCreatePipelineLayout(_device, &layout, null, out program.Layout), "create a screen-quad pipeline layout");
            Plugin.Log($"Compiled native Vulkan screen quad {info.Name} ({file}) with {slots.Count} push slots and {tables.Count} table slots.");
        }
        catch (Exception error)
        {
            program.Unsupported = error.Message;
            Plugin.Log($"Screen quad {info.Name} stays on Render12: {error}");
        }
    }

    private static Slot? FindRoot(System.Collections.Immutable.ImmutableArray<Keen.VRage.Render12.Resources.RootSignature.RootParameter> parameters,
        int space, int register, bool constant)
    {
        for (int i = 0; i < parameters.Length; i++)
        {
            var p = parameters[i];
            if (p.Space != space || p.InitialRegister != register)
                continue;
            // b and t registers share numbers inside a space, so skip parameters of the other class.
            Slot? slot = constant
                ? p.Type == RenderRootParameterType.IConstantBufferView && p.DescriptorCount == 1
                    ? new Slot(Kind.Constant, i, VkDescriptorType.UniformBuffer) : null
                : p.Type switch
            {
                RenderRootParameterType.ITexture2DView => new Slot(Kind.Texture, i, VkDescriptorType.SampledImage),
                RenderRootParameterType.ITextureCubeView => new Slot(Kind.Cube, i, VkDescriptorType.SampledImage),
                RenderRootParameterType.ITexture2DArrayView => new Slot(Kind.Array, i, VkDescriptorType.SampledImage),
                RenderRootParameterType.IStructuredBufferView => new Slot(Kind.Buffer, i, VkDescriptorType.StorageBuffer),
                RenderRootParameterType.Texture2DTable or RenderRootParameterType.CubeTextureTable =>
                    new Slot(Kind.Table, i, VkDescriptorType.SampledImage, p.DescriptorCount),
                _ => null,
            };
            if (slot != null)
                return slot;
        }
        return null;
    }

    // Rewrites every DescriptorSet and Binding decoration to the set and binding that assign returns.
    private static void Remap(byte[] spirv, Func<int, int, int, (uint Set, int Binding)> assign)
    {
        var words = MemoryMarshal.Cast<byte, uint>(spirv.AsSpan());
        var sets = new Dictionary<uint, int>();
        var bindings = new Dictionary<uint, int>();
        for (int i = 5; i < words.Length;)
        {
            uint header = words[i];
            int length = (int)(header >> 16);
            if (length == 0 || length > words.Length - i)
                throw new InvalidOperationException("Invalid SPIR-V instruction size.");
            if ((header & 0xffff) == 71 && length >= 4) // OpDecorate target DescriptorSet(34) / Binding(33) value
            {
                if (words[i + 2] == 34) sets[words[i + 1]] = i + 3;
                else if (words[i + 2] == 33) bindings[words[i + 1]] = i + 3;
            }
            // GLSL.std.450 FClamp(43) to NClamp(81): HLSL saturate and clamp turn NaN into the lower bound, FClamp leaves it undefined.
            if ((header & 0xffff) == 12 && words[i + 4] == 43)
                words[i + 4] = 81;
            i += length;
        }
        foreach (var (target, at) in bindings.OrderBy(entry => entry.Key))
        {
            if (!sets.TryGetValue(target, out int setAt))
                throw new NotSupportedException("A SPIR-V binding has no descriptor set.");
            int binding = (int)words[at];
            int shift = binding >= TextureShift ? TextureShift : binding >= UavShift ? UavShift : binding >= SamplerShift ? SamplerShift : 0;
            (words[setAt], int remapped) = assign((int)words[setAt], binding - shift, shift);
            words[at] = (uint)remapped;
        }
    }

    private VkShaderModule Compile(string file, string entry, ShaderStage stage, (string, string)[] defines, string[] extra, out byte[] spirv)
    {
        if (!_files.TryGetValue(file, out string path))
            throw new FileNotFoundException($"Shader {file} is not in the staged shader tree.");
        string[] args =
        [
            "-spirv", "-fspv-target-env=vulkan1.3", "-fvk-use-dx-layout",
            "-fvk-b-shift", "0", "all", "-fvk-s-shift", SamplerShift.ToString(), "all",
            "-fvk-u-shift", UavShift.ToString(), "all", "-fvk-t-shift", TextureShift.ToString(), "all", ..extra,
        ];
        spirv = NativeCachePass.CompileCached(_tree.Root, Path.GetRelativePath(_tree.Root, path), entry, "6_1", defines, args, stage);
        fixed (byte* bytes = spirv)
        {
            var info = new VkShaderModuleCreateInfo { pCode = (uint*)bytes, codeSize = (nuint)spirv.Length };
            Check(_api.vkCreateShaderModule(_device, &info, null, out var module), "create a screen-quad shader module");
            return module;
        }
    }

    private VkPipeline CreatePipeline(Program program, VkFormat[] formats, VkFormat depth, GraphicsPSODescription description, DepthStencilDescription depthState, bool hasStencil)
    {
        var d3dBlend = CoreSystems.BlendStates.GetD3D(in description.BlendState);
        int count = formats.Length;
        var attachments = stackalloc VkPipelineColorBlendAttachmentState[Math.Max(count, 1)];
        for (int i = 0; i < count; i++)
        {
            var rt = d3dBlend.RenderTarget[d3dBlend.IndependentBlendEnable ? i : 0];
            attachments[i] = new VkPipelineColorBlendAttachmentState
            {
                blendEnable = (bool)rt.BlendEnable,
                srcColorBlendFactor = Factor(rt.SourceBlend), dstColorBlendFactor = Factor(rt.DestinationBlend), colorBlendOp = Op(rt.BlendOperation),
                srcAlphaBlendFactor = Factor(rt.SourceBlendAlpha), dstAlphaBlendFactor = Factor(rt.DestinationBlendAlpha), alphaBlendOp = Op(rt.BlendOperationAlpha),
                colorWriteMask = (VkColorComponentFlags)rt.RenderTargetWriteMask,
            };
        }
        var depthStencil = new VkPipelineDepthStencilStateCreateInfo
        {
            depthTestEnable = (bool)depthState.DepthEnable,
            depthWriteEnable = (bool)depthState.DepthEnable && depthState.DepthWriteMask == DepthWriteMask.All,
            depthCompareOp = Compare(depthState.DepthFunc),
            stencilTestEnable = (bool)depthState.StencilEnable && hasStencil,
            front = Stencil(depthState.FrontFace, depthState), back = Stencil(depthState.BackFace, depthState),
        };
        fixed (VkFormat* colors = formats)
        fixed (byte* vertex = "__VertexShader\0"u8, pixel = "__PixelShader\0"u8)
        {
            var stages = stackalloc VkPipelineShaderStageCreateInfo[]
            {
                new() { stage = VkShaderStageFlags.Vertex, module = _vertex, pName = vertex },
                new() { stage = VkShaderStageFlags.Fragment, module = program.Fragment, pName = pixel },
            };
            var rendering = new VkPipelineRenderingCreateInfo
            {
                colorAttachmentCount = (uint)count, pColorAttachmentFormats = colors,
                depthAttachmentFormat = depth, stencilAttachmentFormat = hasStencil ? depth : VkFormat.Undefined,
            };
            var input = new VkPipelineVertexInputStateCreateInfo();
            var assembly = new VkPipelineInputAssemblyStateCreateInfo { topology = VkPrimitiveTopology.TriangleStrip };
            var viewport = new VkPipelineViewportStateCreateInfo { viewportCount = 1, scissorCount = 1 };
            var raster = new VkPipelineRasterizationStateCreateInfo
            {
                polygonMode = VkPolygonMode.Fill, cullMode = VkCullModeFlags.None, frontFace = VkFrontFace.Clockwise, lineWidth = 1,
            };
            var samples = new VkPipelineMultisampleStateCreateInfo { rasterizationSamples = VkSampleCountFlags.Count1 };
            var blend = new VkPipelineColorBlendStateCreateInfo { attachmentCount = (uint)count, pAttachments = attachments };
            var dynamic = stackalloc VkDynamicState[]
            {
                VkDynamicState.Viewport, VkDynamicState.Scissor, VkDynamicState.BlendConstants, VkDynamicState.StencilReference,
            };
            var dynamics = new VkPipelineDynamicStateCreateInfo { dynamicStateCount = 4, pDynamicStates = dynamic };
            var info = new VkGraphicsPipelineCreateInfo
            {
                pNext = &rendering, layout = program.Layout, flags = _descriptorBuffer ? VkPipelineCreateFlags.DescriptorBufferEXT : 0,
                stageCount = 2, pStages = stages, pVertexInputState = &input, pInputAssemblyState = &assembly,
                pViewportState = &viewport, pRasterizationState = &raster, pMultisampleState = &samples,
                pDepthStencilState = &depthStencil, pColorBlendState = &blend, pDynamicState = &dynamics,
            };
            VkPipeline pipeline;
            Check(_api.vkCreateGraphicsPipelines(_device, default, 1, &info, null, &pipeline), $"create the {program.Name} pipeline");
            return pipeline;
        }
    }

    private static VkStencilOpState Stencil(DepthStencilOperationDescription face, DepthStencilDescription state) => new()
    {
        failOp = StencilOp(face.StencilFailOp), passOp = StencilOp(face.StencilPassOp),
        depthFailOp = StencilOp(face.StencilDepthFailOp), compareOp = Compare(face.StencilFunc),
        compareMask = state.StencilReadMask, writeMask = state.StencilWriteMask,
    };

    private static VkCompareOp Compare(ComparisonFunction function) => function switch
    {
        ComparisonFunction.Never => VkCompareOp.Never,
        ComparisonFunction.Less => VkCompareOp.Less,
        ComparisonFunction.Equal => VkCompareOp.Equal,
        ComparisonFunction.LessEqual => VkCompareOp.LessOrEqual,
        ComparisonFunction.Greater => VkCompareOp.Greater,
        ComparisonFunction.NotEqual => VkCompareOp.NotEqual,
        ComparisonFunction.GreaterEqual => VkCompareOp.GreaterOrEqual,
        _ => VkCompareOp.Always,
    };

    private static VkStencilOp StencilOp(StencilOperation op) => op switch
    {
        StencilOperation.Zero => VkStencilOp.Zero,
        StencilOperation.Replace => VkStencilOp.Replace,
        StencilOperation.IncrementSaturate => VkStencilOp.IncrementAndClamp,
        StencilOperation.DecrementSaturate => VkStencilOp.DecrementAndClamp,
        StencilOperation.Invert => VkStencilOp.Invert,
        StencilOperation.Increment => VkStencilOp.IncrementAndWrap,
        StencilOperation.Decrement => VkStencilOp.DecrementAndWrap,
        _ => VkStencilOp.Keep,
    };

    private static VkBlendFactor Factor(Blend factor) => factor switch
    {
        Blend.Zero => VkBlendFactor.Zero,
        Blend.One => VkBlendFactor.One,
        Blend.SourceColor => VkBlendFactor.SrcColor,
        Blend.InverseSourceColor => VkBlendFactor.OneMinusSrcColor,
        Blend.SourceAlpha => VkBlendFactor.SrcAlpha,
        Blend.InverseSourceAlpha => VkBlendFactor.OneMinusSrcAlpha,
        Blend.DestinationColor => VkBlendFactor.DstColor,
        Blend.InverseDestinationColor => VkBlendFactor.OneMinusDstColor,
        Blend.DestinationAlpha => VkBlendFactor.DstAlpha,
        Blend.InverseDestinationAlpha => VkBlendFactor.OneMinusDstAlpha,
        Blend.SourceAlphaSaturate => VkBlendFactor.SrcAlphaSaturate,
        Blend.BlendFactor => VkBlendFactor.ConstantColor,
        Blend.InverseBlendFactor => VkBlendFactor.OneMinusConstantColor,
        Blend.Source1Color => VkBlendFactor.Src1Color,
        Blend.InverseSource1Color => VkBlendFactor.OneMinusSrc1Color,
        Blend.Source1Alpha => VkBlendFactor.Src1Alpha,
        Blend.InverseSource1Alpha => VkBlendFactor.OneMinusSrc1Alpha,
        _ => throw new NotSupportedException($"Unsupported blend factor {factor}."),
    };

    private static VkBlendOp Op(BlendOperation op) => op switch
    {
        BlendOperation.Add => VkBlendOp.Add,
        BlendOperation.Subtract => VkBlendOp.Subtract,
        BlendOperation.RevSubtract => VkBlendOp.ReverseSubtract,
        BlendOperation.Min => VkBlendOp.Min,
        BlendOperation.Max => VkBlendOp.Max,
        _ => throw new NotSupportedException($"Unsupported blend operation {op}."),
    };

    private void AttachmentBarrier(VkCommandBuffer commands)
    {
        const VkPipelineStageFlags2 stages = VkPipelineStageFlags2.ColorAttachmentOutput |
            VkPipelineStageFlags2.EarlyFragmentTests | VkPipelineStageFlags2.LateFragmentTests;
        const VkAccessFlags2 writes = VkAccessFlags2.ColorAttachmentWrite | VkAccessFlags2.DepthStencilAttachmentWrite;
        var barrier = new VkMemoryBarrier2
        {
            srcStageMask = stages, srcAccessMask = writes, dstStageMask = stages,
            dstAccessMask = writes | VkAccessFlags2.ColorAttachmentRead | VkAccessFlags2.DepthStencilAttachmentRead,
        };
        var dependency = new VkDependencyInfo { memoryBarrierCount = 1, pMemoryBarriers = &barrier };
        _api.vkCmdPipelineBarrier2(commands, &dependency);
    }

    private void Barrier(VkCommandBuffer commands, bool before)
    {
        const VkPipelineStageFlags2 raster = VkPipelineStageFlags2.FragmentShader | VkPipelineStageFlags2.EarlyFragmentTests |
            VkPipelineStageFlags2.LateFragmentTests | VkPipelineStageFlags2.ColorAttachmentOutput;
        const VkAccessFlags2 memory = VkAccessFlags2.MemoryRead | VkAccessFlags2.MemoryWrite;
        const VkAccessFlags2 writes = VkAccessFlags2.ColorAttachmentWrite | VkAccessFlags2.DepthStencilAttachmentWrite;
        var barrier = new VkMemoryBarrier2
        {
            srcStageMask = before ? VkPipelineStageFlags2.AllCommands : raster,
            dstStageMask = before ? raster : VkPipelineStageFlags2.AllCommands,
            srcAccessMask = before ? memory : writes,
            dstAccessMask = before ? VkAccessFlags2.UniformRead | VkAccessFlags2.ShaderSampledRead |
                VkAccessFlags2.ColorAttachmentRead | VkAccessFlags2.DepthStencilAttachmentRead | writes : memory,
        };
        var dependency = new VkDependencyInfo { memoryBarrierCount = 1, pMemoryBarriers = &barrier };
        _api.vkCmdPipelineBarrier2(commands, &dependency);
    }

    public void Dispose()
    {
        if (_api != null)
        {
            foreach (var program in _programs.Values)
            {
                program.Compiled.Wait();
                foreach (var pipeline in program.Pipelines)
                    _api.vkDestroyPipeline(_device, pipeline.Handle, null);
                _api.vkDestroyShaderModule(_device, program.Fragment, null);
                _api.vkDestroyPipelineLayout(_device, program.Layout, null);
                _api.vkDestroyDescriptorSetLayout(_device, program.Set, null);
            }
            _programs.Clear();
            _api.vkDestroyShaderModule(_device, _vertex, null);
        }
        _tree?.Dispose();
        _interop?.Dispose();
    }

    private static void Check(VkResult result, string operation)
    {
        if (result != VkResult.Success)
            throw new InvalidOperationException($"Could not {operation}: {result}.");
    }
}
