using System.Diagnostics;
using Axiom.Providers.Windows;

namespace Axiom.Engine.Tests;

public sealed class ProcessSubscriptionTests
{
    [Fact]
    public void PinnedImageMustStillMatchTheCandidateNameAndAnyRequiredFullPath()
    {
        var expected = Path.Combine("installed", "Game.Client.exe");
        var other = Path.Combine("other", "game.client.EXE");
        Assert.True(ProcessCandidates.MatchesImage("game.client", null, other));
        Assert.True(ProcessCandidates.MatchesImage("GAME.CLIENT", expected, expected));
        Assert.False(ProcessCandidates.MatchesImage("game.client", expected, other));
        Assert.False(ProcessCandidates.MatchesImage("different", null, other));
        Assert.False(ProcessCandidates.MatchesImage("game.client", null, Path.ChangeExtension(other, ".com")));
    }

    private sealed class Source : WindowsProcessStartEvents.ISource
    {
        public int Starts, Stops, Reads;
        public Action? OnStart, OnStop;
        private WindowsProcessStartEvents.Hub hub = null!;

        public void Start(WindowsProcessStartEvents.Hub target)
        {
            hub = target;
            Interlocked.Increment(ref Starts);
            OnStart?.Invoke();
        }

        public void Send(string name, int pid) => hub.Route(this, name, pid, (number, image) =>
        {
            Reads++;
            return new(number, 100 + number) { ExecutableName = image };
        });

        public void Fail() => hub.Fail(this, new IOException("lost source"));
        public void Dispose() { Interlocked.Increment(ref Stops); OnStop?.Invoke(); }
    }

    [Fact]
    public void IrrelevantStartsSkipDetailReadsAndAllModeReceivesEachHintOnce()
    {
        var source = new Source();
        var hub = new WindowsProcessStartEvents.Hub(() => source);
        using var first = new WindowsProcessStartEvents(hub, ["game.exe", "GAME.exe"]);
        using var second = new WindowsProcessStartEvents(hub, ["game.exe", "second.exe"]);
        for (var i = 0; i < 10_000; i++) source.Send("other.exe", i);
        Assert.Equal(0, source.Reads);
        Assert.Equal((10_000L, 0L), hub.Counters);
        using var all = new WindowsProcessStartEvents(hub, ["game.exe"], observeAll: true);
        source.Send("GaMe.exe", 12);
        source.Send("other.exe", 13);
        Assert.Equal(2, source.Reads);
        Assert.Equal((10_002L, 4L), hub.Counters);
        Assert.Equal(1, source.Starts);
        Assert.True(first.Events.TryRead(out var hint));
        Assert.Equal(new ProcessStartHint(12, 112) { ExecutableName = "GaMe.exe" }, hint);
        Assert.True(second.Events.TryRead(out var duplicate));
        Assert.Same(hint, duplicate);
        Assert.True(all.Events.TryRead(out var broadcast));
        Assert.Same(hint, broadcast);
        Assert.True(all.Events.TryRead(out var other));
        Assert.Equal(13, other.ProcessId);
        Assert.False(all.Events.TryRead(out _));
        Assert.False(first.Events.TryRead(out _));
        Assert.False(second.Events.TryRead(out _));
        for (var i = 0; i < 10_000; i++)
        {
            source.Send("other.exe", i);
            Assert.True(all.Events.TryRead(out var each));
            Assert.Equal(i, each.ProcessId);
        }
        Assert.Equal((20_002L, 10_004L), hub.Counters);
        Assert.Equal(10_002, source.Reads);
    }

    [Fact]
    public void OverflowIsLocalButSourceFailureMarksAllClientsUnknown()
    {
        var source = new Source();
        var hub = new WindowsProcessStartEvents.Hub(() => source);
        using var full = new WindowsProcessStartEvents(hub, ["game.exe"]);
        using var healthy = new WindowsProcessStartEvents(hub, [], observeAll: true);
        for (var i = 0; i < 257; i++)
        {
            source.Send("game.exe", i);
            Assert.True(healthy.Events.TryRead(out var hint));
            Assert.Equal(i, hint.ProcessId);
        }
        Assert.Throws<IOException>(full.ThrowIfFailed);
        healthy.ThrowIfFailed();
        source.Fail();
        Assert.Throws<IOException>(healthy.ThrowIfFailed);
        Assert.Throws<InvalidOperationException>(() => new WindowsProcessStartEvents(hub, ["late.exe"]));
    }

