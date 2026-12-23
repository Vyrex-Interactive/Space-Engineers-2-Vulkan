using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace SE2VK.Shaders;

/// <summary>
/// Work-arounds for DXC SPIR-V bugs, applied to staged copies of the game's shader sources. The Steam files stay untouched.
/// Each pattern must match exactly once, so a game update that changes the code shows up as a reported problem.
/// </summary>
internal static class SpirvSourcePatches
{
    private const string ArmorBakingMaterial =
        "#if !defined(RAY_TRACING) && defined(USES_CUSTOM_GLOBAL_DATA)\n$1TilingArmorMaterial tilingMaterial = GlobalCustomData_.Materials[(materialId < 0 || materialId >= MAX_MATERIALS_SIZE) ? 0 : materialId];\n#else\n$1TilingArmorMaterial tilingMaterial = globalCustomData.GetMaterial(materialId);\n#endif";

    private static readonly (string File, Regex Find, string Replace)[] Patches =
    {
        // frexp with an int exponent emits OpConvertSToF on a float (ParticleEmission, ParticleLighting). DXIL truncates the float exponent the same way.
        ("Common/Color.hlsli", new Regex(@"int e;(\s+)float m = frexp\(base, e\);"), "float fe;$1float m = frexp(base, fe);$1int e = (int)fe;"),
        // A hull shader writing its control point through an out parameter crashes DXC in copyHullOutStageVarsToOutputPatch. Returning it compiles.
        ("Water/Mesh/WaterMeshHull.hlsl", new Regex(@"void __HullShader\("), "HullOut __HullShader("),
        ("Water/Mesh/WaterMeshHull.hlsl", new Regex(@",(\s+)out HullOut output\)(\s+)\{"), "$1)$2{$1HullOut output;"),
        ("Water/Mesh/WaterMeshHull.hlsl", new Regex(@"(output\.OppositeEdgeTess = EdgeTessFactor\([^;]*\);)(\s+)\}"), "$1$2return output;$2}"),
        // DXC never finishes SPIR-V lowering of a StructuredBuffer of the bare `matrix` typedef.
        ("Geometry/Template_Data_Rasterization.hlsli", new Regex(@"StructuredBuffer<matrix> BoneTransforms"), "StructuredBuffer<float4x4> BoneTransforms"),
        // Ray tracing loads the whole TriplanarGlobalCustomData (256 materials, ~14k NonUniform loads) and indexes the copy dynamically: a 2 MB closest-hit
        // module whose driver compile never finishes (NVIDIA 620). Loading just the indexed material gives 31 KB and 0.08 s.
        ("Geometry/Materials/TriplanarCommonInputs.hlsli", new Regex(@"(struct TriplanarGlobalCustomData\s*\{)"),
            "#ifdef RAY_TRACING\n#define RT_LAZY_GLOBAL_DATA_BUFFER RtGlobalCustomDataBuffer\nstatic BufferId RtGlobalCustomDataBuffer;\n#endif\n$1"),
        ("Geometry/Materials/TriplanarCommonInputs.hlsli", new Regex(@"( *)TriplanarMaterialConstants mat = Materials\[index\];"),
            "#ifdef RAY_TRACING\n$1TriplanarMaterialConstants mat = LoadBindlessBufferElement<TriplanarMaterialConstants>(RtGlobalCustomDataBuffer, index);\n#else\n$1TriplanarMaterialConstants mat = Materials[index];\n#endif"),
        ("Geometry/Template_Data_Raytracing.hlsli", new Regex(@"( *globalCustomData = LoadBindlessBufferElement<__GlobalCustomData>\(globalCustomDataBufferId, 0\);)"),
            "$1\n#ifdef RT_LAZY_GLOBAL_DATA_BUFFER\n    RT_LAZY_GLOBAL_DATA_BUFFER = globalCustomDataBufferId;\n#endif"),
        // Instance baking (~80 KB per thread) and the GBuffer stages (~26 KB each) copy the whole 128-material armor cbuffer into function memory to index it: the driver sizes
        // local memory for every thread at pipeline creation and the device is lost a second later. Indexing the cbuffer directly leaves no copy.
        ("Geometry/Materials/PBRArmorVertex.hlsl", new Regex(@"( *)TilingArmorMaterial tilingMaterial = globalCustomData\.GetMaterial\(materialId\);"), ArmorBakingMaterial),
        ("Geometry/Materials/PBRArmorPixel.hlsl", new Regex(@"( *)TilingArmorMaterial tilingMaterial = globalCustomData\.GetMaterial\(materialId\);"), ArmorBakingMaterial),
        // Without an explicit binding DXC picks one that can collide. 400000 + register is NativeCachePass's counter range.
        ("Scene/LODShared.hlsli", new Regex(@"AppendStructuredBuffer<LODStateUpdateData> lodTransitionData : register\(u3, space0\);"),
            "[[vk::counter_binding(400003)]] $0"),
        ("Scene/LODShared.hlsli", new Regex(@"AppendStructuredBuffer<LODStateUpdateData> lodTransitionData : register\(u6, space0\);"),
            "[[vk::counter_binding(400006)]] $0"),
        ("Scene/LODStateUpdate.hlsl", new Regex(@"AppendStructuredBuffer<LODStateUpdateData> nextTransitions : register\(u0\);"),
            "[[vk::counter_binding(400000)]] $0"),
        // Baked vertices start at any multiple of 12 bytes, but a storage buffer descriptor needs 16-byte alignment.
        ("Geometry/Passes/Pass_VertexBake.hlsli", new Regex(@"RWStructuredBuffer<float3> OutputVertices : register\( *u0, space0 *\);"),
            "$0\ncbuffer Se2vkVertexBias : register(b9, space0) { uint OutputVertexBias; };"),
        ("Geometry/Passes/Pass_VertexBake.hlsli", new Regex(@"OutputVertices\[vertexId\]"), "OutputVertices[OutputVertexBias + vertexId]"),
        // The water command signature sets root constant GridId per indirect draw, which Vulkan cannot. The vertex shader reads it from the draw
        // arguments (6 dwords each, GridId first) by DrawIndex instead and passes it down. NativeGeometryPass binds the arguments at t0 space100.
        ("Water/Mesh/WaterMeshDrawInputs.hlsli", new Regex(@"cbuffer IndirectCommandArgs0 : register\(b1\)\s*\{\s*int GridId;\s*\}"),
            "StructuredBuffer<uint> IndirectDrawArgs : register(t0, space100);\nstatic int GridId;"),
        ("Water/Mesh/WaterMeshDrawInputs.hlsli", new Regex(@"(struct VertexOut\s*\{)"), "$1\n    nointerpolation uint GridId : GRID_ID;"),
        ("Water/Mesh/WaterMeshDrawInputs.hlsli", new Regex(@"(struct HullOut\s*\{)"), "$1\n    nointerpolation uint GridId : GRID_ID;"),
        ("Water/Mesh/WaterMeshDrawInputs.hlsli", new Regex(@"(struct DomainOut\s*\{)"), "$1\n    nointerpolation uint GridId : GRID_ID;"),
        ("Water/Mesh/WaterMeshVertex.hlsl", new Regex(@"(void __VertexShader\(VertexIn vin,)( out VertexOut output\)\s*\{)"),
            "$1 [[vk::builtin(\"DrawIndex\")]] uint drawIndex : DRAW_INDEX,$2\n    GridId = IndirectDrawArgs[drawIndex * 6];\n    output.GridId = GridId;"),
        ("Water/Mesh/WaterMeshHull.hlsl", new Regex(@"(output\.Normal = input\[pointID\]\.Normal;)"), "output.GridId = input[pointID].GridId;\n    $1"),
        ("Water/Mesh/WaterMeshDomain.hlsl", new Regex(@"(float3 velocity = BARYCENTRIC_INTERPOLATE\(Velocity\);)"),
            "GridId = hullPatch[0].GridId;\n    output.GridId = GridId;\n    $1"),
        ("Water/Mesh/WaterMeshPixel.hlsl", new Regex(@"(pin\.Normal = normalize\(pin\.Normal\);)"), "GridId = pin.GridId;\n    $1"),
        // The comma operator in this assignment crashes DXC at random (8 of 12 runs with the patches above). Its value is the last operand.
        ("Water/Mesh/WaterMeshVertex.hlsl", new Regex(@"output\.WaveStrength = \(profile\.WaveStrength, profile\.VelocityWaveStrength\);"),
            "output.WaveStrength = profile.VelocityWaveStrength;"),
        // Same root constant per draw for flares (5 dwords each, InstanceOffset first).
        ("Flares/FlareRenderingVertex.hlsl", new Regex(@"cbuffer IndirectCommandArgs0 : register\(b0, DEFAULT_SPACE\)\s*\{\s*int InstanceOffset;\s*\}"),
            "StructuredBuffer<uint> IndirectDrawArgs : register(t0, space100);\nstatic int InstanceOffset;"),
        ("Flares/FlareRenderingVertex.hlsl", new Regex(@"(VertexOut __VertexShader\(uint vertexID : SV_VertexID)(\)\s*\{)"),
            "$1, [[vk::builtin(\"DrawIndex\")]] uint drawIndex : DRAW_INDEX$2\n    InstanceOffset = IndirectDrawArgs[drawIndex * 5];"),
        // The hull shaders read Displacement, which these vertex shaders never write. DXC then drops the output (VUID 08743).
        ("Geometry/Materials/TriplanarSingleVertex.hlsl", new Regex(@"output\.IsSkirt = "), "output.Displacement = 0;\n    $0"),
        ("Geometry/Materials/TriplanarMultiVertex.hlsl", new Regex(@"output\.IsSkirt = "), "output.Displacement = 0;\n    $0"),
        // Same again for flare occlusion, whose pixel shader reads the constant too.
        ("Flares/FlareOcclusionVertex.hlsl", new Regex(@"cbuffer IndirectCommandArgs0 : register\(b0, DEFAULT_SPACE\)\s*\{\s*int InstanceOffset;\s*\}"),
            "StructuredBuffer<uint> IndirectDrawArgs : register(t0, space100);"),
        ("Flares/FlareOcclusionVertex.hlsl", new Regex(@"(struct VertexOut\s*\{)"), "$1\n    nointerpolation int InstanceOffset : INSTANCE_OFFSET;"),
        ("Flares/FlareOcclusionVertex.hlsl", new Regex(@"(VertexOut __VertexShader\(uint vertexID : SV_VertexID)\)"),
            "$1, [[vk::builtin(\"DrawIndex\")]] uint drawIndex : DRAW_INDEX)"),
        ("Flares/FlareOcclusionVertex.hlsl", new Regex(@"int instanceId = InstanceOffset;"),
            "int instanceId = output.InstanceOffset = IndirectDrawArgs[drawIndex * 5];"),
        ("Flares/FlareOcclusionPixel.hlsl", new Regex(@"cbuffer IndirectCommandArgs0 : register\(b0, DEFAULT_SPACE\)\s*\{\s*int InstanceOffset;\s*\}"), ""),
        ("Flares/FlareOcclusionPixel.hlsl", new Regex(@"(struct VertexOut\s*\{)"), "$1\n    nointerpolation int InstanceOffset : INSTANCE_OFFSET;"),
        ("Flares/FlareOcclusionPixel.hlsl", new Regex(@"int instanceId = InstanceOffset;"), "int instanceId = input.InstanceOffset;"),
        // Image atomics need a declared format, and ShiftArgs asks for unknown ones.
        ("Geometry/Passes/Pass_Pixel_VolumeCountSegments.hlsli", new Regex(@"RWTexture2D<uint> VolumeMask"), "[[vk::image_format(\"r32ui\")]] $0"),
        // DXC has no SPIR-V for the bitwise float exchange, so exchange the bits as uint.
        ("Geometry/Passes/Pass_Pixel_VolumeGatherSegments.hlsli", new Regex(@"RWStructuredBuffer<float> SegmentData"), "RWStructuredBuffer<uint> SegmentData"),
        ("Geometry/Passes/Pass_Pixel_VolumeGatherSegments.hlsli",
            new Regex(@"InterlockedCompareExchangeFloatBitwise\(SegmentData\[addr\], 0\.f, input\.PositionScreenSpace\.z, oldValue\);"),
            "uint oldBits;\n    InterlockedCompareExchange(SegmentData[addr], 0u, asuint(input.PositionScreenSpace.z), oldBits);\n    oldValue = asfloat(oldBits);"),
        ("Geometry/Passes/Pass_Pixel_VolumeGatherSegments.hlsli", new Regex(@"SegmentData\[addr\] = input\.PositionScreenSpace\.z;"),
            "SegmentData[addr] = asuint(input.PositionScreenSpace.z);"),
        // Render12 feeds INSTANCE_INDEX from an identity buffer at step rate 0 (PSOVariant), so it always equals StartInstanceLocation.
        ("Geometry/Template_Vertex.hlsli", new Regex(@"uint InstanceIndex: INSTANCE_INDEX;"), "[[vk::builtin(\"BaseInstance\")]] uint InstanceIndex: INSTANCE_INDEX;"),
    };

    /// <summary>Changes with every change to the plugin's code, so SPIR-V caches do not serve output of older patches or compiler flags.</summary>
    public static string Version { get; } = typeof(SpirvSourcePatches).Assembly.ManifestModule.ModuleVersionId.ToString();

    public static IEnumerable<string> Files => Patches.Select(p => p.File).Distinct();

    /// <param name="relativePath">Path under the shader root, with '/' separators.</param>
    public static string Apply(string relativePath, string text, List<string> problems)
    {
        foreach (var (file, find, replace) in Patches)
        {
            if (!string.Equals(file, relativePath, StringComparison.OrdinalIgnoreCase))
                continue;
            int matches = find.Matches(text).Count;
            if (matches == 1)
                text = find.Replace(text, replace);
            else
                problems.Add($"{file}: `{find}` matched {matches} times, patch skipped");
        }
        return text;
    }
}
