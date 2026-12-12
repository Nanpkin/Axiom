using Axiom.WinUI;

namespace Axiom.Engine.Tests;

public sealed class WorkbenchNavigationTests
{
    [Fact]
    public async Task ConfirmedCancelReturnsToActualToolEvenAfterReloadingEditor()
    {
        var route = new WorkbenchNavigation();
        route.Open(Page.Toolbox);
        route.OpenDetail("定时Hosts");
        route.BeginEditor(Page.Rules);
        route.BeginEditor(Page.Rules);
        Assert.True(route.EditingRule);
        Assert.Null(route.Detail);
        Assert.Equal("返回定时Hosts", route.ReturnLabel);
        Assert.False(await route.TryLeaveAsync(Page.Activity, true, () => Task.FromResult(false)));
        Assert.True(route.EditingRule);
        Assert.True(await route.TryLeaveAsync(null, true, () => Task.FromResult(true)));
        Assert.Equal(Page.Toolbox, route.Screen);
        Assert.Equal("定时Hosts", route.Detail);
        Assert.False(route.InEditor);
        Assert.True(await route.TryLeaveAsync(Page.Settings, false, () => throw new InvalidOperationException()));
        Assert.Null(route.Detail);
    }

    [Fact]
    public async Task SaveReturnsToListWhileCancelReturnsToOrigin()
    {
        var route = new WorkbenchNavigation();
        route.Open(Page.Usage);
        route.BeginEditor(Page.Rules);
        Assert.True(await route.TryLeaveAsync(null, false, () => throw new InvalidOperationException()));
        Assert.Equal(Page.Usage, route.Screen);
        route.BeginEditor(Page.Rules);
        route.CompleteEditor();
        Assert.Equal(Page.Rules, route.Screen);
        Assert.False(route.InEditor);
        route.Open(Page.Groups);
        route.BeginEditor(Page.Groups);
        Assert.True(route.EditingGroup);
        Assert.True(await route.TryLeaveAsync(null, false, () => throw new InvalidOperationException()));
        Assert.Equal(Page.Groups, route.Screen);
        Assert.False(route.InEditor);
        Assert.Throws<InvalidOperationException>(() => route.OpenDetail("设置"));
        Assert.Throws<ArgumentOutOfRangeException>(() => route.BeginEditor(Page.Activity));
    }

    [Fact]
    public void LateUsageDraftCannotOverwriteEditorOrAnotherSession()
    {
        var route = new WorkbenchNavigation();
        route.Open(Page.Usage);
        var current = route.CaptureUsageDraftOrigin("session");
        Assert.True(current("session", true));
        Assert.False(current("other", true));
        Assert.False(current("session", false));
        route.BeginEditor(Page.Rules);
        Assert.False(current("session", true));
        route.Open(Page.Usage);
        Assert.False(current("session", true));
    }

    [Fact]
    public async Task StaleConfirmationDoesNotDiscardANewerEditor()
    {
        var route = new WorkbenchNavigation();
        route.BeginEditor(Page.Rules);
        var dialog = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var pending = route.TryLeaveAsync(Page.Activity, true, () => dialog.Task);
        Assert.False(await route.TryLeaveAsync(null, true, () => throw new InvalidOperationException()));
        route.BeginEditor(Page.Rules);
        dialog.SetResult(true);
        Assert.False(await pending);
        Assert.True(route.EditingRule);
        Assert.True(await route.TryLeaveAsync(Page.Settings, true, () => Task.FromResult(true)));
        Assert.Equal(Page.Settings, route.Screen);
    }
}
