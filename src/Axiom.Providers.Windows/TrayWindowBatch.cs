namespace Axiom.Providers.Windows;

internal static class TrayWindowBatch
{
    // Keep only handles belonging to already matched processes. Multiple process
    // instances of one target share its limit. A missing target retains its slot.
    internal static List<HashSet<nint>> Collect(IEnumerable<IEnumerable<int>> targets,
        Action<Action<int, nint>, CancellationToken> enumerate, CancellationToken token)
    {
        var windows = new List<HashSet<nint>>();
        var owners = new Dictionary<int, List<HashSet<nint>>>();
        foreach (var target in targets)
        {
            token.ThrowIfCancellationRequested();
            var owned = new HashSet<nint>();
            windows.Add(owned);
            foreach (var pid in target)
            {
                if (!owners.TryGetValue(pid, out var groups)) owners.Add(pid, groups = []);
                groups.Add(owned);
            }
        }

        if (owners.Count > 0)
        {
            enumerate((pid, window) =>
            {
                if (!owners.TryGetValue(pid, out var groups)) return;
                foreach (var group in groups)
                    if (group.Count <= MaximumWindows) group.Add(window);
            }, token);
            token.ThrowIfCancellationRequested();
            // Do not throw across the native enumeration callback.
            foreach (var group in windows) Validate(group);
        }
        return windows;
    }

    private const int MaximumWindows = 256;
    internal static void Validate(HashSet<nint> windows)
    {
        if (windows.Count > MaximumWindows) throw new InvalidOperationException("目标窗口数量超过识别范围，未修改图标。");
    }
}
