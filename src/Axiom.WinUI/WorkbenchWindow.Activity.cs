using Axiom.Contracts;
using Axiom.Domain;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Automation;

namespace Axiom.WinUI;

public sealed partial class WorkbenchWindow
{
    private WorkbenchPresentation.ActivityGroup? selectedActivity;
    private ActivityRecord? activityDetail;
    private string? activityDetailError;
    private double activityListOffset;
    private bool activityRestoreScroll;
    private ActivityNavigation activityNavigation = new();
    private ActivityPage? activity => activityNavigation.Page;
    private string? activityError;
    private bool activityScrollToTop;
    private string? activityRuleId => activityNavigation.RuleId;
    private string? activityRuleTitle;
    private bool activityComposite;

    private void ResetActivityFilter(AutomationTask? task = null)
    {
        activityNavigation = new(task?.Id); activityRuleTitle = task?.Title;
        activityComposite = task?.DetectionExpression is not null;
        activityError = null;
        selectedActivity = null; activityDetail = null; activityRestoreScroll = false;
    }

    private async Task OpenActivityAsync(AutomationTask? task)
    {
        if (busy || closed) return;
        ResetActivityFilter(task);
        notice.IsOpen = false;
        route.Open(Page.Activity); pageScrollToTop = true;
        Render(); await RefreshAsync();
    }

    private int CalculateActivityPageSize()
    {
        var height = pageScroll.ViewportHeight;
        var width = pageScroll.ViewportWidth;
        if (!double.IsFinite(height) || height <= 0) return 4;
        // A card row contains a title, detail and metadata. Reserve the heading,
        // toolbar and date labels so a page contains only complete visible rows.
        var rowHeight = width < 600 ? 82 : 66;
        var available = Math.Max(100, height - 50 - (activityRuleId is null ? 0 : 160));
        return Math.Clamp((int)Math.Floor(available / rowHeight), 1, 64);
    }

    private void AddRuleStatus(ActivityPage page, RuleStatus status)
    {
        var body = Column(6);
        var version = status.Version is long current ? $" · 版本 {current}" : "";
        body.Children.Add(Text($"规则状态{version} · {status.ReadAtUtc.ToLocalTime():MM-dd HH:mm:ss} 读取", 13, Muted));
        body.Children.Add(Text(status.Detection + " · " + status.Execution, 15, Ink, true));
        AddResult(page.LatestAction?.Title.StartsWith("托盘核对 · ", StringComparison.Ordinal) == true
            ? "最近图标结果" : "最近动作", page.LatestAction);
        AddResult("最近释放或恢复", page.LatestRelease);
        if (activityComposite && activityRuleId is { } id && status.Version is long expected)
        {
            var inspect = Action("查看组合条件");
            inspect.Click += async (_, _) => await ShowConditionsAsync(id, expected);
            body.Children.Add(inspect);
        }
        content.Children.Add(Card(body, Surface, 16));

        void AddResult(string label, RuleActivityResult? result)
        {
            var title = result?.Title == "托盘跟随已启用" ? "已接管策略，暂无关联图标结果" : result?.Title;
            var summary = result is null ? (page.Error is null ? "暂无关联记录" : "记录不完整") :
                $"{title} · 版本 {result.Version} · {result.AtUtc.ToLocalTime():yyyy-MM-dd HH:mm:ss}";
            body.Children.Add(Text(label + " · " + summary, 13,
                result?.Level is ActivityLevel.Warning or ActivityLevel.Error ? Amber : Muted));
        }
    }

