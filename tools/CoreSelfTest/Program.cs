// Self-check for the SE2VK core: range allocator, suballocator, owned resources, sync2 state mapping, push
// descriptor layouts, compute and dynamic-rendering pipelines, samplers and the pipeline cache.
// Run: SE2VK_VALIDATION=1 VK_KHRONOS_VALIDATION_VALIDATE_SYNC=true dotnet run -c Release --project tools/CoreSelfTest
// The game's DLLs are Windows ReadyToRun images; Linux throws BadImageFormatException at Main unless DOTNET_ReadyToRun=0.
// `dotnet run` sets it from Properties/launchSettings.json; running CoreSelfTest.dll directly needs it in the environment.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using SE2VK;
using SE2VK.Shaders;
using Vortice.Direct3D12;
using Vortice.DXGI;
using Vortice.Vulkan;

unsafe
{
    int failures = 0;
    void Expect(bool ok, string what)
    {
        Console.WriteLine((ok ? "PASS " : "FAIL ") + what);
        if (!ok)
            failures++;
    }

    // A readback arrives frames after the dispatch; until then the pass must not be compared again.
    var creation = new PassCreation();
    int tries = 0;
    object Fail() { tries++; throw new InvalidOperationException(); }
    try { creation.Try(Fail); } catch (InvalidOperationException) { }
    Expect(creation.Try(Fail) == null && tries == 1, "a pass that failed is not created again at once");
    System.Threading.Thread.Sleep(1100);
    Expect(creation.Try(() => "pass") == "pass", "a pass that failed is created again after a second");
    foreach (var (code, again) in new[] { (VkResult.ErrorOutOfHostMemory, true), (VkResult.ErrorOutOfDeviceMemory, true), (VkResult.ErrorUnknown, false) })
    {
        tries = 0;
        var pipeline = new PipelineCreation<string>(() =>
        {
            VkPipelineFactory.CheckPipeline(++tries == 1 ? code : VkResult.Success, "create a pipeline");
            return "pipeline";
        });
        System.Threading.Tasks.Task.WaitAny(pipeline.Task);
        System.Threading.Tasks.Task.WaitAny(pipeline.Task);
        Expect(tries == 1 && pipeline.Task.IsFaulted, $"{code}: a pipeline that failed is not created again at once");
        System.Threading.Thread.Sleep(1100);
        System.Threading.Tasks.Task.WaitAny(pipeline.Task);
        Expect(tries == (again ? 2 : 1) && pipeline.Task.IsFaulted != again, $"{code}: created again after a second: {again}");
    }
    Expect(!ComputeCompareRetry.Due("p"), "no retry before a comparison finished");
    ComputeCompareRetry.Finished("p", live: false);
    Expect(ComputeCompareRetry.Due("p") && !ComputeCompareRetry.Due("p"), "an idle comparison is retried once");
    ComputeCompareRetry.Finished("p", live: false);
    ComputeCompareRetry.Finished("p", live: true);
    ComputeCompareRetry.Finished("p", live: false);
    Expect(!ComputeCompareRetry.Due("p"), "a proven pass is not retried");

    // Texels from run all1, one step apart with a carry across a byte.
    Span<float> stock = stackalloc float[4], native = stackalloc float[4];
    VkFormats.Unpack(VkFormat.B10G11R11UfloatPack32, 0x75DE7C1D, stock);
    VkFormats.Unpack(VkFormat.B10G11R11UfloatPack32, 0x761E7C1D, native);
    Expect(stock[0] == native[0] && stock[1] == native[1] && stock[2] != native[2] &&
        Math.Abs(stock[2] / native[2] - 1) <= 1 / 32f, "packed 11:11:10 float step");
    VkFormats.Unpack(VkFormat.A2B10G10R10UnormPack32, 0x1F0803FF, stock);
    VkFormats.Unpack(VkFormat.A2B10G10R10UnormPack32, 0x1EF803FF, native);
    Expect(stock[0] == 1 && stock[1] == native[1] && stock[3] == native[3] &&
        Math.Abs(Math.Abs(stock[2] - native[2]) - 1 / 1023f) < 1e-6f, "packed 10:10:10:2 step");

    // Range allocator.
    var ranges = new RangeAllocator(1024);
    Expect(ranges.TryAllocate(100, 1, out ulong a) && a == 0, "first range at 0");
    Expect(ranges.TryAllocate(100, 256, out ulong b) && b == 256, "aligned range at 256");
    Expect(ranges.TryAllocate(100, 1, out ulong c) && c == 100, "alignment padding is reused");
    ranges.Free(a, 100);
    ranges.Free(c, 100);
    ranges.Free(b, 100);
    Expect(ranges.Empty && ranges.TryAllocate(1024, 1, out ulong whole) && whole == 0, "frees coalesce into one range");
    ranges.Free(0, 1024);
    bool threw = false;
    try { ranges.Free(0, 16); } catch (InvalidOperationException) { threw = true; }
    Expect(threw, "double free is detected");

    var rng = new Random(1);
    var big = new RangeAllocator(1 << 20);
    var live = new List<(ulong Offset, ulong Size, ulong Align)>();
    bool consistent = true;
    for (int i = 0; i < 20000 && consistent; i++)
    {
        if (live.Count > 0 && rng.Next(2) == 0)
        {
            int k = rng.Next(live.Count);
            big.Free(live[k].Offset, live[k].Size);
            live.RemoveAt(k);
        }
        else
        {
            ulong size = (ulong)rng.Next(1, 4096), align = 1ul << rng.Next(0, 9);
            if (big.TryAllocate(size, align, out ulong offset))
                live.Add((offset, size, align));
        }
        if (i % 500 == 0)
        {
            var sorted = live.OrderBy(r => r.Offset).ToList();
            for (int k = 0; k < sorted.Count; k++)
                consistent &= sorted[k].Offset % sorted[k].Align == 0 &&
                    (k == 0 || sorted[k - 1].Offset + sorted[k - 1].Size <= sorted[k].Offset) &&
                    sorted[k].Offset + sorted[k].Size <= 1 << 20;
            consistent &= big.Used == (ulong)live.Sum(r => (long)r.Size);
        }
    }
    foreach (var r in live)
        big.Free(r.Offset, r.Size);
    Expect(consistent && big.Empty && big.TryAllocate(1 << 20, 1, out _), "20,000 random operations stay disjoint and aligned");

    // sync2 state mapping.
    Expect(VkState.From(ResourceStates.PixelShaderResource | ResourceStates.NonPixelShaderResource).Layout ==
        VkImageLayout.ShaderReadOnlyOptimal, "shader resource maps to SHADER_READ_ONLY");
    Expect(VkState.From(ResourceStates.DepthRead | ResourceStates.PixelShaderResource).Layout ==
        VkImageLayout.DepthStencilReadOnlyOptimal, "depth read + SRV maps to DEPTH_STENCIL_READ_ONLY");
    Expect(VkState.From(ResourceStates.CopySource | ResourceStates.PixelShaderResource).Layout == VkImageLayout.General,
        "copy source + SRV maps to GENERAL");
    Expect(VkState.From(ResourceStates.GenericRead).Layout == VkImageLayout.General && !VkState.From(ResourceStates.GenericRead).Writes,
        "generic read maps to read-only GENERAL");
    Expect(VkState.From(ResourceStates.UnorderedAccess).Writes && VkState.From(ResourceStates.RenderTarget).Writes,
        "UAV and RT are write states");

    using var context = VkContext.CreateHeadless(Console.WriteLine);
    var api = context.DeviceApi;
    VulkanDrawCounter.Attach(api);
    var device = context.Device;
    Expect(context.HasExtension("VK_KHR_push_descriptor"), "headless device has push descriptors");
    using var memory = new VkMemoryAllocator(api, device, context.InstanceApi, context.PhysicalDevice, deviceAddress: true);
    uint[] families = { context.GraphicsFamily };

    // Suballocation churn: many buffers share a few blocks, and everything returns.
    var buffers = new List<VkOwnedBuffer>();
    for (int i = 0; i < 300; i++)
        buffers.Add(new VkOwnedBuffer(api, device, memory, families, $"churn {i}", (ulong)rng.Next(256, 1 << 20),
            VkBufferUsageFlags.StorageBuffer | VkBufferUsageFlags.TransferDst | VkBufferUsageFlags.ShaderDeviceAddress,
            i % 3 == 0 ? VkMemoryUse.Upload : VkMemoryUse.Device));
    var huge = new VkOwnedBuffer(api, device, memory, families, "dedicated", 300ul << 20, VkBufferUsageFlags.StorageBuffer,
        VkMemoryUse.Device);
    var (blocks, reserved, used, dedicated) = memory.Statistics();
    Console.WriteLine($"     {blocks} blocks, {reserved >> 20} MiB reserved, {used >> 20} MiB used, {dedicated >> 20} MiB dedicated");
    Expect(blocks <= 6 && dedicated == 300ul << 20, "300 buffers fit in a few blocks, the large one is dedicated");
    Expect(buffers.Where((_, i) => i % 3 == 0).All(x => x.Mapped != null) && buffers.All(x => x.Address != 0),
        "upload buffers are mapped and all have device addresses");
    foreach (var buffer in buffers)
        buffer.GPUDispose();
    huge.GPUDispose();
    (blocks, _, used, dedicated) = memory.Statistics();
    Expect(used == 0 && dedicated == 0 && blocks <= 2, $"all memory returns ({blocks} empty blocks kept)");

    var screen = new VkOwnedImage(api, device, memory, families, "4K target", VkOwnedImage.Describe(VkFormat.R16G16B16A16Sfloat,
        3840, 2160, VkImageUsageFlags.ColorAttachment | VkImageUsageFlags.Sampled));
    var dedicatedQuery = new VkImageMemoryRequirementsInfo2 { image = screen.Image };
    var wants = new VkMemoryDedicatedRequirements();
    var wantsInfo = new VkMemoryRequirements2 { pNext = &wants };
    api.vkGetImageMemoryRequirements2(device, &dedicatedQuery, &wantsInfo);
    bool driverWants = wants.prefersDedicatedAllocation || wants.requiresDedicatedAllocation;
    Expect((memory.Statistics().Dedicated > 0) == driverWants, $"4K target is dedicated exactly when the driver asks (asks: {driverWants})");
    screen.GPUDispose();
    Expect(memory.Statistics().Dedicated == 0, "dedicated image memory returns");

    string scratch = Directory.CreateTempSubdirectory("se2vk-core-").FullName;
    string cachePath = Path.Combine(scratch, "pipelines.bin");
    var factory = new VkPipelineFactory(api, device, descriptorBuffer: false, cachePath);

    // Loss B guard: indexing a modified by-value copy of a cbuffer array (ArmorGlobal's shape) needs function memory, indexing the cbuffer does not.
    string Armor(string index) => $$"""
        struct Material { float4 Values[16]; };
        struct Globals { Material Materials[128]; Material Get(int i) { return Materials[i]; } };
        cbuffer Data : register(b0) { Globals G; };
        RWStructuredBuffer<float4> Output : register(u0);
        [numthreads(64, 1, 1)] void main(uint id : SV_DispatchThreadID) { {{index}} }
        """;
    byte[] copied = Compile(scratch, "cs_6_1", Armor("Globals g = G; g.Materials[id % 127].Values[0] = id; Output[id] = g.Get(id % 128).Values[id % 16];"));
    byte[] direct = Compile(scratch, "cs_6_1", Armor("Output[id] = G.Materials[id % 128].Values[id % 16];"));
    long copiedBytes = SpirvFunctionMemory.Bytes(copied), directBytes = SpirvFunctionMemory.Bytes(direct);
    bool refused = false;
    try { SpirvFunctionMemory.Check(copied); } catch (NotSupportedException) { refused = true; }
    SpirvFunctionMemory.Check(direct);
    Expect(refused && copiedBytes >= 32768 && directBytes == 0,
        $"function-memory guard refuses a copied 32 KiB array ({copiedBytes} B) and accepts direct indexing ({directBytes} B)");

    // Compute: Output[i] = Input[i] * 2 + Add, bound with push descriptors and a push constant.
    byte[] cs = Compile(scratch, "cs_6_1", """
        RWStructuredBuffer<uint> Output : register(u0);
        StructuredBuffer<uint> Input : register(t1);
        struct Constants { uint Add; };
        [[vk::push_constant]] Constants Push;
        [numthreads(64, 1, 1)] void main(uint id : SV_DispatchThreadID) { Output[id] = Input[id] * 2 + Push.Add; }
        """);
    var (set, layout) = factory.PushLayout(new VkBinding[]
    {
        new(0, VkDescriptorType.StorageBuffer, Stages: VkShaderStageFlags.Compute),
        new(1, VkDescriptorType.StorageBuffer, Stages: VkShaderStageFlags.Compute),
    }, 4, VkShaderStageFlags.Compute);
    Expect(factory.PushLayout(new VkBinding[]
    {
        new(0, VkDescriptorType.StorageBuffer, Stages: VkShaderStageFlags.Compute),
        new(1, VkDescriptorType.StorageBuffer, Stages: VkShaderStageFlags.Compute),
    }, 4, VkShaderStageFlags.Compute).Layout == layout, "push layouts are deduplicated");
    var compute = factory.Compute(layout, cs);
    const int count = 1024;
    var input = new VkOwnedBuffer(api, device, memory, families, "input", count * 4, VkBufferUsageFlags.StorageBuffer, VkMemoryUse.Upload);
    var output = new VkOwnedBuffer(api, device, memory, families, "output", count * 4,
        VkBufferUsageFlags.StorageBuffer | VkBufferUsageFlags.TransferSrc, VkMemoryUse.Device);
    var readback = new VkOwnedBuffer(api, device, memory, families, "readback", count * 4 + 64 * 64 * 4,
        VkBufferUsageFlags.TransferDst, VkMemoryUse.Readback);
    for (uint i = 0; i < count; i++)
        ((uint*)input.Mapped)[i] = i;

    // Graphics: a full-screen triangle with a constant color into an owned image.
    byte[] vs = Compile(scratch, "vs_6_1", """
        float4 main(uint id : SV_VertexID) : SV_Position { return float4(float2((id << 1) & 2, id & 2) * 2 - 1, 0, 1); }
        """);
    byte[] ps = Compile(scratch, "ps_6_1", "float4 main() : SV_Target0 { return float4(0.25, 0.5, 0.75, 1); }");
    var (_, emptyLayout) = factory.PushLayout(ReadOnlySpan<VkBinding>.Empty);
    var graphics = factory.Graphics(new VkGraphicsDesc
    {
        Layout = emptyLayout, Vertex = vs, Fragment = ps, ColorFormats = new[] { VkFormat.R8G8B8A8Unorm }, Name = "self-test",
    });
    var image = new VkOwnedImage(api, device, memory, families, "target", VkOwnedImage.Describe(VkFormat.R8G8B8A8Unorm, 64, 64,
        VkImageUsageFlags.ColorAttachment | VkImageUsageFlags.TransferSrc));
    var view = image.CreateView(VkImageViewType.Image2D);
    var viewInfo = new VkImageViewCreateInfo
    {
        image = image.Image, viewType = VkImageViewType.Image2D, format = VkFormat.R8G8B8A8Unorm, subresourceRange = image.All,
    };
    var target = image.View(viewInfo, VkImageUsageFlags.ColorAttachment);
    Expect(target == image.View(viewInfo, VkImageUsageFlags.ColorAttachment), "the same view is made once");
    viewInfo.viewType = VkImageViewType.Image2DArray;
    Expect(target != image.View(viewInfo, VkImageUsageFlags.ColorAttachment), "another type gets another view");

    var poolInfo = new VkCommandPoolCreateInfo { queueFamilyIndex = context.GraphicsFamily };
    api.vkCreateCommandPool(device, &poolInfo, null, out var pool);
    var allocInfo = new VkCommandBufferAllocateInfo { commandPool = pool, level = VkCommandBufferLevel.Primary, commandBufferCount = 1 };
    VkCommandBuffer commands;
    api.vkAllocateCommandBuffers(device, &allocInfo, &commands);
    var begin = new VkCommandBufferBeginInfo { flags = VkCommandBufferUsageFlags.OneTimeSubmit };
    api.vkBeginCommandBuffer(commands, &begin);

    var push = (delegate* unmanaged<VkCommandBuffer, VkPipelineBindPoint, VkPipelineLayout, uint, uint, VkWriteDescriptorSet*, void>)
        context.InstanceApi.vkGetDeviceProcAddr(device, "vkCmdPushDescriptorSetKHR"u8).Value;
    var barriers = new VkBarrierBatch(api);
    var host = new VkState(VkPipelineStageFlags2.Host, VkAccessFlags2.HostRead, VkImageLayout.Undefined);
    barriers.Memory(new VkState(VkPipelineStageFlags2.Host, VkAccessFlags2.HostWrite, VkImageLayout.Undefined),
        VkState.From(ResourceStates.NonPixelShaderResource)).Flush(commands);
    api.vkCmdBindPipeline(commands, VkPipelineBindPoint.Compute, compute);
    var outputInfo = output.Descriptor();
    var inputInfo = input.Descriptor();
    var writes = stackalloc VkWriteDescriptorSet[2];
    writes[0] = new VkWriteDescriptorSet { dstBinding = 0, descriptorCount = 1, descriptorType = VkDescriptorType.StorageBuffer, pBufferInfo = &outputInfo };
    writes[1] = new VkWriteDescriptorSet { dstBinding = 1, descriptorCount = 1, descriptorType = VkDescriptorType.StorageBuffer, pBufferInfo = &inputInfo };
    push(commands, VkPipelineBindPoint.Compute, layout, 0, 2, writes);
    uint add = 7;
    api.vkCmdPushConstants(commands, layout, VkShaderStageFlags.Compute, 0, 4, &add);
    api.vkCmdDispatch(commands, count / 64, 1, 1);
    barriers.Buffer(output.Buffer, VkState.From(ResourceStates.UnorderedAccess), VkState.From(ResourceStates.CopySource))
        .Flush(commands);
    // SE2VK_SELFTEST_FAULT=1 drops this transition to prove the validation layer reports errors in this run.
    if (Environment.GetEnvironmentVariable("SE2VK_SELFTEST_FAULT") != "1")
        barriers.Image(image.Image, VkState.Undefined, VkState.From(ResourceStates.RenderTarget)).Flush(commands);
    var region = new VkBufferCopy { size = count * 4 };
    api.vkCmdCopyBuffer(commands, output.Buffer, readback.Buffer, 1, &region);

    var attachment = new VkRenderingAttachmentInfo
    {
        imageView = view, imageLayout = VkImageLayout.ColorAttachmentOptimal, loadOp = VkAttachmentLoadOp.Clear,
        storeOp = VkAttachmentStoreOp.Store, clearValue = new VkClearValue(1f, 0f, 0f, 1f),
    };
    var rendering = new VkRenderingInfo
    {
        renderArea = new VkRect2D(0, 0, 64, 64), layerCount = 1, colorAttachmentCount = 1, pColorAttachments = &attachment,
    };
    api.vkCmdBeginRendering(commands, &rendering);
    api.vkCmdBindPipeline(commands, VkPipelineBindPoint.Graphics, graphics);
    var viewport = new VkViewport(0, 0, 64, 64, 0, 1);
    var scissor = new VkRect2D(0, 0, 64, 64);
    api.vkCmdSetViewport(commands, 0, 1, &viewport);
    api.vkCmdSetScissor(commands, 0, 1, &scissor);
    api.vkCmdSetPrimitiveTopology(commands, VkPrimitiveTopology.TriangleList);
    api.vkCmdDraw(commands, 3, 1, 0, 0);
    api.vkCmdEndRendering(commands);
    Expect(VulkanDrawCounter.Recorded == 2, "the draw counter sees one dispatch and one draw");
    barriers.Image(image.Image, VkState.From(ResourceStates.RenderTarget), VkState.From(ResourceStates.CopySource))
        .Memory(VkState.From(ResourceStates.CopyDest), VkState.From(ResourceStates.CopyDest)).Flush(commands);
    var imageCopy = new VkBufferImageCopy
    {
        bufferOffset = count * 4, imageSubresource = new VkImageSubresourceLayers(VkImageAspectFlags.Color, 0, 0, 1),
        imageExtent = new VkExtent3D(64, 64, 1),
    };
    api.vkCmdCopyImageToBuffer(commands, image.Image, VkImageLayout.TransferSrcOptimal, readback.Buffer, 1, &imageCopy);
    barriers.Memory(VkState.From(ResourceStates.CopyDest), host).Flush(commands);
    api.vkEndCommandBuffer(commands);

    var submit = new VkSubmitInfo { commandBufferCount = 1, pCommandBuffers = &commands };
    var fenceInfo = new VkFenceCreateInfo();
    api.vkCreateFence(device, &fenceInfo, null, out var fence);
    api.vkQueueSubmit(context.GraphicsQueue, 1, &submit, fence);
    api.vkWaitForFences(device, 1, &fence, true, ulong.MaxValue);

    var result = (uint*)readback.Mapped;
    Expect(Enumerable.Range(0, count).All(i => result[i] == (uint)i * 2 + 7), "compute dispatch through push descriptors and push constants");
    var pixels = (byte*)readback.Mapped + count * 4;
    bool color = true;
    for (int i = 0; i < 64 * 64; i++)
        color &= Math.Abs(pixels[i * 4] - 64) <= 1 && Math.Abs(pixels[i * 4 + 1] - 128) <= 1 &&
            Math.Abs(pixels[i * 4 + 2] - 191) <= 1 && pixels[i * 4 + 3] == 255;
    Expect(color, "dynamic-rendering draw covers all 4,096 pixels with the expected color");

    // A D3D12 resource object without a D3D12 device.
    nint released = 0, data = 0x1000;
    VkResourceHandle.Released = pointer => released = pointer;
    var described = ResourceDescription.Buffer(4096);
    var handle = VkResourceHandle.Create(described, HeapType.Upload, 0x12340000, data);
    nint com = handle.NativePointer;
    ResourceDescription answered;
    ((delegate* unmanaged<nint, ResourceDescription*, nint>)(*(nint**)com)[10])(com, &answered);
    void* mapped;
    using (var pageable = handle.QueryInterface<ID3D12Pageable>())
        Expect(answered.Width == 4096 && answered.Dimension == ResourceDimension.Buffer && handle.GPUVirtualAddress == 0x12340000 &&
            handle.HeapProperties.Type == HeapType.Upload && handle.Map(0, &mapped).Success && (nint)mapped == data &&
            handle.QueryInterfaceOrNull<ID3D12Device>() == null && pageable.NativePointer == com,
            "stand-in ID3D12Resource answers description, address, heap and map");
    Expect(released == 0, "stand-in ID3D12Resource lives while a reference remains");
    handle.Dispose();
    Expect(released == com, "stand-in ID3D12Resource reports its last release");

    // Stand-in device and command list: ported slots run, the others log their name once.
    var unported = new List<string>();
    var deviceTable = VkStandalone.Device(unported.Add);
    deviceTable["GetNodeCount"] = (nint)(delegate* unmanaged<nint, uint>)&NodeCount;
    // The stand-in destroys its device with the last reference, so it gets its own.
    var standIn = new ID3D12Device(deviceTable.Create(VkContext.CreateStandalone(null, ["VK_KHR_surface"], Console.WriteLine)));
    using (var newer = standIn.QueryInterface<ID3D12Device8>())
        Expect(newer.NativePointer == standIn.NativePointer && standIn.QueryInterfaceOrNull<ID3D12Resource>() == null &&
            VkStandIn.State<VkContext>(standIn.NativePointer) is { DescriptorBuffer: true, DescriptorBufferPush: true } own &&
            own.Robustness.nullDescriptor && own.HasExtension("VK_KHR_ray_tracing_pipeline") &&
            standIn.CheckFeatureSupport<FeatureDataD3D12Options5>(Vortice.Direct3D12.Feature.Options5).RaytracingTier >= RaytracingTier.Tier1_1 &&
            standIn.CheckFeatureSupport<FeatureDataD3D12Options3>(Vortice.Direct3D12.Feature.Options3).ViewInstancingTier == ViewInstancingTier.Tier2 &&
            standIn.CheckFeatureSupport<FeatureDataD3D12Options1>(Vortice.Direct3D12.Feature.Options1).WaveLaneCountMax == 32 &&
            standIn.CheckFeatureSupport<FeatureDataD3D12Options>(Vortice.Direct3D12.Feature.Options).ResourceBindingTier == ResourceBindingTier.Tier3 &&
            standIn.NodeCount == context.GraphicsFamily + 1, "stand-in ID3D12Device answers its interfaces and a ported slot");
    var state = new Disposed();
    var listTable = VkStandalone.CommandList(unported.Add);
    var list = new ID3D12GraphicsCommandList4(listTable.Create(state));
    list.DrawInstanced(3, 1, 0, 0);
    list.DrawInstanced(3, 1, 0, 0);
    Expect(unported.SequenceEqual(["Not ported to Vulkan: ID3D12GraphicsCommandList4.DrawInstanced."]),
        "an unported slot logs its name once");
    Expect(VkStandIn.Report().EndsWith(": 1 methods, ID3D12GraphicsCommandList4.DrawInstanced x2."), "the report counts unported calls");
    list.AddRef();
    list.Release();
    bool early = state.Value;
    list.Dispose();
    CheckResources(standIn, Expect);
    CheckDescriptors(standIn, Expect);
    CheckTransfers(standIn, Expect);
    Expect(new[] { ResourceStates.CopySource, ResourceStates.CopyDest, ResourceStates.AllShaderResource }.All(state =>
        VkStandalone.StateOf(state, false).Layout == VkStandalone.StateOf(ResourceStates.Common, false).Layout),
        "copy and shader-read states share the common layout");
    standIn.Dispose();
    Expect(!early && state.Value, "stand-in disposes its state with the last reference");

    // Samplers from D3D12 descriptions are deduplicated.
    var linear = new SamplerDescription
    {
        Filter = Filter.MinMagMipLinear, AddressU = TextureAddressMode.Clamp, AddressV = TextureAddressMode.Clamp,
        AddressW = TextureAddressMode.Clamp, MaxAnisotropy = 1, MaxLOD = float.MaxValue,
    };
    var shadow = linear;
    shadow.Filter = Filter.ComparisonMinMagLinearMipPoint;
    shadow.ComparisonFunction = ComparisonFunction.GreaterEqual;
    var aniso = linear;
    aniso.Filter = Filter.Anisotropic;
    aniso.MaxAnisotropy = 16;
    aniso.AddressU = aniso.AddressV = TextureAddressMode.Wrap;
    var minimum = linear;
    minimum.Filter = Filter.MinimumMinMagMipLinear;
    var s1 = factory.Sampler(linear);
    Expect(factory.Sampler(linear).Handle == s1.Handle && factory.Sampler(shadow).Handle != s1.Handle &&
        factory.Sampler(aniso).Handle != 0 && factory.Sampler(minimum).Handle != 0, "D3D12 samplers map and deduplicate");

    api.vkDestroyFence(device, fence, null);
    api.vkDestroyCommandPool(device, pool, null);
    int views = VkOwnedImage.LiveViews;
    image.GPUDispose();
    Expect(VkOwnedImage.LiveViews == views - 3, "a destroyed image drops its three views");
    input.GPUDispose();
    output.GPUDispose();
    readback.GPUDispose();
    factory.Dispose();
    Expect(File.Exists(cachePath) && new FileInfo(cachePath).Length > 0, "pipeline cache saved");
    using (var reloaded = new VkPipelineFactory(api, device, false, cachePath))
        Expect(reloaded.Compute(reloaded.PushLayout(new VkBinding[]
        {
            new(0, VkDescriptorType.StorageBuffer, Stages: VkShaderStageFlags.Compute),
            new(1, VkDescriptorType.StorageBuffer, Stages: VkShaderStageFlags.Compute),
        }, 4, VkShaderStageFlags.Compute).Layout, cs).Handle != 0, "pipeline cache reloads");
    Expect(memory.Statistics().Used == 0, "no leaked suballocations");
    Directory.Delete(scratch, true);
    Console.WriteLine(failures == 0 ? "ALL PASS" : $"{failures} FAILED");
    return failures == 0 ? 0 : 1;
}

