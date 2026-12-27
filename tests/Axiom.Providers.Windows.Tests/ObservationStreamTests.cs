using System.IO.Pipes;
using Axiom.Contracts;
using Axiom.Domain;
using Axiom.SessionAgent;

namespace Axiom.Providers.Windows.Tests;

public sealed class ObservationStreamTests
{
    private sealed class Source(string name, int initialBurst = 0, bool fail = false, int width = 1) : ISessionCapabilityProvider
    {
        public IReadOnlyCollection<string> Capabilities => [name];
        public ProviderResource[] Keys { get; } = [.. Enumerable.Range(0, width).Select(i => new ProviderResource(name, $"test-{i}"))];
        public int Active { get; private set; }
        public Action<CancellationToken>? BeforeReady { get; set; }
        public CancellationToken SubscriptionToken { get; private set; }
        private Action<ProviderUpdate>? publish;
        public void Progress() => publish!(new(false, [new ProviderSample(Keys[0], StateQuality.Known,
            RestorableSettingInvocations.Schema.Id, 1, Text: "target") { LeaseRequestId = "owned" }]));
        public void Send(bool snapshot, bool value = false) =>
            publish!(new(snapshot, [.. Keys.Select(key => new ProviderSample(key, StateQuality.Known, "axiom.bool", 1, Boolean: value))]));
        public Task ObserveAsync(ProviderResource[] resources, Action<ProviderUpdate> send, CancellationToken token)
        {
            if (fail) throw new ArgumentException("synthetic");
            BeforeReady?.Invoke(token);
            SubscriptionToken = token;
            publish = send;
            Active++;
            for (var i = 0; i < initialBurst; i++) Send(i == 0 || width > 1, i % 2 == 1);
            return WaitAsync(token);
        }
        private async Task WaitAsync(CancellationToken token)
        {
            try { await Task.Delay(Timeout.Infinite, token); }
            finally { Active--; publish = null; }
        }
        public Task<(OutcomeStatus Status, string Reason)> InvokeAsync(TaskInvocation invocation, CancellationToken token) =>
            throw new NotSupportedException();
    }

