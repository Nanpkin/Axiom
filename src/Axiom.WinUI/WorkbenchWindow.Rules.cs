using Axiom.Contracts;
using Axiom.Domain;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Axiom.WinUI;

public sealed partial class WorkbenchWindow
{
    private RuleListState ruleList = new();
    private Action? updateRuleRows;
    private bool CurrentRule(AutomationTask task) => !busy && !closed && !hidden && !editing && page == Page.Rules &&
        status?.Tasks.Any(t => ReferenceEquals(t, task)) == true;

    private IEnumerable<string?> RuleNames(AutomationTask task) =>
        status is null ? [] : RuleListState.Names(task, ruleCollections, status);

    private Button BuildTypeFilters(out string applied)
    {
        var button = Action("类型筛选");
        var menu = new MenuFlyout();
        button.Flyout = menu;
        var labels = new List<string>();
        var tasks = status?.Tasks ?? [];
        Add("条件", TaskCapabilityKind.Detection, ruleList.DetectionId,
            tasks.SelectMany(RuleListState.Detections).Select(d => d.CapabilityId));
        Add("动作", TaskCapabilityKind.Action, ruleList.ActionId, tasks.Select(t => t.Action.CapabilityId));
        void Add(string name, TaskCapabilityKind kind, string? selected, IEnumerable<string> ids)
        {
            var used = ids.ToHashSet(StringComparer.Ordinal);
            var choices = (status?.Capabilities ?? []).Where(c => c.Kind == kind && used.Contains(c.Id))
                .OrderBy(c => c.Name, StringComparer.CurrentCulture).ToArray();
            if (selected is not null)
                labels.Add(name + "：" + (choices.FirstOrDefault(c => c.Id == selected)?.Name ?? "类型不可用"));
            var group = new MenuFlyoutSubItem { Text = "按" + name + "筛选" };
            Option(null, "全部" + name);
            foreach (var choice in choices) Option(choice.Id, choice.Name);
            menu.Items.Add(group);
            void Option(string? id, string text)
            {
                var item = new ToggleMenuFlyoutItem { Text = text, IsChecked = selected == id };
                item.Click += (_, _) =>
                {
                    ruleList = kind == TaskCapabilityKind.Detection
                        ? ruleList with { DetectionId = id, Highlight = null }
                        : ruleList with { ActionId = id, Highlight = null };
                    Render();
                };
                group.Items.Add(item);
            }
        }
        menu.Items.Add(new MenuFlyoutSeparator());
        var clear = new MenuFlyoutItem { Text = "清除关键词、状态和类型筛选" };
        clear.Click += (_, _) => { ruleList = new(); Render(); };
        menu.Items.Add(clear);
        if (labels.Count > 0) button.Content = $"类型筛选 ({labels.Count})";
        applied = string.Concat(labels.Select(label => " · " + label));
        return button;
    }

