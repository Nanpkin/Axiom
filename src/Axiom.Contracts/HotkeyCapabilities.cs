using System.Collections.Immutable;
using System.Globalization;
using Axiom.Domain;

namespace Axiom.Contracts;

public static class HotkeyCapabilities
{
    public const string StreamOnly = "sunshineOnly";
    public const string StreamLabel = "仅 Sunshine 串流已连接时启用";
    public const string WaitingForStream = "等待 Sunshine 串流连接";
    public const string StreamPrefix = "Sunshine 串流中 · ";
    public const string Pressed = "keyboard.hotkey";
    public const string Send = "keyboard.send";
    public const string MouseBack = "鼠标后退";
    public const string MouseForward = "鼠标前进";
    private static readonly Dictionary<string, ushort> AdditionalKeys = new()
    {
        ["VolumeMute"] = 0xAD, ["VolumeDown"] = 0xAE, ["VolumeUp"] = 0xAF,
        ["MediaNext"] = 0xB0, ["MediaPrevious"] = 0xB1, ["MediaStop"] = 0xB2, ["MediaPlayPause"] = 0xB3,
        ["NumMultiply"] = 0x6A, ["NumAdd"] = 0x6B, ["NumSubtract"] = 0x6D, ["NumDecimal"] = 0x6E, ["NumDivide"] = 0x6F
    };
    public static ImmutableArray<string> Keys { get; } = [.. KeyboardShortcuts.Keys,
        .. Enumerable.Range(12, 13).Select(i => "F" + i), "Enter", "Tab", "Escape", "Space", "Backspace", "Delete", "Insert", "Home", "End", "PageUp", "PageDown", "Left", "Right", "Up", "Down",
        .. Enumerable.Range(0, 10).Select(i => "Num" + i), .. AdditionalKeys.Keys];
    public static TaskCapability Detection { get; } = new(Pressed, 1, TaskCapabilityKind.Detection, "键盘", "按下单键或组合键",
        "按下任一全局快捷键时触发，可用于按键映射或执行其他动作。",
        [new("chords", "触发快捷键", TaskFieldKind.HotkeyList, true, "可选单键或组合键。监听时占用所选输入；系统保留或已占用的键可能无法登记。", null, 1024, []),
         new(StreamOnly, StreamLabel, TaskFieldKind.Boolean, false, "未连接或状态未知时释放快捷键。", "false", 5, [])],
        "每次按下触发一次，按住不重复。窗口关闭后继续监听，暂停后释放不再需要的组合。",
        "重新连接不补发旧按键；动作忙时的新按键不排队重放。多组合中任意一个都能触发。");
    public static TaskCapability Action { get; } = new(Send, 1, TaskCapabilityKind.Action, "输入模拟", "发送按键或鼠标侧键",
        "按键映射可依次模拟按下键盘单键、组合键、鼠标后退或鼠标前进。每步包含按下和松开。",
        [new("chords", "发送序列", TaskFieldKind.HotkeyList, true, "键盘输入发往前台窗口，鼠标侧键由 Windows 按当前指针位置和捕获状态分发。不能发送 Axiom 正在监听的快捷键。", null, 1024, []),
         new("repeat", "序列重复次数", TaskFieldKind.Number, false, "按顺序重复整个序列。", "1", 2, [], 1, 8, "更多选项"),
         new("delaySeconds", "延迟执行（秒）", TaskFieldKind.Number, true, "等待后发送输入；暂停或删除会取消尚未发送的动作。", "0", 8, [], 0, 86400, "更多选项")],
        "结果只确认输入已发送，不保证目标软件执行其功能。失败或未知不自动重试。",
        "修改、暂停或删除不会撤销已发送的输入。安全桌面或拒绝模拟输入的软件可能无法接收。");