    [Fact]
    public async Task LastReleaseCanOverlapRestartWithoutStaleEventsOrStaleFailures()
    {
        using var releasing = new ManualResetEventSlim();
        using var finish = new ManualResetEventSlim();
        var old = new Source { OnStop = () => { releasing.Set(); Assert.True(finish.Wait(TimeSpan.FromSeconds(5))); } };
        var next = new Source();
        next.OnStart = () => next.Send("game.exe", 2);
        var count = 0;
        var hub = new WindowsProcessStartEvents.Hub(() => ++count == 1 ? old : next);
        var clients = Enumerable.Range(0, 32).Select(_ => new WindowsProcessStartEvents(hub, ["game.exe"])).ToArray();
        var release = Task.Run(() => Parallel.ForEach(clients, client => { client.Dispose(); client.Dispose(); }));
        try
        {
            Assert.True(releasing.Wait(TimeSpan.FromSeconds(5)));
            using var fresh = new WindowsProcessStartEvents(hub, ["game.exe"]);
            old.Send("game.exe", 1);
            old.Fail();
            fresh.ThrowIfFailed();
            Assert.True(fresh.Events.TryRead(out var initial));
            Assert.Equal(2, initial.ProcessId);
            Assert.False(fresh.Events.TryRead(out _));
            Assert.Equal(0, old.Reads);
        }
        finally { finish.Set(); await release; }
        Assert.Equal(0, hub.Count);
        Assert.Equal(1, old.Stops);
        Assert.Equal(1, next.Stops);
        Assert.Equal(2, count);
    }

    [Fact]
    public async Task FailedConsumerReleasesSourceBeforeItsOwnerDisposesAndKeepsFailureLatched()
    {
        var old = new Source();
        var next = new Source();
        var hub = new WindowsProcessStartEvents.Hub(() => old.Stops == 0 ? old : next);
        using var observer = new WindowsProcessStartEvents(hub, ["game.exe"]);
        var read = observer.ConsumeAsync(_ => throw new InvalidOperationException(), default);
        old.Fail();
        await Assert.ThrowsAsync<IOException>(() => read.WaitAsync(TimeSpan.FromSeconds(2)));
        Assert.Equal(0, hub.Count);
        Assert.Equal(1, old.Stops);
        using var fresh = new WindowsProcessStartEvents(hub, ["game.exe"]);
        next.Send("game.exe", 1);
        Assert.True(fresh.Events.TryRead(out _));
        Assert.Throws<IOException>(observer.ThrowIfFailed);
        observer.Dispose();
        Assert.Equal(1, hub.Count);
    }

    [Fact]
    public void FailedStartDoesNotKeepAClientOrPreventRecovery()
    {
        var failed = new Source { OnStart = () => throw new IOException() };
        var source = new Source();
        var hub = new WindowsProcessStartEvents.Hub(() => failed.Stops == 0 ? failed : source);
        Assert.Throws<IOException>(() => new WindowsProcessStartEvents(hub, ["game.exe"]));
        Assert.Equal(0, hub.Count);
        Assert.Equal(1, failed.Stops);
        using var retry = new WindowsProcessStartEvents(hub, ["game.exe"]);
        source.Send("game.exe", 1);
        Assert.True(retry.Events.TryRead(out _));
    }

    [Fact]
    public void OneTargetStillUsesTheNamedQuery()
    {
        using var self = Process.GetCurrentProcess();
        var name = self.ProcessName;
        var names = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase) { [name] = null };
        var ids = new List<int>();
        ProcessCandidates.Scan(names, query =>
        {
            Assert.Equal(name, query);
            return [self];
        }, () => throw new InvalidOperationException(), (pid, image) =>
        {
            Assert.Equal(name + ".exe", image);
            ids.Add(pid);
        });
        Assert.Equal(Environment.ProcessId, Assert.Single(ids));
    }

    [Fact]
    public void ManyNamesUseOneSnapshotAndInspectionFailureReleasesAllCandidates()
    {
        using var first = Process.GetCurrentProcess();
        using var last = Process.GetCurrentProcess();
        var names = Enumerable.Range(0, 127).ToDictionary(i => $"synthetic{i}", _ => (string?)null, StringComparer.OrdinalIgnoreCase);
        names.Add(first.ProcessName.ToUpperInvariant(), null);
        var calls = 0;
        var inspected = 0;
        var handles = new[] { first.SafeHandle, last.SafeHandle };
        Assert.Throws<IOException>(() => ProcessCandidates.Scan(names, _ => throw new InvalidOperationException(),
            () => { calls++; return [first, last]; }, (pid, image) =>
            {
                Assert.Equal(Environment.ProcessId, pid);
                Assert.Equal(first.ProcessName + ".exe", image);
                inspected++;
                throw new IOException();
            }));
        Assert.Equal(1, calls);
        Assert.Equal(1, inspected);
        Assert.All(handles, handle => Assert.True(handle.IsClosed));
    }
}
