using System;
using System.Linq;
using SE2VK.Shaders;
using Vortice.Vulkan;

static class BindingsCheck
{
    public static void Run()
    {
        var layout = SpirvBindings.Build(new[]
        {
            new RootParam(RootParamKind.Constant32Bit, 0, 0),
            new RootParam(RootParamKind.Constant32Bit, 1, 0),
            new RootParam(RootParamKind.IRWStructuredBufferView, 0, 0),
            new RootParam(RootParamKind.ITexture2DView, 2, 0),
            new RootParam(RootParamKind.Sampler, 0, 0, 10),
            new RootParam(RootParamKind.Texture2DTable, 0, 13, 8, VkShaderStageFlags.Fragment),
            new RootParam(RootParamKind.SRVManaged, 0, 6, 29696),
        });
        string args = string.Join(' ', layout.DxcArgs);
        Assert(args.StartsWith("-spirv -fspv-target-env=vulkan1.2 -fvk-use-dx-layout "), args);
        // space0: b0..b1 -> 0..1, s0..s9 -> 2..11, u0 -> 12, t2 -> 15
        Assert(args.Contains("-fvk-b-shift 0 0 -fvk-s-shift 2 0 -fvk-u-shift 12 0 -fvk-t-shift 13 0"), args);
        Assert(args.Contains("-fvk-t-shift 0 6") && args.Contains("-fvk-t-shift 0 13"), args);
        Expect(layout, 2, 0, 12, VkDescriptorType.StorageBuffer, 1);
        Expect(layout, 3, 0, 15, VkDescriptorType.SampledImage, 1);
        Expect(layout, 4, 0, 2, VkDescriptorType.Sampler, 10);
        Expect(layout, 5, 13, 0, VkDescriptorType.SampledImage, 8);
        Expect(layout, 6, 6, 25600, VkDescriptorType.StorageBuffer, 4096);
        Assert(layout.Bindings.Count(b => b.RootIndex == 6) == 4, "managed table expands to 4 bindings");
        Assert(layout.Bindings.Single(b => b.RootIndex == 5).Stages == VkShaderStageFlags.Fragment, "stages kept");

        bool threw = false;
        try { SpirvBindings.Build(new[] { new RootParam(RootParamKind.IConstantBufferView, 0, 1), new RootParam(RootParamKind.Constant32Bit, 0, 1) }); }
        catch (InvalidOperationException) { threw = true; }
        Assert(threw, "clashing registers must throw");
        Console.WriteLine("SpirvBindings self-check OK");
    }

    static void Expect(SpirvBindingLayout layout, int root, int set, int binding, VkDescriptorType type, int count) =>
        Assert(layout.Bindings.Any(b => b.RootIndex == root && b.Set == set && b.Binding == binding && b.Type == type && b.Count == count),
            $"root {root}: want set {set} binding {binding} {type} x{count}, got {string.Join("; ", layout.Bindings.Where(b => b.RootIndex == root))}");

    static void Assert(bool ok, string message)
    {
        if (!ok) throw new Exception("SpirvBindings self-check failed: " + message);
    }
}
