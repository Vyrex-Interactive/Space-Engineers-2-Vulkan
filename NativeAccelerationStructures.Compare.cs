using System;
using System.IO;
using System.Runtime.InteropServices;
using Keen.VRage.Render12.Core;
using Keen.VRage.Render12.Resources.Utilities;
using SE2VK.Shaders;
using Vortice.Direct3D12;
using Vortice.DXGI;
using Vortice.Vulkan;

namespace SE2VK;

// SE2VK_RT_AS_COMPARE=1: for selected builds the D3D12 path builds the game's structure, a Vulkan build of the same
// inputs goes into a private buffer, and a ray query pass traces identical rays through both and compares every hit.
internal sealed unsafe partial class NativeAccelerationStructures
{
    internal static readonly bool CompareEnabled = Environment.GetEnvironmentVariable("SE2VK_RT_AS_COMPARE") == "1";
    private const uint Rays = 65536;
    private const int TlasTests = 4, BlasTests = 24, TlasInterval = 300;

    private VkDescriptorSetLayout _compareDescriptors;
    private VkPipelineLayout _compareLayout;
    private VkPipeline _comparePipeline;
    private delegate* unmanaged<VkCommandBuffer, VkPipelineBindPoint, VkPipelineLayout, uint, uint, VkWriteDescriptorSet*, void> _pushDescriptors;
    private int _tlasSeen, _tlasTests, _blasTests;

    [StructLayout(LayoutKind.Sequential)]
    private struct CompareParameters
    {
        public ulong Instances, Vertices, Indices, Results;
        public uint Mode, Count, RayCount, VertexStride, Indexed, Pad0, Pad1, Pad2;
    }

    private const string CompareShader = """
        struct Parameters
        {
            uint64_t Instances; uint64_t Vertices; uint64_t Indices; uint64_t Results;
            uint Mode; uint Count; uint RayCount; uint VertexStride; uint Indexed; uint3 Pad;
        };
        [[vk::push_constant]] Parameters P;
        [[vk::binding(0, 0)]] RaytracingAccelerationStructure Reference;
        [[vk::binding(1, 0)]] RaytracingAccelerationStructure Candidate;

        float3 Position(uint triangleCorner)
        {
            uint index = P.Indexed != 0 ? vk::RawBufferLoad<uint>(P.Indices + triangleCorner * 4ull, 4) : triangleCorner;
            return vk::RawBufferLoad<float3>(P.Vertices + (uint64_t)index * P.VertexStride, 4);
        }

        float3 Spread(uint i, uint n)
        {
            float z = 1.0 - 2.0 * (i + 0.5) / n;
            float r = sqrt(saturate(1.0 - z * z));
            float phi = i * 2.39996323;
            return float3(r * cos(phi), r * sin(phi), z);
        }

        void Trace(RaytracingAccelerationStructure scene, RayDesc ray, uint64_t address)
        {
            RayQuery<RAY_FLAG_FORCE_OPAQUE> query;
            query.TraceRayInline(scene, RAY_FLAG_NONE, 0xFF, ray);
            while (query.Proceed()) { }
            uint4 hit = uint4(0xFFFFFFFF, 0, 0, 0);
            uint2 barycentrics = 0;
            if (query.CommittedStatus() == COMMITTED_TRIANGLE_HIT)
            {
                hit = uint4(asuint(query.CommittedRayT()), query.CommittedInstanceIndex(),
                    query.CommittedPrimitiveIndex(), query.CommittedGeometryIndex());
                barycentrics = asuint(query.CommittedTriangleBarycentrics());
            }
            vk::RawBufferStore<uint4>(address, hit, 16);
            vk::RawBufferStore<uint4>(address + 16, uint4(barycentrics, query.CommittedInstanceID(), 0), 16);
        }

        [numthreads(64, 1, 1)]
        void main(uint id : SV_DispatchThreadID)
        {
            if (id >= P.RayCount)
                return;
            RayDesc ray;
            ray.TMin = 0.0;
            ray.TMax = 1.0e7;
            if (P.Mode == 0)
            {
                uint64_t instance = P.Instances + (uint64_t)(id % P.Count) * 64;
                float4 row0 = vk::RawBufferLoad<float4>(instance, 16);
                float4 row1 = vk::RawBufferLoad<float4>(instance + 16, 16);
                float4 row2 = vk::RawBufferLoad<float4>(instance + 32, 16);
                ray.Origin = float3(row0.w, row1.w, row2.w);
                ray.Direction = Spread(id, P.RayCount);
            }
            else
            {
                uint face = id % P.Count;
                float3 a = Position(face * 3), b = Position(face * 3 + 1), c = Position(face * 3 + 2);
                float3 normal = cross(b - a, c - a);
                float area = length(normal);
                normal = area > 1.0e-12 ? normal / area : float3(0, 0, 1);
                float extent = max(max(length(b - a), length(c - a)), 1.0e-3);
                ray.Origin = (a + b + c) / 3.0 + normal * extent;
                // The first pass aims at each triangle; later passes leave its centroid in spread directions.
                ray.Direction = id < P.Count ? -normal : Spread(id, P.RayCount);
            }
            uint64_t result = P.Results + (uint64_t)id * 64;
            Trace(Reference, ray, result);
            Trace(Candidate, ray, result + 32);
        }
        """;

