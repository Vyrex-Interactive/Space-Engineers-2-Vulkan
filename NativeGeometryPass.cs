using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Keen.VRage.Library.Mathematics;
using Keen.VRage.Render12.Core;
using Keen.VRage.Render12.Core.CommandLists;
using Keen.VRage.Render12.Resources.BindableBuffers;
using Keen.VRage.Render12.Resources.PipelineStates;
using Keen.VRage.Render12.Resources.Shaders;
using Keen.VRage.Render12.Resources.Views;
using SE2VK.Shaders;
using Vortice.Direct3D;
using Vortice.Direct3D12;
using Vortice.DXGI;
using Vortice.Mathematics;
using Vortice.Vulkan;

namespace SE2VK;

/// <summary>
/// Material geometry draws (GBuffer, depth, cascades) recorded in Vulkan. Render12 keeps culling, draw-command
/// generation and resource states; only the final ExecuteIndirect becomes vkCmdDrawIndexedIndirectCount with
/// pipelines compiled from the same HLSL. <see cref="VkRootBinder"/> binds the root parameters.
/// </summary>
internal sealed unsafe class NativeGeometryPass
{
    private sealed record Spirv(byte[] Vertex, byte[] Hull, byte[] Domain, byte[] Pixel);

    private sealed class Program(string name)
    {
        public readonly string Name = name;
        public readonly object Gate = new();
        public volatile string Unsupported;
        public Task<Spirv> Shaders;
        public VkRootBinder Binder;
        public int Roots, Pushes;
        public bool ReadsArguments;
        // One per set of attachment formats: switching FSR to DLSS takes a target away.
        public readonly List<(VkFormat[] Colors, VkFormat Depth, PipelineCreation<VkPipeline> Creation)> Pipelines = [];
        public long Draws, Comparing, Retries, NextCompare = -1;
    }

    private readonly VkGameDevice _core;
    private readonly VulkanResourceBindings _resources;
    private readonly ShaderIncludeTree _tree;
    private readonly Dictionary<string, string> _files;
    private readonly ConcurrentDictionary<GraphicsPSO, Program> _programs = new(ReferenceEqualityComparer.Instance);
    private readonly bool _compare = !VkStandalone.Enabled && Environment.GetEnvironmentVariable("SE2VK_GEOMETRY_COMPARE") == "1";
    private readonly long _compareAfter = long.TryParse(Environment.GetEnvironmentVariable("SE2VK_GEOMETRY_COMPARE_AFTER"), out long after) ? after : 200;
    private int _inFlight, _compared;
    private static readonly ConcurrentDictionary<(string, string), bool> Rejected = new();
    private readonly string[] _only = Environment.GetEnvironmentVariable("SE2VK_GEOMETRY_ONLY")?.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    internal NativeGeometryPass()
    {
        _core = VkGameDevice.Current;
        _resources = new VulkanResourceBindings(_core.Interop, _core.Api, _core.Device, _core.Limits);
        string root = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../VRage/GameData/Engine/Shaders"));
        _tree = new ShaderIncludeTree(root);
        _files = Directory.EnumerateFiles(_tree.Root, "*.hlsl", SearchOption.AllDirectories)
            .ToDictionary(file => Path.GetRelativePath(_tree.Root, file).Replace('\\', '/'), StringComparer.OrdinalIgnoreCase);
    }

    // Render12 draws these once and keeps the result. Without D3D12 nothing else draws them, so a skipped draw stays missing.
    private static bool Ready(Task task, NativeGeometryPatch.Info info)
    {
        if (VkStandalone.Enabled && info.Pass is "Depth" or "DepthShadowCube" or "DepthShadowMask" or "SurfelGeneration" or "FloraImpostorAtlasBake" && !task.IsCompleted)
        {
            long start = Stopwatch.GetTimestamp();
            Task.WaitAny(task);
            Plugin.Log($"Geometry {info.Name} waited {Stopwatch.GetElapsedTime(start).TotalMilliseconds:F0} ms.");
        }
        return task.IsCompleted;
    }

