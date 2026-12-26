using System.Diagnostics;

namespace Axiom.Providers.Windows;

internal static class ProcessCandidates
{
    internal static bool MatchesImage(string processName, string? expectedPath, string image) =>
        string.Equals(Path.GetFileName(image), processName + ".exe", StringComparison.OrdinalIgnoreCase) &&
        (expectedPath is null || string.Equals(expectedPath, image, StringComparison.OrdinalIgnoreCase));

    internal static void Scan(IReadOnlyDictionary<string, string?> names, Func<string, Process[]> single,
        Func<Process[]> snapshot, Action<int, string> inspect)
    {
        if (names.Count == 0) return;
        var candidates = names.Count == 1 ? single(names.Keys.Single()) : snapshot();
        try
        {
            foreach (var candidate in candidates)
            {
                string name;
                try { name = candidate.ProcessName; }
                catch (InvalidOperationException) { continue; } // Already exited.
                if (names.ContainsKey(name)) inspect(candidate.Id, name + ".exe");
            }
        }
        finally { foreach (var candidate in candidates) candidate.Dispose(); }
    }
}
