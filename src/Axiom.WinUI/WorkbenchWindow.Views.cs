using System.Collections.Immutable;
using Axiom.Contracts;
using Axiom.Domain;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Axiom.WinUI;

public sealed partial class WorkbenchWindow
{
    private TaskCapability? FindCapability(TaskInvocation? invocation, TaskCapabilityKind kind) => invocation is null ? null :
        status?.Capabilities.FirstOrDefault(x => x.Id == invocation.CapabilityId && x.Kind == kind);
    private string ActionWarning(TaskInvocation invocation) => FindCapability(invocation, TaskCapabilityKind.Action)?.EditWarning ?? "";
    private string Summary(TaskInvocation invocation, TaskCapabilityKind kind)
    {
        var descriptor = FindCapability(invocation, kind);
        if (descriptor is null) return "该类型暂不可用";
        var values = descriptor.Fields.Where(f => f.Kind != TaskFieldKind.ProcessSelection && invocation.Parameters.TryGetValue(f.Id, out var v) && !string.IsNullOrWhiteSpace(v) &&
            (f.Required && f.Group is null || v != f.DefaultValue)).Select(f =>
        {
            var value = invocation.Parameters[f.Id];
            if (descriptor.Id == OutputVolumeCapabilities.Set && f.Id == OutputVolumeCapabilities.Field)
                return f.Label + (OutputVolumeCapabilities.IsKey(value) ? "：已指定" : "：需重新选择");
            var label = f.Kind == TaskFieldKind.Boolean ? value == "true" ? "开" : "关" :
                f.Kind is TaskFieldKind.TextList or TaskFieldKind.HotkeyList ? string.Join("、", value.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Take(3)) :
                f.Choices.FirstOrDefault(x => x.Value == value)?.Label ?? (f.Kind == TaskFieldKind.Resource ? "已选资源" :
                    f.Kind == TaskFieldKind.FilePath ? System.IO.Path.GetFileName(value) :
                    f.Kind is TaskFieldKind.ExecutableSelection or TaskFieldKind.TraySelection ? string.Join("、", value.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Take(3).Select(System.IO.Path.GetFileName)) +
                        (value.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries).Length > 3 ? " 等" : "") : value.Length > 60 ? value[..60] + "…" : value);
            return f.Label + "：" + label;
        });
        var details = string.Join(" / ", values);
        return descriptor.Name + (details.Length == 0 ? "" : "  ·  " + details);
    }
    private Button RefreshButton()
    {
        var button = Action("刷新"); button.Click += async (_, _) => await RefreshAsync(); return button;
    }
    private TextBlock? behaviorSummary;
    private void UpdateBehaviorSummary()
    {
        if (editing && behaviorSummary is not null)
            behaviorSummary.Text = RuleBehaviorSummary.Describe(editor, status, reachable);
    }
    private void BuildEditor()
    {
        var back = Action("← " + route.ReturnLabel); back.Click += async (_, _) => await CancelEditorAsync(); content.Children.Add(back);
        var name = new TextBox { Header = "任务名称", PlaceholderText = "为这个任务起一个容易识别的名字", MaxLength = 120, Text = editor.Title };
        name.TextChanged += (_, _) => editor.Title = name.Text; content.Children.Add(name);
        var detectionHost = new ContentControl { HorizontalContentAlignment = HorizontalAlignment.Stretch };
        var actionHost = new ContentControl { HorizontalContentAlignment = HorizontalAlignment.Stretch };
        var save = Action("保存任务", true); save.Click += async (_, _) => await SaveAsync();
        var enabled = new ToggleSwitch { Header = "启用任务", OnContent = "保存后启用", OffContent = "暂不启用", IsOn = !editor.Paused };
        var copyHint = Text("HDR 与其他动作不能互相覆盖。将另存为暂停任务，原任务及其启用状态保持不变。", 13, Amber);
        pageTools.Children.Add(copyHint);
        void UpdateSave()
        {
            var check = editor.UnconfirmedSave is not null;
            var copy = editor.RequiresCopy;
            copyHint.Visibility = copy ? Visibility.Visible : Visibility.Collapsed;
            enabled.IsEnabled = !copy;
            enabled.IsOn = !copy && !editor.Paused;
            save.Content = check ? "核对保存结果" : copy ? "另存为暂停任务" : "保存任务";
            save.IsEnabled = check || EditorCanSave;
        }
        enabled.Toggled += (_, _) =>
        {
            if (!editor.RequiresCopy) editor.Paused = !enabled.IsOn;
            UpdateBehaviorSummary();
        };
        UpdateSave();
        var behavior = Column(12); behavior.Children.Add(Text("运行设置", 18, Ink, true));
        var actionDescriptor = FindCapability(editor.Action, TaskCapabilityKind.Action);
        var timeWindowHost = new ContentControl { HorizontalContentAlignment = HorizontalAlignment.Stretch };
        var runConditionsHost = new ContentControl { HorizontalContentAlignment = HorizontalAlignment.Stretch };
        void UpdateTimeWindow()
        {
            timeWindowHost.Content = BuildTimeWindowEditor(FindCapability(editor.Action, TaskCapabilityKind.Action)?.SupportsTimeWindow == true);
            runConditionsHost.Content = BuildRunConditionsEditor();
        }
        var behaviorText = Text(actionDescriptor?.Behavior ?? "选择动作后，这里会说明执行和结束方式。", 13, Muted);
        var warningText = Text(editor.Version > 0 ? actionDescriptor?.EditWarning ?? "" : "", 12, Amber);
        var warningDetails = Details("修改任务须知", warningText);
        warningDetails.Visibility = string.IsNullOrWhiteSpace(warningText.Text) ? Visibility.Collapsed : Visibility.Visible;
        void SelectionChanged(TaskCapabilityKind kind)
        {
            if (kind == TaskCapabilityKind.Detection) BuildActions();
            else if (editor.Composite) detectionHost.Content = BuildDetectionSection(SelectionChanged);
            var selected = FindCapability(editor.Action, TaskCapabilityKind.Action);
            behaviorText.Text = selected?.Behavior ?? "选择动作后，这里会说明执行和结束方式。";
            warningText.Text = editor.Version > 0 ? selected?.EditWarning ?? "" : "";
            warningDetails.Visibility = string.IsNullOrWhiteSpace(warningText.Text) ? Visibility.Collapsed : Visibility.Visible;
            UpdateSave();
            UpdateTimeWindow();
            UpdateBehaviorSummary();
        }
        void BuildActions() => actionHost.Content = BuildCapabilitySection(TaskCapabilityKind.Action,
            HostsEditor ? "Hosts 与 DNS 设置" : "执行什么", "选择条件满足后要执行的动作。", editor.Action, SelectionChanged, HostsEditor);
        detectionHost.Content = BuildDetectionSection(SelectionChanged); content.Children.Add(detectionHost);
        BuildActions(); content.Children.Add(actionHost);
        var explanation = Details("执行与结束方式", behaviorText);
        behavior.Children.Add(runConditionsHost);
        UpdateTimeWindow(); behavior.Children.Add(timeWindowHost);
        behavior.Children.Insert(1, enabled);
        behavior.Children.Add(explanation);
        behavior.Children.Add(warningDetails);
        content.Children.Add(Card(behavior));
        if (!HostsEditor)
        {
            var preview = Column(6);
            preview.Children.Add(Text("这条规则会做什么", 15, Ink, true));
            behaviorSummary = Text("", 14, Ink);
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(behaviorSummary, "RuleEditor.BehaviorSummary");
            preview.Children.Add(behaviorSummary);
            content.Children.Add(Card(preview, Soft));
            UpdateBehaviorSummary();
        }
        footer.Children.Add(save);
        var cancel = Action("取消"); cancel.Click += async (_, _) => await CancelEditorAsync(); footer.Children.Add(cancel);
        if (editor.Version > 0)
        {
            var more = Action("更多操作"); var menu = new MenuFlyout(); more.Flyout = menu;
            var delete = new MenuFlyoutItem { Text = "删除任务", Icon = new SymbolIcon(Symbol.Delete) };
            delete.Click += async (_, _) => await DeleteAsync();
            var reload = new MenuFlyoutItem { Text = "重读已保存版本", Icon = new SymbolIcon(Symbol.Refresh) }; reload.Click += async (_, _) =>
            {
                if (!await ConfirmDiscardAsync()) return;
                await RefreshAsync(); if (!reachable) return;
                var saved = status?.Tasks.FirstOrDefault(x => x.Id == editor.Id);
                if (saved is null) { ShowNotice("任务已不存在，当前输入仍保留。"); return; } SelectRule(saved);
            }; menu.Items.Add(reload); menu.Items.Add(delete); footer.Children.Add(more);
        }
    }
    private Border BuildCapabilitySection(TaskCapabilityKind kind, string title, string hint, TaskInvocation? invocation, Action<TaskCapabilityKind> changed, bool fixedCapability = false)
    {
        var body = Column(12); if (!string.IsNullOrWhiteSpace(title)) body.Children.Add(Text(title, 18, Ink, true));
        var choices = status is null ? [] : CapabilityPickerState.Candidates(status, editor, kind);
        var picker = new ContentControl { HorizontalContentAlignment = HorizontalAlignment.Stretch };
        var parameters = Column(12);
        if (kind == TaskCapabilityKind.Action && editor.Composite && invocation is not null && !choices.Any(c => c.Id == invocation.CapabilityId))
            body.Children.Add(Text("原动作不支持全部条件，参数仍保留。请选择兼容动作后保存。", 12, Amber));
        void ShowParameters(TaskInvocation? current)
        {
            parameters.Children.Clear();
            var descriptor = FindCapability(current, kind);
            if (descriptor is null)
            {
                parameters.Children.Add(Text(current is null ? "选择类型后填写对应参数。" : "原类型暂不可用。配置已保留，请恢复对应功能后再编辑。", 12, Muted));
                return;
            }
            void Fields(StackPanel host, IEnumerable<TaskField> source)
            {
                var fields = source.ToArray();
                for (var i = 0; i < fields.Length; i++)
                {
                    if (fields[i].Kind == TaskFieldKind.Number && i + 1 < fields.Length && fields[i + 1].Kind == TaskFieldKind.Number)
                    {
                        var left = Column(6); var right = Column(6);
                        AddField(left, descriptor, current!, fields[i]); AddField(right, descriptor, current!, fields[++i]);
                        host.Children.Add(SideBySide(left, right));
                    }
                    else AddField(host, descriptor, current!, fields[i]);
                }
            }
            if (kind == TaskCapabilityKind.Action && status is { } snapshot)
            {
                var alternative = editor.RestoreAlternative(snapshot);
                if (alternative is not null)
                {
                    var restore = new ToggleSwitch { Header = "条件结束后恢复原状态", IsOn = descriptor.OriginalActionId is not null,
                        OnContent = "结束后尝试恢复本轮执行前的状态", OffContent = "只执行动作，结束后保留结果",
                        IsEnabled = editor.CanSwitchRestore(snapshot) };
                    restore.Toggled += (_, _) =>
                    {
                        try
                        {
                            editor.SwitchRestore(snapshot);
                            picker.Content = Selection(); ShowParameters(Current()); changed(kind);
                        }
                        catch (ArgumentException failure)
                        {
                            ShowNotice(failure.Message);
                            ShowParameters(Current());
                        }
                    };
                    parameters.Children.Add(restore);
                    parameters.Children.Add(Text(restore.IsEnabled
                        ? "开启后在条件成立期间控制设置；条件结束时尝试恢复执行前的值。外部调整、目标变化或结果未确认时不会强行恢复。切换方式会更新下方可用参数与执行说明。"
                        : descriptor.OriginalActionId is not null
                            ? "当前条件只支持恢复型动作，不能切换为一次执行。恢复行为保持开启。"
                            : "当前检测不支持此恢复方式；请使用兼容的持续状态条件。一次事件没有可判断的结束状态。", 12, Muted));
                }
                else parameters.Children.Add(Text("此动作没有可选恢复方式；执行与结束行为见运行设置。", 12, Muted));
            }
            Fields(parameters, descriptor.Fields.Where(f => f.Group is null));
            foreach (var group in descriptor.Fields.Where(f => f.Group is not null).GroupBy(f => f.Group))
            {
                var extra = Column(12);
                Fields(extra, group);
                parameters.Children.Add(new Expander { Header = group.Key, Content = extra,
                    HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch });
            }
        }
        TaskInvocation? Current() => kind == TaskCapabilityKind.Detection ? editor.Detection : editor.Action;
        Grid Selection() => BuildCapabilityPicker(kind == TaskCapabilityKind.Detection ? "检测类型" : "动作类型", Current(), kind,
            "CapabilityPicker." + kind, ChooseAsync);
        async Task ChooseAsync()
        {
            if (busy || closed || !editing || page != Page.Rules || !picker.IsLoaded || status is null) return;
            var snapshot = status; var id = editor.Id; var version = editor.TreeVersion; var before = Current();
            var selection = await ShowCapabilityPickerAsync(kind == TaskCapabilityKind.Detection ? "选择检测类型" : "选择动作类型",
                CapabilityPickerState.Candidates(snapshot, editor, kind), before);
            if (selection is null || closed || busy || !editing || page != Page.Rules || !picker.IsLoaded || editor.Id != id ||
                editor.TreeVersion != version || !ReferenceEquals(status, snapshot) || !ReferenceEquals(Current(), before)) return;
            try
            {
                editor.Select(selection, snapshot.Combinations);
                if (ReferenceEquals(Current(), before)) return;
                DispatcherQueue.TryEnqueue(() =>
                {
                    if (closed || !editing || page != Page.Rules || !picker.IsLoaded || editor.Id != id || editor.TreeVersion != version) return;
                    picker.Content = Selection(); ShowParameters(Current()); changed(kind);
                });
            }
            catch (ArgumentException failure) { ShowNotice(failure.Message); }
        }
        picker.Content = Selection();
        if (!fixedCapability) body.Children.Add(picker);
        body.Children.Add(parameters); ShowParameters(invocation);
        return string.IsNullOrWhiteSpace(title) ? new Border { Child = body } : Card(body);
    }
    private void AddOutputDevices(StackPanel panel, string label, string? key, Action<string> changed)
    {
        var picker = new OutputDevicePicker(key);
        var select = new ComboBox { Header = label, PlaceholderText = "读取列表后选择", IsEnabled = false,
            HorizontalAlignment = HorizontalAlignment.Stretch };
        var read = Action("读取输出设备");
        var hint = Text(picker.Status, 12, Muted);
        panel.Children.Add(select);
        panel.Children.Add(read);
        panel.Children.Add(hint);
        var updating = false;
        select.SelectionChanged += (_, _) =>
        {
            if (updating || select.SelectedIndex < 0) return;
            changed(picker.Select(select.SelectedIndex));
            hint.Text = picker.Status;
        };
        read.Click += async (_, _) =>
        {
            if (busy || closed || !editing || !read.IsLoaded) return;
            var id = editor.Id;
            SetBusy(true);
            try
            {
                hint.Text = "正在读取本机播放设备…";
                try
                {
                    var result = await WorkbenchClient.RequestAsync(new(1, "read-output-devices", Guid.NewGuid().ToString("N")));
                    picker.Refresh(result.Type == "output-devices" ? result.OutputDevices : null);
                }
                catch (Exception) { picker.Failed(); }
                if (closed || !editing || page != Page.Rules || !read.IsLoaded || editor.Id != id ||
                    editor.Action?.CapabilityId != OutputVolumeCapabilities.Set) return;
                updating = true;
                var labels = picker.Labels;
                select.ItemsSource = labels;
                select.SelectedIndex = picker.SelectedIndex;
                select.IsEnabled = labels.Length > 0;
                select.PlaceholderText = labels.Length > 0 ? "请选择" : "读取列表后选择";
                read.Content = "刷新输出设备";
                hint.Text = picker.Status;
            }
            finally { updating = false; SetBusy(false); }
        };
    }

    private void AddField(StackPanel host, TaskCapability descriptor, TaskInvocation invocation, TaskField field, Action<string, string>? changed = null)
    {
        var body = Column(6);
        var update = changed;
        changed = (key, value) =>
        {
            if (update is null) editor.SetParameter(descriptor.Kind, key, value);
            else update(key, value);
            UpdateBehaviorSummary();
        };
        invocation.Parameters.TryGetValue(field.Id, out var value);
        switch (field.Kind)
        {
            case TaskFieldKind.FilePath:
            case TaskFieldKind.DirectoryPath:
                var path = new TextBox { Header = field.Label, Text = value ?? "", MaxLength = field.MaximumLength };
                path.TextChanged += (_, _) => changed(field.Id, path.Text); body.Children.Add(path);
                AddLocalPathBrowse(body, path, field.Kind == TaskFieldKind.FilePath, field.Kind == TaskFieldKind.DirectoryPath); break;
            case TaskFieldKind.Number:
                var number = new NumberBox { Header = field.Label,
                    Minimum = (double)(field.Minimum ?? decimal.MinValue), Maximum = (double)(field.Maximum ?? decimal.MaxValue),
                    Value = double.TryParse(value, System.Globalization.CultureInfo.InvariantCulture, out var parsed) ? parsed : double.NaN,
                    SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Compact, SmallChange = 1, LargeChange = 10 };
                number.ValueChanged += (_, _) => changed(field.Id,
                    double.IsNaN(number.Value) ? "" : number.Value.ToString(System.Globalization.CultureInfo.InvariantCulture));
                body.Children.Add(number); break;
            case TaskFieldKind.Text:
                var text = new TextBox { Header = field.Label, Text = value ?? "", MaxLength = field.MaximumLength };
                text.TextChanged += (_, _) => changed(field.Id, text.Text); body.Children.Add(text);
                if (field.BrowseLocalPath) AddLocalPathBrowse(body, text, true, true);
                break;
            case TaskFieldKind.TextList:
                if (field.EditAsList)
                { body.Children.Add(BuildNamedListEditor(field, value, selection => changed(field.Id, selection))); break; }
                var lines = new TextBox { Header = field.Label, MaxLength = field.MaximumLength,
                    AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, MinHeight = 112, Text = value ?? "" };
                lines.TextChanged += (_, _) => changed(field.Id, lines.Text); body.Children.Add(lines); break;
            case TaskFieldKind.ProcessSelection:
                body.Children.Add(BuildProcessPicker(value, selection => changed(field.Id, selection)));
                break;
            case TaskFieldKind.HotkeyList:
                body.Children.Add(Text(field.Label, 14, Ink, true));
                body.Children.Add(BuildHotkeyPicker(value, descriptor.Kind == TaskCapabilityKind.Detection, selection => changed(field.Id, selection)));
                break;
            case TaskFieldKind.ExecutableSelection:
            case TaskFieldKind.TraySelection:
                body.Children.Add(Text(field.Label, 14, Ink, true));
                body.Children.Add(BuildProcessPicker(value, selection => changed(field.Id, selection), false, true, field.Kind == TaskFieldKind.TraySelection));
                break;
            case TaskFieldKind.Boolean:
                var toggle = new ToggleSwitch { Header = field.Label, IsOn = value == "true", OnContent = "开", OffContent = "关" };
                toggle.Toggled += (_, _) => changed(field.Id, toggle.IsOn ? "true" : "false"); body.Children.Add(toggle); break;
            case TaskFieldKind.Resource when descriptor.Id == OutputVolumeCapabilities.Set && field.Id == OutputVolumeCapabilities.Field:
                AddOutputDevices(body, field.Label, value, key => changed(field.Id, key));
                break;
            case TaskFieldKind.Choice:
            case TaskFieldKind.Resource:
                var choices = field.Choices;
                if (!string.IsNullOrEmpty(value) && !choices.Any(x => x.Value == value)) choices = choices.Add(new(value, "原选择（当前不可用）"));
                var select = new ComboBox { Header = field.Label, PlaceholderText = "请选择", ItemsSource = choices, DisplayMemberPath = nameof(TaskChoice.Label), HorizontalAlignment = HorizontalAlignment.Stretch };
                select.SelectedItem = choices.FirstOrDefault(x => x.Value == value);
                select.SelectionChanged += (_, _) => { if (select.SelectedItem is TaskChoice item) changed(field.Id, item.Value); }; body.Children.Add(select);
                if (field.Choices.IsEmpty) { body.Children.Add(Text("当前没有可用选项，连接设备或恢复功能后刷新。", 12, Amber)); body.Children.Add(RefreshButton()); }
                break;
            default: body.Children.Add(Text("此参数类型需要更新 Axiom 后编辑。", 12, Amber)); break;
        }
        var layout = new Grid { ColumnSpacing = 6 };
        layout.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        layout.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        layout.Children.Add(body);
        if (!string.IsNullOrWhiteSpace(field.Hint))
        {
            var help = Help(field.Hint, field.Label + "说明"); help.VerticalAlignment = VerticalAlignment.Top;
            Grid.SetColumn(help, 1); layout.Children.Add(help);
        }
        host.Children.Add(layout);
    }
    private void AddLocalPathBrowse(StackPanel body, TextBox path, bool files, bool directories)
    {
        var choices = Row(8);
        if (files) Add("选择文件…", true);
        if (directories) Add("选择文件夹…", false);
        body.Children.Add(choices);
        void Add(string label, bool file)
        {
            var browse = Action(label);
            browse.Click += async (_, _) =>
            {
                foreach (var button in choices.Children.OfType<Button>()) button.IsEnabled = false;
                try
                {
                    if (file)
                    {
                        var picker = new Microsoft.Windows.Storage.Pickers.FileOpenPicker(AppWindow.Id); picker.FileTypeFilter.Add("*");
                        var selected = await picker.PickSingleFileAsync(); if (selected is not null) path.Text = selected.Path;
                    }
                    else
                    {
                        var picker = new Microsoft.Windows.Storage.Pickers.FolderPicker(AppWindow.Id);
                        var selected = await picker.PickSingleFolderAsync(); if (selected is not null) path.Text = selected.Path;
                    }
                }
                catch (Exception failure) { ShowNotice("无法打开选择器，原输入已保留：" + failure.Message); }
                finally { foreach (var button in choices.Children.OfType<Button>()) button.IsEnabled = true; }
            };
            choices.Children.Add(browse);
        }
    }
    private void BuildStartupSettings()
    {

        var login = Column(10);
        var toggle = new ToggleSwitch { Header = "登录 Windows 后自动在后台运行", OnContent = "已登记",
            OffContent = startup is null || startup.Error is not null ? "状态未确认" : "已关闭",
            IsOn = startup?.Registered == true, IsEnabled = reachable && startup is not null && startup.Error is null && (startup.LauncherAvailable || startup.Registered) };
        toggle.Toggled += async (_, _) => await SetLoginStartupAsync(toggle.IsOn);
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(toggle, "登录 Windows 后自动在后台运行");
        toggle.Header = null;
        var loginTitle = Column(5); loginTitle.Children.Add(Text("登录启动", 18, Ink, true));
        loginTitle.Children.Add(Text("登录后在后台运行，关闭窗口也继续工作。", 13, Muted));
        login.Children.Add(SideBySide(loginTitle, toggle));
        if (startupError is not null) login.Children.Add(Text(startupError, 13, Amber));
        else if (startup is null) login.Children.Add(Text("正在读取登录启动设置；可点击刷新重试。", 13, Muted));
        if (startup?.Registered == true && !startup.CurrentLocation)
        {
            login.Children.Add(Text("启动登记指向其他位置。若移动过程序，请更新为当前文件夹。", 13, Amber));
            var repair = Action("更新启动位置"); repair.IsEnabled = startup.LauncherAvailable;
            repair.Click += async (_, _) => await SetLoginStartupAsync(true); login.Children.Add(repair);
        }
        if (startup?.LauncherAvailable == false) login.Children.Add(Text("当前程序文件不完整，请从完整交付文件夹打开 Axiom 后设置。", 13, Amber));
        login.Children.Add(Help("以管理员权限在当前用户登录后启动后台，不保存密码。Windows 可能延迟启动；未自动运行时可检查任务计划程序中的 Axiom 任务。删除程序前请先关闭登录启动。", "登录启动说明"));
        content.Children.Add(Card(login));
    }

    private void BuildStopSettings()
    {
        var stop = Column(12); stop.Children.Add(Text("停止所有任务", 20, Ink, true)); stop.Children.Add(Text("停止后不再检测；保存的任务会在下次打开时加载。", 14, Muted));
        var button = Action("停止后台并退出"); button.Click += async (_, _) => await StopBackendAsync(); stop.Children.Add(button); content.Children.Add(Details("停止与退出", stop));
    }
}
