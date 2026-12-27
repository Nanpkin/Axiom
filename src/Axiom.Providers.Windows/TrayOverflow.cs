namespace Axiom.Providers.Windows;

internal sealed record OverflowRead(uint Pid, nint Main, nint Area, nint Popup);

internal readonly record struct TrayBounds(int Left, int Top, int Right, int Bottom)
{
    internal long Width => (long)Right - Left;
    internal long Height => (long)Bottom - Top;
}

internal static class TrayOverflow
{
    internal static bool SameShell(OverflowRead? before, OverflowRead? after, int written) =>
        written == 1 && before is not null && before == after;

    internal static bool CanCheck(bool visible, bool removeOnUnconfirmedHide, bool hasLease, int processCount, int iconCount) =>
        !visible && !removeOnUnconfirmedHide && !hasLease && processCount == 1 && iconCount == 1;

    // Explorer can report the overflow button for both a folded icon and a hidden
    // registration. This geometry can only invalidate a claim of visibility.
    internal static bool IsProxy(TrayBounds icon, TrayBounds area, TrayBounds overflow, bool verifiedShell)
    {
        if (!verifiedShell || icon.Width <= 0 || icon.Height <= 0 || area.Width <= area.Height ||
            overflow.Width <= icon.Width || overflow.Height <= icon.Height ||
            icon.Left < area.Left || icon.Right > area.Right || icon.Top < area.Top || icon.Bottom > area.Bottom ||
            2 * icon.Width < icon.Height || 2 * icon.Width > 3 * icon.Height || 2 * icon.Height < area.Height)
            return false;
        var edge = Math.Min((long)icon.Left - area.Left, (long)area.Right - icon.Right);
        var gap = Math.Max((long)area.Top - overflow.Bottom, (long)overflow.Top - area.Bottom);
        return 2 * edge <= icon.Width && gap >= 0 && gap <= 2 * area.Height &&
            4 * Math.Abs((long)icon.Top + icon.Bottom - area.Top - area.Bottom) <= icon.Height &&
            4 * Math.Abs((long)icon.Left + icon.Right - overflow.Left - overflow.Right) <= icon.Width;
    }
}
