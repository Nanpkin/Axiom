using Axiom.Contracts;
using Axiom.ServiceHost;
using System.Security.Principal;
using System.Runtime.Versioning;

namespace Axiom.Engine.Tests;

[SupportedOSPlatform("windows")]
public sealed class LocalUserPipeTests
{
    [Fact(Timeout = 5000)]
    public async Task ReadClientSidRequiresAConnectedCallerAndReleasesEachImpersonation()
    {
        var name = "axiom-client-sid-test-" + Guid.NewGuid().ToString("N");
        using var identity = WindowsIdentity.GetCurrent();
        var expected = identity.User!.Value;
        Assert.Equal(expected, LocalUserPipe.ReadCurrentSid());
        using var server = LocalPipeFactory.Create(name, expected);
        Assert.Throws<InvalidOperationException>(() => server.ReadClientSid());
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        var accepting = server.WaitForConnectionAsync(deadline.Token);
        using var client = LocalUserPipe.Create(name);
        await client.ConnectForUserAsync(2000, deadline.Token);
        await accepting;
        await client.WriteAsync(new byte[] { 1 }, deadline.Token);
        await server.ReadExactlyAsync(new byte[1], deadline.Token);
        for (var i = 0; i < 128; i++)
        {
            Assert.Equal(expected, server.ReadClientSid());
            using var impersonated = WindowsIdentity.GetCurrent(ifImpersonating: true);
            Assert.Null(impersonated);
        }
    }

    [Fact(Timeout = 5000)]
    public async Task ExplicitUserOwnershipWorksForElevatedAndNormalClients()
    {
        var name = "axiom-user-owner-test-" + Guid.NewGuid().ToString("N");
        using var identity = WindowsIdentity.GetCurrent();
        using var server = LocalPipeFactory.Create(name, identity.User!.Value);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        var accepting = server.WaitForConnectionAsync(deadline.Token);
        using var client = LocalUserPipe.Create(name);
        await client.ConnectForUserAsync(2000, deadline.Token);
        await accepting;
        server.WriteByte(17);
        Assert.Equal(17, client.ReadByte());
    }
    private static readonly Func<string, int?, string>[] SessionEndpoints =
    [
        AutomationProtocol.PipeName, ProviderProtocol.PipeName,
        GameHdrProtocol.HostPipe, GameHdrProtocol.AgentPipe,
        KeyboardShortcuts.AgentPipe, ServiceStatusProtocol.PipeName, RuleDraftProtocol.PipeName
    ];

    [Fact]
    public void EveryEndpointSeparatesUsersSessionsAndChannelsAndDefaultsToOsSession()
    {
        using var process = System.Diagnostics.Process.GetCurrentProcess();
        const string user = "S-1-5-21-1001";
        var first = SessionEndpoints.Select(name => name(user, 1)).ToArray();
        var second = SessionEndpoints.Select(name => name(user, 2)).ToArray();
        var otherUser = SessionEndpoints.Select(name => name("S-1-5-21-1002", 1)).ToArray();
        Assert.Equal(21, first.Concat(second).Concat(otherUser).Distinct(StringComparer.Ordinal).Count());
        foreach (var name in SessionEndpoints)
        {
            Assert.Equal(name(user, process.SessionId), name(user, null));
            Assert.EndsWith("-s1", name(user, 1));
            Assert.Throws<ArgumentOutOfRangeException>(() => name(user, -1));
        }
    }

