using System.Collections.Immutable;
using Axiom.Contracts;
using Axiom.Domain;
using Microsoft.UI.Xaml.Controls;

namespace Axiom.WinUI;

public sealed partial class WorkbenchWindow
{
    private void BuildKeyMappings()
    {
        var add = Action("新建映射");
        add.IsEnabled = reachable && status?.Combinations.Contains(new(HotkeyCapabilities.Pressed, HotkeyCapabilities.Send)) == true;
        add.Click += async (_, _) => await EditKeyMappingAsync(null);
        content.Children.Add(add);
        content.Children.Add(Text("监听时全局占用触发键，按住不连发。键盘输入发往前台窗口，鼠标侧键由指针位置和捕获状态决定接收窗口。", 13, Muted));
        if (status is null) return;
        foreach (var mapping in status.Tasks.Where(t => t.Detection.CapabilityId == HotkeyCapabilities.Pressed &&
            t.Action.CapabilityId == HotkeyCapabilities.Send && t.DetectionExpression is null))
        {
            var body = Column(8);
            body.Children.Add(Text(mapping.Title, 16, Ink, true));
            var source = HotkeyCapabilities.Validate(mapping.Detection);
            var sequence = HotkeyCapabilities.Validate(mapping.Action);
            var repeat = HotkeyCapabilities.Repeat(mapping.Action);
            body.Children.Add(Text(string.Join(" 或 ", source.AsEnumerable()) + " → " + string.Join("，", sequence.AsEnumerable()) +
                (repeat > 1 ? $"（重复 {repeat} 次）" : ""), 14, Ink));
            if (HotkeyCapabilities.RequiresStream(mapping.Detection)) body.Children.Add(Text(HotkeyCapabilities.StreamLabel, 13, Muted));
            var observation = status.Observations.FirstOrDefault(o => o.Name == HotkeyCapabilities.DetectionResource(mapping.Detection));
            body.Children.Add(Text(mapping.Paused ? "已暂停" : observation?.Value ?? "已启用，等待读取注册状态", 13, Muted));
            var buttons = FlowActions();
            var toggle = Action(mapping.Paused ? "启用" : "暂停");
            toggle.Click += async (_, _) => await MutateAsync(new(1, "save", Guid.NewGuid().ToString("N"),
                Task: mapping with { Paused = !mapping.Paused }), "saved", mapping.Paused ? "映射已启用。" : "映射已暂停。", false);
            var edit = Action("编辑"); edit.Click += async (_, _) => await EditKeyMappingAsync(mapping);
            var delete = Action("删除");
            delete.Click += async (_, _) =>
            {
                if (await ConfirmAsync("删除按键映射？", mapping.Title, "删除"))
                    await MutateAsync(new(1, "delete", Guid.NewGuid().ToString("N"), Id: mapping.Id, ExpectedVersion: mapping.Version),
                        "deleted", "映射已删除。", false);
            };
            foreach (var button in new[] { toggle, edit, delete }) { button.IsEnabled = reachable; buttons.Children.Add(button); }
            body.Children.Add(buttons);
            content.Children.Add(Card(body));
        }
    }