    internal bool TryDraw(ID3D12GraphicsCommandList native, DirectCommandList list, in GraphicsState state,
        NativeGeometryPatch.Info info, ID3D12CommandSignature signature, uint maxCount, ID3D12Resource arguments,
        ulong argumentOffset, ID3D12Resource count, ulong countOffset, NativeGeometryPatch.DrawArguments layout)
    {
        bool indexed = layout.Indexed;
        if (_only != null && !_only.Any(m => info.Name.Contains($" - {m} - ")))
            return false;
        var program = _programs.GetOrAdd(state.PSO, _ => Build(info));
        if (program.Unsupported != null || !Ready(program.Shaders, info))
            return false;
        if (program.Binder == null && !Finish(program, info))
            return false;

        var description = info.Description;
        ref var targets = ref list._requestedRenderTargets;
        var depthView = list._requestedDepthStencil;
        var depthState = CoreSystems.DepthStencilStates.GetD3D(description.DepthStencilState);
        // D3D12 drops writes to formats without a bound target (TerrainBlending without the FSR mask); the pipeline is made for the bound ones.
        if (targets.Count > description.RenderTargetFormats.Length || (targets.Count == 0 && depthView == null))
            return Reject(program, $"{targets.Count} bound targets for {description.RenderTargetFormats.Length} formats");
        if (indexed && list._requestedIndexBufferView == null)
            return Reject(program, "no index buffer");

        var views = new VulkanResourceBindings.ViewLifetime(_core.Api, _core.Device);
        bool handedOff = false;
        try
        {
            int colors = targets.Count;
            var attachments = stackalloc VkRenderingAttachmentInfo[Math.Max(colors, 1)];
            var formats = new VkFormat[colors];
            var rendered = new (VkImage, uint, VkFormat, VkImageLayout)[colors + (depthView != null ? 1 : 0)];
            var parityTargets = new List<GeometryParity.Target>(colors + 1);
            Vector2I size = colors > 0 ? targets[0].Resolution : depthView.Resolution;
            for (int i = 0; i < colors; i++)
            {
                var target = targets[i];
                var resource = target.AutoResourceState?.D3DResource;
                uint layer = 0;
                if (resource == null || !IsSlice(target, resource, out layer) || target.Resolution != size ||
                    !_resources.TryImage(views, resource, target.Format, ResourceStates.RenderTarget, 0, 1,
                        VkImageUsageFlags.ColorAttachment, out var view, layer: layer))
                    return Reject(program, $"render target {target.Name} ({target.Format}) has no simple Vulkan view");
                var image = _core.Interop.GetImage(resource, ResourceStates.RenderTarget, out _, out var nativeFormat);
                formats[i] = VulkanResourceBindings.FormatForView(target.Format, nativeFormat);
                attachments[i] = new VkRenderingAttachmentInfo
                {
                    imageView = view.imageView, imageLayout = view.imageLayout,
                    loadOp = VkAttachmentLoadOp.Load, storeOp = VkAttachmentStoreOp.Store,
                };
                rendered[i] = (image, layer, formats[i], view.imageLayout);
                parityTargets.Add(new(target.Name, image, view.imageLayout, nativeFormat, VkImageAspectFlags.Color, (uint)size.X, (uint)size.Y, layer));
            }

            var depth = new VkRenderingAttachmentInfo();
            VkFormat depthFormat = VkFormat.Undefined;
            bool stencil = false;
            if (depthView != null)
            {
                bool depthWrites = depthState.DepthEnable && depthState.DepthWriteMask == DepthWriteMask.All ||
                    depthState.StencilEnable && depthState.StencilWriteMask != 0;
                if (depthView.Resolution != size || !TryDepth(views, depthView, depthWrites, out depth, out var image, out uint layer, out depthFormat, out stencil))
                    return Reject(program, $"depth target {depthView.Name} ({depthView.Format}) has no Vulkan view");
                rendered[colors] = (image, layer, depthFormat, depth.imageLayout);
                parityTargets.Add(new(depthView.Name, image, depth.imageLayout, depthFormat,
                    VkImageAspectFlags.Depth | (stencil ? VkImageAspectFlags.Stencil : 0), (uint)size.X, (uint)size.Y, layer));
            }

            var indexView = indexed ? list._requestedIndexBufferView.D3DIndexBufferView : default;
            VkBuffer indexBuffer = default;
            ulong indexOffset = 0;
            if (indexed && (indexView.Format is not (Format.R16_UInt or Format.R32_UInt) ||
                !TryBuffer(list._requestedIndexBufferView.AutoResourceState?.D3DResource ??
                    (list._requestedIndexBufferView as IStructuredBufferView)?.D3DResourceExt.D3DResource, indexView.BufferLocation, out indexBuffer, out indexOffset)))
                return Reject(program, $"index buffer {indexView.Format} not addressable");
            var vertexView = info.PerVertex ? list._requestedVertexBufferViews[0].D3DVertexBufferView : default;
            VkBuffer vertexBuffer = default;
            ulong vertexOffset = 0;
            if (info.PerVertex && !TryBuffer(list._requestedVertexBufferViews[0].AutoResourceState?.D3DResource, vertexView.BufferLocation, out vertexBuffer, out vertexOffset))
                return Reject(program, "vertex buffer not addressable");
            // No argument buffer means the four-vertex quad of deferred texturing.
            ulong argumentBase = 0;
            var argumentBuffer = arguments == null ? default : _core.Interop.GetBuffer(arguments, out argumentBase);
            VkBuffer countBuffer = default;
            ulong countBase = 0;
            if (count != null)
                countBuffer = _core.Interop.GetBuffer(count, out countBase);
            if (arguments != null && argumentBuffer.Handle == 0 || (count != null && countBuffer.Handle == 0))
                return Reject(program, "indirect argument or count buffer has no Vulkan buffer");

            var values = stackalloc VkRootDescriptor[program.Roots];
            var outputs = _compare ? new List<VulkanComputeComparison.Output>() : null;
            if (!program.Binder.TryResolve(list, values, views, outputs, out var table))
                return program.Binder.LastFailure.Contains("table space") ? false : Reject(program, program.Binder.LastFailure);
            int argumentRoot = program.Roots - 1;
            if (program.ReadsArguments && !_resources.TryStorage(arguments, argumentOffset, (ulong)maxCount * layout.Stride, out values[argumentRoot].Buffer))
                return Reject(program, "indirect arguments are not addressable as a storage buffer");
            uint patchPoints = state.PrimitiveTopology >= PrimitiveTopology.PatchListWith1ControlPoints
                ? (uint)(state.PrimitiveTopology - PrimitiveTopology.PatchListWith1ControlPoints + 1) : 0;
            // Some drivers take tens of seconds on the largest material pipelines; Render12 draws until it is ready.
            PipelineCreation<VkPipeline> creation;
            lock (program.Gate)
            {
                creation = program.Pipelines.Find(p => p.Depth == depthFormat && p.Colors.AsSpan().SequenceEqual(formats)).Creation;
                if (creation == null)
                {
                    creation = new(() =>
                    {
                        long start = Stopwatch.GetTimestamp();
                        var created = CreatePipeline(program, info, formats, depthFormat, depthState, stencil, vertexView.StrideInBytes, patchPoints);
                        if (Stopwatch.GetElapsedTime(start).TotalSeconds > 1)
                            Plugin.Log($"Geometry pipeline {program.Name} took {Stopwatch.GetElapsedTime(start).TotalSeconds:F1} s.");
                        return created;
                    });
                    program.Pipelines.Add((formats, depthFormat, creation));
                }
            }
            var pipeline = creation.Task;
            if (!Ready(pipeline, info))
                return false;
            if (pipeline.IsFaulted)
                return Reject(program, pipeline.Exception.InnerException?.Message);

            CoreSystems.GPUResourcePool.DelayedDisposeNonpooled(views);
            handedOff = true;

            var viewport = state.Viewport ?? new Viewport(size.X, size.Y);
            var scissor = Rectangle.Intersect(new Rectangle(0, 0, size.X, size.Y), state.ScissorRect ?? new Rectangle(0, 0, size.X, size.Y));
            if (scissor.Width <= 0 || scissor.Height <= 0)
                return true;

            long draws = Interlocked.Increment(ref program.Draws);
            GeometryParity parity = null;
            // One comparison per PSO, at most 2 readbacks in flight (each holds three copies of every target).
            if (_compare && draws >= Math.Max(_compareAfter, Volatile.Read(ref program.NextCompare)) && Volatile.Read(ref _compared) < 200 &&
                Interlocked.CompareExchange(ref program.Comparing, 1, 0) == 0 &&
                (Interlocked.Increment(ref _inFlight) <= 2 || Release(program)))
            {
                parityTargets.AddRange(outputs.Select(GeometryParity.Uav));
                parity = new GeometryParity(_core, program.Name, parityTargets, drawn =>
                {
                    if (drawn)
                        Interlocked.Increment(ref _compared);
                    Release(program, !drawn);
                });
                using (var save = _core.Record(native))
                    parity.Save(save.Commands);
                if (arguments == null)
                    native.DrawInstanced(4, 1, 0, 0);
                else
                    native.ExecuteIndirect(signature, maxCount, arguments, argumentOffset, count, countOffset);
            }

            var open = VkStandalone.Enabled ? VkStandIn.State<VkListState>(native.NativePointer) : null;
            // One rendering keeps its draws in order without a barrier, and it cannot contain one.
            bool joins = open?.Rendering != null && !program.ReadsArguments && open.Rendering.AsSpan().SequenceEqual(rendered);
            using (var recording = joins ? new VkRecording(_core, native, open.Raw) : _core.Record(native))
            {
                var commands = recording.Commands;
                var api = _core.Api;
                if (!joins)
                {
                    parity?.CaptureStockAndRestore(commands);
                    Barrier(commands, program.ReadsArguments);
                    var rendering = new VkRenderingInfo
                    {
                        renderArea = new VkRect2D(0, 0, (uint)size.X, (uint)size.Y), layerCount = 1,
                        colorAttachmentCount = (uint)colors, pColorAttachments = colors > 0 ? attachments : null,
                        pDepthAttachment = depthView != null ? &depth : null, pStencilAttachment = stencil ? &depth : null,
                    };
                    api.vkCmdBeginRendering(commands, &rendering);
                    if (open != null)
                        open.Rendering = rendered;
                }
                api.vkCmdBindPipeline(commands, VkPipelineBindPoint.Graphics, pipeline.Result);
                program.Binder.Bind(commands, VkPipelineBindPoint.Graphics, values, table);
                // The vertex shaders are compiled with -fvk-invert-y, so the D3D viewport applies unchanged.
                var vkViewport = new VkViewport(viewport.X, viewport.Y, viewport.Width, viewport.Height, viewport.MinDepth, viewport.MaxDepth);
                var vkScissor = new VkRect2D(scissor.X, scissor.Y, (uint)scissor.Width, (uint)scissor.Height);
                api.vkCmdSetViewport(commands, 0, 1, &vkViewport);
                api.vkCmdSetScissor(commands, 0, 1, &vkScissor);
                api.vkCmdSetPrimitiveTopology(commands, Topology(state.PrimitiveTopology));
                api.vkCmdSetStencilReference(commands, VkStencilFaceFlags.FrontAndBack, (uint)list._stencilRef);
                var factor = list._requestedBlendFactor ?? new Color4(1, 1, 1, 1);
                var blend = stackalloc float[] { factor.R, factor.G, factor.B, factor.A };
                api.vkCmdSetBlendConstants(commands, blend);
                if (indexed)
                    api.vkCmdBindIndexBuffer(commands, indexBuffer, indexOffset,
                        indexView.Format == Format.R16_UInt ? VkIndexType.Uint16 : VkIndexType.Uint32);
                if (info.PerVertex)
                    api.vkCmdBindVertexBuffers(commands, 0, 1, &vertexBuffer, &vertexOffset);
                ulong at = argumentBase + argumentOffset + layout.Offset;
                if (arguments == null)
                    api.vkCmdDraw(commands, 4, 1, 0, 0);
                else if (indexed && count != null)
                    api.vkCmdDrawIndexedIndirectCount(commands, argumentBuffer, at, countBuffer, countBase + countOffset, maxCount, layout.Stride);
                else if (indexed)
                    api.vkCmdDrawIndexedIndirect(commands, argumentBuffer, at, maxCount, layout.Stride);
                else if (count != null)
                    api.vkCmdDrawIndirectCount(commands, argumentBuffer, at, countBuffer, countBase + countOffset, maxCount, layout.Stride);
                else
                    api.vkCmdDrawIndirect(commands, argumentBuffer, at, maxCount, layout.Stride);
                if (open == null)
                {
                    api.vkCmdEndRendering(commands);
                    Barrier(commands, false);
                    parity?.CaptureNative(commands);
                }
            }
            program.Binder.Restore(native);
            if (draws is 1 or 1000 or 100000)
                Plugin.Log($"Native Vulkan geometry {program.Name}: {program.Draws} indirect draws, {colors} targets, " +
                    $"depth {depthFormat}, {program.Pushes} root descriptors, {size.X}x{size.Y}" +
                    (indexed ? $", index {indexView.Format} {(list._requestedIndexBufferView.AutoResourceState != null ? "resource" : "structured view")} " +
                        $"at +{indexOffset} of {indexView.SizeInBytes} bytes." : ", not indexed."));
            return true;
        }
        finally
        {
            if (!handedOff)
                views.GPUDispose();
        }
    }

