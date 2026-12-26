using Axiom.Contracts;
using Axiom.Domain;
using Axiom.SessionAgent;

namespace Axiom.Providers.Windows.Tests;

public sealed class ExternalDisplayProviderTests
{
    private static readonly ProviderResource Key = new(ExternalDisplayCapabilities.Active, ExternalDisplayCapabilities.Resource);

    [Fact]
    public async Task InvalidResourcesAreRejectedBeforeSubscribing()
    {
        var provider = new ExternalDisplayCapabilityProvider((_, _) => throw new InvalidOperationException());
        foreach (var selection in new ProviderResource[][] { [], [Key, Key], [new(Key.CapabilityId, "device-id")], [new("invalid", Key.ResourceId)] })
            await Assert.ThrowsAsync<ArgumentException>(() => provider.ObserveAsync(selection, _ => Assert.Fail(), default));
    }

    [Theory(Timeout = 10000)]
    [InlineData(true)]
    [InlineData(false)]
    public async Task FailureReplacesStateWithUnknownUntilCancelledWithoutRetryOrDeviceDetails(bool failsAtStartup)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var updates = new List<ProviderUpdate>();
        var leases = 0;
        var provider = new ExternalDisplayCapabilityProvider((report, _) =>
        {
            leases++;
            if (!failsAtStartup)
            {
                report(false, true);
                report(null, false);
                report(true, true);
            }
            throw new IOException("synthetic-private");
        });
        var run = provider.ObserveAsync([Key], updates.Add, timeout.Token);
        Assert.False(run.IsCompleted);
        Assert.Equal(failsAtStartup ? 1 : 4, updates.Count);
        Assert.True(updates[0].Snapshot);
        if (!failsAtStartup)
        {
            Assert.False(Assert.Single(updates[0].Samples).Boolean);
            Assert.Equal(StateQuality.Unknown, Assert.Single(updates[1].Samples).Quality);
            Assert.True(updates[2].Snapshot);
            Assert.True(Assert.Single(updates[2].Samples).Boolean);
        }
        var failed = Assert.Single(updates[^1].Samples);
        Assert.Equal(Key, failed.Resource);
        Assert.Equal(StateQuality.Unknown, failed.Quality);
        Assert.Null(failed.Boolean);
        Assert.DoesNotContain("synthetic-private", failed.Reason);
        timeout.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);
        Assert.Equal(1, leases);
    }
}