    public static ShortcutChord[] ParseList(string? text, bool detection)
    {
        if (string.IsNullOrWhiteSpace(text) || text.Length > 1024) throw new ArgumentException("请添加触发键或发送步骤。");
        var lines = text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (lines.Length is < 1 or > 16) throw new ArgumentException("最多添加 16 项。");
        var chords = lines.Select(line => !detection && line is (MouseBack or MouseForward)
            ? new ShortcutChord(ShortcutModifiers.None, line) : Parse(line)).ToArray();
        if (detection && chords.Any(c => c.Key == "F12"))
            throw new ArgumentException("F12 为系统保留按键，无法作为全局触发键。");
        return detection ? chords.Distinct().ToArray() : chords;
    }
    public static ShortcutChord Parse(string text)
    {
        var parts = text.Split('+', StringSplitOptions.TrimEntries);
        if (parts.Length is < 1 or > 5 || parts.Any(string.IsNullOrWhiteSpace)) throw new ArgumentException("组合键格式无效。");
        var flags = ShortcutModifiers.None;
        foreach (var part in parts[..^1])
        {
            var flag = part.ToUpperInvariant() switch { "CTRL" => ShortcutModifiers.Control, "ALT" => ShortcutModifiers.Alt,
                "SHIFT" => ShortcutModifiers.Shift, "WIN" => ShortcutModifiers.Windows, _ => throw new ArgumentException("未知修饰键：" + part) };
            if (flags.HasFlag(flag)) throw new ArgumentException("修饰键不能重复。");
            flags |= flag;
        }
        var key = Keys.FirstOrDefault(k => k.Equals(parts[^1], StringComparison.OrdinalIgnoreCase)) ?? throw new ArgumentException("不支持这个按键。");
        return new(flags, key);
    }
    public static ShortcutChord[] Validate(TaskInvocation config)
    {
        if (config.CapabilityId is not (Pressed or Send)) throw new ArgumentException("键盘能力无效。");
        var descriptor = config.CapabilityId == Pressed ? Detection : Action;
        if (config.SchemaVersion != 1 || config.Parameters.Keys.Any(k => !descriptor.Fields.Any(f => f.Id == k))) throw new ArgumentException("键盘能力参数无效。");
        if (config.Parameters.TryGetValue(StreamOnly, out var only) && only is not ("true" or "false"))
            throw new ArgumentException("串流限制参数无效。");
        if (config.CapabilityId == Send) Delay(config);
        config.Parameters.TryGetValue("chords", out var text);
        var chords = ParseList(text, config.CapabilityId == Pressed);
        if (config.CapabilityId == Send && chords.Sum(c => 2 + 2 * System.Numerics.BitOperations.PopCount((uint)c.Modifiers)) * Repeat(config) > 240)
            throw new ArgumentException("发送序列过长，请减少发送步骤或重复次数。");
        return chords;
    }
    public static bool RequiresStream(TaskInvocation detection) => detection.Parameters.GetValueOrDefault(StreamOnly) == "true";
    public static string DetectionResource(TaskInvocation detection) =>
        (RequiresStream(detection) ? StreamPrefix : "") + ResourceId(Validate(detection));
    public static string ResourceId(IEnumerable<ShortcutChord> chords) => string.Join("\n", chords.Select(c => c.ToString()).Distinct().Order(StringComparer.Ordinal));
    public static uint Modifiers(ShortcutChord chord) => (chord.Modifiers.HasFlag(ShortcutModifiers.Control) ? 2u : 0) |
        (chord.Modifiers.HasFlag(ShortcutModifiers.Alt) ? 1u : 0) | (chord.Modifiers.HasFlag(ShortcutModifiers.Shift) ? 4u : 0) | (chord.Modifiers.HasFlag(ShortcutModifiers.Windows) ? 8u : 0);
    public static ushort VirtualKey(ShortcutChord chord) => (ushort)(chord.Key.Length == 1 ? chord.Key[0] : chord.Key.StartsWith('F') && int.TryParse(chord.Key[1..], out var f) ? 0x6F + f : chord.Key switch
    {
        MouseBack => 0x05, MouseForward => 0x06,
        "Backspace" => 0x08, "Tab" => 0x09, "Enter" => 0x0D, "Escape" => 0x1B, "Space" => 0x20, "PageUp" => 0x21, "PageDown" => 0x22,
        "End" => 0x23, "Home" => 0x24, "Left" => 0x25, "Up" => 0x26, "Right" => 0x27, "Down" => 0x28, "Insert" => 0x2D, "Delete" => 0x2E,
        _ when AdditionalKeys.TryGetValue(chord.Key, out var vk) => vk,
        _ when chord.Key is ['N', 'u', 'm', >= '0' and <= '9'] => 0x60 + chord.Key[3] - '0',
        _ => throw new ArgumentException("不支持这个按键。")
    });
    public static int Repeat(TaskInvocation config) => !config.Parameters.TryGetValue("repeat", out var value) ? 1 :
        int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var count) && count is >= 1 and <= 8
            ? count : throw new ArgumentException("序列重复次数须为 1–8 的整数。");
    public static double Delay(TaskInvocation config) => config.Parameters.TryGetValue("delaySeconds", out var value) && double.TryParse(value, NumberStyles.Number, CultureInfo.InvariantCulture, out var seconds) && seconds is >= 0 and <= 86400
        ? seconds : throw new ArgumentException("延迟执行参数无效。");
}
