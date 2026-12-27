using System.Collections.Immutable;
using Axiom.Contracts;
using Axiom.Domain;
using Axiom.Engine;
using Axiom.Infrastructure;

namespace Axiom.ServiceHost;

internal interface IRuleStatusSource
{
    Task<RuleStatus?> ReadRuleStatusAsync(string id, CancellationToken token);
}

// All mutations and reads after initialization run under the runtime's status gate.
// Unavailable rows stay visible for repair, but cannot enter the execution set.
[System.Runtime.Versioning.SupportedOSPlatform("windows")]
internal sealed class PluginTaskReader(EngineHost engine, RuntimeClock clock,
    ImmutableArray<TaskCapability> catalog, ImmutableArray<TaskCombination> combinations)
{
    private readonly Dictionary<string, AutomationTask> unavailable = [];
    private readonly Dictionary<string, string?> pauses = [];
    private string state = "等待条件", reason = "程序任务等待下一次状态变化。";
    private DateTimeOffset at = DateTimeOffset.MinValue;
    internal AutomationTask[] Active { get; private set; } = [];

    internal void Initialize(AutomationTask[] tasks) => Active = tasks;
    internal void Isolate(AutomationTask task) => unavailable.Add(task.Id, task);
    internal void FinishInitialization() => Active = [.. Active.Where(t => !unavailable.ContainsKey(t.Id))];
    internal void Saved(AutomationTask task)
    {
        unavailable.Remove(task.Id);
        Active = [.. Active.Where(t => t.Id != task.Id), task];
    }
    internal void Deleted(string id)
    {
        unavailable.Remove(id); pauses.Remove(id);
        Active = [.. Active.Where(t => t.Id != id)];
    }
    internal string? Title(string id) => Active.FirstOrDefault(t => t.Id == id)?.Title ?? unavailable.GetValueOrDefault(id)?.Title;
    internal void SetPause(string id, string? pause) => pauses[id] = pause;
    internal string? Pause(string id) => pauses.GetValueOrDefault(id);
    internal void Record(string title, string detail, DateTimeOffset now)
    {
        state = title; reason = ActivityText.Summary(detail); at = now;
    }
    private static bool Visible(AutomationTask task) =>
        !PluginTaskRuntime.IsTrayToolTask(task) && !PluginTaskRuntime.IsWheelToolTask(task);
    internal ImmutableArray<TaskRunStatus> RunStates() =>
        [.. Active.Where(Visible).Select(t => new TaskRunStatus(t.Id, !t.Paused && Pause(t.Id) is not null, t.Paused ? null : Pause(t.Id))),
         .. unavailable.Values.Select(t => new TaskRunStatus(t.Id, !t.Paused, "任务暂不可用，原配置已保留。请检查检测和动作设置，或删除此任务。"))];
    internal AutomationSnapshot Snapshot(bool available, ResourceKey[] watching, ResourceKey gameKey,
        IReadOnlyDictionary<ResourceKey, string> reasons)
    {
        var observations = engine.ReadSnapshot().States.Where(p => watching.Contains(p.Key) || p.Key == gameKey)
            .Select(p => TaskObservationPresentation.Describe(p.Value.Observation, reasons.GetValueOrDefault(p.Key), Active));
        return new([.. Active.Where(Visible), .. unavailable.Values], catalog, combinations, available, state, reason, at,
            [.. observations, .. Active.Where(t => t.TimeWindow is not null).Select(TimeWindow)],
            CompositeDetectionVersion: 1, RunConditionsVersion: 1, RunStates: RunStates());
    }
    private TaskObservation TimeWindow(AutomationTask task) => new(task.Title + " · 时间限制",
        task.Paused ? "已暂停" : engine.GetRuleEvaluation(task.Id).Reason.StartsWith("OutsideTimeWindow", StringComparison.Ordinal)
            ? "上次触发已跳过：不在允许时段，进入时段不会补执行。"
            : task.TimeWindow!.Contains(clock.UtcNow, clock.LocalTimeZone) ? "读取时在允许时段；等待新的条件边沿。" : "读取时在时段外；新的触发将跳过。", task.Id);

    internal RuleConditionReport? Conditions(string id, long version)
    {
        var task = Active.SingleOrDefault(t => t.Id == id && t.Version == version && Visible(t));
        if (task?.DetectionExpression is not { } expression || engine.InspectConditions(id, version) is not { } reading)
            return null;
        return RuleStatusPresentation.Conditions(expression, reading, catalog);
    }

    internal RuleStatus? Status(string id, ResourceScope scope, IReadOnlyDictionary<ResourceKey, string> reasons,
        Func<AutomationTask, bool, string> followStatus)
    {
        if (unavailable.TryGetValue(id, out var old))
            return new(old.Version, clock.UtcNow, "检测或动作暂不可用", "已保留配置，请检查规则设置。");
        var task = Active.SingleOrDefault(t => t.Id == id && Visible(t));
        if (task is null) return null;
        var view = engine.ReadRuleExecution(id);
        var follow = task.Action.CapabilityId == ConditionRestoreCapabilities.TrayVisibility &&
            task.Action.Parameters.GetValueOrDefault("followCondition") == "true";
        var status = RuleStatusPresentation.Describe(view, task.Version, clock.UtcNow,
            follow ? followStatus(task, view?.Value == TruthValue.True) : null);
        if (view is { Value: TruthValue.False, Condition: ConditionKind.Event } && view.Version == task.Version &&
            task.Detection.CapabilityId == HotkeyCapabilities.Pressed && HotkeyCapabilities.RequiresStream(task.Detection) &&
            reasons.GetValueOrDefault(new(HotkeyCapabilities.Pressed, HotkeyCapabilities.DetectionResource(task.Detection), scope)) == HotkeyCapabilities.WaitingForStream)
            return status with { Detection = HotkeyCapabilities.WaitingForStream };
        return status;
    }
}