    // Frees an in-flight parity slot; rearm lets a later draw of the PSO compare again. Always false, for the gate above.
    private bool Release(Program program, bool rearm = true)
    {
        Interlocked.Decrement(ref _inFlight);
        if (rearm)
        {
            // Slots free up at frame boundaries and each PSO draws a fixed number of times per frame (GBuffer: first pass, then the mostly empty
            // disocclusion pass), so a constant step always samples the same draw. The growing step visits all of them.
            Volatile.Write(ref program.NextCompare, Volatile.Read(ref program.Draws) + 100 + Interlocked.Increment(ref program.Retries) % 100);
            Interlocked.Exchange(ref program.Comparing, 0);
        }
        return false;
    }

    private Program Build(NativeGeometryPatch.Info info)
    {
        var program = new Program(info.Name);
        var d = info.Description;
        string Reason()
        {
            if (d.GeometryShader.Handle.RelativePath.Length != 0 || d.ViewInstanceCount != 0 || d.StreamOutput != null)
                return "geometry shader, view instancing or stream output";
            if (d.PixelShader.Handle.RelativePath.Length == 0 && d.RenderTargetFormats.Length != 0)
                return "color targets without a pixel shader";
            var elements = info.InputLayout;
            if (info.PerVertex
                ? elements.Any(e => VulkanResourceBindings.FormatForView(e.Format, VkFormat.Undefined) == VkFormat.Undefined)
                : elements.Length > 1 || elements.Length == 1 && (elements[0].Format != Format.R32_UInt || elements[0].Slot != 0 ||
                    elements[0].Classification != InputClassification.PerInstanceData || elements[0].InstanceDataStepRate != 0))
                return $"input layout [{string.Join(", ", elements.Select(e => $"{e.SemanticName}:{e.Format}/{e.Classification}"))}]";
            var raster = CoreSystems.RasterizerStates.GetD3D(d.RasterizerState);
            if (raster.FillMode != FillMode.Solid || raster.ConservativeRaster != ConservativeRasterizationMode.Off || raster.ForcedSampleCount != 0)
                return $"raster {raster.FillMode}/{raster.ConservativeRaster}";
            return null;
        }
        if (Reason() is { } reason)
        {
            program.Unsupported = reason;
            Plugin.Log($"Geometry {info.Name} stays on Render12: {reason}.");
            return program;
        }
        program.Shaders = Task.Run(() =>
        {
            byte[] Optional(ShaderDescription shader, ShaderStage stage, params string[] extra) =>
                shader.Handle.RelativePath.Length == 0 ? null : Compile(shader, stage, extra);
            byte[] domain = Optional(d.DomainShader, ShaderStage.Domain, "-fvk-invert-y");
            byte[] vertex = Compile(d.VertexShader, ShaderStage.Vertex, domain != null
                ? ["-fvk-support-nonzero-base-instance"] : ["-fvk-invert-y", "-fvk-support-nonzero-base-instance"]);
            var spirv = new Spirv(vertex, Optional(d.HullShader, ShaderStage.Hull), domain, Optional(d.PixelShader, ShaderStage.Pixel, "-fvk-use-dx-position-w"));
            long local = new[] { spirv.Vertex, spirv.Hull, spirv.Domain, spirv.Pixel }.Max(code => code == null ? 0 : SpirvFunctionMemory.Bytes(code));
            // ArmorGlobal's GBuffer stages kept 25.6 KB each, below the compute limit, when the device was lost.
            const long limit = 16384;
            if (local > limit)
                throw new NotSupportedException($"its SPIR-V keeps {local} bytes of function memory per thread (limit {limit})");
            return spirv;
        });
        return program;
    }

