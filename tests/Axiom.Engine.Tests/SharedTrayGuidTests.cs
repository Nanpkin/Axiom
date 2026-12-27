using Axiom.Domain;
using Axiom.Providers.Windows;
using static Axiom.Engine.Tests.AutomationFixture;

namespace Axiom.Engine.Tests;

// Exercise arbitration and identity decisions without registering icons or accessing Explorer.
[System.Runtime.Versioning.SupportedOSPlatform("windows")]
public sealed class SharedTrayGuidTests
{
    private static readonly string Image = Path.GetFullPath(Path.Combine("sample", "Tray.exe"));
    private static readonly string Other = Path.GetFullPath(Path.Combine("previous", "Tray.exe"));
    private static readonly Guid Icon = new("09e18cdb-104b-4a38-abde-41187c461092");
    private static readonly Guid Different = new("91b91b19-c748-41b8-a2b7-b31ea2685bda");

    [Fact]
    public void TwoSameImagesUseOneUnambiguousRegistrationRegardlessOfCaseOrDuplicateHistory()
    {
        var upper = Image.ToUpperInvariant();
        Assert.True(WindowsTrayActions.TrySharedGuid([Image, upper],
            [(upper, Icon), (Image, Icon), (Other, Different)], out var identity));
        Assert.Equal(Icon, identity);
    }

    [Fact]
    public void NeverSelectAnInstanceAcrossImagesOrOutsideThePair()
    {
        foreach (string[] images in new string[][] { [], [Image], [Image, Image, Image],
            [Other, Image], [Image, Other], ["Tray.exe", "Tray.exe"] })
        {
            Assert.False(WindowsTrayActions.TrySharedGuid(images, [(images.FirstOrDefault() ?? Image, Icon)], out var rejected));
            Assert.Equal(Guid.Empty, rejected);
        }
    }

    [Fact]
    public void MissingMixedAmbiguousOrExcessiveHistoryCannotAuthorizeWrites()
    {
        void Reject(params (string, Guid)[] registrations)
        {
            Assert.False(WindowsTrayActions.TrySharedGuid([Image, Image], registrations, out var rejected));
            Assert.Equal(Guid.Empty, rejected);
        }

        Reject();
        Reject((Other, Icon));
        Reject((Image, Guid.Empty));
        Reject((Image, Icon), (Image, Guid.Empty));
        Reject((Image, Icon), (Image, Different));
        Reject((Image, Icon), (Other, Icon));
        Reject(Enumerable.Repeat((Image, Icon), 65).ToArray());
    }

    [Theory]
    [InlineData(1, 0, true)]
    [InlineData(0, 256, true)]
    [InlineData(0, 0, false)]
    [InlineData(257, 0, false)]
    [InlineData(1, 1, false)]
    [InlineData(2, 7, false)]
    public void MissingIconRebuildRequiresOneWindowOwner(int first, int second, bool expected)
    {
        Assert.Equal(expected, WindowsTrayActions.CanRebuildSharedGuid([first, second]));
        Assert.False(WindowsTrayActions.CanRebuildSharedGuid([first]));
        Assert.False(WindowsTrayActions.CanRebuildSharedGuid([first, second, 0]));
    }

    [Fact(Timeout = 10000)]
    public async Task SupersededHideIsCancelledAndCannotOverrideALaterShowOrDisconnect()
    {
        var executor = new ControlledExecutor();
        using var f = new AutomationFixture(executor);
        f.Update(true, Output);
        var follow = RuleAction.Follow(Output, StateValue.From(Schema, true), StateValue.From(Schema, false));
        f.Engine.SetRule(new("follow", 1, "owner", ResourceScope.Machine, f.Rule().Condition, follow));
        f.Engine.StartExecution();
        var hide = await executor.NextAsync().WaitAsync(TimeSpan.FromSeconds(2));
        Assert.False(hide.Desired!.Target.Boolean);
        f.Update(true);
        Assert.True(hide.Token.IsCancellationRequested);
        hide.Complete();
        await f.Engine.WaitForIdleAsync().WaitAsync(TimeSpan.FromSeconds(2));
        f.Update(false, Output);
        var show = await executor.NextAsync().WaitAsync(TimeSpan.FromSeconds(2));
        Assert.True(show.Desired!.Target.Boolean);
        Assert.True(show.Desired.Generation > hide.Desired.Generation);
        f.Engine.Update(f.Source, ++f.Sequence, new(Input, StateQuality.Unknown, null, f.Clock.UtcNow));
        Assert.True(show.Token.IsCancellationRequested);
        Assert.Null(f.Engine.GetDecision(Output).Action);
        show.Complete();
        await f.Engine.WaitForIdleAsync();
        Assert.Equal(2, executor.Count);
        f.Update(true, Output);
        f.Update(false);
        var disconnected = await executor.NextAsync().WaitAsync(TimeSpan.FromSeconds(2));
        Assert.False(disconnected.Desired!.Target.Boolean);
        Assert.True(disconnected.Desired.Generation > show.Desired.Generation);
        disconnected.Complete();
    }
}