    private void BuildRules()
    {
        LoadRuleCollections();
        var toolbar = new Grid { ColumnSpacing = 8, RowSpacing = 8 };
        toolbar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        toolbar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        toolbar.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        toolbar.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        var search = new TextBox { PlaceholderText = "搜索规则、程序、分类、条件或动作", Text = ruleList.Search, MaxLength = 200, MinWidth = 120 };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(search, "查找规则");
        ToolTipService.SetToolTip(search, "按规则名称、程序文件名、分类、条件或动作名称查找，不搜索目录或启动参数。");
        toolbar.Children.Add(search);
        var actions = Row(6);
        var state = new ComboBox { ItemsSource = RuleListState.States, SelectedIndex = ruleList.Filter, MinWidth = 112 };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(state, "规则状态筛选"); actions.Children.Add(state);
        actions.Children.Add(BuildTypeFilters(out var applied));
        var add = Action("＋ 新建", true); add.MinHeight = 34; add.Padding = new Thickness(12, 5, 12, 5); add.IsEnabled = status is not null;
        add.Click += (_, _) => SelectRule(null); actions.Children.Add(add);
        var more = RuleIconButton("\uE712", "规则库选项"); var menu = new MenuFlyout(); more.Flyout = menu;
        var template = new MenuFlyoutItem { Text = "从常用场景创建", IsEnabled = reachable && status is not null };
        template.Click += async (_, _) => await ChooseTaskTemplateAsync(); menu.Items.Add(template);
        var refresh = new MenuFlyoutItem { Text = "刷新", Icon = new SymbolIcon(Symbol.Refresh) };
        refresh.Click += async (_, _) => await RefreshAsync(); menu.Items.Add(refresh);
        var activity = new MenuFlyoutItem { Text = "查看活动记录" };
        activity.Click += async (_, _) => await OpenActivityAsync(null); menu.Items.Add(activity);
        actions.Children.Add(more); Grid.SetColumn(actions, 1); toolbar.Children.Add(actions);
        toolbar.SizeChanged += (_, _) =>
        {
            var narrow = toolbar.ActualWidth < 600;
            Grid.SetColumnSpan(search, narrow ? 2 : 1);
            Grid.SetRow(actions, narrow ? 1 : 0); Grid.SetColumn(actions, narrow ? 0 : 1);
            Grid.SetColumnSpan(actions, narrow ? 2 : 1);
        };
        pageTools.Children.Add(BuildCollectionStrip()); pageTools.Children.Add(toolbar);
        if (collectionsError is not null) content.Children.Add(Text(collectionsError, 12, Amber));
        var connectionWarning = Text(reachable ? "正在重新连接检测，恢复后会自动更新。" : "后台状态未确认，显示上次读取的内容。", 13, Amber);
        content.Children.Add(connectionWarning);
        var cards = Column(0); content.Children.Add(Card(cards, Surface, 0));
        var rows = new RuleRows<RuleRow>(status, ruleCollections, CreateRuleRow,
            (row, info) => row.Update(info), row => cards.Children.Remove(row.Container));
        Border? emptyCard = null;
        var emptyFiltered = false;
        Action update = ShowRules;
        updateRuleRows = update;
        search.TextChanged += (_, _) =>
        {
            if (!ReferenceEquals(updateRuleRows, update) || ruleList.Search == search.Text) return;
            ruleList = ruleList with { Search = search.Text, Highlight = null };
            ShowRules();
        };
        state.SelectionChanged += (_, _) =>
        {
            if (!ReferenceEquals(updateRuleRows, update) || state.SelectedIndex < 0 || ruleList.Filter == state.SelectedIndex) return;
            ruleList = ruleList with { Filter = state.SelectedIndex, Highlight = null };
            ShowRules();
        };
        ShowRules();
        void ShowRules()
        {
            var filtered = ruleList.Filtered;
            connectionWarning.Visibility = !reachable || status?.DetectionAvailable != true ? Visibility.Visible : Visibility.Collapsed;
            var visible = rows.Refresh(ruleList, runStatesFailed ? [] : status?.RunStates ?? []);
            var collectionName = ruleCollections.Selected.Length == 0 ? "全部规则" : ruleCollections.Selected == RuleCollections.Unfiled ? "未分类" :
                ruleCollections.Collections.FirstOrDefault(x => x.Id == ruleCollections.Selected)?.Name ?? "全部规则";
            pageSubtitle.Text = $"{collectionName} · {visible.Length} 条规则{applied}";
            if (emptyCard is not null)
            {
                if (visible.Length == 0 && emptyFiltered == filtered) return;
                cards.Children.Remove(emptyCard);
                emptyCard = null;
            }
            if (visible.Length == 0)
            {
                var empty = Column(8);
                empty.Children.Add(Text(filtered ? "没有匹配的规则" : status?.Tasks.Length is > 0 ? "这里还没有规则" : "让日常自动一点", 20, Ink, true));
                empty.Children.Add(Text(filtered ? "请调整关键词或筛选条件。清除筛选会保留当前分类。" :
                    ruleCollections.Selected.Length > 0 ? "在这里新建规则，或从“全部”中将已有规则移到这个分类。" : "新建一条规则，或从常用场景开始。", 13, Muted));
                if (filtered)
                {
                    var reset = Action("清除筛选");
                    reset.Click += (_, _) => { ruleList = new(); Render(); };
                    empty.Children.Add(reset);
                }
                else if (reachable && status is not null)
                {
                    var start = Action("从常用场景创建");
                    start.Click += async (_, _) => await ChooseTaskTemplateAsync();
                    empty.Children.Add(start);
                }
                emptyFiltered = filtered;
                emptyCard = new Border { Padding = new Thickness(24), Child = empty };
                cards.Children.Add(emptyCard);
            }
            for (var index = 0; index < visible.Length; index++)
            {
                var item = visible[index].Container;
                var line = index == 0 ? 0 : 1;
                if (item.BorderThickness.Top != line) item.BorderThickness = new Thickness(0, line, 0, 0);
                if (index < cards.Children.Count && ReferenceEquals(cards.Children[index], item)) continue;
                if (item.Parent is not null) cards.Children.Remove(item);
                cards.Children.Insert(index, item);
            }
        }
    }

