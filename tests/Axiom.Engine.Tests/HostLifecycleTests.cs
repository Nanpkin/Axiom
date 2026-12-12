using Axiom.Domain;
using Axiom.ServiceHost;

namespace Axiom.Engine.Tests;

public sealed class HostLifecycleTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ListenerFaultRecordsOnlyStageAndTypeAndPreservesException(bool stopping)
    {
        using var stop = new CancellationTokenSource();
        var events = new List<ActivityEvent>();
        var listener = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var observed = new HostLifecycle(events.Add, stop.Token).ObserveListenerAsync("自动化任务", listener.Task);
        Assert.Empty(events);
        if (stopping) stop.Cancel();
        var failure = new IOException("synthetic-private-detail");
        listener.SetException(failure);
        Assert.Same(failure, await Assert.ThrowsAsync<IOException>(() => observed));
        var entry = Assert.Single(events);
        Assert.Equal(ActivityLevel.Error, entry.Level);
        Assert.Contains("自动化任务", entry.Detail);
        Assert.Contains(stopping ? "停止期间" : "运行期间", entry.Detail);
        Assert.Contains(nameof(IOException), entry.Detail);
        Assert.DoesNotContain(failure.Message, entry.ToString());
    }

    [Fact]
    public async Task EarlyCompletionIsReportedButExpectedShutdownIsQuiet()
    {
        using var stop = new CancellationTokenSource();
        var events = new List<ActivityEvent>();
        var lifecycle = new HostLifecycle(events.Add, stop.Token);
        await lifecycle.ObserveListenerAsync("规则草稿", Task.CompletedTask);
        stop.Cancel();
        await lifecycle.ObserveListenerAsync("服务状态", Task.CompletedTask);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            lifecycle.ObserveListenerAsync("游戏 HDR", Task.FromCanceled(stop.Token)));
        Assert.Contains("规则草稿", Assert.Single(events).Detail);
    }
}
