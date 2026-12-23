using System;
using System.Collections.Generic;
using System.Linq;
using Vortice.Vulkan;

namespace SE2VK.Shaders;

// Names match Keen's RootParameterType so the runtime hook can map by name. Sampler covers the static and LOD-biased sampler ranges.
public enum RootParamKind
{
    SRVManaged, IConstantBufferView, IStructuredBufferView, IRWStructuredBufferView, IRWCountedStructuredBufferView,
    ITexture2DView, ITexture2DArrayView, ITextureCubeView, IRWTexture2DView, IRWTexture2DArrayView,
    Texture2DTable, CubeTextureTable, StructuredBufferTable, ConstantBufferTable, RWTexture2DViewTable, Constant32Bit,
    Sampler,
    // Not in Keen's enum: SE2VK's constant with the first element of a baked vertex buffer (Pass_VertexBake patch).
    VertexBias,
}

// Arrayed is read from the SPIR-V: the shader declares the texture as a 2D array.
public readonly record struct RootParam(RootParamKind Kind, int Register, int Space, int Count = 1, VkShaderStageFlags Stages = VkShaderStageFlags.All,
    bool Arrayed = false);

public readonly record struct SpirvBinding(int RootIndex, int Set, int Binding, VkDescriptorType Type, int Count, VkShaderStageFlags Stages);

public sealed record SpirvBindingLayout(string[] DxcArgs, SpirvBinding[] Bindings);

public static class SpirvBindings
{
    const string Classes = "bsut";

    // DXC maps register space N to descriptor set N. Inside a set, each register class gets a shift so b, s, u and t ranges
    // never share binding numbers. t goes last because the bindless space reaches t29695.
    public static SpirvBindingLayout Build(IReadOnlyList<RootParam> rootSignature)
    {
        var slots = new List<(int Root, char Class, int Register, int Space, VkDescriptorType Type, int Count, VkShaderStageFlags Stages)>();
        for (int i = 0; i < rootSignature.Count; i++)
        {
            var p = rootSignature[i];
            if (p.Kind == RootParamKind.SRVManaged)
            {
                // One D3D table, but Common/Resources/Managed.hlsli declares four arrays, and SPIR-V gives each array its own binding.
                slots.Add((i, 't', p.Register, p.Space, VkDescriptorType.SampledImage, 8192, p.Stages));
                slots.Add((i, 't', p.Register + 8192, p.Space, VkDescriptorType.SampledImage, 1024, p.Stages));
                slots.Add((i, 't', p.Register + 9216, p.Space, VkDescriptorType.SampledImage, 16384, p.Stages));
                slots.Add((i, 't', p.Register + 25600, p.Space, VkDescriptorType.StorageBuffer, 4096, p.Stages));
                continue;
            }
            var (cls, type) = Map(p.Kind);
            // Root constants are plain cbuffers in HLSL, and some shaders declare several (Decals/FlagClustersToSort.hlsl has b0..b3),
            // while SPIR-V allows one push-constant block per entry point. So they stay 1-DWORD uniform buffers until the source is patched.
            slots.Add((i, cls, p.Register, p.Space, type, p.Kind == RootParamKind.Constant32Bit ? 1 : p.Count, p.Stages));
        }

        // The game's DXC 1.6.2112 rejects vulkan1.3. SPIR-V 1.5 from vulkan1.2 loads fine on the 1.3 device.
        var args = new List<string> { "-spirv", "-fspv-target-env=vulkan1.2", "-fvk-use-dx-layout" };
        var shift = new Dictionary<(int Space, char Class), int>();
        foreach (var space in slots.Select(s => s.Space).Distinct().Order())
        {
            int next = 0;
            foreach (char c in Classes)
            {
                shift[(space, c)] = next;
                args.AddRange(new[] { $"-fvk-{c}-shift", next.ToString(), space.ToString() });
                next += slots.Where(s => s.Space == space && s.Class == c).Select(s => s.Register + s.Count).DefaultIfEmpty(0).Max();
            }
        }

        var bindings = slots.Select(s => new SpirvBinding(s.Root, s.Space, s.Register + shift[(s.Space, s.Class)], s.Type, s.Count, s.Stages)).ToArray();
        var clash = bindings.GroupBy(b => (b.Set, b.Binding)).FirstOrDefault(g => g.Count() > 1);
        if (clash != null)
            throw new InvalidOperationException($"Root parameters {string.Join(", ", clash.Select(b => b.RootIndex))} share set {clash.Key.Set} binding {clash.Key.Binding}");
        return new SpirvBindingLayout(args.ToArray(), bindings);
    }

    static (char, VkDescriptorType) Map(RootParamKind kind) => kind switch
    {
        RootParamKind.Constant32Bit or RootParamKind.IConstantBufferView or RootParamKind.ConstantBufferTable => ('b', VkDescriptorType.UniformBuffer),
        RootParamKind.IStructuredBufferView or RootParamKind.StructuredBufferTable => ('t', VkDescriptorType.StorageBuffer),
        RootParamKind.ITexture2DView or RootParamKind.ITexture2DArrayView or RootParamKind.ITextureCubeView
            or RootParamKind.Texture2DTable or RootParamKind.CubeTextureTable => ('t', VkDescriptorType.SampledImage),
        // shortcut: the counter of a counted UAV is not in this layout; NativeCachePass places it for compute passes.
        RootParamKind.IRWStructuredBufferView or RootParamKind.IRWCountedStructuredBufferView => ('u', VkDescriptorType.StorageBuffer),
        RootParamKind.IRWTexture2DView or RootParamKind.IRWTexture2DArrayView or RootParamKind.RWTexture2DViewTable => ('u', VkDescriptorType.StorageImage),
        RootParamKind.Sampler => ('s', VkDescriptorType.Sampler),
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, null),
    };
}
