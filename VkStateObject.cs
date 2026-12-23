using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using SE2VK.Shaders;
using Vortice.Direct3D12;
using Vortice.Vulkan;

namespace SE2VK;

/// <summary>State of a stand-in ID3D12RootSignature.</summary>
internal sealed class VkRootSignature
{
    internal VkPipelineLayout Layout { get; init; }
}

/// <summary>
/// State of a stand-in ID3D12StateObject. SPIR-V libraries become a Vulkan ray tracing pipeline. DXIL libraries, which Vulkan
/// cannot run, only give null shader identifiers: <see cref="RayTracingDispatchPatch"/> traces those from the shader source.
/// </summary>
internal sealed unsafe partial class VkStateObject : IDisposable
{
    private const uint SpirvMagic = 0x07230203;
    private const int IdentifierSize = 32; // D3D12_SHADER_IDENTIFIER_SIZE_IN_BYTES

    private static readonly Guid PropertiesId = typeof(ID3D12StateObjectProperties).GUID;
    private static readonly VkStandIn Properties = CreateProperties(), Objects = CreateObjects();
    private static delegate* unmanaged<nint, Guid*, nint*, int> _query;

    private VkDevice _device;
    private VkDeviceApi _api;
    private VkPipeline _pipeline;
    private byte* _identifiers;
    private readonly Dictionary<string, int> _groups = [];

    /// <summary>Returns a new ID3D12StateObject with one reference.</summary>
    internal static nint Create(VkContext context, DxrStateObject* description)
    {
        var state = new VkStateObject { _device = context.Device, _api = context.DeviceApi };
        try
        {
            state.Build(context, description);
            return Objects.Create(state);
        }
        catch
        {
            state.Dispose();
            throw;
        }
    }

    private void Build(VkContext context, DxrStateObject* description)
    {
        var stages = new List<(byte[] Spirv, string Entry, VkShaderStageFlags Stage)>();
        var shaders = new Dictionary<string, uint>();
        var groups = new List<VkRayTracingShaderGroupCreateInfoKHR>();
        var hitGroups = new List<DxrHitGroup>();
        VkPipelineLayout layout = default;
        uint depth = 1;
        bool dxil = false;
        for (uint i = 0; i < description->Count; i++)
        {
            void* data = description->Subobjects[i].Description;
            switch (description->Subobjects[i].Type)
            {
                case StateSubObjectType.GlobalRootSignature:
                    nint root = *(nint*)data;
                    if (root != 0)
                        layout = VkStandIn.State<VkRootSignature>(root).Layout;
                    break;
                case StateSubObjectType.DxilLibrary:
                    AddLibrary(*(DxrLibrary*)data);
                    break;
                case StateSubObjectType.HitGroup:
                    hitGroups.Add(*(DxrHitGroup*)data);
                    break;
                case StateSubObjectType.RaytracingPipelineConfig or StateSubObjectType.RaytracingPipelineConfig1:
                    depth = *(uint*)data;
                    break;
                // Vulkan needs payload sizes only for pipeline libraries.
                case StateSubObjectType.RaytracingShaderConfig or StateSubObjectType.SubObjectToExportsAssociation:
                    break;
                case var type:
                    throw new NotSupportedException($"State object with a {type} subobject.");
            }
        }

        foreach (var hit in hitGroups)
        {
            _groups.Add(new string(hit.Name), groups.Count);
            groups.Add(new()
            {
                type = hit.Type == HitGroupType.Triangles ? VkRayTracingShaderGroupTypeKHR.TrianglesHitGroup :
                    VkRayTracingShaderGroupTypeKHR.ProceduralHitGroup,
                generalShader = Vulkan.VK_SHADER_UNUSED_KHR, anyHitShader = Shader(hit.AnyHit),
                closestHitShader = Shader(hit.ClosestHit), intersectionShader = Shader(hit.Intersection),
            });
        }
        _identifiers = (byte*)NativeMemory.AllocZeroed((nuint)(groups.Count * IdentifierSize));
        if (!dxil)
            CreatePipeline(context, layout, stages, groups.ToArray(), depth);

        uint Shader(char* name) => name == null || dxil ? Vulkan.VK_SHADER_UNUSED_KHR : shaders[new string(name)];

        void AddLibrary(DxrLibrary library)
        {
            byte[] spirv = null;
            if (library.Size >= 4 && *(uint*)library.Code == SpirvMagic)
                SpirvFunctionMemory.Check(spirv = new Span<byte>(library.Code, (int)library.Size).ToArray());
            else
                dxil = true;
            var entries = spirv == null ? [] : EntryPoints(spirv);
            var exports = library.Count == 0 ? entries.Keys.Select(name => (Name: name, Entry: name)).ToArray() :
                Enumerable.Range(0, (int)library.Count).Select(i => library.Exports[i]).Select(export =>
                    (Name: new string(export.Name), Entry: new string(export.Original == null ? export.Name : export.Original))).ToArray();
            foreach (var (name, entry) in exports)
            {
                var stage = spirv == null ? VkShaderStageFlags.None : entries[entry];
                shaders.Add(name, (uint)stages.Count);
                stages.Add((spirv, entry, stage));
                if (stage is VkShaderStageFlags.AnyHitKHR or VkShaderStageFlags.ClosestHitKHR or VkShaderStageFlags.IntersectionKHR)
                    continue;
                _groups.Add(name, groups.Count);
                groups.Add(new()
                {
                    type = VkRayTracingShaderGroupTypeKHR.General, generalShader = shaders[name],
                    anyHitShader = Vulkan.VK_SHADER_UNUSED_KHR, closestHitShader = Vulkan.VK_SHADER_UNUSED_KHR,
                    intersectionShader = Vulkan.VK_SHADER_UNUSED_KHR,
                });
            }
        }
    }