    private static async Task ExerciseAsync(Source first, Source second, TimeSpan timeout,
        Func<Source, Source, Task, NamedPipeClientStream, CancellationTokenSource, Task> exercise,
        Action<NamedPipeClientStream>? beforeStart = null, bool correlated = false)
    {
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        var id = Guid.NewGuid().ToString("N");
        using var server = new NamedPipeServerStream(id, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        using var client = new NamedPipeClientStream(".", id, PipeDirection.InOut, PipeOptions.Asynchronous);
        await Task.WhenAll(server.WaitForConnectionAsync(stop.Token), client.ConnectAsync(stop.Token));
        beforeStart?.Invoke(client);
        var groups = new[] { first, second }.SelectMany(s => s.Keys.Select(key => (s, key)))
            .GroupBy(pair => (ISessionCapabilityProvider)pair.s, pair => pair.key).ToArray();
        var run = CapabilityProviderServer.ObserveAsync(server, correlated ? ProviderProtocol.LeaseProgressPrefix + id : id, groups, stop.Token, timeout);
        try { await exercise(first, second, run, client, stop); }
        finally { stop.Cancel(); }
        Assert.True(run.IsCompleted);
        Assert.Equal(0, first.Active);
        Assert.Equal(0, second.Active);
    }

    [Theory(Timeout = 15000)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LeaseProgressRequiresExplicitNegotiation(bool correlated)
    {
        await ExerciseAsync(new("first", 1), new("second", 1), TimeSpan.FromSeconds(5),
            async (first, second, run, client, stop) =>
            {
                await ProviderProtocol.ReadAsync(client, stop.Token);
                first.Progress();
                second.Send(true);
                foreach (var type in new[] { "update", "snapshot" })
                {
                    var message = await ProviderProtocol.ReadAsync(client, stop.Token);
                    Assert.Equal(type, message.Type);
                    Assert.Equal(correlated ? "owned" : null,
                        message.Samples!.Single(s => s.Resource == first.Keys[0]).LeaseRequestId);
                }
                client.Dispose();
                await run;
            }, correlated: correlated);
    }

    [Fact(Timeout = 15000)]
    public async Task DeadlineInterruptsSynchronousStartupAndReportsTimeout()
    {
        var first = new Source("first", 1);
        var blocked = new Source("blocked");
        var entered = false;
        blocked.BeforeReady = token =>
        {
            entered = true;
            WaitForCancellation(first, token);
        };
        await ExerciseAsync(first, blocked, TimeSpan.FromMilliseconds(500), async (_, _, run, _, _) =>
        {
            Assert.True(entered);
            Assert.Contains("超时", (await Assert.ThrowsAsync<InvalidDataException>(() => run)).Message);
        });
    }

    [Fact(Timeout = 15000)]
    public async Task DisconnectInterruptsSynchronousStartupBeforeDeadline()
    {
        var first = new Source("first", 1);
        var blocked = new Source("blocked");
        await ExerciseAsync(first, blocked, TimeSpan.FromSeconds(6), async (_, _, run, _, _) => await run,
            client => blocked.BeforeReady = token =>
            {
                client.Dispose();
                WaitForCancellation(first, token);
            });
    }

    private static void WaitForCancellation(Source earlier, CancellationToken token)
    {
        Assert.True(token.WaitHandle.WaitOne(TimeSpan.FromSeconds(3)), "Startup remained blocked.");
        Assert.True(earlier.SubscriptionToken.IsCancellationRequested);
        token.ThrowIfCancellationRequested();
    }

    [Fact(Timeout = 15000)]
    public async Task StalledBaselineAndSynchronousStartupFailureReleaseEarlierObservers()
    {
        await ExerciseAsync(new("first", 1), new("second"), TimeSpan.FromMilliseconds(50), async (_, _, run, _, _) =>
            Assert.Contains("超时", (await Assert.ThrowsAsync<InvalidDataException>(() => run)).Message));
        await ExerciseAsync(new("first", 1), new("second", fail: true), TimeSpan.FromSeconds(5), async (_, _, run, _, _) =>
            await Assert.ThrowsAsync<ArgumentException>(() => run));
    }

    [Theory(Timeout = 15000)]
    [InlineData(true)]
    [InlineData(false)]
    public async Task QueueAndPreBaselineOverflowAreExplicit(bool queue)
    {
        var capacity = CapabilityProviderServer.MaximumUpdates;
        var burst = queue ? capacity + 1 : CapabilityProviderServer.MaximumBufferedSamples / 127 + 2;
        await ExerciseAsync(new("first", burst, width: queue ? 1 : 127), new("second"), TimeSpan.FromSeconds(5),
            async (_, _, run, _, _) =>
            {
                var error = await Assert.ThrowsAsync<InvalidDataException>(() => run);
                Assert.Contains(queue ? "队列已满" : "积压过多", error.Message);
            });
    }

    [Fact(Timeout = 20000)]
    public async Task QuietSubscriptionOutlivesInitialDeadline()
    {
        await ExerciseAsync(new("first", 1), new("second", 1), TimeSpan.FromMilliseconds(500),
            async (first, _, run, client, stop) =>
            {
                Assert.Equal("snapshot", (await ProviderProtocol.ReadAsync(client, stop.Token)).Type);
                await Task.Delay(650, stop.Token);
                Assert.False(run.IsCompleted);
                first.Send(false, true);
                Assert.Equal("update", (await ProviderProtocol.ReadAsync(client, stop.Token)).Type);
                client.Dispose();
                await run;
            });
    }

    [Fact(Timeout = 20000)]
    public async Task FullResourcePlanPreservesThirtyTwoBufferedRounds()
    {
        await ExerciseAsync(new("first", 33, width: 127), new("second"), TimeSpan.FromSeconds(5),
            async (_, second, run, client, stop) =>
            {
                second.Send(true);
                for (var i = 0; i <= 32; i++)
                {
                    var message = await ProviderProtocol.ReadAsync(client, stop.Token);
                    Assert.Equal(i, message.Sequence);
                    Assert.Equal(128, message.Samples!.Length);
                    Assert.Equal(i % 2 == 1, message.Samples[0].Boolean);
                }
                client.Dispose();
                await run;
            });
    }

    [Fact(Timeout = 20000)]
    public async Task RepeatedDisconnectAndCancellationDrainSubscriptionsAndPreserveEdges()
    {
        for (var i = 0; i < 100; i++)
        {
            await ExerciseAsync(new("first", 1), new("second"), TimeSpan.FromSeconds(5),
                async (first, second, run, client, stop) =>
                {
                    first.Send(false, true);
                    first.Send(false);
                    if (i % 2 == 0)
                    {
                        second.Send(true);
                        var initial = await ProviderProtocol.ReadAsync(client, stop.Token);
                        Assert.Equal("snapshot", initial.Type);
                        Assert.Equal(2, initial.Samples!.Length);
                        for (var n = 1; n <= 2; n++)
                        {
                            var edge = await ProviderProtocol.ReadAsync(client, stop.Token);
                            Assert.Equal(n, edge.Sequence);
                            Assert.Equal(n == 1, Assert.Single(edge.Samples!).Boolean);
                        }
                    }
                    if (i % 4 < 2) client.Dispose(); else stop.Cancel();
                    try { await run; } catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
                });
        }
    }
}
