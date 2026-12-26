using System.Globalization;
using Axiom.Domain;

namespace Axiom.Contracts;

// Names are for the local picker only. Neither raw endpoint IDs nor friendly names belong in a task.
public sealed record OutputDeviceChoice(string Key, string Label);

public static class OutputVolumeCapabilities
{
    public const string Set = "audio.output.volume";
    public const string Unbound = "needs-selection";
    public const string Field = "outputDevice";
    public static TaskCapability Descriptor { get; } = new(Set, 1, TaskCapabilityKind.Action, "声音", "设置指定耳机或音箱音量",
        "仅调整选中的 Windows 播放设备一次，保持默认设备和静音设置。",
        [new(Field, "输出设备", TaskFieldKind.Resource, true,
            "选择本机可用的播放设备。设备断开时跳过写入，不改用默认设备。驱动重装或恢复备份后可能需要重新选择。", null, 64, []),
         new("percent", "目标音量（%）", TaskFieldKind.Number, true, "0–100 整数。设置音量不会取消静音。", "30", 3, [], Minimum: 0, Maximum: 100),
         new("delaySeconds", "延迟执行（秒）", TaskFieldKind.Number, true, "暂停规则会取消尚未执行的动作。", "0", 5, [], Minimum: 0, Maximum: 86400)],
        "触发后按设备身份设置主音量并读回确认。设备失效时不向其他设备写入，不自动重试或恢复。",
        "影响通过该设备播放的所有应用，音量可能立即变化。设备名称相同也不会自动替换。备份不含设备绑定，恢复后请重新选择。");

    public static bool IsKey(string? key) => key is { Length: 64 } && key.All(c => c is >= 'A' and <= 'F' or >= '0' and <= '9');

    public static void ValidateCatalog(OutputDeviceChoice[]? devices)
    {
        if (devices is null || devices.Length > 128 || devices.Any(d => d is null || !IsKey(d.Key) ||
            string.IsNullOrWhiteSpace(d.Label) || d.Label.Length > 160 || d.Label.Any(char.IsControl)) ||
            devices.Select(d => d.Key).Distinct(StringComparer.Ordinal).Count() != devices.Length ||
            devices.Select(d => d.Label).Distinct(StringComparer.OrdinalIgnoreCase).Count() != devices.Length)
            throw new InvalidDataException("输出设备列表无效或设备无法区分，请刷新后重试。");
    }

    public static (string Key, int Percent, int Delay) Validate(TaskInvocation invocation, bool allowUnbound = false)
    {
        if (invocation.CapabilityId != Set || invocation.SchemaVersion != 1 || invocation.Parameters is not { Count: 3 } fields ||
            !fields.TryGetValue(Field, out var key) || !(IsKey(key) || allowUnbound && key == Unbound))
            throw new ArgumentException("请在本机重新选择输出设备后再启用。");
        if (!fields.TryGetValue("percent", out var percent) || percent is not { Length: >= 1 and <= 3 } || !percent.All(char.IsAsciiDigit) ||
            !int.TryParse(percent, NumberStyles.None, CultureInfo.InvariantCulture, out var p) || p is < 0 or > 100 ||
            !fields.TryGetValue("delaySeconds", out var delay) || delay is not { Length: >= 1 and <= 5 } || !delay.All(char.IsAsciiDigit) ||
            !int.TryParse(delay, NumberStyles.None, CultureInfo.InvariantCulture, out var d) || d is < 0 or > 86400)
            throw new ArgumentException("请填写 0–100 的整数音量和 0–86400 的整数延迟秒数。");
        return (key, p, d);
    }
}