    private void CreateComparePipeline()
    {
        fixed (byte* name = "vkCmdPushDescriptorSetKHR\0"u8)
            _pushDescriptors = (delegate* unmanaged<VkCommandBuffer, VkPipelineBindPoint, VkPipelineLayout, uint, uint, VkWriteDescriptorSet*, void>)
                _instanceApi.vkGetDeviceProcAddr(_device, name).Value;
        if (_pushDescriptors == null)
            throw new NotSupportedException("The game's Vulkan device has no KHR push descriptors.");
        var (descriptorBuffer, _) = _interop.GetDescriptorBufferMode();

        string scratch = Directory.CreateTempSubdirectory("se2vk-rt-compare-").FullName;
        VkShaderModule module = default;
        try
        {
            string path = Path.Combine(scratch, "AccelerationCompare.hlsl");
            File.WriteAllText(path, CompareShader);
            var (spirv, errors) = new SpirvCompiler(scratch, scratch).Compile(path, "main", ShaderStage.Compute, [], "6_5",
                ["-spirv", "-fspv-target-env=vulkan1.2"]);
            if (spirv == null)
                throw new InvalidOperationException(errors);

            var bindings = stackalloc VkDescriptorSetLayoutBinding[2];
            for (uint i = 0; i < 2; i++)
                bindings[i] = new VkDescriptorSetLayoutBinding
                {
                    binding = i, descriptorType = VkDescriptorType.AccelerationStructureKHR, descriptorCount = 1,
                    stageFlags = VkShaderStageFlags.Compute,
                };
            var setInfo = new VkDescriptorSetLayoutCreateInfo
            {
                flags = VkDescriptorSetLayoutCreateFlags.PushDescriptor |
                    (descriptorBuffer ? VkDescriptorSetLayoutCreateFlags.DescriptorBufferEXT : 0),
                bindingCount = 2, pBindings = bindings,
            };
            Check(_api.vkCreateDescriptorSetLayout(_device, &setInfo, null, out _compareDescriptors), "create the compare descriptor layout");
            var range = new VkPushConstantRange { stageFlags = VkShaderStageFlags.Compute, size = (uint)sizeof(CompareParameters) };
            VkDescriptorSetLayout set = _compareDescriptors;
            var layoutInfo = new VkPipelineLayoutCreateInfo { setLayoutCount = 1, pSetLayouts = &set, pushConstantRangeCount = 1, pPushConstantRanges = &range };
            Check(_api.vkCreatePipelineLayout(_device, &layoutInfo, null, out _compareLayout), "create the compare pipeline layout");
            fixed (byte* code = spirv)
            {
                var info = new VkShaderModuleCreateInfo { pCode = (uint*)code, codeSize = (nuint)spirv.Length };
                Check(_api.vkCreateShaderModule(_device, &info, null, out module), "create the compare shader module");
            }
            fixed (byte* entry = "main\0"u8)
            {
                var info = new VkComputePipelineCreateInfo
                {
                    layout = _compareLayout,
                    stage = new VkPipelineShaderStageCreateInfo { stage = VkShaderStageFlags.Compute, module = module, pName = entry },
                    flags = descriptorBuffer ? VkPipelineCreateFlags.DescriptorBufferEXT : 0,
                };
                VkPipeline pipeline;
                Check(_api.vkCreateComputePipelines(_device, default, 1, &info, null, &pipeline), "create the compare pipeline");
                _comparePipeline = pipeline;
            }
            Plugin.Log("Acceleration structure comparison enabled: selected builds run on D3D12 and Vulkan and are traced with ray queries.");
        }
        finally
        {
            if (module.Handle != 0)
                _api.vkDestroyShaderModule(_device, module, null);
            Directory.Delete(scratch, recursive: true);
        }
    }