    [Fact(Timeout = 15000)]
    public async Task ConcurrentSessionEndpointsRouteOnlyToTheirOwnListenerWithoutLegacyFallback()
    {
        using var identity = WindowsIdentity.GetCurrent();
        var owner = identity.User!.Value;
        var user = "routing-test-" + Guid.NewGuid().ToString("N");
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        foreach (var name in SessionEndpoints)
        {
            using var first = LocalPipeFactory.Create(name(user, 1), owner);
            using var second = LocalPipeFactory.Create(name(user, 2), owner);
            // An old unsuffixed listener must not receive either connection.
            using var legacy = LocalPipeFactory.Create(name(user, 1)[..^3], owner);
            var firstAccepted = first.WaitForConnectionAsync(deadline.Token);
            var secondAccepted = second.WaitForConnectionAsync(deadline.Token);
            using var firstClient = LocalUserPipe.Create(name(user, 1));
            using var secondClient = LocalUserPipe.Create(name(user, 2));
            await firstClient.ConnectForUserAsync(2000, deadline.Token);
            await secondClient.ConnectForUserAsync(2000, deadline.Token);
            await Task.WhenAll(firstAccepted, secondAccepted);
            await first.WriteAsync(new byte[] { 17 }, deadline.Token);
            await second.WriteAsync(new byte[] { 29 }, deadline.Token);
            var marker = new byte[1];
            await firstClient.ReadExactlyAsync(marker, deadline.Token);
            Assert.Equal(17, marker[0]);
            await secondClient.ReadExactlyAsync(marker, deadline.Token);
            Assert.Equal(29, marker[0]);
            Assert.False(legacy.IsConnected);
        }
    }
    [Theory(Timeout = 15000)]
    [InlineData("status")]
    [InlineData("drafts")]
    [InlineData("hdr")]
    [InlineData("automation")]
    public async Task FullHostCapacityKeepsAListenerAndAcceptsAgainAfterAClientCloses(string endpoint)
    {
        using var identity = WindowsIdentity.GetCurrent();
        var owner = identity.User!.Value;
        var testUser = "capacity-test-" + Guid.NewGuid().ToString("N");
        var name = endpoint switch
        {
            "status" => ServiceStatusProtocol.PipeName(testUser),
            "drafts" => RuleDraftProtocol.PipeName(testUser),
            "hdr" => GameHdrProtocol.HostPipe(testUser),
            _ => AutomationProtocol.PipeName(testUser)
        };
        var clients = new List<System.IO.Pipes.NamedPipeClientStream>();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
        var first = new TaskCompletionSource<Task>(TaskCreationOptions.RunContinuationsAsynchronously);
        int count = 0;
        var listening = LocalPipeFactory.ListenAsync(name, owner, stop.Token, pipe =>
        {
            var client = HandleAsync(pipe);
            first.TrySetResult(client);
            return client;
        });
        async Task HandleAsync(System.IO.Pipes.NamedPipeServerStream pipe)
        {
            using (pipe)
            {
                Interlocked.Increment(ref count);
                try
                {
                    await pipe.WriteAsync(new byte[] { 37 }, stop.Token);
                    Assert.Equal(0, await pipe.ReadAsync(new byte[1], stop.Token));
                }
                catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
                finally { Interlocked.Decrement(ref count); }
            }
        }
        async Task ConnectAsync()
        {
            var client = LocalUserPipe.Create(name); clients.Add(client);
            await client.ConnectForUserAsync(2000, deadline.Token);
            var marker = new byte[1];
            await client.ReadExactlyAsync(marker, deadline.Token);
            Assert.Equal(37, marker[0]);
        }
        try
        {
            for (var i = 0; i < 8; i++) await ConnectAsync();
            using (var extra = LocalUserPipe.Create(name))
            {
                await extra.ConnectForUserAsync(2000, deadline.Token);
                Assert.Equal(0, await extra.ReadAsync(new byte[1], deadline.Token));
            }
            Assert.Equal(8, Volatile.Read(ref count));
            clients[0].Dispose();
            await first.Task.Unwrap().WaitAsync(deadline.Token);
            await ConnectAsync();
            Assert.Equal(8, Volatile.Read(ref count));
            stop.Cancel();
            await listening.WaitAsync(deadline.Token);
            Assert.Equal(0, Volatile.Read(ref count));
        }
        finally
        {
            stop.Cancel();
            foreach (var client in clients) client.Dispose();
            await listening.WaitAsync(deadline.Token);
        }
    }
}
