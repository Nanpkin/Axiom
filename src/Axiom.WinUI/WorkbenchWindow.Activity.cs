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
    private ActivityPage? activity;
    private string? activityError;
    private long? activityBeforeId;
    private readonly Stack<long?> activityPositions = [];
    private bool activityScrollToTop;
    private string? activityRuleId, activityRuleTitle;

    private void ResetActivityFilter()
    {
        activityRuleId = activityRuleTitle = null;
        activity = null; activityBeforeId = null; activityError = null; activityPositions.Clear();
        selectedActivity = null; activityDetail = null; activityRestoreScroll = false;
    }

    private async Task OpenActivityAsync(AutomationTask? task)
    {
        if (busy || closed) return;
        ResetActivityFilter();
        notice.IsOpen = false;
        activityRuleId = task?.Id; activityRuleTitle = task?.Title;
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
        AddResult("最近动作", page.LatestAction);
        AddResult("最近释放或恢复", page.LatestRelease);
        content.Children.Add(Card(body, Surface, 16));

        void AddResult(string label, RuleActivityResult? result)
        {
            var summary = result is null ? (page.Error is null ? "暂无关联记录" : "记录不完整") :
                $"{result.Title} · 版本 {result.Version} · {result.AtUtc.ToLocalTime():yyyy-MM-dd HH:mm:ss}";
            body.Children.Add(Text(label + " · " + summary, 13,
                result?.Level is ActivityLevel.Warning or ActivityLevel.Error ? Amber : Muted));
        }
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
                activityRuleId is not null && activityBeforeId is null ? "暂时没有关联到此规则的活动。较早版本未记录规则来源，可在全部活动中查看。" :
                activityBeforeId is null ? "检测、执行与配置操作发生后，会按时间显示在这里。" : "更早的记录已被清理，可返回查看较新的活动。", 14, Muted));
            content.Children.Add(Card(empty, Surface, 28));
        }
        else
        {
            if (activityPositions.Count > 0 || activity.BeforeId is not null) pageTools.Children.Add(ActivityPager());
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
        if (activity is not null && (activityPositions.Count > 0 || activity.BeforeId is not null)) content.Children.Add(ActivityPager());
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
        var newer = Action("← 较新记录"); newer.IsEnabled = reachable && activityPositions.Count > 0;
        newer.Click += async (_, _) => await ChangeActivityPageAsync(older: false); pager.Children.Add(newer);
        var older = Action("更早记录 →"); older.IsEnabled = reachable && activity?.BeforeId is not null;
        older.Click += async (_, _) => await ChangeActivityPageAsync(older: true);
        Grid.SetColumn(older, 1); pager.Children.Add(older);
        return pager;
    }

    private async Task<bool> ReadActivityCoreAsync(long? beforeId, bool reset)
    {
        try
        {
            var pageSize = CalculateActivityPageSize();
            var request = new AutomationMessage(1, activityRuleId is null ? "read-activity" : "read-rule-diagnostics",
                Guid.NewGuid().ToString("N"), Id: activityRuleId, ActivityBeforeId: beforeId, ActivityPageSize: pageSize);
            var response = await WorkbenchClient.RequestAsync(request);
            if (request.Id is not null && response is { Type: "error", Error: "请求字段无效。" or "请求操作或字段无效。" })
                response = await WorkbenchClient.RequestAsync(request with { Type = "read-rule-activity", RequestId = Guid.NewGuid().ToString("N") });
            if (response.Type != "activity" || response.Activity is null) throw new InvalidDataException(response.Error ?? "活动记录回复未确认。");
            activity = response.Activity; activityBeforeId = beforeId; activityError = null;
            activityScrollToTop = true;
            if (reset) activityPositions.Clear();
            Render(); return true;
        }
        catch (Exception) { activityError = "活动记录读取失败，请刷新重试。上次读取的记录仍保留。"; Render(); return false; }
    }

    private async Task ChangeActivityPageAsync(bool older)
    {
        if (busy || closed) return;
        var target = older ? activity?.BeforeId : activityPositions.Count > 0 ? activityPositions.Peek() : null;
        if (older && target is null || !older && activityPositions.Count == 0) return;
        var previous = activityBeforeId;
        SetBusy(true);
        try
        {
            if (await ReadActivityCoreAsync(target, reset: false))
            {
                if (older) activityPositions.Push(previous); else activityPositions.Pop();
                Render();
            }
        }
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
            await ReadActivityCoreAsync(null, reset: true);
            ShowNotice(response.ActivityCleanup.DeletedCount == 0 ? "没有七天前的记录，最近七天的活动已保留。" :
                $"已清除 {response.ActivityCleanup.DeletedCount} 条七天前的记录，最近七天的活动已保留。", true);
        }
        catch (Exception error) { ShowNotice("清理结果未确认：" + error.Message); }
        finally { SetBusy(false); }
    }
}