    private void DisposeCompare()
    {
        if (_comparePipeline.Handle != 0) _api.vkDestroyPipeline(_device, _comparePipeline, null);
        if (_compareLayout.Handle != 0) _api.vkDestroyPipelineLayout(_device, _compareLayout, null);
        if (_compareDescriptors.Handle != 0) _api.vkDestroyDescriptorSetLayout(_device, _compareDescriptors, null);
        _comparePipeline = default;
        _compareLayout = default;
        _compareDescriptors = default;
    }

    /// <summary>True when this build should go through D3D12 and then be compared with a private Vulkan build.</summary>
    internal bool WantsCompare(in BuildRaytracingAccelerationStructureDescription description)
    {
        if (_comparePipeline.Handle == 0)
            return false;
        var inputs = description.Inputs;
        if (inputs.Type == RaytracingAccelerationStructureType.TopLevel)
            return inputs.DescriptorsCount > 0 && ++_tlasSeen % TlasInterval == 0 && _tlasTests < TlasTests;
        var geometries = inputs.GeometryDescriptions;
        if (_blasTests >= BlasTests || inputs.DescriptorsCount != 1 || geometries == null || geometries.Length < 1)
            return false;
        var triangles = geometries[0].Triangles;
        uint primitives = (triangles.IndexFormat == Format.Unknown ? triangles.VertexCount : triangles.IndexCount) / 3;
        return geometries[0].Type == RaytracingGeometryType.Triangles && triangles.Transform3x4 == 0 && primitives >= 32 &&
            triangles.IndexFormat is Format.Unknown or Format.R32_UInt;
    }