    private async Task EditKeyMappingAsync(AutomationTask? existing)
    {
        if (busy || activeDialog is not null) return;
        var body = Column(10);
        var name = new TextBox { Header = "名称", MaxLength = 120, Text = existing?.Title ?? "", PlaceholderText = "例如：复制选区" };
        TextBox Chords(string header, string example, TaskInvocation? invocation) => new() { Header = header, AcceptsReturn = true,
            MaxLength = 1024, Text = invocation?.Parameters.GetValueOrDefault("chords") ?? "", PlaceholderText = example };
        var input = Chords("触发键（每行一个，任一触发）", "F8", existing?.Detection);
        var output = Chords("发送序列（每行一步）", "Ctrl + C", existing?.Action);
        body.Children.Add(name); body.Children.Add(input);
        var stream = new CheckBox { Content = HotkeyCapabilities.StreamLabel,
            IsChecked = existing is not null && HotkeyCapabilities.RequiresStream(existing.Detection) };
        body.Children.Add(stream); body.Children.Add(output);
        body.Children.Add(MouseSideButtons(side => AppendStep(output, side)));
        static void AppendStep(TextBox target, string step)
        {
            var prior = target.Text.TrimEnd();
            target.Text = prior.Length == 0 ? step : prior + "\n" + step;
        }
        var key = new ComboBox { Header = "可用主键", ItemsSource = HotkeyCapabilities.Keys, SelectedItem = "F8" };
        var modifiers = Row(8);
        var boxes = new[] { "Ctrl", "Alt", "Shift", "Win" }.Select(label => new CheckBox { Content = label }).ToArray();
        foreach (var box in boxes) modifiers.Children.Add(box);
        var picker = Column(6); picker.Children.Add(modifiers); picker.Children.Add(key);
        var append = Row(8);
        foreach (var (label, target) in new[] { ("加入触发键", input), ("追加发送步骤", output) })
        {
            var button = Action(label);
            button.Click += (_, _) =>
            {
                var chord = string.Join(" + ", boxes.Where(b => b.IsChecked == true).Select(b => (string)b.Content).Append((string)key.SelectedItem));
                AppendStep(target, chord);
            };
            append.Children.Add(button);
        }
        picker.Children.Add(append); body.Children.Add(new Expander { Header = "从列表选择按键", Content = picker });
        var delay = new TextBox { Header = "发送前延迟（秒）", Text = existing?.Action.Parameters.GetValueOrDefault("delaySeconds") ?? "0", MaxLength = 8 };
        var repeat = new TextBox { Header = "整组重复次数（1–8）", Text = existing?.Action.Parameters.GetValueOrDefault("repeat") ?? "1", MaxLength = 2 };
        body.Children.Add(delay); body.Children.Add(repeat);
        var error = Text("", 13, Amber); body.Children.Add(error);
        var dialog = new ContentDialog { Title = existing is null ? "新建按键映射" : "编辑按键映射",
            Content = new ScrollViewer { Content = body, MaxHeight = 480 }, XamlRoot = shell.XamlRoot,
            PrimaryButtonText = existing is null ? "保存为暂停" : "保存", CloseButtonText = "取消" };
        AutomationTask? draft = null;
        dialog.PrimaryButtonClick += (_, args) =>
        {
            try
            {
                var sources = HotkeyCapabilities.ParseList(input.Text, true);
                var targets = HotkeyCapabilities.ParseList(output.Text, false);
                if (sources.Intersect(targets).Any()) throw new ArgumentException("发送序列包含本映射的触发键，请更换。");
                var detection = new TaskInvocation(HotkeyCapabilities.Pressed, 1, ImmutableDictionary<string,string>.Empty.Add("chords", string.Join("\n", sources.AsEnumerable())));
                if (stream.IsChecked == true)
                    detection = detection with { Parameters = detection.Parameters.Add(HotkeyCapabilities.StreamOnly, "true") };
                var action = new TaskInvocation(HotkeyCapabilities.Send, 1, ImmutableDictionary<string,string>.Empty.Add("chords", string.Join("\n", targets.AsEnumerable()))
                    .Add("repeat", repeat.Text.Trim()).Add("delaySeconds", delay.Text.Trim()));
                HotkeyCapabilities.Validate(action);
                var title = string.IsNullOrWhiteSpace(name.Text) ? $"{sources[0]} → {targets[0]}" : name.Text.Trim();
                draft = existing is null ? new(Guid.NewGuid().ToString("D"), 0, title, true, detection, action)
                    : existing with { Title = title, Detection = detection, Action = action };
            }
            catch (ArgumentException problem) { error.Text = problem.Message; args.Cancel = true; }
        };
        if (await ShowDialogAsync(dialog) == ContentDialogResult.Primary && draft is not null)
            await MutateAsync(new(1, "save", Guid.NewGuid().ToString("N"), Task: draft), "saved", "按键映射已保存。", false);
    }
}