    private void CreatePipeline(VkContext context, VkPipelineLayout layout, List<(byte[] Spirv, string Entry, VkShaderStageFlags Stage)> stages,
        VkRayTracingShaderGroupCreateInfoKHR[] groups, uint depth)
    {
        if (layout.Handle == 0)
            throw new NotSupportedException("State object without a global root signature.");
        var properties = new VkPhysicalDeviceRayTracingPipelinePropertiesKHR();
        var all = new VkPhysicalDeviceProperties2 { pNext = &properties };
        context.InstanceApi.vkGetPhysicalDeviceProperties2(context.PhysicalDevice, &all);
        if (properties.shaderGroupHandleSize != IdentifierSize || depth > properties.maxRayRecursionDepth)
            throw new NotSupportedException($"Shader identifiers of {properties.shaderGroupHandleSize} bytes, recursion depth {depth} of " +
                $"{properties.maxRayRecursionDepth}.");

        var modules = new Dictionary<byte[], VkShaderModule>();
        var infos = new VkPipelineShaderStageCreateInfo[stages.Count];
        try
        {
            for (int i = 0; i < infos.Length; i++)
            {
                var (spirv, entry, stage) = stages[i];
                if (!modules.TryGetValue(spirv, out var module))
                    fixed (byte* code = spirv)
                    {
                        var create = new VkShaderModuleCreateInfo { pCode = (uint*)code, codeSize = (nuint)spirv.Length };
                        VkContextChecks.Check(_api.vkCreateShaderModule(_device, &create, null, out module), "create a ray tracing module");
                        modules.Add(spirv, module);
                    }
                infos[i] = new() { stage = stage, module = module, pName = (byte*)Marshal.StringToCoTaskMemUTF8(entry) };
            }
            fixed (VkPipelineShaderStageCreateInfo* s = infos)
            fixed (VkRayTracingShaderGroupCreateInfoKHR* g = groups)
            {
                var info = new VkRayTracingPipelineCreateInfoKHR
                {
                    flags = context.DescriptorBuffer ? VkPipelineCreateFlags.DescriptorBufferEXT : 0,
                    stageCount = (uint)infos.Length, pStages = s, groupCount = (uint)groups.Length, pGroups = g,
                    maxPipelineRayRecursionDepth = depth, layout = layout,
                };
                VkPipeline pipeline;
                VkContextChecks.Check(_api.vkCreateRayTracingPipelinesKHR(_device, default, default, 1, &info, null, &pipeline),
                    "create a ray tracing pipeline");
                _pipeline = pipeline;
            }
            VkContextChecks.Check(_api.vkGetRayTracingShaderGroupHandlesKHR(_device, _pipeline, 0, (uint)groups.Length,
                (nuint)(groups.Length * IdentifierSize), _identifiers), "read shader group handles");
        }
        finally
        {
            foreach (var info in infos)
                Marshal.FreeCoTaskMem((nint)info.pName);
            foreach (var module in modules.Values)
                _api.vkDestroyShaderModule(_device, module, null);
        }
    }

    /// <summary>False when the libraries were DXIL.</summary>
    internal bool Traceable => _pipeline.Handle != 0;