    /// <summary>Records the comparison after the D3D12 build of <paramref name="description"/> in the same list.</summary>
    internal void Compare(ID3D12GraphicsCommandList list, in BuildRaytracingAccelerationStructureDescription description, ID3D12Resource destination)
    {
        if (!TryTranslate(description.Inputs, out var inputs))
            return;
        var sizes = GetSizes(ref inputs);
        bool top = inputs.Info.type == VkAccelerationStructureTypeKHR.TopLevel;
        var test = new CompareRun(this, top, inputs.Ranges[0].primitiveCount);
        try
        {
            if (!TryCreateOver(destination, description.DestinationAccelerationStructureData, sizes.accelerationStructureSize,
                inputs.Info.type, out var reference))
                throw new InvalidOperationException("The D3D12 destination could not be viewed as a Vulkan acceleration structure.");
            test.Structures.Add(reference);
            var candidate = test.CreateStructure(sizes.accelerationStructureSize, inputs.Info.type);
            var scratch = test.Allocate(Math.Max(sizes.buildScratchSize, 65536), VkBufferUsageFlags.StorageBuffer, false);
            var results = test.Allocate(Rays * 64ul, VkBufferUsageFlags.StorageBuffer, true);
            test.Results = results;

            VkCommandBuffer command = _interop.Begin(list);
            BuildBarrier(command);
            RecordBuild(command, ref inputs, candidate, scratch.Address);
            BuildBarrier(command);

            var parameters = new CompareParameters { Results = results.Address, RayCount = Rays };
            VkAccelerationStructureKHR traceReference = reference, traceCandidate = candidate;
            if (top)
            {
                parameters.Mode = 0;
                parameters.Count = inputs.Ranges[0].primitiveCount;
                parameters.Instances = description.Inputs.InstanceDescriptions;
            }
            else
            {
                // Wrap each bottom-level structure in a one-instance TLAS with an identity transform.
                var triangles = description.Inputs.GeometryDescriptions[0].Triangles;
                parameters.Mode = 1;
                parameters.Count = inputs.Ranges[0].primitiveCount;
                parameters.Vertices = triangles.VertexBuffer.StartAddress;
                parameters.VertexStride = (uint)triangles.VertexBuffer.StrideInBytes;
                parameters.Indices = triangles.IndexBuffer;
                parameters.Indexed = triangles.IndexFormat == Format.R32_UInt ? 1u : 0u;
                var instances = test.Allocate(128, VkBufferUsageFlags.AccelerationStructureBuildInputReadOnlyKHR, true);
                WriteInstance((byte*)instances.Mapped, description.DestinationAccelerationStructureData);
                WriteInstance((byte*)instances.Mapped + 64, AddressOf(candidate));
                traceReference = BuildSingleInstance(command, test, instances.Address, scratch.Address);
                BuildBarrier(command);
                traceCandidate = BuildSingleInstance(command, test, instances.Address + 64, scratch.Address);
                BuildBarrier(command);
            }

            _api.vkCmdBindPipeline(command, VkPipelineBindPoint.Compute, _comparePipeline);
            var structures = stackalloc VkAccelerationStructureKHR[2] { traceReference, traceCandidate };
            var structureWrites = stackalloc VkWriteDescriptorSetAccelerationStructureKHR[2];
            var writes = stackalloc VkWriteDescriptorSet[2];
            for (int i = 0; i < 2; i++)
            {
                structureWrites[i] = new VkWriteDescriptorSetAccelerationStructureKHR { accelerationStructureCount = 1, pAccelerationStructures = &structures[i] };
                writes[i] = new VkWriteDescriptorSet
                {
                    pNext = &structureWrites[i], dstBinding = (uint)i, descriptorCount = 1,
                    descriptorType = VkDescriptorType.AccelerationStructureKHR,
                };
            }
            _pushDescriptors(command, VkPipelineBindPoint.Compute, _compareLayout, 0, 2, writes);
            _api.vkCmdPushConstants(command, _compareLayout, VkShaderStageFlags.Compute, 0, (uint)sizeof(CompareParameters), &parameters);
            _api.vkCmdDispatch(command, Rays / 64, 1, 1);
            var barrier = new VkMemoryBarrier2
            {
                srcStageMask = VkPipelineStageFlags2.ComputeShader, srcAccessMask = VkAccessFlags2.ShaderStorageWrite,
                dstStageMask = VkPipelineStageFlags2.Host | VkPipelineStageFlags2.AllCommands,
                dstAccessMask = VkAccessFlags2.HostRead | VkAccessFlags2.MemoryRead | VkAccessFlags2.MemoryWrite,
            };
            var dependency = new VkDependencyInfo { memoryBarrierCount = 1, pMemoryBarriers = &barrier };
            _api.vkCmdPipelineBarrier2(command, &dependency);
            EndInterop(list);
            if (top) _tlasTests++; else _blasTests++;
            // The pool releases the run after the GPU has retired this frame; the results are read then.
            CoreSystems.GPUResourcePool.DelayedDisposeNonpooled(test);
        }
        catch (Exception error)
        {
            Plugin.Log($"Acceleration structure comparison could not be recorded: {error.Message}");
            test.GPUDispose();
            _comparePipeline = default;
        }
    }

    private void BuildBarrier(VkCommandBuffer command) => Barrier(command, VkPipelineStageFlags2.AllCommands,
        VkAccessFlags2.MemoryWrite | VkAccessFlags2.AccelerationStructureWriteKHR,
        VkAccessFlags2.AccelerationStructureReadKHR | VkAccessFlags2.AccelerationStructureWriteKHR | VkAccessFlags2.ShaderRead);

    private static void WriteInstance(byte* target, ulong blas)
    {
        new Span<byte>(target, 64).Clear();
        var transform = (float*)target;
        transform[0] = transform[5] = transform[10] = 1;
        target[51] = 0xFF; // instance mask
        *(ulong*)(target + 56) = blas;
    }

    private VkAccelerationStructureKHR BuildSingleInstance(VkCommandBuffer command, CompareRun test, ulong instance, ulong scratch)
    {
        var top = new BuildRaytracingAccelerationStructureInputs
        {
            Type = RaytracingAccelerationStructureType.TopLevel, Layout = ElementsLayout.Array, DescriptorsCount = 1,
            InstanceDescriptions = instance,
        };
        TryTranslate(top, out var inputs);
        var structure = test.CreateStructure(GetSizes(ref inputs).accelerationStructureSize, VkAccelerationStructureTypeKHR.TopLevel);
        RecordBuild(command, ref inputs, structure, scratch);
        return structure;
    }

    private sealed class CompareRun(NativeAccelerationStructures owner, bool top, uint primitives) : INonpooledGPUResource
    {
        internal readonly System.Collections.Generic.List<VkAccelerationStructureKHR> Structures = new();
        private readonly System.Collections.Generic.List<(VkBuffer Buffer, VkDeviceMemory Memory)> _buffers = new();
        internal Allocation Results;