    private async Task ShowConditionsAsync(string id, long version)
    {
        if (busy || closed) return;
        SetBusy(true);
        try
        {
            var reply = await WorkbenchClient.RequestAsync(new(1, "read-rule-conditions", Guid.NewGuid().ToString("N"),
                Id: id, ExpectedVersion: version));
            if (closed || activityRuleId != id) return;
            if (reply.Type != "rule-conditions" || reply.Conditions is not { } report ||
                report.Status.Version != version || report.Rows.Length is < 1 or > TaskDetectionExpressionLimits.MaximumNodes)
            {
                ShowNotice("未取得当前版本的组合条件。请刷新规则库后重新查看，旧版后台可能不支持此功能。");
                return;
            }
            var body = Column(10);
            body.Children.Add(Text($"版本 {version} · {report.Status.ReadAtUtc.ToLocalTime():yyyy-MM-dd HH:mm:ss} 读取", 13, Muted));
            body.Children.Add(Text(report.Status.Detection + " · " + report.Status.Execution, 15, Ink, true));
            if (report.InsideWindow is bool inside)
                body.Children.Add(Text(inside ? "读取时在允许执行时段内。" : "读取时在允许执行时段外。", 13, Muted));
            if (report.Follow) body.Children.Add(Text("此动作双向联动，条件不成立也有对应目标。未知时不选择目标。", 13, Muted));
            body.Children.Add(Text("以下为当前输入，按编辑器顺序排列。时段、暂停或延迟仍会影响执行，无法据此还原历史触发原因。", 13, Muted));
            foreach (var row in report.Rows)
            {
                if (row.Depth is < 0 or >= TaskDetectionExpressionLimits.MaximumDepth) throw new InvalidDataException();
                var state = row.Value switch { TruthValue.True => "成立", TruthValue.False => "不成立", _ => "未知" };
                var item = Text($"{row.Label} · {state}" + (row.Reason is null ? "" : $"（{row.Reason}）"),
                    14, row.Value == TruthValue.Unknown ? Amber : Ink, row.Depth == 0);
                item.Margin = new Thickness(18 * row.Depth, 0, 0, 0);
                body.Children.Add(item);
            }
            await ShowDialogAsync(new ContentDialog { XamlRoot = shell.XamlRoot, Title = "组合条件", CloseButtonText = "关闭",
                Content = new ScrollViewer { MaxHeight = 420, Content = body } });
        }
        catch (Exception) { ShowNotice("组合条件读取失败，请稍后重试。"); }
        finally { SetBusy(false); }
    }

