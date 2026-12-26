using Axiom.Providers.Windows;

namespace Axiom.Engine.Tests;

public sealed class WindowObservationTests
{
    [Fact]
    public void InitialSnapshotThenOnlyChangedNamesPreserveEveryEdgeAndUnknown()
    {
        var names = Enumerable.Range(0, 127).Select(i => $"app{i}.exe").ToArray();
        var state = new WindowPresenceState(names);
        var values = state.Changes().ToDictionary(sample => sample.ProcessName, sample => sample.Visible);
        Assert.Equal(127, values.Count);
        Assert.All(values.Values, value => Assert.False(value));
        for (var i = 0; i < 33; i++)
        {
            state.Set(1, i % 2 == 0, names[^1], true);
            var sample = Assert.Single(state.Changes());
            Assert.Equal(names[^1], sample.ProcessName);
            Assert.Equal(i % 2 == 0, sample.Visible);
            values[sample.ProcessName] = sample.Visible;
            Assert.Empty(state.Changes());
        }
        state.Set(2, true, null, false);
        var unknown = state.Changes();
        Assert.Equal(126, unknown.Length);
        Assert.All(unknown, sample => { Assert.Null(sample.Visible); values[sample.ProcessName] = sample.Visible; });
        Assert.All(state.Samples(), sample => Assert.Equal(sample.Visible, values[sample.ProcessName]));
        state.Set(2, false, null, true);
        var recovered = state.Changes();
        Assert.Equal(126, recovered.Length);
        Assert.All(recovered, sample => Assert.False(sample.Visible));
    }

    [Fact]
    public void CancelledWaitDoesNotCancelOtherLeasesAndLastTimeoutRejectsLateLoop()
    {
        var startup = new NotificationStartup();
        using var stop = new CancellationTokenSource();
        stop.Cancel();
        Assert.ThrowsAny<OperationCanceledException>(() => startup.Wait(stop.Token));
        Assert.False(startup.Abandoned);
        Assert.True(startup.TrySetResult());
        startup.Wait(default);
        Assert.False(startup.Abandon());

        var late = new NotificationStartup();
        Assert.Throws<TimeoutException>(() => late.Wait(default, TimeSpan.Zero));
        Assert.True(late.Abandon());
        Assert.True(late.Abandoned);
        Assert.False(late.TrySetResult());
    }

    [Fact]
    public async Task LastReleaseAndThreadReadinessHaveExactlyOneWinner()
    {
        for (var i = 0; i < 100; i++)
        {
            var startup = new NotificationStartup();
            var ready = Task.Run(startup.TrySetResult);
            var abandoned = startup.Abandon();
            Assert.NotEqual(abandoned, await ready);
            Assert.Equal(abandoned, startup.Abandoned);
        }
    }
}
