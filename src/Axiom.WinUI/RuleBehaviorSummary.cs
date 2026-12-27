using System.Globalization;
using Axiom.Contracts;
using Axiom.Domain;

namespace Axiom.WinUI;

internal static class RuleBehaviorSummary
{
    // Describe intent, never a live observation. Only use catalog names, fixed choices,
    // counts and validated numbers. No user-entered text, resource labels or raw IDs.
    public static string Describe(TaskEditorState draft, AutomationSnapshot? snapshot, bool connected = true)
    {
        var lines = new List<string>();
        if (draft.UnconfirmedSave is not null) lines.Add("上次保存结果未确认。以下是当前输入的预览。");
        if (draft.Paused || draft.RequiresCopy) lines.Add("保存后先暂停，手动启用后才开始检测。");
        if (!connected || snapshot is null || !snapshot.DetectionAvailable) lines.Add("后台检测状态未确认。");
        if (draft.RunConditions is { } gates)
        {
            if (gates.Hdr != "any") lines.Add(gates.Hdr switch
            {
                "on" => "仅在主屏 HDR 开启时检测，关闭或状态未知时自动暂停。",
                "off" => "仅在主屏 HDR 关闭时检测，开启或状态未知时自动暂停。",
                _ => "主屏 HDR 暂停条件未确认。"
            });
            if (gates.TimeWindow is { } allowed) lines.Add(Window(allowed) is { } hours
                ? $"仅在{hours}检测，其他时间自动暂停。" : "请检查自动暂停时段和星期。");
        }
        if (draft.TimeWindow is { } admission) lines.Add(Window(admission) is { } period
            ? $"仅在{period}接受新触发并开始执行。" : "请检查执行时段和星期。");

        TaskCapability? Find(TaskInvocation item, TaskCapabilityKind kind) =>
            snapshot?.Capabilities.FirstOrDefault(c => c.Id == item.CapabilityId && c.Kind == kind && c.SchemaVersion == item.SchemaVersion);
        string Condition(TaskDetectionExpression node)
        {
            if (node.Kind == "leaf")
            {
                if (node.Invocation is not { } input) return "待选择条件";
                return Find(input, TaskCapabilityKind.Detection) is { } type ? Detection(type, input) : "检测类型未确认";
            }
            if (node.Kind == "not" && node.Children.Length == 1) return $"确认不满足（{Condition(node.Children[0])}）";
            if (node.Children.Length < 2 || node.Kind is not ("all" or "any")) return "组合条件待补齐";
            var join = node.Kind == "all" ? "并且" : "或者";
            return "（" + string.Join(join, node.Children.Select(Condition)) + "）";
        }
        var condition = Condition(draft.DetectionExpression ?? new("leaf", draft.Detection));
        if (draft.Action is not { } invocation || Find(invocation, TaskCapabilityKind.Action) is not { } action)
            lines.Add($"触发条件为{condition}。" + (draft.Action is null ? "请选择动作。" : "动作类型未确认，无法判断结束方式。"));
        else
        {
            var label = snapshot!.Capabilities.FirstOrDefault(c => c.Kind == TaskCapabilityKind.Action && c.Id == action.OriginalActionId)?.Name ?? action.Name;
            var stateCommand = action is { SupportsTimeWindow: true, OriginalActionId: null } &&
                draft.Complete && draft.SupportsAction(action, snapshot.Combinations) &&
                draft.Detections().All(d => Find(d, TaskCapabilityKind.Detection) is { IsStateCondition: true });
            var delay = DelaySeconds(invocation) switch
            {
                > 0 and var seconds => (stateCommand ? "条件持续成立 " : "等待 ") + seconds.ToString(CultureInfo.InvariantCulture) + " 秒后",
                null when invocation.Parameters.ContainsKey("delaySeconds") => "（延迟时间待确认）",
                _ => ""
            };
            var follow = action.Id == ConditionRestoreCapabilities.TrayVisibility && invocation.Parameters.GetValueOrDefault("followCondition") == "true";
            if (follow)
                lines.Add($"当{condition}时，{delay}尝试显示托盘图标。确认不成立时尝试隐藏。状态未知时不推断为隐藏，结束跟随后不恢复原状态。");
            else
            {
                var operation = action.Id == "display.hdr" ? (invocation.Parameters.GetValueOrDefault("enabled") switch
                {
                    "true" => "打开所选显示器的 HDR", "false" => "关闭所选显示器的 HDR", _ => "设置 HDR（目标未确认）"
                }) + Parameters(action, invocation) : label + Parameters(action, invocation);
                var trigger = stateCommand ? $"触发条件为{condition}。只有条件从不成立变为成立时" :
                    draft.Composite ? $"当{condition}成立时" :
                    draft.Detection is { } item && Find(item, TaskCapabilityKind.Detection) is { } descriptor
                    ? descriptor switch
                    {
                        { Category: "时间" } => condition,
                        { IsStateCondition: true } => $"当{condition}时",
                        _ => $"检测到{condition}时"
                    } : condition;
                lines.Add($"{trigger}，{delay}尝试{operation}。" + Ending(action, invocation));
                if (stateCommand) lines.Add("首次检测时条件已成立，不补执行。");
            }
            if (!draft.SupportsAction(action, snapshot.Combinations))
                lines.Add("检测与动作的组合未确认，请检查后再保存。");
            if (draft.TimeWindow is not null && !action.SupportsTimeWindow)
                lines.Add("此动作不支持执行时段。");
            if (draft.RunConditions is not null && (!action.SupportsRunConditions || snapshot.RunConditionsVersion < 1))
                lines.Add("当前后台或动作不支持自动暂停。");
        }
        if (draft.Composite) lines.Add("状态未知不等于条件不成立。");
        return string.Join("\n", lines);
    }

