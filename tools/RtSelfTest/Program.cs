// Self-check for the ray tracing stand-ins: builds, copies, compacts and updates structures through ID3D12GraphicsCommandList4,
// traces them with an ID3D12StateObject made from SPIR-V libraries, and compares every ray with a CPU reference.
// Run: SE2VK_VALIDATION=1 VK_KHRONOS_VALIDATION_VALIDATE_SYNC=true dotnet run -c Release --project tools/RtSelfTest
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using Keen.VRage.Render12.Resources.Utilities;
using SE2VK;
using Vortice.Direct3D12;
using Vortice.DXGI;
using Vortice.Vulkan;

unsafe
{
    const int Size = 64;
    int failures = 0;
    void Expect(bool ok, string what)
    {
        Console.WriteLine((ok ? "PASS " : "FAIL ") + what);
        if (!ok)
            failures++;
    }

    var log = new List<string>();
    void Log(string line)
    {
        Console.WriteLine(line);
        log.Add(line);
    }

    var retired = new List<INonpooledGPUResource>();
    VkAccelerationStructures.Retire = retired.Add;
    VkResourceHandle.Released = pointer => VkResourceTable.Shared.Remove(pointer);

    var context = VkContext.CreateStandalone(null, ["VK_KHR_surface"], Log);
    var api = context.DeviceApi;
    var memory = new VkMemoryAllocator(api, context.Device, context.InstanceApi, context.PhysicalDevice, deviceAddress: true);
    var device = new ID3D12Device8(VkStandalone.Device(Log).Create(context));
    var state = new VkListState { Context = context };
    var list = new ID3D12GraphicsCommandList4(VkStandalone.CommandList(Log).Create(state));

    var owned = new List<(VkOwnedBuffer Buffer, ID3D12Resource Resource)>();
    // SE2VK_SELFTEST_FAULT=1 leaves out the structure storage usage to prove that the validation layer reports errors in this run.
    var storage = Environment.GetEnvironmentVariable("SE2VK_SELFTEST_FAULT") == "1" ? 0 : VkBufferUsageFlags.AccelerationStructureStorageKHR;
    VkOwnedBuffer Buffer(string name, ulong size, VkMemoryUse use = VkMemoryUse.Device)
    {
        var buffer = new VkOwnedBuffer(api, context.Device, memory, [context.GraphicsFamily], name, size, storage |
            VkBufferUsageFlags.ShaderDeviceAddress | VkBufferUsageFlags.AccelerationStructureBuildInputReadOnlyKHR |
            VkBufferUsageFlags.ShaderBindingTableKHR | VkBufferUsageFlags.StorageBuffer | VkBufferUsageFlags.TransferSrc |
            VkBufferUsageFlags.TransferDst, use);
        var resource = VkResourceHandle.Create(ResourceDescription.Buffer(size), HeapType.Default, buffer.Address, (nint)buffer.Mapped);
        VkResourceTable.Shared.Register(resource.NativePointer, buffer, VkState.Undefined);
        owned.Add((buffer, resource));
        return buffer;
    }

    var poolInfo = new VkCommandPoolCreateInfo { queueFamilyIndex = context.GraphicsFamily };
    api.vkCreateCommandPool(context.Device, &poolInfo, null, out var pool);
    void Submit(Action record)
    {
        var allocate = new VkCommandBufferAllocateInfo { commandPool = pool, level = VkCommandBufferLevel.Primary, commandBufferCount = 1 };
        VkCommandBuffer commands;
        api.vkAllocateCommandBuffers(context.Device, &allocate, &commands);
        var begin = new VkCommandBufferBeginInfo { flags = VkCommandBufferUsageFlags.OneTimeSubmit };
        api.vkBeginCommandBuffer(commands, &begin);
        state.Commands = commands;
        record();
        api.vkEndCommandBuffer(commands);
        var submit = new VkSubmitInfo { commandBufferCount = 1, pCommandBuffers = &commands };
        VkContextChecks.Check(api.vkQueueSubmit(context.GraphicsQueue, 1, &submit, default), "submit");
        VkContextChecks.Check(api.vkQueueWaitIdle(context.GraphicsQueue), "wait");
    }

    // A quad of two triangles, moved 3 along z by the geometry transform.
    var geometry = Buffer("geometry", 256, VkMemoryUse.Upload);
    float[] vertices = [-1, -1, 0, 1, -1, 0, 1, 1, 0, -1, 1, 0], transform = [1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 3];
    uint[] indices = [0, 1, 2, 0, 2, 3];
    vertices.CopyTo(new Span<float>(geometry.Mapped, 12));
    indices.CopyTo(new Span<uint>(geometry.Mapped + 64, 6));
    transform.CopyTo(new Span<float>(geometry.Mapped + 128, 12));
    var bottom = new BuildRaytracingAccelerationStructureInputs
    {
        Type = RaytracingAccelerationStructureType.BottomLevel, Layout = ElementsLayout.Array, DescriptorsCount = 1,
        Flags = RaytracingAccelerationStructureBuildFlags.AllowUpdate | RaytracingAccelerationStructureBuildFlags.AllowCompaction,
        GeometryDescriptions =
        [
            new RaytracingGeometryDescription
            {
                Type = RaytracingGeometryType.Triangles, Flags = RaytracingGeometryFlags.None,
                Triangles = new RaytracingGeometryTrianglesDescription
                {
                    VertexBuffer = new GpuVirtualAddressAndStride { StartAddress = geometry.Address, StrideInBytes = 12 },
                    VertexFormat = Format.R32G32B32_Float, VertexCount = 4, IndexBuffer = geometry.Address + 64,
                    IndexFormat = Format.R32_UInt, IndexCount = 6, Transform3x4 = geometry.Address + 128,
                },
            },
        ],
    };
    var top = new BuildRaytracingAccelerationStructureInputs
    {
        Type = RaytracingAccelerationStructureType.TopLevel, Layout = ElementsLayout.Array, DescriptorsCount = 2,
    };
    var bottomInfo = device.GetRaytracingAccelerationStructurePrebuildInfo(bottom);
    var topInfo = device.GetRaytracingAccelerationStructurePrebuildInfo(top);
    Expect(bottomInfo.ResultDataMaxSizeInBytes > 0 && bottomInfo.ScratchDataSizeInBytes > 0 && bottomInfo.UpdateScratchDataSizeInBytes > 0 &&
        topInfo.ResultDataMaxSizeInBytes > 0, $"prebuild info: BLAS {bottomInfo.ResultDataMaxSizeInBytes} B, TLAS {topInfo.ResultDataMaxSizeInBytes} B");

    var scratchBuffer = Buffer("scratch", Math.Max(bottomInfo.ScratchDataSizeInBytes, topInfo.ScratchDataSizeInBytes) + 256);
    ulong scratch = (scratchBuffer.Address + 255) & ~255ul;
    var original = Buffer("BLAS", bottomInfo.ResultDataMaxSizeInBytes);
    var clone = Buffer("cloned BLAS", bottomInfo.ResultDataMaxSizeInBytes);
    var tlas = Buffer("TLAS", topInfo.ResultDataMaxSizeInBytes);
    var info = Buffer("postbuild info", 8, VkMemoryUse.Readback);
    Submit(() =>
    {
        list.BuildRaytracingAccelerationStructure(new BuildRaytracingAccelerationStructureDescription
        {
            Inputs = bottom, DestinationAccelerationStructureData = original.Address, ScratchAccelerationStructureData = scratch,
        }, [new() { DestBuffer = info.Address, InfoType = RaytracingAccelerationStructurePostBuildInfoType.CompactedSize }]);
        list.CopyRaytracingAccelerationStructure(clone.Address, original.Address, RaytracingAccelerationStructureCopyMode.Clone);
    });
    ulong compactedSize = *(ulong*)info.Mapped;
    Expect(compactedSize > 0 && compactedSize <= bottomInfo.ResultDataMaxSizeInBytes, $"postbuild info: compacted size {compactedSize} B");

    // State object in the shape Render12 builds it.
    string scratchFolder = Directory.CreateTempSubdirectory("se2vk-rt-").FullName;
    byte[] raygenLibrary = Compile(scratchFolder, """
        struct Payload { uint4 Value; };
        [[vk::binding(0, 0)]] RaytracingAccelerationStructure Scene : register(t0);
        [[vk::binding(1, 0)]] RWStructuredBuffer<uint4> Output : register(u0);
        [shader("raygeneration")] void RayGen()
        {
            uint2 id = DispatchRaysIndex().xy, size = DispatchRaysDimensions().xy;
            RayDesc ray;
            ray.Origin = float3((id + 0.5) / size * 2 - 1, -1);
            ray.Direction = float3(0, 0, 1);
            ray.TMin = 0;
            ray.TMax = 100;
            Payload payload;
            payload.Value = 0xFFFFFFFF;
            TraceRay(Scene, RAY_FLAG_NONE, 0xFF, 0, 1, 0, ray, payload);
            Output[id.y * size.x + id.x] = payload.Value;
        }
        [shader("miss")] void Miss(inout Payload payload) { payload.Value = 0; }
        """);
    byte[] hitLibrary = Compile(scratchFolder, """
        struct Payload { uint4 Value; };
        uint4 Hit(uint group) { return uint4(group, InstanceID(), PrimitiveIndex(), asuint(RayTCurrent())); }
        [shader("closesthit")] void Hit0(inout Payload payload, BuiltInTriangleIntersectionAttributes a) { payload.Value = Hit(1); }
        [shader("closesthit")] void Hit1(inout Payload payload, BuiltInTriangleIntersectionAttributes a) { payload.Value = Hit(2); }
        [shader("anyhit")] void SkipSecond(inout Payload payload, BuiltInTriangleIntersectionAttributes a)
        {
            if (PrimitiveIndex() == 1)
                IgnoreHit();
        }
        """);
    using (var graphics = device.CreateGraphicsPipelineState<ID3D12PipelineState>(new GraphicsPipelineStateDescription()))
    using (var compute = device.CreateComputePipelineState<ID3D12PipelineState>(new ComputePipelineStateDescription()))
    using (var signature = device.CreateCommandSignature<ID3D12CommandSignature>(new CommandSignatureDescription(), null))
    {
        (graphics.Name, compute.Name, signature.Name) = ("first", "Compute PSO", "Signature");
        graphics.Name = "Graphics PSO";
        list.SetPipelineState(graphics);
        list.DrawInstanced(3, 1, 0, 0);
        list.DrawIndexedInstanced(3, 1, 0, 0, 0);
        list.SetPipelineState(compute);
        list.Dispatch(1, 1, 1);
        Expect(graphics.Name == "Graphics PSO" && signature.Name == "Signature" && log.TakeLast(2).SequenceEqual(
            ["Not ported to Vulkan: pipeline Graphics PSO.", "Not ported to Vulkan: pipeline Compute PSO."]),
            "placeholder pipelines keep their names, and draws that are not native log them once");
    }

    var factory = new VkPipelineFactory(api, context.Device, context.DescriptorBuffer, null);
    var layout = factory.PushLayout([new(0, VkDescriptorType.AccelerationStructureKHR), new(1, VkDescriptorType.StorageBuffer)]).Layout;
    using var root = new ID3D12RootSignature(new VkStandIn("ID3D12RootSignature", Log).Create(new VkRootSignature { Layout = layout }));
    ID3D12StateObject StateObject(byte[] first, byte[] second)
    {
        static StateSubObject Library(byte[] code, params string[] names) =>
            new(new DxilLibraryDescription(code, names.Select(name => new ExportDescription { Name = name }).ToArray()));
        var config = new StateSubObject(new RaytracingShaderConfig(16, 8));
        return device.CreateStateObject<ID3D12StateObject>(new StateObjectDescription(StateObjectType.RaytracingPipeline,
        [
            Library(first, "RayGen", "Miss"), Library(second, "Hit0", "Hit1", "SkipSecond"),
            new(new HitGroupDescription("HG0_0", HitGroupType.Triangles, null, "Hit0")),
            new(new HitGroupDescription("HG1_0", HitGroupType.Triangles, "SkipSecond", "Hit1")),
            config, new(new SubObjectToExportsAssociation(config, "RayGen", "Miss", "Hit0", "Hit1", "SkipSecond")),
            new(new RaytracingPipelineConfig(1)), new(new GlobalRootSignature(root)),
        ]));
    }

    var pipeline = StateObject(raygenLibrary, hitLibrary);
    var table = Buffer("shader table", 256, VkMemoryUse.Upload);
    using (var properties = pipeline.QueryInterface<ID3D12StateObjectProperties>())
    {
        // Render12's layout: ray generation at 0, misses at 64, hit groups after them.
        foreach (var (name, offset) in new[] { ("RayGen", 0), ("Miss", 64), ("HG0_0", 128), ("HG1_0", 160) })
            new ReadOnlySpan<byte>((void*)properties.GetShaderIdentifier(name), 32).CopyTo(new Span<byte>(table.Mapped + offset, 32));
        Expect(properties.GetShaderIdentifier("Hit0") == 0 && !new Span<byte>(table.Mapped + 160, 32).SequenceEqual(new Span<byte>(table.Mapped + 128, 32)) &&
            new Span<byte>(table.Mapped, 32).ContainsAnyExcept((byte)0), "state object gives identifiers for exports and none for hit shaders");
    }

    var instances = Buffer("instances", 256, VkMemoryUse.Upload);
    void Instance(int index, float x, uint id, ulong structure)
    {
        byte* data = instances.Mapped + index * 64;
        new float[] { 0.4f, 0, 0, x, 0, 0.4f, 0, 0.01f, 0, 0, 0.4f, index }.CopyTo(new Span<float>(data, 12));
        ((uint*)data)[12] = id | 0xFFu << 24;
        ((uint*)data)[13] = (uint)index; // hit group
        ((ulong*)data)[7] = structure;
    }

    var output = Buffer("output", Size * Size * 16);
    var readback = Buffer("readback", Size * Size * 16, VkMemoryUse.Readback);
    var push = (delegate* unmanaged<VkCommandBuffer, VkPipelineBindPoint, VkPipelineLayout, uint, uint, VkWriteDescriptorSet*, void>)
        context.InstanceApi.vkGetDeviceProcAddr(context.Device, "vkCmdPushDescriptorSetKHR"u8).Value;
    void Trace()
    {
        top.InstanceDescriptions = instances.Address;
        list.BuildRaytracingAccelerationStructure(new BuildRaytracingAccelerationStructureDescription
        {
            Inputs = top, DestinationAccelerationStructureData = tlas.Address, ScratchAccelerationStructureData = scratch,
        });
        var scene = VkAccelerationStructures.For(context).At(tlas.Address);
        var sceneWrite = new VkWriteDescriptorSetAccelerationStructureKHR { accelerationStructureCount = 1, pAccelerationStructures = &scene };
        var outputInfo = output.Descriptor();
        var writes = stackalloc VkWriteDescriptorSet[2];
        writes[0] = new() { pNext = &sceneWrite, dstBinding = 0, descriptorCount = 1, descriptorType = VkDescriptorType.AccelerationStructureKHR };
        writes[1] = new() { dstBinding = 1, descriptorCount = 1, descriptorType = VkDescriptorType.StorageBuffer, pBufferInfo = &outputInfo };
        push(state.Commands, VkPipelineBindPoint.RayTracingKHR, layout, 0, 2, writes);
        list.SetPipelineState1(pipeline);
        list.DispatchRays(new DispatchRaysDescription
        {
            RayGenerationShaderRecord = new GpuVirtualAddressRange { StartAddress = table.Address, SizeInBytes = 32 },
            MissShaderTable = new GpuVirtualAddressRangeAndStride { StartAddress = table.Address + 64, SizeInBytes = 32, StrideInBytes = 32 },
            HitGroupTable = new GpuVirtualAddressRangeAndStride { StartAddress = table.Address + 128, SizeInBytes = 64, StrideInBytes = 32 },
            Width = Size, Height = Size, Depth = 1,
        });
        var region = new VkBufferCopy { size = output.Size };
        api.vkCmdCopyBuffer(state.Commands, output.Buffer, readback.Buffer, 1, &region);
    }

    void Compare(float z, string what)
    {
        var results = new ReadOnlySpan<uint>(readback.Mapped, Size * Size * 4);
        int wrong = 0, hits = 0;
        for (int i = 0; i < Size * Size; i++)
        {
            float x = (i % Size + 0.5f) / Size * 2 - 1, y = (i / Size + 0.5f) / Size * 2 - 1;
            uint group = x < 0 ? 1u : 2u;
            float localX = (x - (x < 0 ? -0.5f : 0.5f)) / 0.4f, localY = (y - 0.01f) / 0.4f;
            uint primitive = localY > localX ? 1u : 0u;
            bool hit = Math.Abs(localX) < 1 && Math.Abs(localY) < 1 && !(group == 2 && primitive == 1);
            var actual = results.Slice(i * 4, 4);
            hits += hit ? 1 : 0;
            float distance = 0.4f * (z + 3) + (group - 1) + 1;
            bool same = hit ? actual[0] == group && actual[1] == 5 + group && actual[2] == primitive &&
                Math.Abs(BitConverter.UInt32BitsToSingle(actual[3]) - distance) < 1e-5f : !actual.ContainsAnyExcept(0u);
            wrong += same ? 0 : 1;
        }
        Expect(wrong == 0 && hits > 500, $"{what}: {Size * Size} rays, {hits} hits, {wrong} differ from the CPU reference");
    }

    var compact = Buffer("compacted BLAS", 256 + compactedSize);
    ulong compactAddress = compact.Address + (0 - compact.Address & 255);
    Instance(0, -0.5f, 6, compactAddress);
    Instance(1, 0.5f, 7, clone.Address);
    Submit(() =>
    {
        list.CopyRaytracingAccelerationStructure(compactAddress, original.Address, RaytracingAccelerationStructureCopyMode.Compact);
        Trace();
    });
    Compare(0, "compacted and cloned BLAS");

    for (int i = 0; i < 4; i++)
        ((float*)geometry.Mapped)[i * 3 + 2] = 2;
    Instance(0, -0.5f, 6, original.Address);
    Instance(1, 0.5f, 7, original.Address);
    Submit(() =>
    {
        bottom.Flags |= RaytracingAccelerationStructureBuildFlags.PerformUpdate;
        list.BuildRaytracingAccelerationStructure(new BuildRaytracingAccelerationStructureDescription
        {
            Inputs = bottom, DestinationAccelerationStructureData = original.Address, SourceAccelerationStructureData = original.Address,
            ScratchAccelerationStructureData = scratch,
        });
        Trace();
    });
    Compare(2, "BLAS updated in place");

    // Render12 passes DXIL, which only RayTracingDispatchPatch can trace.
    using (var dxil = StateObject([1, 2, 3, 4], [1, 2, 3, 4]))
    {
        using (var properties = dxil.QueryInterface<ID3D12StateObjectProperties>())
            Expect(new[] { "RayGen", "Miss", "HG0_0", "HG1_0" }.All(name => properties.GetShaderIdentifier(name) is var id && id != 0 &&
                !new Span<byte>((void*)id, 32).ContainsAnyExcept((byte)0)), "DXIL state object gives null identifiers");
        dxil.Name = "DXIL rays";
        Submit(() =>
        {
            list.SetPipelineState1(dxil);
            list.DispatchRays(default);
            list.DispatchRays(default);
        });
        Expect(log.Count(line => line == "Not ported to Vulkan: pipeline DXIL rays.") == 1 && VkStandIn.Report().Contains("pipeline DXIL rays x2"),
            "a DXIL dispatch is skipped and logged once by name");
    }
    int before = log.Count;
    bottom.GeometryDescriptions[0].Triangles.VertexFormat = Format.R16G16_Float;
    Expect(device.GetRaytracingAccelerationStructurePrebuildInfo(bottom).ResultDataMaxSizeInBytes == 0 && log.Count == before + 1,
        "an unsupported vertex format is logged and gives size 0");

    pipeline.Dispose();
    list.Dispose();
    foreach (var item in retired)
        item.GPUDispose();
    factory.Dispose();
    api.vkDestroyCommandPool(context.Device, pool, null);
    foreach (var (buffer, resource) in owned)
    {
        resource.Dispose();
        buffer.GPUDispose();
    }
    memory.Dispose();
    device.Dispose(); // destroys the structures, then the device
    Directory.Delete(scratchFolder, true);
    Console.WriteLine(failures == 0 ? "ALL PASS" : $"{failures} FAILED");
    return failures == 0 ? 0 : 1;
}

static byte[] Compile(string folder, string source)
{
    string dxc = Environment.GetEnvironmentVariable("SE2VK_DXC") ??
        Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../../third_party/dxc-linux/bin/dxc"));
    string input = Path.Combine(folder, "library.hlsl"), output = Path.Combine(folder, "library.spv");
    File.WriteAllText(input, source);
    var start = new ProcessStartInfo(dxc, ["-T", "lib_6_6", "-spirv", "-fspv-target-env=vulkan1.3", "-fvk-use-dx-layout", "-Fo", output, input])
        { RedirectStandardError = true };
    using var process = Process.Start(start)!;
    string errors = process.StandardError.ReadToEnd();
    process.WaitForExit();
    if (process.ExitCode != 0)
        throw new InvalidOperationException($"dxc: {errors}");
    return File.ReadAllBytes(output);
}