// Clears and copies of a stand-in list, read back from the GPU.
static unsafe void CheckTransfers(ID3D12Device device, Action<bool, string> Expect)
{
    var own = VkStandIn.State<VkContext>(device.NativePointer);
    ID3D12Resource Texture(Format format, ResourceFlags flags, ResourceStates state) => device.CreateCommittedResource<ID3D12Resource>(
        HeapProperties.DefaultHeapProperties, HeapFlags.None, ResourceDescription.Texture2D(format, 32, 16, 2, 2, 1, 0, flags), state);
    using var color = Texture(Format.R8G8B8A8_Typeless, ResourceFlags.AllowRenderTarget, ResourceStates.RenderTarget);
    using var depth = Texture(Format.R32G8X24_Typeless, ResourceFlags.AllowDepthStencil, ResourceStates.DepthWrite);
    using var storage = Texture(Format.R32_UInt, ResourceFlags.AllowUnorderedAccess, ResourceStates.UnorderedAccess);
    // Render12's UploadTexture: written by the CPU, then copied from the common state without a barrier.
    using var written = device.CreateCommittedResource<ID3D12Resource>(new HeapProperties(CpuPageProperty.WriteBack, MemoryPool.L0),
        HeapFlags.None, ResourceDescription.Texture2D(Format.R16G16_UInt, 32, 16, 1, 1), ResourceStates.Common);
    using var upload = device.CreateCommittedResource<ID3D12Resource>(HeapProperties.UploadHeapProperties, HeapFlags.None,
        ResourceDescription.Buffer(8192), ResourceStates.GenericRead);
    using var back = device.CreateCommittedResource<ID3D12Resource>(HeapProperties.ReadbackHeapProperties, HeapFlags.None,
        ResourceDescription.Buffer(32768), ResourceStates.CopyDest);
    void* from = null, to = null;
    upload.Map(0, &from);
    back.Map(0, &to);
    for (int i = 0; i < 2048; i++)
        ((uint*)from)[i] = (uint)i;
    written.WriteToSubresource(0, null, (nint)from, 32 * 4, 0).CheckError();

    using var heap = device.CreateDescriptorHeap<ID3D12DescriptorHeap>(new DescriptorHeapDescription(DescriptorHeapType.RenderTargetView, 3));
    var slot = heap.GetCPUDescriptorHandleForHeapStart();
    int step = (int)device.GetDescriptorHandleIncrementSize(DescriptorHeapType.RenderTargetView);
    var half = new RenderTargetViewDescription { Format = Format.R8G8B8A8_UNorm_SRgb,
        ViewDimension = RenderTargetViewDimension.Texture2DArray, Texture2DArray = new Texture2DArrayRenderTargetView { MipSlice = 1, FirstArraySlice = 1, ArraySize = 1 } };
    device.CreateDepthStencilView(depth, new DepthStencilViewDescription { Format = Format.D32_Float_S8X24_UInt,
        ViewDimension = DepthStencilViewDimension.Texture2DArray, Texture2DArray = new Texture2DArrayDepthStencilView { ArraySize = 2 } }, slot + step);
    device.CreateUnorderedAccessView(storage, null, new UnorderedAccessViewDescription { Format = Format.R32_UInt,
        ViewDimension = UnorderedAccessViewDimension.Texture2D }, slot + 2 * step);

    var allocators = new VkStandIn("ID3D12CommandAllocator", Console.WriteLine);
    using var allocator = new ID3D12CommandAllocator(allocators.Create(new TestAllocator(own)));
    using var list = device.CreateCommandList<ID3D12GraphicsCommandList4>(0, CommandListType.Direct, allocator);
    VkStandalone.RecordInitialWork(own, VkStandIn.State<VkListState>(list.NativePointer).Commands);
    // Resized like Render12's targets: a new texture takes over the memory after the first submit.
    var target = ResourceDescription.Texture2D(Format.R8G8B8A8_UNorm, 32, 16, 1, 1, 1, 0, ResourceFlags.AllowRenderTarget);
    using var memory = device.CreateHeap<ID3D12Heap>(new HeapDescription(65536, HeapProperties.DefaultHeapProperties, 65536, HeapFlags.None));
    using var older = device.CreatePlacedResource<ID3D12Resource>(memory, 0, target, ResourceStates.RenderTarget);
    using var newer = device.CreatePlacedResource<ID3D12Resource>(memory, 0, target, ResourceStates.Common);
    list.ResourceBarrier([new ResourceBarrier(new ResourceAliasingBarrier(null, older))]);
    list.ResourceBarrier([new ResourceBarrier(new ResourceAliasingBarrier(older, newer)),
        new ResourceBarrier(new ResourceTransitionBarrier(newer, ResourceStates.Common, ResourceStates.RenderTarget))]);
    Expect(!VkStandalone.RecordInitialWork(own, VkStandIn.State<VkListState>(list.NativePointer).Commands),
        "an aliasing barrier takes over a texture's first transition");
    device.CreateRenderTargetView(newer, null, slot);
    list.ClearRenderTargetView(slot, new Vortice.Mathematics.Color4(1f, 0f, 0f, 1f));
    list.ResourceBarrierTransition(newer, ResourceStates.RenderTarget, ResourceStates.CopySource);
    // Mip 1 of layer 1 only.
    device.CreateRenderTargetView(color, half, slot);
    list.ClearRenderTargetView(slot, new Vortice.Mathematics.Color4(0.5f, 0f, 1f, 1f));
    list.ClearDepthStencilView(slot + step, ClearFlags.Depth | ClearFlags.Stencil, 0.25f, 7);
    list.ClearDepthStencilView(slot + step, ClearFlags.Depth, 0.75f, 9); // must leave stencil alone
    var values = stackalloc uint[] { 5, 5, 5, 5 };
    ((delegate* unmanaged<nint, nint, nint, nint, uint*, uint, void*, void>)(*(nint**)list.NativePointer)[
        Array.IndexOf(D3D12CallNames.Slots["ID3D12GraphicsCommandList4"], "ClearUnorderedAccessViewUint")])(
        list.NativePointer, 0, (nint)(slot + 2 * step).Ptr, storage.NativePointer, values, 0, null);
    list.ResourceBarrierTransition(color, ResourceStates.RenderTarget, ResourceStates.CopySource);
    list.ResourceBarrierTransition(depth, ResourceStates.DepthWrite, ResourceStates.CopySource);
    list.ResourceBarrierTransition(storage, ResourceStates.UnorderedAccess, ResourceStates.CopyDest);
    // Texels 2..5 of rows 1..3 of the upload go to 10, 4.
    var placed = new PlacedSubresourceFootPrint { Offset = 512, Footprint = new SubresourceFootPrint(Format.R32_UInt, 32, 16, 1, 256) };
    list.CopyTextureRegion(new TextureCopyLocation(storage, 0), 10, 4, 0, new TextureCopyLocation(upload, placed), new Vortice.Mathematics.Box(2, 1, 0, 6, 4, 1));
    list.ResourceBarrierTransition(storage, ResourceStates.CopyDest, ResourceStates.CopySource);
    TextureCopyLocation Out(ulong offset, Format format, uint width, uint height) =>
        new(back, new PlacedSubresourceFootPrint { Offset = offset, Footprint = new SubresourceFootPrint(format, width, height, 1, 256) });
    list.CopyTextureRegion(Out(0, Format.R8G8B8A8_Typeless, 16, 8), 0, 0, 0, new TextureCopyLocation(color, 3));
    list.CopyTextureRegion(Out(4096, Format.R32_Typeless, 32, 16), 0, 0, 0, new TextureCopyLocation(depth, 2));
    list.CopyTextureRegion(Out(8192, Format.R8_Typeless, 32, 16), 0, 0, 0, new TextureCopyLocation(depth, 6));
    list.CopyTextureRegion(Out(12288, Format.R32_UInt, 32, 16), 0, 0, 0, new TextureCopyLocation(storage, 0));
    list.CopyTextureRegion(Out(16384, Format.R16G16_UInt, 32, 16), 0, 0, 0, new TextureCopyLocation(written, 0));
    list.CopyTextureRegion(Out(20480, Format.R8G8B8A8_UNorm, 32, 16), 0, 0, 0, new TextureCopyLocation(newer, 0));
    list.ResourceBarrierTransition(back, ResourceStates.CopyDest, ResourceStates.Common);
    list.Close();
    var commands = VkStandIn.State<VkListState>(list.NativePointer).Commands;
    var submit = new VkSubmitInfo { commandBufferCount = 1, pCommandBuffers = &commands };
    own.DeviceApi.vkQueueSubmit(own.GraphicsQueue, 1, &submit, default);
    own.DeviceApi.vkDeviceWaitIdle(own.Device);

    var bytes = (byte*)to;
    int last = 7 * 256 + 15 * 4; // last texel of the 16x8 mip
    Expect(Math.Abs(bytes[last] - 188) <= 1 && bytes[last + 1] == 0 && bytes[last + 2] == 255, "stand-in clears one sRGB mip and layer");
    Expect(*(float*)(bytes + 4096 + 15 * 256 + 31 * 4) == 0.75f && bytes[8192 + 15 * 256 + 31] == 7, "stand-in clears depth and stencil apart");
    uint Texel(int x, int y) => *(uint*)(bytes + 12288 + y * 256 + x * 4);
    uint Source(int x, int y) => (uint)(128 + y * 64 + x);
    Expect(Texel(10, 4) == Source(2, 1) && Texel(13, 6) == Source(5, 3) && Texel(14, 6) == 5 && Texel(9, 4) == 5 && Texel(10, 7) == 5,
        "stand-in copies a region of a placed footprint");
    Expect(*(uint*)(bytes + 16384 + 15 * 256 + 31 * 4) == 511 && *(uint*)(bytes + 16384 + 256) == 32,
        "a texture written by the CPU copies without a barrier");
    Expect(*(uint*)(bytes + 20480 + 15 * 256 + 31 * 4) == 0xFF0000FF, "a texture in reused memory clears");
}