    private sealed record RuleRow(Border Container, TextBlock Label, TextBlock Hint)
    {
        public void Update(RuleRowStatus state)
        {
            Label.Text = state.Label;
            Label.Foreground = state.Label switch { "手动暂停" => Muted, "已启用" => Accent, _ => Amber };
            Hint.Text = state.Hint ?? "";
            Hint.Visibility = state.Hint is null ? Visibility.Collapsed : Visibility.Visible;
        }
    }

    private RuleRow CreateRuleRow(AutomationTask task, bool highlighted)
    {
        var row = new Grid { ColumnSpacing = 10, Padding = new Thickness(14, 9, 10, 9), MinHeight = 64 };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(32) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.Children.Add(CategoryTile(FindCapability(task.Action, TaskCapabilityKind.Action)?.Category, 32));
        var body = Column(3);
        body.Children.Add(Preview(task.Title, 14, Ink, true));
        var detection = task.DetectionExpression is null ? FindCapability(task.Detection, TaskCapabilityKind.Detection)?.Name ?? "检测暂不可用" : DetectionSummary(task);
        var action = FindCapability(task.Action, TaskCapabilityKind.Action)?.Name ?? "动作暂不可用";
        body.Children.Add(Preview(detection + "  →  " + action, 12, Muted));
        var hint = Text("", 12, Amber);
        body.Children.Add(hint);
        var edit = new Button { Content = body, HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch, Padding = new Thickness(0), BorderThickness = new Thickness(0),
            Background = new Microsoft.UI.Xaml.Media.SolidColorBrush(Microsoft.UI.Colors.Transparent) };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(edit, "编辑 " + task.Title);
        edit.Click += (_, _) => { if (CurrentRule(task)) SelectRule(task); }; Grid.SetColumn(edit, 1); row.Children.Add(edit);
        var controls = Row(6); controls.VerticalAlignment = VerticalAlignment.Center;
        var label = Text("", 12, Muted);
        label.VerticalAlignment = VerticalAlignment.Center; controls.Children.Add(label);
        var toggle = highlighted ? Action(task.Paused ? "启用" : "暂停") :
            RuleIconButton(task.Paused ? "\uE768" : "\uE769", (task.Paused ? "启用 " : "暂停 ") + task.Title);
        if (highlighted) Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(toggle, (task.Paused ? "启用 " : "暂停 ") + task.Title);
        toggle.IsEnabled = reachable; toggle.Click += async (_, _) => { if (CurrentRule(task)) await ToggleRuleAsync(task); }; controls.Children.Add(toggle);
        controls.Children.Add(BuildRuleMenu(task)); Grid.SetColumn(controls, 2); row.Children.Add(controls);
        var item = new Border { Child = row, Background = highlighted ? Soft : Surface, BorderBrush = Line };
        item.PointerEntered += (_, _) => item.Background = Hover; item.PointerExited += (_, _) => item.Background = highlighted ? Soft : Surface;
        return new(item, label, hint);
    }

