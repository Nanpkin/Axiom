using System.Threading.Channels;
using Axiom.Providers.Windows;

namespace Axiom.Engine.Tests;

// Deliberately separate from TrayActionTests. No shell registrations, registry cleanup or native calls.
public sealed class TrayConfirmationTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DeadlineCrossedInBatchChecksEarlyIconAgainBeforeDeciding(bool settled)
    {
        var clock = new ManualTimeProvider();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(3), clock);
        var reads = 0;
        bool ReadBatch()
        {
            var earlyIcon = reads++ > 0 && settled;
            if (reads == 1) clock.Advance(TimeSpan.FromSeconds(3));
            return earlyIcon;
        }

        var confirmed = await WindowsTrayConfirmation.WaitAsync(ReadBatch,
            Channel.CreateBounded<bool>(1).Reader, true, deadline, default, clock);
        Assert.Equal(settled, confirmed);
        Assert.Equal(2, reads);
    }

    [Fact(Timeout = 5000)]
    public async Task EarlyNotificationAndSettlingDelayAllowOnlyOneExtraReadUntilDeadline()
    {
        var clock = new ManualTimeProvider();
        var events = Channel.CreateBounded<bool>(1);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(3), clock);
        var reads = 0;
        var settled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        bool ReadBatch()
        {
            if (++reads == 3) settled.SetResult();
            return deadline.IsCancellationRequested;
        }
        Assert.True(events.Writer.TryWrite(true));
        var pending = WindowsTrayConfirmation.WaitAsync(ReadBatch, events.Reader, true, deadline, default, clock);
        Assert.Equal(2, reads);
        clock.Advance(TimeSpan.FromMilliseconds(100));
        await settled.Task;
        Assert.False(pending.IsCompleted);
        Assert.Equal(3, reads);
        Assert.Single(clock.ScheduledDelays());
        clock.Advance(TimeSpan.FromMilliseconds(2900));
        Assert.True(await pending);
        Assert.Equal(4, reads);
    }

    [Fact(Timeout = 5000)]
    public async Task CallerCancellationNeverEntersFinalRead()
    {
        var clock = new ManualTimeProvider();
        using var caller = new CancellationTokenSource();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(caller.Token);
        var reads = 0;
        var pending = WindowsTrayConfirmation.WaitAsync(() => ++reads == 2,
            Channel.CreateBounded<bool>(1).Reader, true, deadline, caller.Token, clock);
        caller.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
        Assert.Equal(1, reads);
    }

    [Fact]
    public async Task UnknownFinalReadingNeverCountsAsAnExplicitMismatch()
    {
        using var deadline = new CancellationTokenSource();
        deadline.Cancel();
        await Assert.ThrowsAsync<IOException>(() => WindowsTrayConfirmation.WaitAsync(
            () => throw new IOException(), Channel.CreateBounded<bool>(1).Reader, false,
            deadline, default, new ManualTimeProvider()));
    }

    [Fact]
    public void OnlyExplicitFallbackFollowingAnActualHideWriteCanProceedToOwnerChecks()
    {
        var hide = Assert.Throws<TrayConfirmationException>(() =>
            WindowsTrayConfirmation.RequireRemovalPermission(false, false, 1));
        Assert.Contains("仍有原图标可见", hide.Message);
        var show = Assert.Throws<TrayConfirmationException>(() =>
            WindowsTrayConfirmation.RequireRemovalPermission(true, true, 1));
        Assert.Contains("隐藏状态", show.Message);
        Assert.Throws<TrayConfirmationException>(() =>
            WindowsTrayConfirmation.RequireRemovalPermission(false, true, 0));
        WindowsTrayConfirmation.RequireRemovalPermission(false, true, 1);
    }
}
