using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Threading.Channels;

namespace Axiom.Providers.Windows;

public static class WindowsExternalDisplay
{
    // DISPLAYCONFIG_VIDEO_OUTPUT_TECHNOLOGY from active target paths. Count clones too,
    // and never treat a missing, wireless or indirect path as proof of an internal-only setup.
    internal static bool? Classify(IEnumerable<(uint Technology, bool Available)> paths)
    {
        var panel = false;
        var uncertain = false;
        foreach (var (technology, available) in paths)
        {
            if (!available) { uncertain = true; continue; }
            if (technology is 0 or 4 or 5 or 10 or 12 or 18) return true; // VGA, DVI, HDMI, DP, UDI, USB tunnel
            if (BuiltInBrightnessOperation.IsInternalConnection(technology)) panel = true;
            else uncertain = true;
        }
        return panel && !uncertain ? false : null;
    }

    [SupportedOSPlatform("windows")]
    public static async Task ObserveAsync(Action<bool?, bool> publish, CancellationToken token)
    {
        using var source = new WindowsSessionEvents(monitorOnly: true, token: token);
        await ObserveAsync(source.Events, Read, publish, token, () => source.Failed);
    }

    [SupportedOSPlatform("windows")]
    internal static bool? Read()
    {
        // SM_REMOTESESSION alone may report a RemoteFX session as local. Check the
        // physical console before and after the query, including attachment transitions.
        if (!ProcessIdToSessionId((uint)Environment.ProcessId, out var current) ||
            !IsLocalConsole(current, WTSGetActiveConsoleSessionId(), GetSystemMetrics(0x1000) != 0)) return null;
        var value = WindowsHdrDisplayProbe.ReadExternalDisplay();
        return WTSGetActiveConsoleSessionId() == current ? value : null;
    }

    internal static bool IsLocalConsole(uint current, uint console, bool remote) =>
        !remote && console != uint.MaxValue && current == console;

    [DllImport("kernel32.dll")]
    private static extern uint WTSGetActiveConsoleSessionId();

    [DllImport("kernel32.dll")]
    private static extern bool ProcessIdToSessionId(uint processId, out uint sessionId);

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int index);

    internal static async Task ObserveAsync(ChannelReader<string> events, Func<bool?> read, Action<bool?, bool> publish,
        CancellationToken token, Func<bool>? failed = null)
    {
        bool? previous = null;
        var first = true;
        var suspended = false;
        var detached = false;
        void Refresh(bool baseline)
        {
            token.ThrowIfCancellationRequested();
            if (failed?.Invoke() == true) throw new IOException("显示通知已中断。");
            bool? current;
            try { current = suspended || detached ? null : read(); }
            catch (Exception error) when (error is InvalidOperationException or ExternalException or UnauthorizedAccessException or IOException)
            { current = null; }
            token.ThrowIfCancellationRequested();
            if (failed?.Invoke() == true) throw new IOException("显示通知已中断。");
            if (!first && !baseline && previous == current) return;
            publish(current, first || baseline || previous is null);
            first = false;
            previous = current;
        }

        Refresh(true);
        await foreach (var firstHint in events.ReadAllAsync(token))
        {
            // Notifications are hints to re-read current state. Preserve lifecycle boundaries
            // even when a dock produces an entire burst of interface changes.
            var baseline = false;
            var changed = false;
            var hint = firstHint;
            for (var i = 0; i < 64; i++)
            {
                if (i > 0 && !events.TryRead(out hint)) break;
                switch (hint)
                {
                    case "display-changed": changed = true; break;
                    case "monitor-suspend": suspended = true; baseline = true; break;
                    case "resumed": suspended = false; baseline = true; break;
                    case "monitor-detach": detached = true; baseline = true; break;
                    case "monitor-attach": detached = false; baseline = true; break;
                }
            }
            if (changed || baseline) Refresh(baseline);
        }
    }
}
