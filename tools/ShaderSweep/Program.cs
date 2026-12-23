using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using SE2VK.Shaders;

// Usage: ShaderSweep [shaderRoot] [game2Dir] [reportPath]
//        ShaderSweep --one <shaderRoot> <game2Dir> <file> <stage> <NAME=VALUE;NAME...>
// The sweep runs every compile in a child process because DXC 1.6.2112 crashes the process on some -spirv inputs.
// SWEEP_EXTRA_ARGS adds DXC flags to every compile, for trying fixes.
var bindingArgs = SpirvBindings.Build(Array.Empty<RootParam>()).DxcArgs
    .Concat(OperatingSystem.IsLinux() ? ["-fspv-use-unknown-image-format"] : Array.Empty<string>()) // as NativeCachePass.ShiftArgs
    .Concat(Environment.GetEnvironmentVariable("SWEEP_EXTRA_ARGS")?.Split(' ', StringSplitOptions.RemoveEmptyEntries) ?? []).ToArray();
string cacheDir = Path.Combine(AppContext.BaseDirectory, "spvcache");
if (args.Length > 0 && args[0] == "--one")
{
    if (OperatingSystem.IsWindows())
        NativeLibrary.Load(Path.Combine(args[2], "dxcompiler.dll"));
    var oneDefines = args[5].Split(';', StringSplitOptions.RemoveEmptyEntries).Select(d => d.Split('=', 2)).Select(p => (p[0], p.Length > 1 ? p[1] : null));
    var oneStage = Enum.Parse<ShaderStage>(args[4]);
    // Ray generation libraries compile as lib_6_6, the target the native ray dispatch work uses.
    var (oneSpirv, oneErrors) = oneStage == ShaderStage.Library
        ? new SpirvCompiler(args[1], cacheDir).Compile(args[3], "__RayGenerationShader", oneStage, oneDefines, "6_6", bindingArgs)
        : new SpirvCompiler(args[1], cacheDir).Compile(args[3], "__" + args[4] + "Shader", oneStage, oneDefines, "6_1", bindingArgs);
    // OpDPdx, OpDPdy and OpFwidth leave coarse or fine to the driver; D3D's ddx, ddy and fwidth are coarse.
    var oneWords = MemoryMarshal.Cast<byte, uint>(oneSpirv ?? []);
    for (int i = 5; i < oneWords.Length; i += (int)(oneWords[i] >> 16))
        if ((oneWords[i] & 0xffff) is 207 or 208 or 209)
            oneErrors ??= "error: derivative without coarse precision";
    Console.Write(oneErrors);
    return oneErrors == null ? 0 : 1;
}

if (OperatingSystem.IsLinux() && args.Length < 2)
{
    Console.Error.WriteLine("Usage: ShaderSweep <shader root> <Game2 directory> [report path]");
    return 2;
}
string sourceRoot = args.Length > 0 ? Path.GetFullPath(args[0]) : @"G:\SteamLibrary\steamapps\common\SpaceEngineers2\VRage\GameData\Engine\Shaders";
string gameDir = args.Length > 1 ? args[1] : @"G:\SteamLibrary\steamapps\common\SpaceEngineers2\Game2";
string report = args.Length > 2 ? args[2] : Path.GetFullPath("shader-sweep.md");
using var stagedIncludes = OperatingSystem.IsLinux() ? new ShaderIncludeTree(sourceRoot) : null;
string root = stagedIncludes?.Root ?? sourceRoot;

BindingsCheck.Run();

// Same pattern as Keen's ShaderFileCache.DEFINE_REGEX. A mandatory line needs one of its alternatives, so take the first.
var defineRegex = new Regex(@"^//\s*(@defineMandatory|@define)\s+(\w+)((?:\s+[^,\s]+)?)\s*(?:,\s*(\w+)((?:\s+[^,\s]+)?)\s*)*$", RegexOptions.Multiline);
var entryRegex = new Regex(@"\b__(Vertex|Pixel|Hull|Domain|Geometry|Compute)Shader\s*\(");
var rayGenerationRegex = new Regex(@"\[shader\(""raygeneration""\)\]");

