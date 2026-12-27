using Axiom.Contracts;
using Axiom.Domain;

namespace Axiom.WinUI;

internal static class WorkbenchPresentation
{
    // The contract exposes the action warning but no per-rule live HDR ownership.
    // Check the persisted action, even when a draft now selects something else.
    public static bool ConfirmHdrEdit(AutomationTask? saved) =>
        saved is { Version: > 0, Paused: false, Action.CapabilityId: "display.hdr" };

    internal sealed record ActivityGroup(ActivityRecord Latest, DateTimeOffset FirstAtUtc, DateTimeOffset LastAtUtc, int Count);

    // Adjacent identical records share one row; durable history and page cursors stay intact.
    public static ActivityGroup[] GroupActivity(IEnumerable<ActivityRecord> records)
    {
        var groups = new List<ActivityGroup>();
        foreach (var record in records)
        {
            var entry = record.Event;
            if (groups.Count > 0)
            {
                var previous = groups[^1]; var last = previous.Latest.Event;
                if (entry.Category == last.Category && entry.Title == last.Title && entry.Detail == last.Detail &&
                    entry.Subject == last.Subject && entry.Level == last.Level && record.DetailFingerprint == previous.Latest.DetailFingerprint &&
                    entry.AtUtc.ToLocalTime().Date == last.AtUtc.ToLocalTime().Date)
                {
                    groups[^1] = previous with { Count = previous.Count + 1,
                        FirstAtUtc = entry.AtUtc < previous.FirstAtUtc ? entry.AtUtc : previous.FirstAtUtc,
                        LastAtUtc = entry.AtUtc > previous.LastAtUtc ? entry.AtUtc : previous.LastAtUtc };
                    continue;
                }
            }
            groups.Add(new(record, entry.AtUtc, entry.AtUtc, 1));
        }
        return [.. groups];
    }

    public static string ActivitySummary(string detail)
    {
        var line = ActivityText.Summary(detail, 120);
        return line.Length == 0 ? "查看详情" : line;
    }

    public static string TaskLimitMessage(bool hdr) => hdr
        ? $"HDR 规则已达 {GameHdrProtocol.MaximumRules} 条上限。请先清理不需要的 HDR 规则。"
        : $"扩展任务已达 {AutomationTaskLimits.MaximumTasks} 个上限。托盘和亮度滚轮等工具任务也占用名额，HDR 规则单独计算。";

    public static string SaveError(string? error)
    {
        if (error == "DNS服务器须为IP地址，可附带1–65535端口。")
            return "普通 DNS 服务器或 Bootstrap DNS 格式无效。请填写单个IP地址，可带端口；DoH网址请填在“DoH 地址”栏。";
        if (error?.Contains("版本", StringComparison.Ordinal) == true || error?.Contains("别处更改", StringComparison.Ordinal) == true || error?.Contains("conflict", StringComparison.OrdinalIgnoreCase) == true)
            return "任务已被修改或类型版本已变化。输入已保留，请重新读取已保存版本后再编辑。";
        if (error?.Trim() == $"最多保存 {GameHdrProtocol.MaximumRules} 条游戏规则。") return TaskLimitMessage(true) + "当前输入已保留。";
        if (error == $"最多保存 {AutomationTaskLimits.MaximumTasks} 个扩展任务。") return TaskLimitMessage(false) + "当前输入已保留。";
        if (error?.StartsWith("请", StringComparison.Ordinal) == true && error.Length < 200) return error;
        return "更改未确认，输入已保留。请检查检测和动作参数，或重新读取已保存版本。";
    }
}