    private byte[] Compile(ShaderDescription shader, ShaderStage stage, string[] extra)
    {
        string file = shader.Handle.RelativePath.Replace('\\', '/');
        if (!_files.TryGetValue(file, out string path))
            throw new FileNotFoundException($"Shader {file} is not in the staged shader tree.");
        var defines = (shader.Defines ?? []).Select(x => (x.Name, string.IsNullOrEmpty(x.Value) ? null : x.Value)).ToArray();
        string[] args =
        [
            ..NativeCachePass.ShiftArgs, "-fspv-target-env=vulkan1.3", ..extra, // the last target wins; 1.3 makes discard a demote, like D3D
        ];
        return NativeCachePass.CompileCached(_tree.Root, Path.GetRelativePath(_tree.Root, path), $"__{stage}Shader", "6_1", defines, args, stage);
    }

    // Runs once on the first draw after the shaders compiled: remaps bindings and creates the pipeline layout.
    private bool Finish(Program program, NativeGeometryPatch.Info info)
    {
        lock (program.Gate)
        {
            if (program.Binder != null || program.Unsupported != null)
                return program.Binder != null;
            try
            {
                var spirv = program.Shaders.Result;
                var parameters = info.Root.RootParameters;
                var roots = parameters.Select(p => new RootParam(Enum.Parse<RootParamKind>(p.Type.ToString()), p.InitialRegister, p.Space, p.DescriptorCount,
                    p.Visibility switch { ShaderVisibility.Vertex => VkShaderStageFlags.Vertex, ShaderVisibility.Pixel => VkShaderStageFlags.Fragment, _ => VkShaderStageFlags.AllGraphics }))
                    // Last root: the indirect arguments, which the patched water and flare shaders read.
                    .Append(new RootParam(RootParamKind.IStructuredBufferView, 0, VkRootBinder.ArgumentSpace, 1, VkShaderStageFlags.AllGraphics)).ToArray();
                var used = new HashSet<int>();
                bool bindless = false;
                foreach (var (code, stage) in new[] { (spirv.Vertex, VkShaderStageFlags.Vertex), (spirv.Hull, VkShaderStageFlags.TessellationControl),
                    (spirv.Domain, VkShaderStageFlags.TessellationEvaluation), (spirv.Pixel, VkShaderStageFlags.Fragment) })
                    if (code != null)
                        bindless |= Remap(code, roots, stage, used);
                // The binder skips SRVManaged roots, so roots neither stage reads cost no descriptors or views.
                for (int i = 0; i < roots.Length; i++)
                    if (!used.Contains(i))
                        roots[i] = roots[i] with { Kind = RootParamKind.SRVManaged };
                var pushes = used.Where(i => roots[i].Kind != RootParamKind.SRVManaged && !VkRootBinder.IsTable(roots[i].Kind)).Order()
                    .Select(i => new SpirvBinding(i, 0, i, NativeCachePass.DescriptorType(roots[i].Kind), 1, roots[i].Stages)).ToArray();
                if (pushes.Length > 32)
                    throw new NotSupportedException($"{pushes.Length} root descriptors");
                program.Roots = roots.Length;
                program.Pushes = pushes.Length;
                program.ReadsArguments = used.Contains(roots.Length - 1);
                program.Binder = new VkRootBinder(_core, roots, pushes, bindless);
                Plugin.Log($"Compiled native Vulkan geometry {program.Name} ({info.Description.VertexShader.Handle.RelativePath}, " +
                    $"{info.Description.PixelShader.Handle.RelativePath}) {(spirv.Hull == null ? "" : "tessellated ")}with {pushes.Length} root descriptors, " +
                    $"function memory {SpirvFunctionMemory.Bytes(spirv.Vertex)}/{(spirv.Pixel == null ? 0 : SpirvFunctionMemory.Bytes(spirv.Pixel))} bytes.");
                return true;
            }
            catch (Exception error)
            {
                program.Unsupported = (error as AggregateException)?.InnerException?.Message ?? error.Message;
                Plugin.Log($"Geometry {program.Name} stays on Render12: {program.Unsupported}");
                return false;
            }
        }
    }