static void CheckDescriptors(ID3D12Device device, Action<bool, string> Expect)
{
    var kind = DescriptorHeapType.ConstantBufferViewShaderResourceViewUnorderedAccessView;
    using var from = device.CreateDescriptorHeap<ID3D12DescriptorHeap>(new DescriptorHeapDescription(kind, 4));
    using var to = device.CreateDescriptorHeap<ID3D12DescriptorHeap>(new DescriptorHeapDescription(kind, 4, DescriptorHeapFlags.ShaderVisible));
    int step = (int)device.GetDescriptorHandleIncrementSize(kind);
    CpuDescriptorHandle source = from.GetCPUDescriptorHandleForHeapStart(), target = to.GetCPUDescriptorHandleForHeapStart();
    for (uint i = 0; i < 4; i++)
        device.CreateConstantBufferView(new ConstantBufferViewDescription(0x1000 * (i + 1), 256), source + (int)i * step);
    device.CreateRenderTargetView(null, new RenderTargetViewDescription { Format = Format.R8G8B8A8_UNorm_SRgb,
        ViewDimension = RenderTargetViewDimension.Texture2DArray, Texture2DArray = new Texture2DArrayRenderTargetView { MipSlice = 1, FirstArraySlice = 5, ArraySize = 2 } },
        source + 3 * step);
    // Two ranges of 1 and 3 into two ranges of 2.
    device.CopyDescriptors(2, new[] { target + 2 * step, target }, new uint[] { 2, 2 }, 2, new[] { source, source + step }, new uint[] { 1, 3 }, kind);
    ulong Address(int slot) => VkViewSlot.At(target + slot * step).Description<ConstantBufferViewDescription>().BufferLocation;
    ref var view = ref VkViewSlot.At(target + step);
    var description = view.Description<RenderTargetViewDescription>();
    Expect(Address(2) == 0x1000 && Address(3) == 0x2000 && Address(0) == 0x3000 && view.Kind == VkViewKind.RenderTarget && view.Described &&
        description.Format == Format.R8G8B8A8_UNorm_SRgb && description.Texture2DArray is { MipSlice: 1, FirstArraySlice: 5, ArraySize: 2 },
        "stand-in descriptor heaps record and copy views");
}

