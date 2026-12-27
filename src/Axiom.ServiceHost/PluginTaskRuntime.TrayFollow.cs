using Axiom.Contracts;
using Axiom.Domain;

namespace Axiom.ServiceHost;

internal sealed partial class PluginTaskRuntime
{
    // One projection per actual lease. A resource and its desired value can both be
    // reused after an edit or a rapid false -> true -> false transition.
    private sealed class TrayFollow(string requestId, string target, bool show, ActivityRule[]? rules)
    {
        internal readonly string RequestId = requestId;
        internal readonly string Target = target;
        internal readonly bool Show = show;
        internal readonly ActivityRule[]? Rules = rules;
        internal bool Accepted;
        internal TrayCheck? Last;
    }

    // Callers hold statusGate. Never publish or take statusGate under settingGate.
    private TrayFollow? CurrentFollow(ResourceKey key)
    {
        lock (settingGate)
            return settingAuthorizations.GetValueOrDefault(key) is
                { Authorized: true, Lease: { Release: null, Follow: { } follow } } ? follow : null;
    }

    private string TrayFollowStatus(AutomationTask task, bool show)
    {
        var key = new ResourceKey(ConditionRestoreCapabilities.TrayVisibility,
            ConditionRestoreCapabilities.ResourceId(task.Action), scope);
        var direction = show ? "持续显示" : "持续隐藏";
        if (CurrentFollow(key) is not { Accepted: true } follow || follow.Show != show ||
            follow.Rules?.Any(r => r.Id == task.Id && r.Version == task.Version) != true)
            return direction + "，当前版本尚未确认接管";
        return direction + " · " + (follow.Last?.Detail ?? "策略已接管，等待图标核对");
    }

    private void AcceptTrayFollow(ResourceKey key, TrayFollow follow, string reason)
    {
        lock (statusGate)
        {
            if (follow.Accepted || !ReferenceEquals(CurrentFollow(key), follow)) return;
            Record("托盘跟随已启用", reason, ActivityLevel.Information, rules: follow.Rules);
            follow.Accepted = true;
            // Observation and acquisition use independent pipes. Retain the latest
            // early report until authorization and the acquisition reply agree.
            if (follow.Last is { } early) PublishTrayCheck(follow, early);
        }
    }

    private void ObserveTrayFollow(ResourceKey key, ProviderSample sample)
    {
        if (CurrentFollow(key) is not { } follow || sample.LeaseRequestId != follow.RequestId ||
            sample.Text != follow.Target || sample.Quality != StateQuality.Known ||
            sample.SchemaId != RestorableSettingInvocations.Schema.Id || sample.SchemaVersion != 1 ||
            sample.Boolean is not null || sample.Number is not null) return;
        var next = TrayCheck.Describe(sample.Reason!, follow.Show);
        if (next == follow.Last) return;
        follow.Last = next;
        if (follow.Accepted) PublishTrayCheck(follow, next);
    }

    private void PublishTrayCheck(TrayFollow follow, TrayCheck check) =>
        Record("托盘核对 · " + check.Result, (follow.Show ? "持续显示：" : "持续隐藏：") + check.Detail,
            check.Level, rules: follow.Rules);
}

internal sealed record TrayCheck(string Result, string Detail, ActivityLevel Level = ActivityLevel.Warning)
{
    internal static TrayCheck Describe(string reason, bool show)
    {
        var text = reason["托盘跟随：".Length..];
        if (text.StartsWith("共享 GUID ", StringComparison.Ordinal)) text = text["共享 GUID ".Length..];
        if (show && (PositiveCount(text, "显示后读回可见图标 ") || PositiveCount(text, "已核对可见图标 ")))
            return new("已显示", text, ActivityLevel.Success);
        return text switch
        {
            "隐藏后读回可见图标 0 个。" when !show => new("已隐藏", text, ActivityLevel.Success),
            "已核验移除原注册，读回可见图标 0 个。" when !show => new("已移除图标注册", text, ActivityLevel.Success),
            "未发现可见图标，继续监听。" when !show => new("未发现可见图标", text, ActivityLevel.Information),
            "等待目标进程启动。" => new("等待程序启动", text, ActivityLevel.Information),
            "隐藏后读回仍可见。" when !show => new("仍可见", text),
            "存在多个候选进程，未操作。" => new("多个候选进程", text),
            "归属不明，未操作。" => new("图标归属不明", "共享图标归属不明，未操作。"),
            "已请求重建，等待图标出现。" when show => new("等待图标重建", text, ActivityLevel.Information),
            "无唯一重建窗口所属进程，未操作。" => new("无法确认重建窗口", text),
            "版本内容不符，未操作。" => new("版本不符", text),
            "图标反复变化，已限制写入频率。" => new("已限制写入", text),
            "进程启动通知不可用，仍监听托盘注册。" => new("进程通知不可用", text),
            "写入或读回未确认，等待重新核对。" or "身份或图标读回未确认，等待重新核对。" => new("未确认", text),
            _ when text.StartsWith("通知中断（", StringComparison.Ordinal) => new("通知中断", "通知中断，等待重新订阅。"),
            _ => new("未确认", "尚未确认图标状态。")
        };
    }

    private static bool PositiveCount(string value, string prefix) =>
        value.Length > prefix.Length + 3 && value.StartsWith(prefix, StringComparison.Ordinal) && value.EndsWith(" 个。", StringComparison.Ordinal) &&
        int.TryParse(value.AsSpan(prefix.Length, value.Length - prefix.Length - 3),
            System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var count) && count > 0;
}