var jobs = new List<(string File, ShaderStage Stage, (string, string)[] Defines)>();
var skipped = new List<string>();
foreach (var file in Directory.EnumerateFiles(root, "*.hlsl", SearchOption.AllDirectories).Order())
{
    string text = File.ReadAllText(file);
    var defines = defineRegex.Matches(text).Where(m => m.Groups[1].Value == "@defineMandatory")
        .Select(m => (m.Groups[2].Value, m.Groups[3].Value.Trim() is { Length: > 0 } v ? v : null)).ToArray();
    var stages = entryRegex.Matches(text).Select(m => Enum.Parse<ShaderStage>(m.Groups[1].Value)).Distinct().ToList();
    if (rayGenerationRegex.IsMatch(text)) stages.Add(ShaderStage.Library);
    if (stages.Count == 0) skipped.Add(Path.GetRelativePath(root, file));
    jobs.AddRange(stages.Select(s => (file, s, defines)));
}

// The volume passes are material variants, so no default entry point covers them.
foreach (string material in new[] { "AsteroidRing", "AsteroidField" })
    foreach (string pass in new[] { "COUNT_SEGMENTS", "GATHER_SEGMENTS", "RENDERING" })
        jobs.Add((Path.Combine(root, "Geometry", "Materials", material + "Pixel.hlsl"), ShaderStage.Pixel,
            [("PASS_VOLUME_" + pass, null), ("USES_MATERIAL_DATA", null), ("USES_ENTITY_CUSTOM_DATA", null)]));

var results = new ConcurrentBag<(string File, ShaderStage Stage, string Errors)>();
Parallel.ForEach(jobs, new ParallelOptions { MaxDegreeOfParallelism = 4 }, job =>
{
    var psi = new ProcessStartInfo(Environment.ProcessPath) { RedirectStandardOutput = true, UseShellExecute = false, CreateNoWindow = true };
    foreach (var a in new[] { "--one", root, gameDir, job.File, job.Stage.ToString(), string.Join(';', job.Defines.Select(d => d.Item2 == null ? d.Item1 : d.Item1 + "=" + d.Item2)) })
        psi.ArgumentList.Add(a);
    using var p = Process.Start(psi);
    string output = p.StandardOutput.ReadToEnd();
    p.WaitForExit();
    string errors = p.ExitCode switch { 0 => null, 1 => output, _ => $"error: DXC crashed the compiler process (exit code 0x{p.ExitCode:X8})" };
    results.Add((Path.GetRelativePath(root, job.File), job.Stage, errors));
});

var failed = results.Where(r => r.Errors != null).OrderBy(r => r.File).ToList();
var diagRegex = new Regex(@"^(?<file>.*?):(?<line>\d+):\d+: (?:fatal )?error: (?<msg>.*)$|^(?:fatal )?error: (?<msg>.*)$", RegexOptions.Multiline);
var groups = failed
    .SelectMany(r => diagRegex.Matches(r.Errors).Select(m => (Msg: Regex.Replace(m.Groups["msg"].Value.Trim(), @"'[^']*'", "'_'"),
        Where: m.Groups["file"].Success ? $"{Path.GetRelativePath(root, Path.GetFullPath(m.Groups["file"].Value))}:{m.Groups["line"].Value}" : r.File, Shader: r.File))
        .DefaultIfEmpty((Msg: r.Errors.Split('\n')[0].Trim(), Where: r.File, Shader: r.File)))
    .GroupBy(d => d.Msg).OrderByDescending(g => g.Select(d => d.Shader).Distinct().Count()).ToList();

// Constructs the -spirv path compiles but that need a source patch or a check against Vulkan semantics.
var patchPatterns = new (string Why, Regex Pattern)[]
{
    ("SV_ViewID layer selection (Vulkan multiview fixes layer = view index)", new Regex(@"SV_ViewID|SV_RenderTargetArrayIndex")),
    ("Wave ops (subgroup size assumptions)", new Regex(@"\bWave\w+\s*\(")),
    ("D3D12-only vendor intrinsics", new Regex(@"AmdExtD3DShaderIntrinsics\w*|NvShaderExtn\w*|NvInterlocked\w*")),
};
var patchHits = new List<(string Why, string Where)>();
foreach (var file in Directory.EnumerateFiles(root, "*.hlsl*", SearchOption.AllDirectories).Order())
{
    var lines = File.ReadAllLines(file);
    for (int i = 0; i < lines.Length; i++)
        foreach (var (why, pattern) in patchPatterns)
            if (pattern.IsMatch(lines[i]) && !lines[i].TrimStart().StartsWith("//"))
                patchHits.Add((why, $"{Path.GetRelativePath(root, file)}:{i + 1}"));
}