    private static string Ending(TaskCapability action, TaskInvocation invocation)
    {
        if (action.Id == "display.hdr") return "已在运行的游戏不会补接管。最后一个相关游戏退出后，尝试恢复本轮开始前的 HDR 状态。";
        if (action.Id == KeepAwakeCapabilities.Hold) return "条件结束后释放本任务的唤醒请求。";
        if (action.Id == ConditionRestoreCapabilities.TrayVisibility && invocation.Parameters.GetValueOrDefault("hideOnRelease") == "true")
            return "控制结束时尝试隐藏已接管的图标。";
        if (action.OriginalActionId is not null) return "条件结束后尝试恢复原状态。目标变化或结果未确认时不强行恢复。";
        return action.SupportsTimeWindow ? "这是一次性动作，条件结束时不自动撤销。" : "结束方式请查看“执行与结束方式”。";
    }

    private static string Detection(TaskCapability type, TaskInvocation invocation)
    {
        try
        {
            switch (type.Id)
            {
                case "process.running" when invocation.Parameters.GetValueOrDefault("processNames") is { } names:
                    var count = CountTargets(names);
                    return count switch
                    {
                        0 => "待选择程序",
                        1 => "所选程序正在运行",
                        _ => $"所选 {count} 个程序中至少有一个正在运行"
                    };
                case ExternalDisplayCapabilities.Active:
                    return invocation.Parameters.GetValueOrDefault("state") switch
                    {
                        "external" => "有外接显示器参与显示",
                        "internal-only" => "仅内置显示器参与显示",
                        _ => "外接显示器条件待确认"
                    };
                case DisplayCountCapabilities.Count:
                    var comparison = invocation.Parameters.GetValueOrDefault("comparison") switch
                    {
                        "at-least" => "至少", "exact" => "恰好", _ => null
                    };
                    return comparison is not null && Number(invocation, "count", 16) is > 0 and var displays
                        ? $"逻辑显示器数量{comparison}为 {displays} 个" : "显示器数量条件待确认";
                case DailyTimeCapabilities.Due:
                    var daily = DailyTimeCapabilities.Validate(invocation);
                    return $"{Days(daily.Days)} {daily.Hour:00}:{daily.Minute:00}";
                case MonthlyTimeCapabilities.Due:
                    var month = MonthlyTimeCapabilities.Validate(invocation);
                    return $"每月 {month.Dates.Replace("last", "最后一天")} 的 {month.Hour:00}:{month.Minute:00}";
                case OnceTimeCapabilities.Due:
                    return OnceTimeCapabilities.Validate(invocation).Local.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
                case IntervalCapabilities.Elapsed:
                    return $"每隔 {IntervalCapabilities.Validate(invocation)} 分钟";
                case WindowedIntervalCapabilities.Due:
                    var interval = WindowedIntervalCapabilities.Validate(invocation);
                    return $"{Window(new(interval.StartMinute, interval.EndMinute, interval.Days))} 内每隔 {interval.Minutes} 分钟";
                case WindowOnceCapabilities.Due:
                    var once = WindowOnceCapabilities.Validate(invocation);
                    return $"{Window(new(once.StartMinute, once.EndMinute, once.Days))} 内一次" +
                        (once.MaxRetries == 0 ? "" : $"（明确失败最多重试 {once.MaxRetries} 次）");
                default:
                    return $"“{type.Name}”" + Parameters(type, invocation);
            }
        }
        catch (ArgumentException) { return "定时参数待补齐"; }
    }

