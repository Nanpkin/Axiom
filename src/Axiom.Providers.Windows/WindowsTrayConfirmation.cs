using System.Threading.Channels;

namespace Axiom.Providers.Windows;

internal sealed class TrayConfirmationException(string message) : IOException(message);

internal static class WindowsTrayConfirmation
{
    // A settled or final read must check every original identity. This helper never writes
    // to the shell and only a confirmed mismatch may reach the caller's opt-in fallback.
    internal static async Task<bool> WaitAsync(Func<bool> matches, ChannelReader<bool> events,
        bool wrote, CancellationTokenSource confirmation, CancellationToken caller, TimeProvider time)
    {
        // The caller links the deadline to cancellation and cancels any remaining
        // wait in its finally block before the channel is reused.
        var deadline = confirmation.Token;
        Task? settle = wrote ? Task.Delay(TimeSpan.FromMilliseconds(100), time, deadline) : null;
        Task<bool>? notification = null;
        while (true)
        {
            caller.ThrowIfCancellationRequested();
            var final = deadline.IsCancellationRequested;
            var confirmed = matches();
            caller.ThrowIfCancellationRequested();
            if (confirmed || final) return confirmed;
            // A batch can cross the deadline after reading an early target. Recheck
            // all identities once before declaring failure or considering removal.
            if (deadline.IsCancellationRequested) continue;
            notification ??= events.ReadAsync(deadline).AsTask();
            try
            {
                if (settle is not null && await Task.WhenAny(notification, settle) == settle)
                {
                    await settle;
                    settle = null;
                }
                else
                {
                    await notification;
                    notification = null;
                }
            }
            catch (OperationCanceledException) when (deadline.IsCancellationRequested && !caller.IsCancellationRequested)
            {
                // Perform a final actual read even if Explorer sent no notification.
            }
        }
    }

    internal static void RequireRemovalPermission(bool visible, bool optedIn, int written)
    {
        if (visible) throw new TrayConfirmationException("确认期限结束时仍有原图标处于隐藏状态。");
        if (!optedIn || written <= 0) throw new TrayConfirmationException("确认期限结束时仍有原图标可见。");
    }
}