    private void BuildActivity()
    {
        if (selectedActivity is not null) { BuildActivityDetail(); return; }
        var toolbar = Column(12);
        var actions = new Grid { ColumnSpacing = 12 };
        actions.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        actions.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        actions.Children.Add(RefreshButton());
        if (activityRuleId is not null)
        {
            pageSubtitle.Text = "仅查看此规则的活动 · " + activityRuleTitle;
            var all = Action("查看全部活动");
            all.Click += async (_, _) => await OpenActivityAsync(null);
            Grid.SetColumn(all, 1); actions.Children.Add(all);
        }
        else
        {
            var clear = Action("清除 7 天前的记录");
            clear.IsEnabled = reachable && activity is not null;
            clear.Click += async (_, _) => await ClearOldActivityAsync();
            Grid.SetColumn(clear, 1); actions.Children.Add(clear);
            ToolTipService.SetToolTip(clear, "保留最近七天的记录，清理后无法撤销");
        }
        toolbar.Children.Add(actions);
        pageTools.Children.Add(toolbar);

        if (activityError is not null || activity?.Error is not null || !reachable)
            content.Children.Add(Card(Text(activityError ?? activity?.Error ?? "后台未连接，下面保留的是上次读取的记录。", 13, Amber), PaleAmber, 16));
        if (activityRuleId is not null && activity?.CurrentRule is { } status) AddRuleStatus(activity, status);
        if (activity?.Records.Length is not > 0)
        {
            var empty = Column(12);
            empty.Children.Add(new FontIcon { Glyph = "\uE81C", FontSize = 30, Foreground = Muted,
                HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 0, 0, 8) });
            empty.Children.Add(Text(activity is null ? "活动记录尚未读取" : "这里还没有活动", 22, Ink, true));
            empty.Children.Add(Text(activity is null ? "连接后台后点击刷新，即可查看已保存的记录。" :
                activityRuleId is not null && !activityNavigation.HasNewer ? "暂时没有关联到此规则的活动。较早版本未记录规则来源，可在全部活动中查看。" :
                !activityNavigation.HasNewer ? "检测、执行与配置操作发生后，会按时间显示在这里。" : "更早的记录已被清理，可返回查看较新的活动。", 14, Muted));
            content.Children.Add(Card(empty, Surface, 28));
        }
        else
        {
            if (activityNavigation.HasNewer || activity.BeforeId is not null) pageTools.Children.Add(ActivityPager());
            // Group consecutive dates so each page follows the durable event order.
            DateOnly? date = null;
            StackPanel? rows = null;
            foreach (var group in WorkbenchPresentation.GroupActivity(activity.Records))
            {
                var record = group.Latest;
                var local = group.LastAtUtc.ToLocalTime();
                var nextDate = DateOnly.FromDateTime(local.DateTime);
                if (date != nextDate)
                {
                    date = nextDate;
                    var section = Column(10);
                    section.Children.Add(Text(local.ToString("yyyy 年 M 月 d 日"), 13, Muted, true));
                    rows = Column(0); section.Children.Add(Card(rows, Surface, 0)); content.Children.Add(section);
                }
                var entry = record.Event;
                var warning = entry.Level is ActivityLevel.Warning or ActivityLevel.Error;
                var row = new Grid { ColumnSpacing = 14, Padding = new Thickness(16, 10, 16, 10) };
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(22) });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                var icon = new FontIcon { Glyph = entry.Level switch { ActivityLevel.Success => "\uE73E",
                    ActivityLevel.Warning => "\uE7BA", ActivityLevel.Error => "\uEA39", _ => "\uE946" },
                    FontSize = 16, Foreground = warning ? Amber : entry.Level == ActivityLevel.Success ? Accent : Muted,
                    VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, 3, 0, 0) };
                AutomationProperties.SetName(icon, entry.Level switch { ActivityLevel.Success => "完成", ActivityLevel.Warning => "提醒",
                    ActivityLevel.Error => "异常", _ => "活动" });
                row.Children.Add(icon);
                var body = Column(4);
                var heading = new Grid { ColumnSpacing = 8 };
                heading.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                heading.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                heading.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                heading.Children.Add(Preview(entry.Title, 14, Ink, true));
                if (group.Count > 1)
                {
                    var repeat = Badge($"连续 {group.Count} 次", true); Grid.SetColumn(repeat, 1); heading.Children.Add(repeat);
                    ToolTipService.SetToolTip(repeat, $"本页连续相同记录 · {group.FirstAtUtc.ToLocalTime():HH:mm:ss}–{local:HH:mm:ss}。原始记录仍保留。");
                }
                var time = Text($"{local:HH:mm:ss}", 11, Muted); time.VerticalAlignment = VerticalAlignment.Center;
                ToolTipService.SetToolTip(time, $"{local:yyyy-MM-dd HH:mm:ss} · {entry.Category}");
                Grid.SetColumn(time, 2); heading.Children.Add(time); body.Children.Add(heading);
                var summary = WorkbenchPresentation.ActivitySummary(entry.Detail);
                if (!string.IsNullOrWhiteSpace(entry.Subject) && entry.Subject != entry.Detail) summary = entry.Subject + " · " + summary;
                body.Children.Add(Preview(summary, 12, warning ? Amber : Muted));
                Grid.SetColumn(body, 1); row.Children.Add(body);
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(18) });
                var arrow = new FontIcon { Glyph = "\uE76C", FontSize = 12, Foreground = Muted, VerticalAlignment = VerticalAlignment.Center };
                Grid.SetColumn(arrow, 2); row.Children.Add(arrow);
                var open = new Button { Content = row, Padding = new Thickness(0), MinHeight = 56,
                    Background = Surface, BorderThickness = new Thickness(0), CornerRadius = new CornerRadius(0),
                    HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch };
                open.Resources["ButtonBackgroundPointerOver"] = Hover;
                AutomationProperties.SetName(open, "查看活动详情：" + entry.Title + $" {local:HH:mm:ss}");
                AutomationProperties.SetAutomationId(open, "Activity.Record." + record.Id);
                open.Click += async (_, _) => await OpenActivityDetailAsync(group);
                rows!.Children.Add(new Border { Child = open, BorderBrush = Line,
                    BorderThickness = new Thickness(0, rows.Children.Count == 0 ? 0 : 1, 0, 0) });
            }
        }
        if (activity is not null && (activityNavigation.HasNewer || activity.BeforeId is not null)) content.Children.Add(ActivityPager());
    }

    private async Task OpenActivityDetailAsync(WorkbenchPresentation.ActivityGroup group)
    {
        if (busy || closed) return;
        activityListOffset = pageScroll.VerticalOffset;
        selectedActivity = group; activityDetail = null; activityDetailError = null;
        pageScrollToTop = true; Render();
        await LoadActivityDetailAsync();
    }

    private async Task LoadActivityDetailAsync()
    {
        if (busy || closed || selectedActivity is not { } selection) return;
        SetBusy(true);
        try
        {
            var response = await WorkbenchClient.RequestAsync(new(1, "read-activity-detail", Guid.NewGuid().ToString("N"),
                Id: selection.Latest.Id.ToString(System.Globalization.CultureInfo.InvariantCulture)));
            if (response.Type != "activity-detail" || response.ActivityDetail is { } item && item.Id != selection.Latest.Id)
                throw new InvalidDataException();
            if (!ReferenceEquals(selectedActivity, selection) || closed) return;
            activityDetail = response.ActivityDetail;
            activityDetailError = activityDetail is null ? "这条记录已清理，或已不在当前记录库中。" : null;
        }
        catch (Exception) { activityDetailError = "详情读取未确认，请重试。"; }
        finally { SetBusy(false); Render(); }
    }

    private void BuildActivityDetail()
    {
        var group = selectedActivity!;
        var entry = activityDetail?.Event ?? group.Latest.Event;
        pageTitle.Text = "活动详情"; pageSubtitle.Text = "活动记录 / " + entry.Category;
        content.MaxWidth = 940;
        var actions = Row(8);
        var back = Action("← 返回活动记录");
        back.Click += (_, _) =>
        {
            selectedActivity = null; activityDetail = null; activityDetailError = null;
            pageScrollToTop = activityScrollToTop = false; activityRestoreScroll = true; Render();
        };
        actions.Children.Add(back);
        var retry = Action("刷新详情"); retry.Click += async (_, _) => await LoadActivityDetailAsync(); actions.Children.Add(retry);
        pageTools.Children.Add(actions);
        var heading = Column(8); heading.Children.Add(Text(entry.Title, 20, Ink, true));
        heading.Children.Add(Badge(entry.Level switch { ActivityLevel.Success => "完成", ActivityLevel.Warning => "提醒", ActivityLevel.Error => "异常", _ => "信息" },
            entry.Level is not ActivityLevel.Success));
        if (!string.IsNullOrWhiteSpace(entry.Subject)) heading.Children.Add(Text(entry.Subject, 14, Accent));
        if (activityRuleId is not null && entry.Rules?.FirstOrDefault(rule => rule.Id == activityRuleId) is { } origin)
            heading.Children.Add(Text($"当时的规则版本 · {origin.Version}", 12, Muted));
        heading.Children.Add(Text(group.Count > 1
            ? $"本页连续 {group.Count} 次 · {group.FirstAtUtc.ToLocalTime():yyyy-MM-dd HH:mm:ss} – {group.LastAtUtc.ToLocalTime():yyyy-MM-dd HH:mm:ss}"
            : $"{entry.AtUtc.ToLocalTime():yyyy-MM-dd HH:mm:ss}", 12, Muted));
        content.Children.Add(Card(heading));
        if (activityDetailError is not null) content.Children.Add(Card(Text(activityDetailError, 14, Amber), PaleAmber));
        if (activityDetail is null)
        {
            if (activityDetailError is null) content.Children.Add(Text("正在读取详情…", 14, Muted));
            return;
        }
        var detail = Text(string.IsNullOrWhiteSpace(entry.Detail) ? "此记录没有额外说明。" : entry.Detail, 14);
        detail.IsTextSelectionEnabled = true;
        AutomationProperties.SetName(detail, "活动完整详情");
        content.Children.Add(Card(detail));
    }

    private Grid ActivityPager()
    {
        var pager = new Grid { ColumnSpacing = 8 };
        pager.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        pager.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var newer = Action("← 较新记录"); newer.IsEnabled = activityNavigation.HasNewer;
        newer.Click += async (_, _) => await ChangeActivityPageAsync(older: false); pager.Children.Add(newer);
        var older = Action("更早记录 →"); older.IsEnabled = activityNavigation.HasOlder;
        older.Click += async (_, _) => await ChangeActivityPageAsync(older: true);
        Grid.SetColumn(older, 1); pager.Children.Add(older);
        return pager;
    }

    private async Task ReadActivityCoreAsync(ActivityMove move)
    {
        try
        {
            await activityNavigation.ReadAsync(move, CalculateActivityPageSize(), request => WorkbenchClient.RequestAsync(request));
            reachable = true;
            activityError = null;
            activityScrollToTop = true;
        }
        catch (Exception)
        {
            reachable = false;
            activityError = activity is null ? "活动记录读取失败，请刷新重试。" : "读取失败，仍保留上次读取的记录。可重试翻页或刷新。";
        }
        Render();
    }

    private async Task ChangeActivityPageAsync(bool older)
    {
        if (busy || closed || !(older ? activityNavigation.HasOlder : activityNavigation.HasNewer)) return;
        SetBusy(true);
        try { await ReadActivityCoreAsync(older ? ActivityMove.Older : ActivityMove.Newer); }
        finally { SetBusy(false); }
    }

    private async Task ClearOldActivityAsync()
    {
        if (busy || closed) return;
        SetBusy(true);
        try
        {
            var response = await WorkbenchClient.RequestAsync(new(1, "clear-old-activity", Guid.NewGuid().ToString("N")));
            if (response.Type != "activity-cleared" || response.ActivityCleanup is null)
                throw new InvalidDataException(response.Error ?? "清理结果未确认，请刷新核对。");
            ResetActivityFilter();
            await ReadActivityCoreAsync(ActivityMove.Refresh);
            ShowNotice(response.ActivityCleanup.DeletedCount == 0 ? "没有七天前的记录，最近七天的活动已保留。" :
                $"已清除 {response.ActivityCleanup.DeletedCount} 条七天前的记录，最近七天的活动已保留。", true);
        }
        catch (Exception error) { ShowNotice("清理结果未确认：" + error.Message); }
        finally { SetBusy(false); }
    }
}
