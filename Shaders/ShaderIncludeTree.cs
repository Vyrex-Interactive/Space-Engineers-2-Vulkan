#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;

namespace SE2VK.Shaders;

// DXC follows the host filesystem's case rules. Stage only the include lines that need
// spelling fixes, and let unchanged files resolve to the Steam installation.
// A missing include is not only an error: DXC 1.10.2611 segfaults in MatchArguments on calls into the
// undeclared code (IRCacheTraceCommon.hlsli includes <Raytracing/...>, the folder is RayTracing).
internal sealed class ShaderIncludeTree : IDisposable
{
    private static readonly Regex Include = new(
        """(?m)^(?<start>[ \t]*#[ \t]*include[ \t]*[<"])(?<path>[^>"\r\n]+)(?<end>[>"])""");

    public string Root { get; }
    public int RewrittenFiles { get; }
    public List<string> PatchProblems { get; } = new();

    public ShaderIncludeTree(string source)
    {
        source = Path.GetFullPath(source);
        string[] files = Directory.GetFiles(source, "*", SearchOption.AllDirectories);
        var exact = new HashSet<string>(files, StringComparer.Ordinal);
        var folded = files.ToLookup(file => file, StringComparer.OrdinalIgnoreCase);
        Root = Directory.CreateTempSubdirectory("se2vk-shaders-").FullName;
        try
        {
            foreach (string file in files)
            {
                string relative = Path.GetRelativePath(source, file);
                string staged = Path.Combine(Root, relative);
                string directory = Path.GetDirectoryName(file)!;
                Directory.CreateDirectory(Path.GetDirectoryName(staged)!);
                if (file.EndsWith(".hlsl", StringComparison.OrdinalIgnoreCase) ||
                    file.EndsWith(".hlsli", StringComparison.OrdinalIgnoreCase) ||
                    file.EndsWith(".h", StringComparison.OrdinalIgnoreCase))
                {
                    string original = File.ReadAllText(file);
                    string rewritten = Include.Replace(original, match =>
                    {
                        string include = match.Groups["path"].Value.Replace('\\', '/');
                        if (Path.IsPathRooted(include))
                            return match.Value;

                        bool quoted = match.Groups["start"].Value.EndsWith('"');
                        string? target = (quoted ? Resolve(directory, include) : null) ?? Resolve(source, include);
                        if (target == null)
                            return match.Value;
                        string spelling = Path.GetRelativePath(quoted ? directory : source, target);
                        return match.Groups["start"].Value + spelling + match.Groups["end"].Value;
                    });
                    rewritten = SpirvSourcePatches.Apply(relative.Replace('\\', '/'), rewritten, PatchProblems);
                    if (rewritten != original)
                    {
                        File.WriteAllText(staged, rewritten);
                        RewrittenFiles++;
                        continue;
                    }
                }
                File.CreateSymbolicLink(staged, file);
            }
        }
        catch
        {
            Dispose();
            throw;
        }
        foreach (string patched in SpirvSourcePatches.Files)
            if (!exact.Contains(Path.Combine(source, patched)))
                PatchProblems.Add($"{patched}: file not found, patch skipped");

        string? Resolve(string parent, string include)
        {
            string candidate = Path.GetFullPath(Path.Combine(parent, include));
            if (exact.Contains(candidate))
                return candidate;
            return folded[candidate].Take(2).ToArray() is [string match] ? match : null;
        }
    }

    public void Dispose() => Directory.Delete(Root, recursive: true);
}