internal static class RuleStatusPresentation
{
    // A public leaf may compile to several engine nodes (e.g. several programs).
    // Keep only the result at the corresponding subtree root, never the configured targets.
    internal static RuleConditionReport Conditions(TaskDetectionExpression expression, RuleConditionReading reading,
        ImmutableArray<TaskCapability> catalog)
    {
        TaskDetectionExpressions.Validate(expression);
        var rows = new List<RuleConditionRow>();
        var leaf = 0;
        Visit(expression, reading.Root, 0);
        return new(Describe(reading.Execution, reading.Execution.Version, reading.AtUtc), reading.InsideWindow, reading.Follow, [.. rows]);

        void Visit(TaskDetectionExpression node, ConditionReading value, int depth)
        {
            if (node.Invocation is { } invocation)
            {
                var descriptor = catalog.FirstOrDefault(c => c.Kind == TaskCapabilityKind.Detection &&
                    c.Id == invocation.CapabilityId && c.SchemaVersion == invocation.SchemaVersion);
                var name = descriptor?.Name is { Length: > 0 and <= 120 } label ? label : "检测条件";
                var reason = value.Value switch
                {
                    TruthValue.False => "未满足设定条件",
                    TruthValue.Unknown when value.InputQuality == StateQuality.Unavailable => "检测不可用",
                    TruthValue.Unknown when value.InputQuality == StateQuality.Stale => "检测数据已过期",
                    TruthValue.Unknown => "暂无有效的检测结果",
                    _ => null
                };
                rows.Add(new(depth, $"条件 {++leaf} · {name}", value.Value, reason));
                return;
            }
            var title = (node.Kind, value.Kind) switch
            {
                ("all", ConditionKind.All) => "全部满足",
                ("any", ConditionKind.Any) => "任一满足",
                ("not", ConditionKind.Not) => "取反",
                _ => throw new InvalidDataException("组合条件结构已变化。")
            };
            if (node.Children.Length != value.Children.Length) throw new InvalidDataException("组合条件数量已变化。");
            rows.Add(new(depth, title, value.Value, null));
            for (var i = 0; i < node.Children.Length; i++) Visit(node.Children[i], value.Children[i], depth + 1);
        }
    }