    // Points one stage's bindings at the root descriptors and collects the roots it reads. Roots the stage cannot see never match.
    private static bool Remap(byte[] spirv, RootParam[] roots, VkShaderStageFlags stage, HashSet<int> used)
    {
        bool bindless = NativeCachePass.RemapDescriptors(spirv, roots.Select(r => (r.Stages & stage) != 0 ? r : r with { Space = -1 }).ToArray());
        var words = MemoryMarshal.Cast<byte, uint>(spirv.AsSpan());
        var sets = new Dictionary<uint, uint>();
        var bindings = new List<(uint Target, uint Binding)>();
        for (int i = 5; i < words.Length; i += (int)(words[i] >> 16))
        {
            if ((words[i] & 0xffff) != 71 || words[i] >> 16 < 4) // OpDecorate
                continue;
            if (words[i + 2] == 34) sets[words[i + 1]] = words[i + 3];
            else if (words[i + 2] == 33) bindings.Add((words[i + 1], words[i + 3]));
        }
        foreach (var (target, binding) in bindings)
            if (sets[target] is 0 or VkRootBinder.TableSet)
                used.Add((int)binding);
        return bindless;
    }

    private VkPipeline CreatePipeline(Program program, NativeGeometryPatch.Info info, VkFormat[] colors, VkFormat depth,
        DepthStencilDescription depthState, bool stencil, uint vertexStride, uint patchPoints)
    {
        var d = info.Description;
        var spirv = program.Shaders.Result;
        var attributes = new List<VkVertexInputAttributeDescription>();
        if (info.PerVertex)
        {
            uint next = 0;
            foreach (var e in info.InputLayout)
            {
                uint offset = e.AlignedByteOffset == uint.MaxValue ? next : e.AlignedByteOffset;
                // DXC numbers vertex inputs in declaration order, which the game's layouts follow.
                attributes.Add(new VkVertexInputAttributeDescription((uint)attributes.Count, VulkanResourceBindings.FormatForView(e.Format, VkFormat.Undefined), offset));
                next = offset + (uint)e.Format.GetBitsPerPixel() / 8;
            }
        }
        var raster = CoreSystems.RasterizerStates.GetD3D(d.RasterizerState);
        var blendState = CoreSystems.BlendStates.GetD3D(in d.BlendState);
        var blends = new VkPipelineColorBlendAttachmentState[colors.Length];
        for (int i = 0; i < blends.Length; i++)
        {
            var rt = blendState.RenderTarget[blendState.IndependentBlendEnable ? i : 0];
            blends[i] = new VkPipelineColorBlendAttachmentState
            {
                blendEnable = (bool)rt.BlendEnable,
                srcColorBlendFactor = Factor(rt.SourceBlend), dstColorBlendFactor = Factor(rt.DestinationBlend), colorBlendOp = Op(rt.BlendOperation),
                srcAlphaBlendFactor = Factor(rt.SourceBlendAlpha), dstAlphaBlendFactor = Factor(rt.DestinationBlendAlpha), alphaBlendOp = Op(rt.BlendOperationAlpha),
                colorWriteMask = (VkColorComponentFlags)rt.RenderTargetWriteMask,
            };
        }
        VkStencilOpState Face(DepthStencilOperationDescription face) => new()
        {
            failOp = StencilOp(face.StencilFailOp), passOp = StencilOp(face.StencilPassOp),
            depthFailOp = StencilOp(face.StencilDepthFailOp), compareOp = VkPipelineFactory.CompareOf(face.StencilFunc),
            compareMask = depthState.StencilReadMask, writeMask = depthState.StencilWriteMask,
        };
        var desc = new VkGraphicsDesc
        {
            Name = program.Name, Layout = program.Binder.Layout,
            Vertex = spirv.Vertex, VertexEntry = "__VertexShader", Hull = spirv.Hull, HullEntry = "__HullShader",
            Domain = spirv.Domain, DomainEntry = "__DomainShader", Fragment = spirv.Pixel, FragmentEntry = "__PixelShader",
            VertexBindings = info.PerVertex ? [new VkVertexInputBindingDescription(vertexStride, VkVertexInputRate.Vertex, 0)] : [],
            VertexAttributes = attributes.ToArray(), PatchControlPoints = patchPoints,
            ColorFormats = colors, DepthFormat = depth, Blend = blends,
            Topology = d.PrimitiveTopologyType switch
            {
                PrimitiveTopologyType.Point => VkPrimitiveTopology.PointList,
                PrimitiveTopologyType.Line => VkPrimitiveTopology.LineList,
                PrimitiveTopologyType.Patch => VkPrimitiveTopology.PatchList,
                _ => VkPrimitiveTopology.TriangleList,
            },
            Cull = raster.CullMode switch { CullMode.Front => VkCullModeFlags.Front, CullMode.Back => VkCullModeFlags.Back, _ => VkCullModeFlags.None },
            FrontFace = raster.FrontCounterClockwise ? VkFrontFace.CounterClockwise : VkFrontFace.Clockwise,
            DepthClamp = !raster.DepthClipEnable,
            DepthBias = raster.DepthBias, DepthBiasClamp = raster.DepthBiasClamp, DepthBiasSlope = raster.SlopeScaledDepthBias,
            DepthTest = depthState.DepthEnable, DepthWrite = depthState.DepthEnable && depthState.DepthWriteMask == DepthWriteMask.All,
            DepthCompare = VkPipelineFactory.CompareOf(depthState.DepthFunc),
            Stencil = depthState.StencilEnable && stencil, StencilFront = Face(depthState.FrontFace), StencilBack = Face(depthState.BackFace),
            AlphaToCoverage = blendState.AlphaToCoverageEnable,
        };
        return _core.Pipelines.Graphics(desc);
    }