static unsafe void CheckResources(ID3D12Device device, Action<bool, string> Expect)
{
    VkResourceHandle.Released = pointer =>
    {
        Keen.VRage.Render12.Resources.Utilities.INonpooledGPUResource owned = VkResourceTable.Shared.TryImage(pointer, out var image, out _) ? image :
            VkResourceTable.Shared.TryBuffer(pointer, out var buffer, out _) ? buffer : null;
        VkResourceTable.Shared.Remove(pointer);
        owned?.GPUDispose();
    };
    ResourceAllocationInfo Size(ResourceDescription description)
    {
        ResourceAllocationInfo info;
        ((delegate* unmanaged<nint, ResourceAllocationInfo*, uint, uint, ResourceDescription*, void*>)(*(nint**)device.NativePointer)[25])(
            device.NativePointer, &info, 0, 1, &description);
        return info;
    }

    var small = ResourceDescription.Texture2D(Format.BC7_UNorm_SRgb, 64, 64, 1, 7);
    small.Alignment = 4096;
    var target = ResourceDescription.Texture2D(Format.R8G8B8A8_Typeless, 640, 360, 1, 1, 1, 0,
        ResourceFlags.AllowRenderTarget | ResourceFlags.AllowUnorderedAccess);
    var depth = ResourceDescription.Texture2D(Format.R32G8X24_Typeless, 640, 360, 1, 1, 1, 0, ResourceFlags.AllowDepthStencil);
    var need = Size(target);
    Expect(Size(small) is { Alignment: 4096, SizeInBytes: > 0 and <= 65536 } && need.SizeInBytes >= 640 * 360 * 4 &&
        need.Alignment >= 65536 && Size(ResourceDescription.Buffer(100)).SizeInBytes == 65536, "stand-in resource sizes");

    // Offsets and pitches as the D3D12 layout rules give them.
    var layouts = new PlacedSubresourceFootPrint[7];
    var rows = new uint[7];
    var sizes = new ulong[7];
    device.GetCopyableFootprints(small, 0, 7, 0, layouts, rows, sizes, out ulong total);
    Expect(layouts[0].Footprint.RowPitch == 256 && rows[0] == 16 && sizes[0] == 256 && layouts[1].Offset == 4096 &&
        rows[1] == 8 && sizes[1] == 128 && layouts[1].Footprint.RowPitch == 256 && layouts[6].Footprint.Width == 4 && sizes[6] == 16 &&
        total == layouts[6].Offset + 16, "stand-in footprints of a compressed mip chain");
    device.GetCopyableFootprints(depth, 0, 2, 0, layouts, rows, sizes, out _);
    Expect(sizes[0] == 640 * 4 && sizes[1] == 640 && layouts[1].Footprint.Format == Format.R8_Typeless &&
        layouts[1].Offset == 2560 * 360, "stand-in footprints of depth and stencil");

    var heap = device.CreateHeap<ID3D12Heap>(new HeapDescription(need.SizeInBytes, HeapProperties.DefaultHeapProperties, 65536, HeapFlags.None));
    var first = device.CreatePlacedResource<ID3D12Resource>(heap, 0, target, ResourceStates.RenderTarget);
    var alias = device.CreatePlacedResource<ID3D12Resource>(heap, 0, target, ResourceStates.PixelShaderResource);
    bool refused = false;
    try { device.CreatePlacedResource<ID3D12Resource>(heap, 65536, target, ResourceStates.Common); } catch (SharpGen.Runtime.SharpGenException) { refused = true; }
    var stencil = device.CreateCommittedResource<ID3D12Resource>(HeapProperties.DefaultHeapProperties, HeapFlags.None, depth, ResourceStates.DepthWrite);
    var zeroed = device.CreateCommittedResource<ID3D12Resource>(HeapProperties.DefaultHeapProperties, HeapFlags.None,
        ResourceDescription.Buffer(4096), ResourceStates.Common);
    var back = device.CreateCommittedResource<ID3D12Resource>(HeapProperties.ReadbackHeapProperties, HeapFlags.None,
        ResourceDescription.Buffer(4096), ResourceStates.CopyDest);
    void* mapped = null;
    Expect(refused && back.Map(0, &mapped).Success && zeroed.GPUVirtualAddress != 0 && VkResourceTable.Shared.Count == 5,
        "stand-in heaps place and alias, and refuse what does not fit");
    new Span<byte>(mapped, 4096).Fill(0xCD);
    var table = VkResourceTable.Shared;
    table.TryBuffer(zeroed.NativePointer, out var expected, out _);
    Expect(table.TryBufferAt(zeroed.GPUVirtualAddress + 100, out var found, out ulong at) && at == 100 && found == expected &&
        !table.TryBufferAt(0, out _, out _) && !(table.TryBufferAt(zeroed.GPUVirtualAddress + 4096, out found, out _) && found == expected),
        "the resource table finds a buffer by GPU address");

    var own = VkStandIn.State<VkContext>(device.NativePointer);
    var api = own.DeviceApi;
    var allocators = new VkStandIn("ID3D12CommandAllocator", Console.WriteLine);
    var allocator = new TestAllocator(own);
    var allocatorObject = new ID3D12CommandAllocator(allocators.Create(allocator));
    var commands = device.CreateCommandList<ID3D12GraphicsCommandList4>(0, CommandListType.Direct, allocatorObject);
    bool recorded = VkStandalone.RecordInitialWork(own, VkStandIn.State<VkListState>(commands.NativePointer).Commands);
    // What Render12 does with an aliased target, a depth target and a readback.
    commands.ResourceBarrier(new ResourceBarrier(new ResourceAliasingBarrier(alias, first)));
    commands.DiscardResource(first);
    commands.ResourceBarrierTransition(first, ResourceStates.RenderTarget, ResourceStates.CopySource);
    commands.ResourceBarrierTransition(stencil, ResourceStates.DepthWrite, ResourceStates.DepthRead | ResourceStates.PixelShaderResource, 0);
    commands.ResourceBarrierTransition(zeroed, ResourceStates.Common, ResourceStates.CopySource);
    commands.CopyBufferRegion(back, 0, zeroed, 0, 4096);
    commands.ResourceBarrierTransition(back, ResourceStates.CopyDest, ResourceStates.Common);
    commands.Close();
    var buffer = VkStandIn.State<VkListState>(commands.NativePointer).Commands;
    var submit = new VkSubmitInfo { commandBufferCount = 1, pCommandBuffers = &buffer };
    api.vkQueueSubmit(own.GraphicsQueue, 1, &submit, default);
    api.vkDeviceWaitIdle(own.Device);
    Expect(recorded && !VkStandalone.RecordInitialWork(own, buffer) && new Span<byte>(mapped, 4096).IndexOfAnyExcept((byte)0) < 0,
        "stand-in list records initial states, zeroed buffers, barriers and a copy");
    commands.Dispose();
    allocatorObject.Dispose();
    foreach (var resource in new ID3D12Resource[] { first, alias, stencil, zeroed, back })
        resource.Dispose();
    heap.Dispose();
    Expect(own.Memory.Statistics().Used == 0 && VkResourceTable.Shared.Count == 0, "stand-in resources free their memory");
}