    /// <summary>D3D12 shader tables have the Vulkan layout, because identifiers have the same size in both APIs.</summary>
    internal void Trace(VkCommandBuffer commands, in DispatchRaysDescription rays)
    {
        var barriers = new VkBarrierBatch(_api);
        var any = new VkState(VkPipelineStageFlags2.AllCommands, VkAccessFlags2.MemoryRead | VkAccessFlags2.MemoryWrite, VkImageLayout.Undefined);
        // ShaderRead covers the shader table; its own access bit needs VK_KHR_ray_tracing_maintenance1.
        var shaders = new VkState(VkPipelineStageFlags2.RayTracingShaderKHR, VkAccessFlags2.ShaderRead | VkAccessFlags2.ShaderWrite |
            VkAccessFlags2.UniformRead | VkAccessFlags2.AccelerationStructureReadKHR, VkImageLayout.Undefined);
        barriers.Memory(any, shaders).Flush(commands);
        _api.vkCmdBindPipeline(commands, VkPipelineBindPoint.RayTracingKHR, _pipeline);
        // A ray generation region holds one record, so its stride is its size.
        var raygen = Region(rays.RayGenerationShaderRecord.StartAddress, rays.RayGenerationShaderRecord.SizeInBytes,
            rays.RayGenerationShaderRecord.SizeInBytes);
        var miss = Region(rays.MissShaderTable.StartAddress, rays.MissShaderTable.SizeInBytes, rays.MissShaderTable.StrideInBytes);
        var hit = Region(rays.HitGroupTable.StartAddress, rays.HitGroupTable.SizeInBytes, rays.HitGroupTable.StrideInBytes);
        var callable = Region(rays.CallableShaderTable.StartAddress, rays.CallableShaderTable.SizeInBytes, rays.CallableShaderTable.StrideInBytes);
        _api.vkCmdTraceRaysKHR(commands, &raygen, &miss, &hit, &callable, rays.Width, rays.Height, rays.Depth);
        barriers.Memory(shaders, any).Flush(commands);
    }

    private static VkStridedDeviceAddressRegionKHR Region(ulong address, ulong size, ulong stride) =>
        new() { deviceAddress = address, size = size, stride = stride };

    private static Dictionary<string, VkShaderStageFlags> EntryPoints(byte[] spirv)
    {
        var words = MemoryMarshal.Cast<byte, uint>(spirv);
        var entries = new Dictionary<string, VkShaderStageFlags>();
        for (int i = 5; i < words.Length && words[i] >> 16 != 0; i += (int)(words[i] >> 16))
        {
            if ((words[i] & 0xFFFF) != 15) // OpEntryPoint
                continue;
            var name = MemoryMarshal.AsBytes(words[(i + 3)..]);
            entries.Add(Encoding.UTF8.GetString(name[..name.IndexOf((byte)0)]), words[i + 1] switch
            {
                5313 => VkShaderStageFlags.RaygenKHR,
                5314 => VkShaderStageFlags.IntersectionKHR,
                5315 => VkShaderStageFlags.AnyHitKHR,
                5316 => VkShaderStageFlags.ClosestHitKHR,
                5317 => VkShaderStageFlags.MissKHR,
                5318 => VkShaderStageFlags.CallableKHR,
                var model => throw new NotSupportedException($"Execution model {model} in a ray tracing library."),
            });
        }
        return entries;
    }

    public void Dispose()
    {
        if (_pipeline.Handle != 0)
            _api.vkDestroyPipeline(_device, _pipeline, null);
        _pipeline = default;
        NativeMemory.Free(_identifiers);
        _identifiers = null;
    }

    private static VkStandIn CreateObjects()
    {
        var table = new VkStandIn("ID3D12StateObject", VkStandalone.Log);
        // ID3D12StateObjectProperties is not a base of ID3D12StateObject, so it needs an object with its own vtable.
        nint probe = table.Create(new object());
        var vtable = *(nint**)probe;
        _query = (delegate* unmanaged<nint, Guid*, nint*, int>)vtable[0];
        ((delegate* unmanaged<nint, uint>)vtable[2])(probe);
        vtable[0] = (nint)(delegate* unmanaged<nint, Guid*, nint*, int>)&QueryInterface;
        return table;
    }

    private static VkStandIn CreateProperties()
    {
        var table = new VkStandIn("ID3D12StateObjectProperties", VkStandalone.Log);
        table["GetShaderIdentifier"] = (nint)(delegate* unmanaged<nint, char*, nint>)&GetShaderIdentifier;
        return table;
    }

    [UnmanagedCallersOnly]
    private static int QueryInterface(nint self, Guid* iid, nint* result)
    {
        if (*iid != PropertiesId)
            return _query(self, iid, result);
        *result = Properties.Create(new PropertiesState(self));
        return 0;
    }

    [UnmanagedCallersOnly]
    private static nint GetShaderIdentifier(nint self, char* name)
    {
        var state = VkStandIn.State<VkStateObject>(VkStandIn.State<PropertiesState>(self).Owner);
        return state._groups.TryGetValue(new string(name), out int group) ? (nint)(state._identifiers + group * IdentifierSize) : 0;
    }

    /// <summary>Keeps the state object alive as long as its properties.</summary>
    private sealed class PropertiesState : IDisposable
    {
        internal readonly nint Owner;

        internal PropertiesState(nint owner)
        {
            Owner = owner;
            Marshal.AddRef(owner);
        }

        public void Dispose() => Marshal.Release(Owner);
    }
}