    private bool TryBuffer(ID3D12Resource resource, ulong address, out VkBuffer buffer, out ulong offset)
    {
        buffer = default;
        offset = 0;
        if (resource == null || resource.NativePointer == 0)
            return false;
        ulong start = resource.GPUVirtualAddress;
        if (address < start || address - start >= Vkd3dInterop.GetDescription(resource).Width)
            return false;
        buffer = _core.Interop.GetBuffer(resource, out ulong baseOffset);
        offset = baseOffset + (address - start);
        return buffer.Handle != 0;
    }

    private bool TryDepth(VulkanResourceBindings.ViewLifetime views, IDepthStencilView view, bool writes,
        out VkRenderingAttachmentInfo attachment, out VkImage image, out uint layer, out VkFormat format, out bool stencil)
    {
        attachment = default;
        image = default;
        layer = 0;
        format = VkFormat.Undefined;
        stencil = false;
        var resource = view.AutoResourceState?.D3DResource;
        if (resource == null)
            return false;
        var desc = Vkd3dInterop.GetDescription(resource);
        // Shadow cascades and local light faces are one slice of an array.
        if (desc.Dimension != ResourceDimension.Texture2D || desc.MipLevels != 1 || desc.SampleDescription.Count != 1 ||
            !LiveDepthClearPatch.TryGetLayers(view, desc.DepthOrArraySize, out layer, out uint layers) || layers != 1)
            return false;
        image = _core.Interop.GetImage(resource, view.D3DRequiredState, out var layout, out format);
        stencil = format is VkFormat.D32SfloatS8Uint or VkFormat.D24UnormS8Uint or VkFormat.D16UnormS8Uint;
        if (image.Handle == 0 || format is not (VkFormat.D32Sfloat or VkFormat.D16Unorm or VkFormat.X8D24UnormPack32) && !stencil)
            return false;
        var usage = new VkImageViewUsageCreateInfo { usage = VkImageUsageFlags.DepthStencilAttachment };
        var create = new VkImageViewCreateInfo
        {
            pNext = &usage, image = image, viewType = VkImageViewType.Image2D, format = format,
            subresourceRange = new VkImageSubresourceRange(VkImageAspectFlags.Depth | (stencil ? VkImageAspectFlags.Stencil : 0), 0, 1, layer, 1),
        };
        if (_core.Api.vkCreateImageView(_core.Device, &create, null, out var imageView) != VkResult.Success)
            return false;
        views.Retain(imageView, resource);
        // Without D3D12 a later draw that writes may join this rendering, so it has to store.
        bool readOnly = layout is VkImageLayout.DepthStencilReadOnlyOptimal or VkImageLayout.DepthReadOnlyOptimal;
        attachment = new VkRenderingAttachmentInfo
        {
            imageView = imageView, imageLayout = layout, loadOp = VkAttachmentLoadOp.Load,
            storeOp = readOnly || !writes && !VkStandalone.Enabled ? VkAttachmentStoreOp.None : VkAttachmentStoreOp.Store,
        };
        return true;
    }

