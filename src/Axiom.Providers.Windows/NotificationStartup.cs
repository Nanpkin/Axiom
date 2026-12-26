namespace Axiom.Providers.Windows;

// Only the last lease can abandon startup. A late native thread must clean up
// its registrations without entering a message loop nobody can wake.
internal sealed class NotificationStartup
{
    private readonly TaskCompletionSource ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal bool Abandoned => ready.Task.IsCanceled;
    internal void Wait(CancellationToken token, TimeSpan? timeout = null) =>
        ready.Task.WaitAsync(timeout ?? TimeSpan.FromSeconds(5), token).GetAwaiter().GetResult();
    internal bool TrySetResult() => ready.TrySetResult();
    internal void TrySetException(Exception error) => ready.TrySetException(error);
    internal bool Abandon() => ready.TrySetCanceled();
}
