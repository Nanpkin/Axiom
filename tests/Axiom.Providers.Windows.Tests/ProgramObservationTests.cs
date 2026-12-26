using System.Threading.Channels;
using Axiom.Contracts;
using Axiom.Domain;
using Axiom.SessionAgent;

namespace Axiom.Providers.Windows.Tests;

public sealed class ProgramObservationTests
{
    private static readonly ProviderResource One = new("process.running", "one.exe");
    private static readonly ProviderResource Two = new("process.running", "two.exe");

    private sealed class Source(string[] names, Action<ProcessPresenceChange> publish,
        Func<string, bool> accepts, Action<Source> start) : IProcessObserver
    {
        public string[] Names => names;
        public int Disposed { get; private set; }
        public bool Accepts(string image) => accepts(image);
        public void Start() => start(this);
        public void Report(ProviderResource target, bool running, int started = 1) =>
            publish(new(new(target.ResourceId, 42, DateTimeOffset.UnixEpoch.AddSeconds(started), 1), running));
        public void Fail(string? image = null) =>
            publish(new(null, false, "private details") { FailedImage = image, AccessDenied = image is not null });
        public ValueTask DisposeAsync()
        {
            Disposed++;
            Fail(); // a late callback racing teardown must not reach the consumer
            return ValueTask.CompletedTask;
        }
    }

    private sealed class Harness : IAsyncDisposable
    {
        private readonly CancellationTokenSource stop = new(TimeSpan.FromSeconds(6));
        private readonly Channel<(TimeSpan, TaskCompletionSource)> waits = Channel.CreateUnbounded<(TimeSpan, TaskCompletionSource)>();
        private readonly Channel<ProviderUpdate> updates = Channel.CreateUnbounded<ProviderUpdate>();
        private readonly Task run;
        public List<Source> Sources { get; } = [];
        public Harness(Action<Source> start)
        {
            run = new ProgramObservation([One, Two], update => updates.Writer.TryWrite(update), stop.Token,
                (names, publish, accepts) =>
                {
                    var source = new Source(names, publish, accepts, start);
                    Sources.Add(source);
                    return source;
                }, (interval, token) =>
                {
                    var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    waits.Writer.TryWrite((interval, resume));
                    return resume.Task.WaitAsync(token);
                }).RunAsync();
        }
        public async Task<TaskCompletionSource> Wait(int seconds)
        {
            var (interval, retry) = await waits.Reader.ReadAsync(stop.Token);
            Assert.Equal(TimeSpan.FromSeconds(seconds), interval);
            return retry;
        }
        public async Task<ProviderSample[]> Read(bool snapshot)
        {
            var next = await updates.Reader.ReadAsync(stop.Token);
            Assert.Equal(snapshot, next.Snapshot);
            return next.Samples;
        }
        public void AssertQuiet()
        {
            Assert.False(updates.Reader.TryPeek(out _));
            Assert.False(waits.Reader.TryPeek(out _));
        }
        public async ValueTask DisposeAsync()
        {
            stop.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run.WaitAsync(TimeSpan.FromSeconds(2)));
            Assert.All(Sources, s => Assert.Equal(1, s.Disposed));
            AssertQuiet();
            stop.Dispose();
        }
    }

    [Fact]
    public async Task FailedImageRecoversAsBaselineWithoutInterruptingOtherNamesOrReplayingLateCallbacks()
    {
        await using var test = new Harness(s => { if (s.Names.Length == 1) s.Report(One, true); });
        Assert.All(await test.Read(true), s => Assert.False(s.Boolean));
        var original = Assert.Single(test.Sources);
        original.Fail("ONE.EXE");
        var unavailable = Assert.Single(await test.Read(true));
        Assert.Equal(One, unavailable.Resource);
        Assert.Equal(StateQuality.Unknown, unavailable.Quality);
        Assert.Null(unavailable.Boolean);
        Assert.Contains("权限", unavailable.Reason);
        Assert.DoesNotContain("private", unavailable.Reason);
        var retry = await test.Wait(5);
        Assert.False(original.Accepts("ONE.EXE"));
        Assert.True(original.Accepts("two.exe"));
        original.Report(One, true);
        original.Report(Two, true);
        Assert.Equal(Two, Assert.Single(await test.Read(false)).Resource);
        retry.SetResult();
        Assert.True(Assert.Single(await test.Read(true)).Boolean);
        var fresh = test.Sources[1];
        Assert.Equal(["one.exe"], fresh.Names);
        original.Report(One, false);
        original.Fail("one.exe");
        test.AssertQuiet();
        fresh.Report(One, true, 2);
        fresh.Report(One, false, 1);
        Assert.True(Assert.Single(await test.Read(false)).Boolean);
        Assert.True(Assert.Single(await test.Read(false)).Boolean);
        fresh.Report(One, false, 2);
        Assert.False(Assert.Single(await test.Read(false)).Boolean);
    }

    [Fact]
    public async Task LastMemberLostDuringBackoffIsRetiredAndLateEventsCannotReplaceFreshBaseline()
    {
        await using var test = new Harness(_ => { });
        Assert.Equal(2, (await test.Read(true)).Length);
        var old = Assert.Single(test.Sources);
        old.Fail("one.exe");
        Assert.Equal(One, Assert.Single(await test.Read(true)).Resource);
        var retry = await test.Wait(5);
        old.Fail();
        Assert.Equal(Two, Assert.Single(await test.Read(true)).Resource);
        retry.SetResult();
        Assert.Equal(2, (await test.Read(true)).Length);
        Assert.Equal(1, old.Disposed);
        old.Report(One, true);
        old.Fail();
        test.AssertQuiet();
        test.Sources[1].Fail();
        Assert.All(await test.Read(true), s => Assert.Equal(StateQuality.Unknown, s.Quality));
        _ = await test.Wait(10);
    }

    [Fact]
    public async Task PersistentDeniedStartupBacksOffWithoutRepeatedReportsAndCancelsWhileWaiting()
    {
        await using var test = new Harness(_ => throw new UnauthorizedAccessException("private details"));
        var initial = await test.Read(true);
        Assert.Equal(2, initial.Length);
        Assert.All(initial, sample =>
        {
            Assert.Equal(StateQuality.Unknown, sample.Quality);
            Assert.Contains("访问受限", sample.Reason);
            Assert.DoesNotContain("private", sample.Reason);
        });
        foreach (var seconds in new[] { 5, 10, 20, 40, 80, 120 })
        {
            var retry = await test.Wait(seconds);
            test.AssertQuiet();
            retry.SetResult();
        }
        _ = await test.Wait(120);
        Assert.Equal(7, test.Sources.Count);
        Assert.All(test.Sources, s => Assert.Equal(1, s.Disposed));
    }
}
