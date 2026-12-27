using System.Runtime.InteropServices;

namespace Axiom.Providers.Windows;

public static partial class WindowsTrayActions
{
    // This is only used for the ordinary, single-target hide. Keep the DPI context
    // local to these synchronous reads. No UI Automation or opening the flyout.
    private static OverflowRead? ReadOverflow((nint Window, uint Id, Guid Guid) candidate, bool capture = false)
    {
        var previous = SetThreadDpiAwarenessContext(-4);
        if (previous == 0) return null;
        try
        {
            var shell = GetShellWindow();
            var main = FindWindowEx(0, 0, "Shell_TrayWnd", null);
            var popup = FindWindowEx(0, 0, "TopLevelWindowForOverflowXamlIsland", null);
            if (shell == 0 || main == 0 || popup == 0 || GetWindowThreadProcessId(shell, out var pid) == 0)
                return null;
            var area = FindWindowEx(main, 0, "TrayNotifyWnd", null);
            bool Owned(nint window) => GetWindowThreadProcessId(window, out var owner) != 0 && owner == pid;
            bool Verified() => GetShellWindow() == shell && Owned(shell) && Owned(main) && Owned(area) && Owned(popup);
            if (area == 0 || !Verified()) return null;
            // Auto-hide can move the entire taskbar. Pin only shell identity before
            // writing; an actual icon can also turn into the proxy during the wait.
            if (capture) return new(pid, main, area, popup);
            if (!GetWindowRect(area, out var tray) || !GetWindowRect(popup, out var panel)) return null;
            var identity = new IconIdentifier { Size = (uint)Marshal.SizeOf<IconIdentifier>(), Window = candidate.Window,
                Id = candidate.Id, Guid = candidate.Guid };
            if (Shell_NotifyIconGetRect(ref identity, out var rect) != 0) return null;
            static TrayBounds Bounds(Rect r) => new(r.Left, r.Top, r.Right, r.Bottom);
            var icon = Bounds(rect);
            return TrayOverflow.IsProxy(icon, Bounds(tray), Bounds(panel), Verified())
                ? new(pid, main, area, popup) : null;
        }
        finally { SetThreadDpiAwarenessContext(previous); }
    }

    [DllImport("user32.dll")] private static extern nint SetThreadDpiAwarenessContext(nint context);
    [DllImport("user32.dll")] private static extern nint GetShellWindow();
    [DllImport("user32.dll")] private static extern bool GetWindowRect(nint window, out Rect rect);
}