var md = new StringBuilder();
md.AppendLine("# SPIR-V shader sweep").AppendLine();
string compiler = OperatingSystem.IsLinux()
    ? Environment.GetEnvironmentVariable("SE2VK_DXC") ?? "dxc"
    : Path.Combine(gameDir, "dxcompiler.dll");
md.AppendLine($"Generated by `tools/ShaderSweep` on {DateTime.Now:yyyy-MM-dd HH:mm} with `{compiler}`.");
if (stagedIncludes != null)
{
    md.AppendLine($"Normalized local include paths and applied the `Shaders/SpirvSourcePatches.cs` work-arounds ({string.Join(", ", SpirvSourcePatches.Files.Select(f => $"`{f}`"))}) in {stagedIncludes.RewrittenFiles} files in a temporary directory. Non-fragment stages compile with `IsHelperLane()=false`.");
    foreach (string problem in stagedIncludes.PatchProblems)
    {
        md.AppendLine($"- Patch problem: {problem}");
        Console.Error.WriteLine("Patch problem: " + problem);
    }
}
md.AppendLine($"Every `.hlsl` under `{sourceRoot}` is compiled once per default entry point (`__VertexShader`, `__PixelShader`, ...) at SM 6.1, and every ray generation library as `lib_6_6`, with `-HV 2021`, the first alternative of each `@defineMandatory` line, and these binding args (empty root signature):").AppendLine();
md.AppendLine("```").AppendLine(string.Join(' ', bindingArgs)).AppendLine("```").AppendLine();
md.AppendLine("| | Count |").AppendLine("|---|---|");
md.AppendLine($"| Entry points compiled | {results.Count} |");
md.AppendLine($"| Passed | {results.Count - failed.Count} |");
md.AppendLine($"| Failed | {failed.Count} |");
md.AppendLine($"| Files skipped (no default entry point or ray generation shader: material fragments, hit and miss libraries) | {skipped.Count} |").AppendLine();
if (OperatingSystem.IsWindows())
{
    md.AppendLine("## Results from the original Windows DXC 1.6.2112 sweep").AppendLine();
    md.AppendLine("- `-fspv-target-env=vulkan1.3` is rejected by this DXC (1.6.2112), so the args use `vulkan1.2` (SPIR-V 1.5).");
    md.AppendLine("- `-WX` is left off. Keen compiles DXIL with warnings as errors, but SPIR-V adds its own warnings.");
    md.AppendLine("- On the crashing and invalid-SPIR-V shaders, `-Od`, `-O0`, `-fspv-debug=line`, `-fspv-flatten-resource-arrays` change nothing. `-fcgl` still crashes, so the crash is in DXC's SPIR-V front end. `-HV 2018` breaks the templates in `Managed.hlsli`.");
    md.AppendLine("- No flag fixed any failure. `select` and `IsHelperLane` are unimplemented in this DXC's SPIR-V backend, and the crashes and invalid SPIR-V look like DXC bugs, so a current DXC release is the next thing to try (not tested).").AppendLine();
}
md.AppendLine("## Errors, grouped").AppendLine();
foreach (var g in groups)
{
    var shaders = g.Select(d => d.Shader).Distinct().ToList();
    md.AppendLine($"### {shaders.Count} shader(s): `{g.Key}`").AppendLine();
    foreach (var where in g.Select(d => d.Where).Distinct().Take(10)) md.AppendLine($"- {where}");
    md.AppendLine();
}
md.AppendLine("## Failed entry points").AppendLine();
foreach (var f in failed) md.AppendLine($"- {f.File} ({f.Stage})");
md.AppendLine().AppendLine("## Needs source patching or a semantic check").AppendLine();
foreach (var g in patchHits.GroupBy(h => h.Why))
{
    md.AppendLine($"### {g.Key} ({g.Count()} lines)").AppendLine();
    foreach (var h in g) md.AppendLine($"- {h.Where}");
    md.AppendLine();
}
md.AppendLine("## Skipped files").AppendLine();
foreach (var s in skipped) md.AppendLine($"- {s}");

File.WriteAllText(report, md.ToString());
Console.WriteLine($"{results.Count - failed.Count}/{results.Count} passed, {skipped.Count} files skipped. Report: {report}");
return 0;