    // A whole 2D texture, or the first mip of one array slice or cube face (environment probes).
    private static bool IsSlice(IRenderTargetView target, ID3D12Resource resource, out uint layer)
    {
        layer = 0;
        var desc = Vkd3dInterop.GetDescription(resource);
        return desc.Dimension == ResourceDimension.Texture2D && desc.SampleDescription.Count == 1 &&
            (desc.MipLevels == 1 || (ulong)target.Resolution.X == desc.Width) &&
            LiveDepthClearPatch.TryGetLayers(target, desc.DepthOrArraySize, out layer, out uint layers) && layers == 1;
    }

    // Without D3D12 the state changes Render12 asks for cover the inputs and later readers. D3D12 also orders writes to
    // the same target, and the patched shaders read the arguments, which Render12 leaves in the indirect state.
    // shortcut: full memory barriers with D3D12, narrow them if that mode has to be fast.
    private void Barrier(VkCommandBuffer commands, bool readsArguments)
    {
        const VkPipelineStageFlags2 targets = VkPipelineStageFlags2.ColorAttachmentOutput |
            VkPipelineStageFlags2.EarlyFragmentTests | VkPipelineStageFlags2.LateFragmentTests;
        const VkAccessFlags2 writes = VkAccessFlags2.ColorAttachmentWrite | VkAccessFlags2.DepthStencilAttachmentWrite;
        var barrier = VkStandalone.Enabled && !readsArguments
            ? new VkMemoryBarrier2
            {
                srcStageMask = targets, dstStageMask = targets,
                srcAccessMask = writes, dstAccessMask = writes | VkAccessFlags2.ColorAttachmentRead | VkAccessFlags2.DepthStencilAttachmentRead,
            }
            : new VkMemoryBarrier2
            {
                srcStageMask = VkPipelineStageFlags2.AllCommands, dstStageMask = VkPipelineStageFlags2.AllCommands,
                srcAccessMask = VkAccessFlags2.MemoryWrite, dstAccessMask = VkAccessFlags2.MemoryRead | VkAccessFlags2.MemoryWrite,
            };
        var dependency = new VkDependencyInfo { memoryBarrierCount = 1, pMemoryBarriers = &barrier };
        _core.Api.vkCmdPipelineBarrier2(commands, &dependency);
    }