[System.Runtime.InteropServices.UnmanagedCallersOnly]
static uint NodeCount(nint self) => VkStandIn.State<VkContext>(self).GraphicsFamily + 1;

static byte[] Compile(string scratch, string profile, string source)
{
    string dxc = Environment.GetEnvironmentVariable("SE2VK_DXC") ??
        Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../../third_party/dxc-linux/bin/dxc"));
    string input = Path.Combine(scratch, profile + ".hlsl"), output = Path.Combine(scratch, profile + ".spv");
    File.WriteAllText(input, source);
    var start = new ProcessStartInfo(dxc, new[] { "-T", profile, "-E", "main", "-spirv", "-fspv-target-env=vulkan1.3",
        "-fvk-use-dx-layout", "-Fo", output, input }) { RedirectStandardError = true };
    using var process = Process.Start(start)!;
    string errors = process.StandardError.ReadToEnd();
    process.WaitForExit();
    if (process.ExitCode != 0)
        throw new InvalidOperationException($"dxc {profile}: {errors}");
    return File.ReadAllBytes(output);
}

internal sealed class Disposed : IDisposable
{
    internal bool Value;
    public void Dispose() => Value = true;
}

internal sealed unsafe class TestAllocator : IVkCommandAllocator, IDisposable
{
    private readonly VkContext _context;
    private VkCommandPool _pool;

    internal TestAllocator(VkContext context)
    {
        _context = context;
        var info = new VkCommandPoolCreateInfo { queueFamilyIndex = context.GraphicsFamily };
        context.DeviceApi.vkCreateCommandPool(context.Device, &info, null, out _pool);
    }

    public VkCommandBuffer Begin()
    {
        var info = new VkCommandBufferAllocateInfo { commandPool = _pool, level = VkCommandBufferLevel.Primary, commandBufferCount = 1 };
        VkCommandBuffer commands;
        _context.DeviceApi.vkAllocateCommandBuffers(_context.Device, &info, &commands);
        var begin = new VkCommandBufferBeginInfo { flags = VkCommandBufferUsageFlags.OneTimeSubmit };
        _context.DeviceApi.vkBeginCommandBuffer(commands, &begin);
        return commands;
    }

    public void Dispose()
    {
        if (_pool.Handle != 0)
            _context.DeviceApi.vkDestroyCommandPool(_context.Device, _pool, null);
        _pool = default;
    }
}