        internal readonly struct Allocation(VkBuffer buffer, ulong address, void* mapped)
        {
            internal readonly VkBuffer Buffer = buffer;
            internal readonly ulong Address = address;
            internal readonly void* Mapped = mapped;
        }

        internal Allocation Allocate(ulong size, VkBufferUsageFlags usage, bool host)
        {
            var api = owner._api;
            var device = owner._device;
            var info = new VkBufferCreateInfo { size = size, usage = usage | VkBufferUsageFlags.ShaderDeviceAddress };
            Check(api.vkCreateBuffer(device, &info, null, out var buffer), "create a comparison buffer");
            api.vkGetBufferMemoryRequirements(device, buffer, out var requirements);
            var flags = new VkMemoryAllocateFlagsInfo { flags = VkMemoryAllocateFlags.DeviceAddress };
            var allocation = new VkMemoryAllocateInfo
            {
                pNext = &flags, allocationSize = requirements.size,
                memoryTypeIndex = VkContext.FindMemoryType(owner._instanceApi, owner._physical, requirements.memoryTypeBits,
                    host ? VkMemoryPropertyFlags.HostVisible | VkMemoryPropertyFlags.HostCoherent : VkMemoryPropertyFlags.DeviceLocal),
            };
            VkDeviceMemory memory;
            if (api.vkAllocateMemory(device, &allocation, null, &memory) != VkResult.Success)
            {
                api.vkDestroyBuffer(device, buffer, null);
                throw new InvalidOperationException("Could not allocate comparison memory.");
            }
            _buffers.Add((buffer, memory));
            Check(api.vkBindBufferMemory(device, buffer, memory, 0), "bind comparison memory");
            void* mapped = null;
            if (host)
                Check(api.vkMapMemory(device, memory, 0, VkWholeSize, 0, &mapped), "map comparison memory");
            var address = new VkBufferDeviceAddressInfo { buffer = buffer };
            return new Allocation(buffer, api.vkGetBufferDeviceAddress(device, &address), mapped);
        }

        private const ulong VkWholeSize = ulong.MaxValue;

        internal VkAccelerationStructureKHR CreateStructure(ulong size, VkAccelerationStructureTypeKHR type)
        {
            var storage = Allocate(size, VkBufferUsageFlags.AccelerationStructureStorageKHR, false);
            if (!owner.TryCreate(storage.Buffer, 0, size, type, out var structure))
                throw new InvalidOperationException("Could not create a comparison acceleration structure.");
            Structures.Add(structure);
            return structure;
        }

        public void GPUDispose()
        {
            if (Results.Mapped != null)
                Report();
            Results = default;
            foreach (var structure in Structures)
                owner.Destroy(structure);
            Structures.Clear();
            foreach (var (buffer, memory) in _buffers)
            {
                owner._api.vkDestroyBuffer(owner._device, buffer, null);
                owner._api.vkFreeMemory(owner._device, memory, null);
            }
            _buffers.Clear();
        }

        private void Report()
        {
            var words = new ReadOnlySpan<uint>(Results.Mapped, (int)(Rays * 16));
            int hits = 0, mismatches = 0, nearMatches = 0;
            string first = null;
            for (int ray = 0; ray < Rays; ray++)
            {
                var reference = words.Slice(ray * 16, 8);
                var candidate = words.Slice(ray * 16 + 8, 8);
                if (reference[0] != uint.MaxValue)
                    hits++;
                if (reference.SequenceEqual(candidate))
                    continue;
                mismatches++;
                float a = BitConverter.UInt32BitsToSingle(reference[0]), b = BitConverter.UInt32BitsToSingle(candidate[0]);
                if (reference[0] != uint.MaxValue && candidate[0] != uint.MaxValue && Math.Abs(a - b) <= 1e-4f * Math.Max(1f, Math.Abs(a)))
                    nearMatches++;
                first ??= $" First difference at ray {ray}: D3D12 t={a} instance {reference[1]} primitive {reference[2]} geometry {reference[3]}, " +
                    $"Vulkan t={b} instance {candidate[1]} primitive {candidate[2]} geometry {candidate[3]}.";
            }
            Plugin.Log($"{(top ? "TLAS" : "BLAS")} comparison ({primitives} {(top ? "instances" : "triangles")}): {Rays} rays, {hits} hits on the D3D12 build, " +
                $"{Rays - mismatches} identical results, {mismatches} differences ({nearMatches} with distance within 1e-4).{first}");
        }
    }
}