    private async Task SaveAsync()
    {
        if (busy || closed) return;
        if (editor.UnconfirmedSave is not null) { await CheckSaveAsync(); return; }
        if (string.IsNullOrWhiteSpace(editor.Title) || !EditorCanSave)
        { ShowNotice("请填写名称，并补齐有效检测条件和兼容动作。"); return; }
        var saved = status?.Tasks.FirstOrDefault(x => x.Id == editor.Id);
        if (editor.RequiresCopy)
        {
            if (!await ConfirmAsync("另存为暂停任务？", "将新建一条暂停的任务，原任务和启用状态保持不变。", "另存为暂停任务")) return;
        }
        else if (WorkbenchPresentation.ConfirmHdrEdit(saved) &&
            !await ConfirmAsync("保存对 HDR 任务的修改？", ActionWarning(saved!.Action), "保存修改")) return;
        AutomationTask submission;
        try
        {
            if (editor.RequiresCopy) { submission = editor.PreparePausedCopy(); Render(); }
            else submission = editor.Build();
        }
        catch (ArgumentException error) { ShowNotice(error.Message); return; }
        await MutateAsync(new(1, "save", Guid.NewGuid().ToString("N"), Task: submission), "saved", "任务已保存。", true);
    }

    private void RevealSavedRule(AutomationTask saved, bool created, bool keepDraft = false)
    {
        LoadRuleCollections();
        var next = created && !HostsEditor ? ruleCollections.FileNew(saved.Id, editor.CopyCollectionId) : ruleCollections;
        var failed = next != ruleCollections && !SaveRuleCollections(next);
        // A failed local preference write must never be mistaken for a failed Host save.
        if (!ruleCollections.Includes(saved.Id)) ruleCollections = ruleCollections with { Selected = "" };
        var previous = ruleList;
        var state = TaskStateLabel(saved);
        ruleList = ruleList.Reveal(saved, state, RuleNames);
        if (!keepDraft) route.CompleteEditor();
        pageScrollToTop = !keepDraft;
        var message = $"已保存“{saved.Title}” · {state}。";
        if (failed) message += "分类未保存，可在全部规则中找到此任务。";
        if (previous with { Highlight = saved.Id } != ruleList) message += "已清除隐藏此任务的筛选。";
        if (keepDraft) message += "之后的修改仍在编辑器中，尚未保存。";
        Render();
        ShowNotice(message, !failed && state != "状态未确认" && !keepDraft);
    }

