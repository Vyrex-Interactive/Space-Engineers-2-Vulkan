using System.Collections.Generic;
using System.Linq;

namespace SE2VK;

/// <summary>Counts UI draws recorded in Vulkan and those left to Render12, by the missing resource.</summary>
internal static class UiDrawCounts
{
    private static readonly SortedDictionary<string, long> Counts = new();
    private static long _total;

    internal static bool Native(string kind) { Add(kind + " native"); return true; }

    internal static bool Fallback(string reason) { Add("Render12: " + reason); return false; }

    private static void Add(string key)
    {
        lock (Counts)
        {
            bool first = !Counts.TryGetValue(key, out long n);
            Counts[key] = n + 1;
            if (++_total % 10000 == 0 || first)
                Plugin.Log($"UI draws after {_total}: {string.Join(", ", Counts.Select(c => $"{c.Key} {c.Value}"))}.");
        }
    }
}
