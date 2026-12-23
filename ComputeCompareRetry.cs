using System.Collections.Concurrent;

namespace SE2VK;

/// <summary>Compares a pass again after a comparison in which Render12 changed nothing, until one proves something.</summary>
internal static class ComputeCompareRetry
{
    private static readonly ConcurrentDictionary<string, bool> Live = new(), Idle = new();

    internal static void Finished(string name, bool live)
    {
        if (live)
            Live[name] = true;
        else if (!Live.ContainsKey(name))
            Idle[name] = true;
    }

    internal static bool Due(string name) => Idle.TryRemove(name, out _) && !Live.ContainsKey(name);
}