    private async Task CheckSaveAsync()
    {
        var submitted = editor.UnconfirmedSave!;
        var session = editor.Session;
        SetBusy(true);
        try
        {
            var reply = await WorkbenchClient.RequestAsync(new(1, "read", Guid.NewGuid().ToString("N")));
            if (closed || !editing || session != editor.Session) return;
            if (reply.Type != "snapshot" || reply.Snapshot is null) throw new InvalidDataException();
            status = reply.Snapshot; reachable = true; readAt = DateTimeOffset.Now; runStatesFailed = false;
            var stored = status.Tasks.FirstOrDefault(x => x.Id == submitted.Id);
            switch (editor.CheckSave(stored))
            {
                case SaveCheck.Confirmed:
                    RevealSavedRule(stored!, submitted.Version == 0, editor.Dirty);
                    break;
                case SaveCheck.NotFound:
                    ShowNotice("尚未查到本次修改。输入已保留，可使用同一任务重新保存。");
                    break;
                case SaveCheck.Conflict:
                    if (stored is not null && await ConfirmAsync("后台已有不同的版本",
                        $"后台任务“{stored.Title}”与本次提交不一致。载入将放弃当前输入，取消则保留输入。", "载入后台版本"))
                        SelectRule(stored);
                    else ShowNotice("保存结果未确认。后台版本与本次提交不一致，输入已保留。");
                    break;
            }
        }
        catch (Exception)
        {
            if (closed || !editing || session != editor.Session) return;
            reachable = false;
            ShowNotice("暂时无法核对结果，输入已保留。连接恢复后请再次核对。");
        }
        finally
        {
            if (!closed && editing && session == editor.Session) Render();
            SetBusy(false);
        }
    }
    private async Task ToggleRuleAsync(AutomationTask rule)
    {
        if (busy || closed) return;
        if (rule.Paused && rule.Action.CapabilityId == OutputVolumeCapabilities.Set)
        {
            try { OutputVolumeCapabilities.Validate(rule.Action); }
            catch (ArgumentException error) { ShowNotice(error.Message); return; }
        }
        var warning = ActionWarning(rule.Action);
        if (!rule.Paused && !string.IsNullOrWhiteSpace(warning) &&
            !await ConfirmAsync("暂停这个任务？", warning, "暂停")) return;
        await MutateAsync(new(1, "save", Guid.NewGuid().ToString("N"), Task: rule with { Paused = !rule.Paused }), "saved", rule.Paused ? "已启用，等待检测条件。" : "已暂停。设置已保留。", false);
    }
    private async Task DeleteAsync()
    {
        if (busy || closed || editor.Version == 0) return;
        var saved = status?.Tasks.FirstOrDefault(x => x.Id == editor.Id);
        if (!await ConfirmAsync("删除这个任务？", "删除后停止检测。" + (saved is { Paused: false } ? ActionWarning(saved.Action) : ""), "删除")) return;
        await MutateAsync(new(1, "delete", Guid.NewGuid().ToString("N"), Id: editor.Id, ExpectedVersion: editor.Version), "deleted", "任务已删除。", true);
    }
    private async Task MutateAsync(AutomationMessage request, string expected, string message, bool leaveEditor)
    {
        var session = editor.Session;
        bool Stale() => closed || leaveEditor && (!editing || session != editor.Session);
        SetBusy(true);
        try
        {
            var response = await WorkbenchClient.RequestAsync(request);
            if (Stale()) return;
            if (response.Type == "error")
            { ShowNotice(WorkbenchPresentation.SaveError(response.Error)); return; }
            if (response.Type != expected || response.Snapshot is null) throw new InvalidDataException();
            StopRunStatesWatch();
            status = response.Snapshot; reachable = true; readAt = DateTimeOffset.Now; runStatesFailed = false;
            if (leaveEditor && request.Task is { } sent)
            {
                var saved = status.Tasks.FirstOrDefault(x => x.Id == sent.Id) ?? throw new InvalidDataException();
                var keepDraft = editor.AcceptReceipt(sent, response.Task, saved);
                RevealSavedRule(saved, sent.Version == 0, keepDraft);
                return;
            }
            if (leaveEditor) route.CompleteEditor();
            Render(); ShowNotice(message, true);
        }
        catch (TaskSubmissionException error)
        {
            if (!Stale()) ShowNotice(error.Message);
        }
        catch (Exception)
        {
            if (Stale()) return;
            reachable = false;
            if (leaveEditor && request.Task is { } sent && sent.Version == editor.Version)
            {
                editor.MarkUnconfirmed(sent);
                ShowNotice("保存结果未确认，输入已保留。点击“核对保存结果”读取后台记录，不会重复提交。");
            }
            else ShowNotice("操作结果未确认，请刷新核对，避免重复操作。");
            Render();
        }
        finally { SetBusy(false); }
    }
}
