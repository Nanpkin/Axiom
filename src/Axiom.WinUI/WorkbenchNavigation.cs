namespace Axiom.WinUI;

internal enum Page { Rules, Groups, Toolbox, Usage, Activity, Settings }

internal sealed class WorkbenchNavigation
{
    private sealed record Location(Page Screen, string? Detail = null, Location? EditorOrigin = null);
    private Location current = new(Page.Rules);
    private bool leaving;

    public Page Screen => current.Screen;
    public string? Detail => current.Detail;
    public bool InEditor => current.EditorOrigin is not null;
    public bool EditingRule => InEditor && Screen == Page.Rules;
    public bool EditingGroup => InEditor && Screen == Page.Groups;
    public string ReturnLabel => current.EditorOrigin switch
    {
        { Screen: Page.Usage } => "返回使用观察",
        { Screen: Page.Toolbox } origin => "返回" + (origin.Detail ?? "工具箱"),
        { Screen: Page.Groups } => "返回程序组",
        _ => "返回任务列表"
    };

    // The detail page owns a list cursor and scroll offset to return to.
    // Reopening a hidden window must not refresh the list underneath it.
    public Task RefreshOnActivationAsync(bool hasActivitySelection, Func<Task> refresh, Func<Task> refreshDetail) =>
        Screen == Page.Activity && hasActivitySelection ? refreshDetail() : refresh();

    public void Open(Page screen) => current = new(screen);

    public void OpenDetail(string? name)
    {
        if (Screen is not (Page.Settings or Page.Toolbox)) throw new InvalidOperationException("当前页面没有工具或设置详情。");
        current = new(Screen, name);
    }

    public void BeginEditor(Page screen)
    {
        if (screen is not (Page.Rules or Page.Groups)) throw new ArgumentOutOfRangeException(nameof(screen));
        // Reloading a saved version must not replace the page to which Cancel returns.
        current = new(screen, EditorOrigin: current.EditorOrigin ?? current);
    }

    public void CompleteEditor() => Open(Screen);

    public Func<string?, bool, bool> CaptureUsageDraftOrigin(string sessionId)
    {
        var before = current;
        return (selectedId, windowVisible) => windowVisible && before.Screen == Page.Usage &&
            ReferenceEquals(before, current) && selectedId == sessionId;
    }

    // A sidebar choice has an explicit destination. Back and Cancel return to the entry point.
    public async Task<bool> TryLeaveAsync(Page? destination, bool dirty, Func<Task<bool>> confirm)
    {
        if (leaving || destination is null && !InEditor) return false;
        var before = current;
        leaving = true;
        try
        {
            if (dirty && !await confirm()) return false;
            if (!ReferenceEquals(before, current)) return false;
            current = destination is { } target ? new(target) : before.EditorOrigin!;
            return true;
        }
        finally { leaving = false; }
    }
}
