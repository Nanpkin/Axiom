using Axiom.Providers.Windows;

namespace Axiom.Engine.Tests;

// Synthetic geometry only. A shared location does not establish whether a specific
// icon is hidden, even when the taskbar is visible and the overflow flyout is open.
public sealed class TrayOverflowTests
{
    private static readonly TrayBounds Area = new(0, 0, 400, 48);
    private static readonly TrayBounds Button = new(0, 2, 40, 46);
    private static readonly TrayBounds Flyout = new(-100, -200, 140, -8);

    [Theory]
    [InlineData(1, 0, 0)]
    [InlineData(2, -2400, -1200)]
    [InlineData(3, 2400, 1800)]
    public void SharedPositionIsIndependentOfDisplayOriginAndScale(int scale, int x, int y)
    {
        TrayBounds Transform(TrayBounds b) => new(x + b.Left * scale, y + b.Top * scale,
            x + b.Right * scale, y + b.Bottom * scale);
        Assert.True(TrayOverflow.IsProxy(Transform(Button), Transform(Area), Transform(Flyout), true));
        Assert.False(TrayOverflow.IsProxy(Transform(Button), Transform(Area), Transform(Flyout), false));
    }

    [Fact]
    public void RightEdgeAndTopTaskbarCanShareTheSameLocation()
    {
        var right = new TrayBounds(360, 2, 400, 46);
        Assert.True(TrayOverflow.IsProxy(right, Area, new(260, 56, 500, 248), true));
        Assert.False(TrayOverflow.IsProxy(right, Area, Flyout, true));
    }

    [Fact]
    public void RealTrayAndExpandedOverflowItemsAreNotTheSharedButton()
    {
        // Even a centered popup is insufficient when the slot is not at the edge.
        Assert.False(TrayOverflow.IsProxy(new(40, 2, 80, 46), Area, new(-60, -200, 180, -8), true));
        Assert.False(TrayOverflow.IsProxy(new(0, -70, 40, -26), Area, Flyout, true));
        Assert.False(TrayOverflow.IsProxy(new(0, 0, 20, 18), Area, Flyout, true));
        Assert.False(TrayOverflow.IsProxy(new(0, -2, 40, 50), Area, Flyout, true));
        Assert.False(TrayOverflow.IsProxy(new(0, 13, 40, 45), Area, Flyout, true));
        Assert.False(TrayOverflow.IsProxy(new(0, 2, 100, 46), Area, new(-70, -200, 170, -8), true));
    }

    [Fact]
    public void MissingForeignOrUnrelatedFlyoutIsInsufficient()
    {
        Assert.False(TrayOverflow.IsProxy(Button, Area, Flyout, false));
        Assert.False(TrayOverflow.IsProxy(Button, Area, default, true));
        Assert.False(TrayOverflow.IsProxy(Button, default, Flyout, true));
        Assert.False(TrayOverflow.IsProxy(default, Area, Flyout, true));
        Assert.False(TrayOverflow.IsProxy(Button, Area, new(-100, -200, 140, 8), true));
        Assert.False(TrayOverflow.IsProxy(Button, Area, new(-100, -350, 140, -150), true));
        Assert.False(TrayOverflow.IsProxy(Button, Area, new(-90, -200, 150, -8), true));
        Assert.False(TrayOverflow.IsProxy(Button, Area, new(0, -200, 40, -8), true));
        Assert.False(TrayOverflow.IsProxy(Button, Area, new(-100, -48, 140, -8), true));
        Assert.False(TrayOverflow.IsProxy(Button, new(0, 0, 48, 300), Flyout, true));
    }

    [Fact]
    public void InsetChevronWithRoundedFlyoutCenterStillMatches()
    {
        // Preserve the observed proportions, translated to a synthetic origin.
        var icon = new TrayBounds(6, 8, 46, 52);
        var area = new TrayBounds(0, 0, 426, 60);
        var overflow = new TrayBounds(-44, -143, 99, -50);
        Assert.True(TrayOverflow.IsProxy(icon, area, overflow, true));
        Assert.False(TrayOverflow.IsProxy(new(46, 8, 86, 52), area, overflow, true));
    }

    [Fact]
    public void OnlyAnOrdinarySingleTargetHideCanUseTheAdditionalCheck()
    {
        Assert.True(TrayOverflow.CanCheck(false, false, false, 1, 1));
        Assert.False(TrayOverflow.CanCheck(true, false, false, 1, 1));
        Assert.False(TrayOverflow.CanCheck(false, true, false, 1, 1));
        Assert.False(TrayOverflow.CanCheck(false, false, true, 1, 1));
        Assert.False(TrayOverflow.CanCheck(false, false, false, 0, 1));
        Assert.False(TrayOverflow.CanCheck(false, false, false, 2, 1));
        Assert.False(TrayOverflow.CanCheck(false, false, false, 1, 0));
        Assert.False(TrayOverflow.CanCheck(false, false, false, 1, 2));
    }

    [Fact]
    public void AutoHideCanTranslateTheButtonWhileAnExpandedItemHasItsOwnLocation()
    {
        var before = new OverflowRead(42, 101, 102, 103);
        var after = new OverflowRead(42, 101, 102, 103);
        Assert.True(TrayOverflow.SameShell(before, after, 1));
        Assert.True(TrayOverflow.IsProxy(new(6, 66, 46, 110), new(0, 58, 426, 118), new(-44, -85, 99, 8), true));
        var area = new TrayBounds(0, 0, 426, 60);
        var open = new TrayBounds(-68, -100, 120, -4);
        Assert.True(TrayOverflow.IsProxy(new(6, 8, 46, 52), area, open, true));
        Assert.False(TrayOverflow.IsProxy(new(-49, -65, 1, -15), area, open, true));
        var failure = Assert.Throws<TrayConfirmationException>(() =>
            WindowsTrayConfirmation.RequireRemovalPermission(false, false, 1));
        Assert.Contains("仍有原图标可见", failure.Message);
    }

    [Fact]
    public void ReplacedShellLostEvidenceAndUnacceptedWritesCannotUseTheProxyException()
    {
        var original = new OverflowRead(42, 101, 102, 103);
        Assert.False(TrayOverflow.SameShell(original, original with { Pid = 44 }, 1));
        Assert.False(TrayOverflow.SameShell(original, original with { Main = 501 }, 1));
        Assert.False(TrayOverflow.SameShell(original, original with { Area = 502 }, 1));
        Assert.False(TrayOverflow.SameShell(original, original with { Popup = 503 }, 1));
        Assert.False(TrayOverflow.SameShell(original, null, 1));
        Assert.False(TrayOverflow.SameShell(null, original, 1));
        Assert.False(TrayOverflow.SameShell(null, null, 1));
        Assert.False(TrayOverflow.SameShell(original, original, 0));
        Assert.False(TrayOverflow.SameShell(original, original, 2));
    }

    [Fact]
    public async Task CancellationInsideFinalReadPreventsMismatchClassification()
    {
        using var deadline = new CancellationTokenSource();
        using var caller = new CancellationTokenSource();
        deadline.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => WindowsTrayConfirmation.WaitAsync(
            () => { caller.Cancel(); return false; }, System.Threading.Channels.Channel.CreateBounded<bool>(1).Reader,
            true, deadline, caller.Token, new ManualTimeProvider()));
    }
}