    internal static RuleStatus Describe(RuleExecutionView? view, long version, DateTimeOffset now, string? followStatus = null)
    {
        if (view is null || view.Version != version)
            return new(version, now, "当前版本暂无检测结果", "尚未取得当前版本的执行状态。");
        var detection = (view.Condition, view.Value) switch
        {
            _ when view.EvaluationReason is "Debounce" or "MinimumDuration" => "条件仍在确认",
            (ConditionKind.Event, TruthValue.True) => "已收到事件",
            (ConditionKind.Event, TruthValue.False) => "等待事件",
            (_, TruthValue.True) => "条件成立",
            (_, TruthValue.False) => "条件不成立",
            _ => "条件未知"
        };
        var block = view.EvaluationReason.Split(';')[0] switch
        {
            "Disabled" => "规则已暂停",
            "PausedInLightweight" => "轻量模式下暂停",
            "AwaitingAutomaticResumeSnapshot" or "AwaitingResumeSnapshot" => "恢复后等待新快照",
            "InputStale" => "检测数据已过期",
            "CapabilityUnavailable" or "CapabilityContractChanged" or "ActionUnauthorized" => "动作不可用或未获授权",
            "InputUnavailableOrUnauthorized" or "InputCapabilityContractChanged" or "DependencyUnavailableOrUnauthorized" => "检测或依赖不可用",
            "OutsideTimeWindow" => "触发时不在允许时段，已跳过",
            "Cooldown" => "冷却期间的触发已跳过",
            "Busy" => "忙碌期间的触发已跳过",
            "Debounce" or "MinimumDuration" => "等待条件持续足够长的时间",
            _ when view.AutomaticPause is "主屏HDR状态未知，等待系统通知。" or "等待主屏HDR开启。" or "等待主屏HDR关闭。" or "不在允许运行时段。" =>
                "已自动暂停，" + view.AutomaticPause.TrimEnd('。'),
            _ when view.AutomaticPause is not null => "运行条件限制，已自动暂停",
            _ => null
        };
        var execution = view switch
        {
            { OwnWork: DecisionStatus.Running } => "动作执行中",
            { OwnWork: DecisionStatus.Queued } => "动作已排队",
            { OwnWork: DecisionStatus.Unknown } => "动作超时，结果未知",
            _ when block is not null => null,
            { Value: TruthValue.Unknown } => "等待有效检测结果",
            { HasTarget: false, Value: TruthValue.False } => "等待条件成立",
            { ResourceStatus: DecisionStatus.Overridden } => "资源已由手动设置接管",
            { Winner: true, ResourceStatus: DecisionStatus.Conflict } => "同优先级规则目标冲突",
            { HasTarget: true, Winner: false } => "当前目标未被选中",
            { ResourceStatus: DecisionStatus.Blocked, ResourceReason: "MinimumApplyInterval" } => "尚未达到最短执行间隔",
            { ResourceStatus: DecisionStatus.Blocked, ResourceReason: "CappedBackoff" } => "资源暂缓重试",
            { ResourceStatus: DecisionStatus.Blocked, ResourceReason: "QueueCapacityExceeded; request not accepted" } => "执行队列已满",
            { ResourceStatus: DecisionStatus.Blocked } => "资源暂不可用",
            { ResourceStatus: DecisionStatus.AwaitingObservation } => "等待新的资源状态",
            { ResourceStatus: DecisionStatus.Running or DecisionStatus.Queued } => "资源正被其他操作占用",
            { Action: RuleActionKind.Command } => "等待下一次触发",
            { ResourceStatus: DecisionStatus.Confirmed, ResourceReason: "Observed target satisfied" } => followStatus ?? "已检测到目标状态",
            _ => "目标状态待确认"
        };
        if (view.HasTarget && view.Value == TruthValue.False) detection += "，采用另一侧目标";
        return new(version, now, detection, string.Join("，", new[] { block, execution }.OfType<string>()));
    }
}