    private static string Parameters(TaskCapability type, TaskInvocation invocation)
    {
        var parts = new List<string>();
        foreach (var field in type.Fields)
        {
            var value = invocation.Parameters.GetValueOrDefault(field.Id);
            if (string.IsNullOrWhiteSpace(value))
            {
                if (field.Required) parts.Add("待填写" + field.Label);
                continue;
            }
            if (field.Kind is TaskFieldKind.ProcessSelection or TaskFieldKind.ExecutableSelection or TaskFieldKind.TraySelection)
                parts.Add(CountTargets(value) + " 个程序");
            else if (type.Id == OutputVolumeCapabilities.Set && field.Id == OutputVolumeCapabilities.Field)
                parts.Add(OutputVolumeCapabilities.IsKey(value) ? "仅限所选设备" : "需重新选择设备");
            else if (field.Kind == TaskFieldKind.Resource && !field.Choices.Any(c => c.Value == value)) parts.Add("目标未确认");
            else if (field.Kind == TaskFieldKind.Choice && field.Group is null)
                parts.Add(field.Choices.FirstOrDefault(c => c.Value == value)?.Label ?? "选项未确认");
            else if (field is { Kind: TaskFieldKind.Number, Id: "percent" } &&
                invocation.Parameters.GetValueOrDefault("operation") is null or "volume")
                parts.Add(Number(invocation, field.Id, 100) is { } percent ? $"{percent}%" : "百分比待确认");
        }
        return parts.Count == 0 ? "" : "（" + string.Join("，", parts) + "）";
    }

    private static int CountTargets(string value) =>
        value.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Distinct(StringComparer.OrdinalIgnoreCase).Count();

    private static decimal? DelaySeconds(TaskInvocation invocation)
    {
        // These command compilers accept fractional seconds. Restorable variants and
        // other commands use integer seconds even when the UI field looks identical.
        if (invocation.CapabilityId is "program.start" or "program.close" or WindowCapabilities.Close
            or WindowCapabilities.State or WindowMonitorCapabilities.Move or TrayCapabilities.Hide or TrayCapabilities.Show)
            return decimal.TryParse(invocation.Parameters.GetValueOrDefault("delaySeconds"), NumberStyles.AllowDecimalPoint,
                CultureInfo.InvariantCulture, out var seconds) && seconds is >= 0 and <= 86400 ? seconds : null;
        return Number(invocation, "delaySeconds", 86400);
    }

    private static int? Number(TaskInvocation invocation, string key, int maximum) =>
        int.TryParse(invocation.Parameters.GetValueOrDefault(key), NumberStyles.None, CultureInfo.InvariantCulture, out var value)
            && value >= 0 && value <= maximum ? value : null;

    private static string Days(int mask) => mask switch
    {
        127 => "每天", 62 => "周一至周五", 65 => "周六和周日",
        _ => string.Join("、", Enumerable.Range(1, 7).Select(i => i % 7).Where(day => (mask & (1 << day)) != 0)
            .Select(day => "周" + "日一二三四五六"[day]))
    };

    private static string? Window(WeeklyTimeWindow window)
    {
        try { window.Validate(); }
        catch (ArgumentException) { return null; }
        static string Clock(int minute) => $"{minute / 60:00}:{minute % 60:00}";
        return $"{Days(window.Days)} {Clock(window.StartMinute)} 至{(window.EndMinute < window.StartMinute ? "次日" : "")} {Clock(window.EndMinute)}";
    }
}
