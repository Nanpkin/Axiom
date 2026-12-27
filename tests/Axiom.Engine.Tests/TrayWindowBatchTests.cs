using System.Diagnostics;
using System.Threading.Channels;
using Axiom.Providers.Windows;

namespace Axiom.Engine.Tests;

public sealed class TrayWindowBatchTests
{
    [Fact]
    public async Task BurstUsesOneFixedDeadlineAndChangesDuringScanRemainPending()
    {
        var events = Channel.CreateBounded<bool>(new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropOldest });
        var clock = new ManualTimeProvider();
        using var stop = new CancellationTokenSource();
        events.Writer.TryWrite(true);
        var first = TrayWindowBatch.WaitForChangeAsync(events.Reader, clock, stop.Token);
        clock.Advance(TimeSpan.FromMilliseconds(31));
        for (var i = 0; i < 100; i++) events.Writer.TryWrite(true);
        Assert.False(first.IsCompleted);
        clock.Advance(TimeSpan.FromMilliseconds(1));
        await first.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.False(events.Reader.TryPeek(out _));
        events.Writer.TryWrite(true); // During the scan.
        var next = TrayWindowBatch.WaitForChangeAsync(events.Reader, clock, stop.Token);
        Assert.Single(clock.ScheduledDelays());
        stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => next);
        Assert.Empty(clock.ScheduledDelays());
    }

    [Fact]
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    public void OneProcessSnapshotKeepsOnlyExactImageMatchesAndReleasesCandidatesOnCancellation()
    {
        if (!OperatingSystem.IsWindows()) return;
        var path = Environment.ProcessPath!;
        var other = Path.Combine(Path.GetTempPath(), "synthetic", Path.GetFileName(path));
        var targets = new Dictionary<string, List<Process>>(StringComparer.OrdinalIgnoreCase)
            { [path] = [], [other] = [] };
        using var stop = new CancellationTokenSource();
        var calls = 0;
        try
        {
            WindowsProgramControl.CollectTrayProcesses(targets, stop.Token, () =>
            {
                calls++;
                return [Process.GetCurrentProcess()];
            });
            Assert.Equal(1, calls);
            Assert.Equal(Environment.ProcessId, Assert.Single(targets[path]).Id);
            Assert.Empty(targets[other]);
            using var first = Process.GetCurrentProcess();
            using var last = Process.GetCurrentProcess();
            var handles = new[] { first.SafeHandle, last.SafeHandle };
            Assert.Throws<OperationCanceledException>(() => WindowsProgramControl.CollectTrayProcesses(targets, stop.Token,
                () => { stop.Cancel(); return [first, last]; }));
            Assert.All(handles, handle => Assert.True(handle.IsClosed));
        }
        finally { foreach (var matches in targets.Values) foreach (var process in matches) process.Dispose(); }
    }

    [Fact]
    public void SingleTraversalSeparatesTargetsAndDoesNotReuseStaleHandles()
    {
        var calls = 0;
        void Enumerate(Action<int, nint> collect, CancellationToken token)
        {
            calls++;
            collect(42, 100 + calls);
            collect(42, 100 + calls);
            collect(43, 200);
            collect(44, 300);
            collect(45, 400);
        }
        int[][] targets = [[42, 43], [], [44]];
        var first = TrayWindowBatch.Collect(targets, Enumerate, default);
        Assert.Equal(1, calls);
        Assert.True(first[0].SetEquals([101, 200]));
        Assert.Empty(first[1]);
        Assert.True(first[2].SetEquals([300]));
        var second = TrayWindowBatch.Collect(targets, Enumerate, default);
        Assert.Equal(2, calls);
        Assert.True(second[0].SetEquals([102, 200]));
        Assert.True(first[0].SetEquals([101, 200]));
        var missing = TrayWindowBatch.Collect([[], []], Enumerate, default);
        Assert.Equal(2, calls);
        Assert.All(missing, group => Assert.Empty(group));
    }

    [Fact]
    public void WindowLimitIsPerTargetAcrossItsProcessInstances()
    {
        var traversals = 0;
        void Enumerate(Action<int, nint> collect, CancellationToken token)
        {
            traversals++;
            for (var i = 1; i <= 256; i++)
            {
                collect(1, i);
                collect(2, i + 256);
            }
        }
        var separate = TrayWindowBatch.Collect([[1], [2]], Enumerate, default);
        Assert.All(separate, group => Assert.Equal(256, group.Count));
        Assert.Equal(1, traversals);
        Assert.Throws<InvalidOperationException>(() => TrayWindowBatch.Collect([[1, 2]], Enumerate, default));
        Assert.Equal(2, traversals);
    }

    [Fact]
    public void IncompleteTraversalCannotReturnPartialCandidates()
    {
        using var lifetime = new CancellationTokenSource();
        Assert.Throws<IOException>(() => TrayWindowBatch.Collect([[1]], (collect, _) =>
        {
            collect(1, 100);
            throw new IOException();
        }, default));
        Assert.Throws<OperationCanceledException>(() => TrayWindowBatch.Collect([[1]], (collect, token) =>
        {
            Assert.Equal(lifetime.Token, token);
            collect(1, 101);
            lifetime.Cancel();
        }, lifetime.Token));
        Assert.Throws<OperationCanceledException>(() => TrayWindowBatch.Collect([[1]], (_, _) =>
            throw new InvalidOperationException(), lifetime.Token));
    }
}