    // Only this draw: the next one may have what is missing here.
    private static bool Reject(Program program, string reason)
    {
        if (Rejected.TryAdd((program.Name, reason), true))
            Plugin.Log($"Geometry {program.Name} skipped a draw: {reason}.");
        return false;
    }

    private static VkPrimitiveTopology Topology(PrimitiveTopology topology) => topology switch
    {
        PrimitiveTopology.PointList => VkPrimitiveTopology.PointList,
        PrimitiveTopology.LineList => VkPrimitiveTopology.LineList,
        PrimitiveTopology.LineStrip => VkPrimitiveTopology.LineStrip,
        PrimitiveTopology.TriangleStrip => VkPrimitiveTopology.TriangleStrip,
        >= PrimitiveTopology.PatchListWith1ControlPoints => VkPrimitiveTopology.PatchList,
        _ => VkPrimitiveTopology.TriangleList,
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
        Blend.SourceColor => VkBlendFactor.SrcColor,
        Blend.InverseSourceColor => VkBlendFactor.OneMinusSrcColor,
        Blend.SourceAlpha => VkBlendFactor.SrcAlpha,
        Blend.InverseSourceAlpha => VkBlendFactor.OneMinusSrcAlpha,
        Blend.DestinationAlpha => VkBlendFactor.DstAlpha,
        Blend.InverseDestinationAlpha => VkBlendFactor.OneMinusDstAlpha,
        Blend.DestinationColor => VkBlendFactor.DstColor,
        Blend.InverseDestinationColor => VkBlendFactor.OneMinusDstColor,
        Blend.SourceAlphaSaturate => VkBlendFactor.SrcAlphaSaturate,
        Blend.BlendFactor => VkBlendFactor.ConstantColor,
        Blend.InverseBlendFactor => VkBlendFactor.OneMinusConstantColor,
        Blend.Source1Color => VkBlendFactor.Src1Color,
        Blend.InverseSource1Color => VkBlendFactor.OneMinusSrc1Color,
        Blend.Source1Alpha => VkBlendFactor.Src1Alpha,
        Blend.InverseSource1Alpha => VkBlendFactor.OneMinusSrc1Alpha,
        _ => VkBlendFactor.One,
    };

    private static VkBlendOp Op(BlendOperation op) => op switch
    {
        BlendOperation.Subtract => VkBlendOp.Subtract,
        BlendOperation.RevSubtract => VkBlendOp.ReverseSubtract,
        BlendOperation.Min => VkBlendOp.Min,
        BlendOperation.Max => VkBlendOp.Max,
        _ => VkBlendOp.Add,
    };
}
