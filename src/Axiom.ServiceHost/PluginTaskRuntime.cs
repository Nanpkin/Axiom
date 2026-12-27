using System.Collections.Immutable;
using System.Diagnostics;
using System.IO.Pipes;
using System.Text.Json;
using Axiom.Contracts;
using Axiom.Domain;
using Axiom.Engine;
using Axiom.Infrastructure;

namespace Axiom.ServiceHost;

// Shared runtime for explicitly registered plugins: no per-capability storage or pipe branches.
[System.Runtime.Versioning.SupportedOSPlatform("windows")]
internal sealed partial class PluginTaskRuntime : IAutomationTaskBackend, IRuleStatusSource, ICapabilityExecutor, ILeasedDesiredExecutor, IAuthorizationPolicy, ICommandIdSource, IAutomationRuntimeLifetime, IAsyncDisposable
{
    private readonly EngineHost engine;
    private readonly DeadlineScheduler scheduler;
    private readonly SqliteAutomationTaskStore database;
    private readonly EngineHost activity;
    private readonly string sid;
    private readonly ResourceScope scope;
    private readonly AutomationTaskCompiler compiler = new(supportsCompositeDetection: true, supportsRunConditions: true);
    private readonly RuntimeClock clock;
    private readonly SemaphoreSlim gate = new(1, 1);
    private readonly ImmutableDictionary<string, CapabilityBinding> bindings;
    private readonly Func<uint>? bootIdentity;
    private ImmutableDictionary<string, long> startupTasks = ImmutableDictionary<string, long>.Empty;
    private readonly HashSet<string> firedStartupTasks = [];
    private bool startupDispatched;
    private bool? firstBoot;
    private readonly PluginTaskReader reader;
    private AutomationTask[] tasks => reader.Active;
    private CancellationTokenSource? watchCancel;
    private Task? watcher;
    private ResourceKey[] watching = [];
    private string? lastWatchError;
    private readonly Dictionary<ResourceKey, string> observationReasons = [];
    private volatile bool connected;
    private bool DetectionAvailable => watching.Length == 0 || connected &&
        (firstBoot is not null || !tasks.Any(t => !t.Paused && t.Detection.CapabilityId == AxiomStartupPlugin.CapabilityId && t.Detection.Parameters["frequency"] == "firstBoot"));
    private volatile bool stopping;
    private readonly object statusGate = new();
    public ImmutableArray<TaskCombination> Combinations { get; }
    public bool SupportsCompositeDetection => true;
    public PluginTaskRuntime(IEnumerable<IAutomationPlugin> plugins, SqliteAutomationTaskStore database, string sid, EngineHost activity, Func<uint>? bootIdentity = null, TimeProvider? windowTime = null,
        Func<Action<bool?>, CancellationToken, Task>? observeRunHdr = null)
    {
        this.database = database; this.sid = sid; this.activity = activity; this.bootIdentity = bootIdentity; this.windowTime = windowTime ?? TimeProvider.System;
        this.observeRunHdr = observeRunHdr;
        scope = ResourceScope.Session(sid, Process.GetCurrentProcess().SessionId);
        var modules = plugins.ToArray();
        if (modules.Select(p => p.Id).Distinct().Count() != modules.Length) throw new ArgumentException("插件重复注册。");
        foreach (var detection in modules.SelectMany(p => p.Detections).DistinctBy(d => d.Descriptor.Id)) compiler.Register(detection);
        foreach (var action in modules.SelectMany(p => p.Actions)) compiler.Register(action);
        Combinations = [.. modules.SelectMany(p => p.Combinations)];
        foreach (var combination in Combinations) compiler.RegisterCombination(combination);
        bindings = modules.SelectMany(p => p.Bindings).Append(WheelBinding()).DistinctBy(b => b.Descriptor.Id).ToImmutableDictionary(b => b.Descriptor.Id);
        if (Combinations.Distinct().Count() != Combinations.Length || bindings.Values.Any(b => b.Descriptor.DesiredState && b.Descriptor.Id != KeepAwakeCapabilities.Hold && !RestorableSettingInvocations.IsRestorable(b.Descriptor.Id) ||
            b.Descriptor.Command && (b.Descriptor.Parameters != TaskInvocationCommands.Schema || b.ParametersKind != ScalarKind.Text)))
            throw new ArgumentException("插件组合重复，或未采用当前会话命令/保持唤醒/可恢复设置租约contract。");
        clock = new RuntimeClock(TimeProvider.System); scheduler = new(clock); engine = new(clock, scheduler, this); engine.Start();
        reader = new(engine, clock, [.. compiler.Catalog.Where(c => c.Id != TrayTool.Trigger)],
            [.. Combinations.Where(c => c.DetectionId != TrayTool.Trigger)]);
        engine.ConfigureAutomation(this, this);
        foreach (var binding in bindings.Values) engine.RegisterCapability(binding);
    }
    public async Task InitializeAsync()
    {
        reader.Initialize(await database.ListAsync());
        InitializeGameMode();
        RestoreBrightnessWheelOverride();
        foreach (var task in tasks.Where(t => !IsWheelToolTask(t)))
        {
            try
            {
                RequireSupportedTask(task);
                if (FollowsTray(task)) CheckTrayOwnership(task);
                SetTaskRule(task);
            }
            catch (ArgumentException error)
            {
                if (!IsTrayToolTask(task)) reader.Isolate(task);
                Record("任务暂不可用", error.Message, ActivityLevel.Warning, task.Title, [new(task.Id, task.Version)]);
            }
        }
        reader.FinishInitialization();
        startupTasks = tasks.Where(t => !t.Paused && t.Detection.CapabilityId is AxiomStartupPlugin.CapabilityId or TrayTool.Trigger).ToImmutableDictionary(t => t.Id, t => t.Version);
        if (bindings.ContainsKey(AxiomStartupPlugin.CapabilityId))
        {
            try { firstBoot = await database.ClaimBootStartAsync((bootIdentity ?? WindowsBootIdentity.Read)()); }
            catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or System.Security.SecurityException or Microsoft.Data.Sqlite.SqliteException)
            { Record("首次启动状态未确认", error.Message + " 首次启动任务不会执行；每次启动任务仍可执行。", ActivityLevel.Warning); }
        }
        // Every supported rule can await independently: an async worker owns no waiting thread.
        // Match the persisted task limit, while retaining resource/capability single-flight fences.
        engine.StartExecution(new(concurrency: AutomationTaskLimits.MaximumTasks, maximumAttempts: 1));
        startupDispatched = engine.GetObservationPlan().References.Count == 0;
        await RefreshObservationAsync();
        await RefreshTrayMonitorAsync(tasks.SingleOrDefault(IsTrayToolTask), default);
        StartWheelMonitor();
        runMonitor = MonitorRunConditionsAsync(runLifetime.Token);
    }
    public AuthorizationDecision Authorize(string principal, ResourceKey key, CapabilityOperation operation) => new(
        principal == sid && key.Scope == scope && bindings.TryGetValue(key.CapabilityId, out var b) &&
        (operation == CapabilityOperation.Observe && b.Descriptor.Observe || operation == CapabilityOperation.ExecuteCommand && b.Descriptor.Command ||
            operation == CapabilityOperation.ApplyDesired && (b.Descriptor.Id == KeepAwakeCapabilities.Hold || RestorableSettingInvocations.IsRestorable(b.Descriptor.Id)) && b.Descriptor.DesiredState ||
            operation is CapabilityOperation.Override or CapabilityOperation.ReleaseOverride && (IsBrightness(key.CapabilityId) || key.CapabilityId == BrightnessWheelTool.Command)),
        "same-user-session registered plugin");
    public Guid NextId() => Guid.NewGuid();
    public ValueTask<Outcome> ApplyDesiredAsync(DesiredState desired, CancellationToken token) =>
        RestorableSettingInvocations.IsRestorable(desired.Key.CapabilityId) ? ApplyRestorableAsync(desired, token) : ApplyKeepAwakeAsync(desired, token);
    public async ValueTask<Outcome> ExecuteCommandAsync(Command command, CancellationToken token)
    {
        var attempts = new List<WindowAttempt>(); var sendStarted = false;
        string? subject;
        lock (statusGate) subject = string.Join("、", command.Origins.Select(origin =>
            tasks.SingleOrDefault(t => t.Id == origin.RuleId && t.Version == origin.RuleVersion)?.Title).OfType<string>().Distinct());
        if (subject.Length == 0) subject = null;
        var origins = ActivityRules(command.Origins);
        void RecordCommand(string title, string detail, ActivityLevel level) => Record(title, detail, level, subject, origins);
        try
        {
            if (stopping || !Authorize(command.Principal, command.Key, CapabilityOperation.ExecuteCommand).Allowed || command.Arguments.Text is null)
                return new(OutcomeStatus.Rejected, "程序命令权限不匹配。", command.CommandId);
            var invocation = JsonSerializer.Deserialize<TaskInvocation>(command.Arguments.Text) ?? throw new InvalidDataException("能力参数无效。");
            if (invocation.CapabilityId == BrightnessWheelTool.Command && command.Key == WheelKey)
                return await ExecuteWheelCommandAsync(command, invocation, token);
            if (wheelTakenOver && IsBrightness(invocation.CapabilityId)) throw new UnauthorizedAccessException("亮度已由滚轮手动接管；请在工具箱恢复自动亮度。");
            var compiled = compiler.Catalog.Single(c => c.Kind == TaskCapabilityKind.Action && c.Id == invocation.CapabilityId);
            AutomationTaskCompiler.ValidateInvocation(invocation, compiled);
            if (invocation.CapabilityId != command.Key.CapabilityId) throw new InvalidDataException("能力参数与命令不匹配。");
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token); timeout.CancelAfter(command.Deadline - DateTimeOffset.UtcNow);
            if (!await BeginWindowAttemptsAsync(command, attempts, timeout.Token))
            {
                const string skipped = "本次请求没有符合当前任务版本和执行条件的来源，动作未发出。";
                RecordCommand("动作已跳过", skipped, ActivityLevel.Information);
                return new(OutcomeStatus.Rejected, skipped, command.CommandId);
            }
            ValidateWindowAttemptsBeforeSend(attempts, timeout.Token);
            if (invocation.CapabilityId == HostsCapabilities.Update)
            {
                if (command.Key.ResourceId != "system-hosts") throw new UnauthorizedAccessException("Hosts资源不匹配。");
                var hostsResult = await ExecuteHostsAsync(invocation, command.CommandId, timeout.Token, () =>
                {
                    ValidateWindowAttemptsBeforeSend(attempts, timeout.Token);
                    sendStarted = true;
                });
                await CompleteWindowAttemptsAsync(attempts, hostsResult.Status);
                RecordCommand(hostsResult.Status == OutcomeStatus.Succeeded ? "定时Hosts已完成" : "定时Hosts未完成", hostsResult.Reason,
                    hostsResult.Status == OutcomeStatus.Succeeded ? ActivityLevel.Success : ActivityLevel.Warning);
                return hostsResult;
            }
            using var pipe = Client(); await pipe.ConnectForUserAsync(2000, timeout.Token);
            ValidateWindowAttemptsBeforeSend(attempts, timeout.Token);
            // The durable attempt exists before the first possible side effect. Any failure
            // from beginning this write onward is uncertain unless a valid final receipt arrives.
            var id = Guid.NewGuid().ToString("N");
            sendStarted = true;
            await ProviderProtocol.WriteAsync(pipe, new(1, "invoke", id, command.Deadline, Invocation: invocation, CommandId: command.CommandId), timeout.Token);
            var response = await ProviderProtocol.ReadAsync(pipe, timeout.Token);
            if (response.Version != 1 || response.Type != "result" || response.RequestId != id || response.CommandId != command.CommandId ||
                response.Status is not (OutcomeStatus.Succeeded or OutcomeStatus.Failed or OutcomeStatus.Rejected) &&
                    !(invocation.CapabilityId == TrayCapabilities.Hide && response.Status == OutcomeStatus.Unknown) ||
                string.IsNullOrWhiteSpace(response.Reason))
                throw new InvalidDataException("Provider 回执无效。");
            await CompleteWindowAttemptsAsync(attempts, response.Status.Value);
            if (response.Status == OutcomeStatus.Unknown)
                RecordCommand("托盘隐藏未确认", response.Reason, ActivityLevel.Warning);
            else RecordCommand(invocation.CapabilityId is TrayCapabilities.Hide or TrayCapabilities.Show
                ? response.Status == OutcomeStatus.Succeeded ? "托盘检查完成" : "托盘处理未完成"
                : response.Status == OutcomeStatus.Succeeded ? "自动化动作已完成" : "自动化动作未完成", response.Reason,
                response.Status == OutcomeStatus.Succeeded ? ActivityLevel.Success : ActivityLevel.Error);
            return TrayOutcome(command, new(response.Status.Value, response.Reason, command.CommandId));
        }
        catch (Exception error) when (error is not (OutOfMemoryException or StackOverflowException))
        {
            try
            {
                if (!sendStarted && error is OperationCanceledException)
                    foreach (var attempt in attempts)
                        await database.AbandonUnsentWindowOnceAttemptAsync(attempt.TaskId, attempt.Date, attempt.AttemptId, windowTime.GetUtcNow());
                else await CompleteWindowAttemptsAsync(attempts, sendStarted ? OutcomeStatus.Unknown : OutcomeStatus.Rejected);
            }
            catch (Exception persistence) when (persistence is not (OutOfMemoryException or StackOverflowException))
            { RecordCommand("时段执行记录未确认", persistence.Message + " 为避免重复操作，不会自动重发。", ActivityLevel.Warning); }
            var message = sendStarted ? error is OperationCanceledException ? "动作已取消或通信超时；无法确认程序是否已执行，不会自动重试。" : error.Message
                : error is OperationCanceledException ? "动作尚未发出，已取消；未消耗本时段的执行或重试次数。" : "动作尚未发出：" + error.Message + " 将按任务的失败重试设置处理。";
            RecordCommand("自动化动作未确认", message, ActivityLevel.Warning);
            return TrayOutcome(command, new(sendStarted ? OutcomeStatus.Unknown : OutcomeStatus.Rejected, message, command.CommandId));
        }
    }
    private bool IsSupportedTask(AutomationTask task)
    {
        try
        {
            compiler.Validate(task);
            return TaskDetectionExpressions.ValidateTask(task).All(leaf => Combinations.Contains(new(leaf.CapabilityId, task.Action.CapabilityId)));
        }
        catch (ArgumentException) { return false; }
    }
    private void RequireSupportedTask(AutomationTask task)
    {
        if (!IsSupportedTask(task)) throw new ArgumentException("插件不支持所有条件与同一动作的组合。");
    }
    public Task<AutomationTask> SaveAsync(AutomationTask task, CancellationToken token)
    {
        if (task.Id == TrayTool.TaskId || task.Detection.CapabilityId == TrayTool.Trigger || task.Id == BrightnessWheelTool.TaskId || task.Detection.CapabilityId == BrightnessWheelTool.Trigger) throw new InvalidOperationException("请在工具箱中管理此工具。");
        return SaveTaskAsync(task, token);
    }
    private async Task<AutomationTask> SaveTaskAsync(AutomationTask task, CancellationToken token)
    {
        RequireSupportedTask(task);
        _ = compiler.Compile(task, sid, scope);
        await gate.WaitAsync(token);
        try
        {
            if (stopping) throw new InvalidOperationException("后台正在停止，请重新打开 Axiom。");
            CheckTrayOwnership(task);
            var candidate = tasks.Where(t => t.Id != task.Id).Append(task).Where(t => !t.Paused && IsSupportedTask(t))
                .SelectMany(t => { var rule = compiler.Compile(t, sid, scope); return rule.Condition.Dependencies.Append(rule.Action.Key).Where(k => bindings[k.CapabilityId].Descriptor.Observe); }).Concat(GameProcessKeys()).Distinct().Count();
            if (candidate > 128) throw new ArgumentException("启用的插件任务最多检测 128 个资源。");
            var saved = await database.SaveAsync(task, token);
            lock (statusGate)
            { SetTaskRule(saved); reader.Saved(saved); PublishRunStates(); }
            WakeRunConditions();
            await RefreshObservationAsync();
            await RefreshWindowTaskAsync(saved, token);
            Record(saved.Paused ? "任务已暂停" : "任务已保存", saved.Title, ActivityLevel.Success, saved.Title, [new(saved.Id, saved.Version)]);
            return saved;
        }
        finally { gate.Release(); }
    }
    public async Task DeleteAsync(string id, long expectedVersion, CancellationToken token)
    {
        if (id is TrayTool.TaskId or BrightnessWheelTool.TaskId) throw new InvalidOperationException("请在工具箱中管理此工具。");
        await gate.WaitAsync(token);
        try
        {
            var deletedTitle = reader.Title(id);
            await database.DeleteAsync(id, expectedVersion, token);
            lock (statusGate) { engine.RemoveRule(id); reader.Deleted(id); PublishRunStates(); }
            WakeRunConditions();
            await RefreshObservationAsync(); Record("任务已删除", "尚未执行的动作已取消。", ActivityLevel.Success, deletedTitle, [new(id, expectedVersion)]);
        }
        finally { gate.Release(); }
    }
    public async Task<AutomationSnapshot> ReadAsync(CancellationToken token)
    {
        await gate.WaitAsync(token);
        try
        {
            lock (statusGate) return reader.Snapshot(DetectionAvailable, watching, GameKey, observationReasons);
        }
        finally { gate.Release(); }
    }
    public Task<RuleStatus?> ReadRuleStatusAsync(string id, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        lock (statusGate) return Task.FromResult(reader.Status(id, scope, observationReasons, TrayFollowStatus));
    }
    internal RuleConditionReport? ReadRuleConditions(string id, long version, CancellationToken token)
    {
        lock (statusGate)
        {
            token.ThrowIfCancellationRequested();
            return reader.Conditions(id, version);
        }
    }
    private async Task RefreshObservationAsync(bool freshBaseline = false)
    {
        var plan = engine.GetObservationPlan(); var resources = plan.References.Keys.Where(k => k.CapabilityId != GameModeCapabilities.State).Concat(GameProcessKeys()).Distinct().ToArray();
        if (!freshBaseline && watching.ToHashSet().SetEquals(resources))
        {
            if (connected || resources.Length == 0) engine.AcknowledgeObservationPlan(plan.Version, plan.References.Keys, guarantees: plan.Requirements);
            return;
        }
        if (watchCancel is not null)
        {
            lock (statusGate)
                if (!freshBaseline && !stopping && startupInput is { } input &&
                    input.Keys.ToHashSet().SetEquals(resources.Where(k => k.CapabilityId == AxiomStartupPlugin.CapabilityId)))
                {
                    // A local startup condition stays true while unrelated Agent demand changes.
                    // Keep its source epoch/sequence so pending startup commands are not withdrawn.
                    input.PreserveOnRebind = true; input.Ready = false;
                }
            watchCancel.Cancel(); if (watcher is not null) await watcher; watchCancel.Dispose();
            watchCancel = null; watcher = null;
        }
        lock (statusGate) { watching = resources; connected = false; PublishRunStates(); }
        lock (statusGate) foreach (var key in observationReasons.Keys.Where(k => !resources.Contains(k)).ToArray()) observationReasons.Remove(key);
        if (resources.Length == 0) { engine.AcknowledgeObservationPlan(plan.Version, plan.References.Keys, guarantees: plan.Requirements); return; }
        watchCancel = new(); watcher = WatchAsync(resources, watchCancel.Token);
    }
    private NamedPipeClientStream Client() => LocalUserPipe.Create(ProviderProtocol.PipeName(sid));
    internal static async Task<ProviderMessage> ReadInitialObservationAsync(Stream pipe, TimeSpan timeout, CancellationToken token)
    {
        // Allow the agent's 30s startup budget plus cleanup and error delivery. Quiet streams have no idle timeout.
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(timeout);
        try
        {
            var response = await ProviderProtocol.ReadAsync(pipe, deadline.Token);
            if (response.Type == "update") throw new InvalidDataException("检测更新缺少初始快照。");
            return response;
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        { throw new TimeoutException("等待会话程序初始检测快照超时。"); }
    }
    private async Task WatchAsync(ResourceKey[] held, CancellationToken token)
    {
        var keys = held.Where(k => bindings[k.CapabilityId].Descriptor.Observe && bindings[k.CapabilityId].Descriptor.Location == ExecutionLocation.SessionAgent).ToArray();
        var local = held.Where(k => k.CapabilityId == AxiomStartupPlugin.CapabilityId).ToArray();
        var wire = keys.Select(k => new ProviderResource(k.CapabilityId, k.ResourceId)).ToArray();
        var mapping = wire.Zip(keys).ToDictionary(p => p.First, p => p.Second);
        while (!token.IsCancellationRequested)
        {
            var source = keys.Length == 0 ? null : engine.RegisterSource("session-plugin-observation", keys);
            StartupInput? input; bool inherited;
            lock (statusGate)
            {
                inherited = startupInput is { PreserveOnRebind: true } retained && retained.Keys.ToHashSet().SetEquals(local);
                input = inherited ? startupInput : local.Length == 0 ? null : new StartupInput(engine.RegisterSource("host-startup", local), local);
                if (input is not null) input.PreserveOnRebind = false;
            }
            var startupSource = input?.Source;
            var currentWatch = BeginWindowWatch(source, keys, token);
            long expected = 0;
            try
            {
                if (startupSource is not null)
                    lock (statusGate)
                    {
                        startupInput = input;
                        if (!inherited) engine.ApplySnapshot(startupSource, input!.Sequence++, local.Select(StartupBaseline).ToArray());
                    }
                using var pipe = Client(); await pipe.ConnectForUserAsync(2000, token);
                var id = ProviderProtocol.LeaseProgressPrefix + Guid.NewGuid().ToString("N");
                await ProviderProtocol.WriteAsync(pipe, new(1, "observe", id, DateTimeOffset.UtcNow.AddSeconds(5), Resources: wire,
                    RequiredCapabilities: held.Where(k => bindings[k.CapabilityId].Descriptor.Location == ExecutionLocation.SessionAgent).Select(k => k.CapabilityId).Distinct().ToArray()), token);
                while (!token.IsCancellationRequested)
                {
                    var response = expected == 0 ? await ReadInitialObservationAsync(pipe, TimeSpan.FromSeconds(40), token)
                        : await ProviderProtocol.ReadAsync(pipe, token);
                    if (response.Type == "result") throw new InvalidDataException(response.Reason ?? "Provider 订阅失败。");
                    if (response.Version != 1 || response.RequestId != id || response.Sequence != expected++ || response.Samples is not { } samples ||
                        response.Type is not ("snapshot" or "update")) throw new InvalidDataException("Provider 检测流中断或缺失事件。");
                    if (samples.Any(s => !mapping.ContainsKey(s.Resource)) || samples.Select(s => s.Resource).Distinct().Count() != samples.Length)
                        throw new InvalidDataException("Provider 返回未请求的检测资源。");
                    if (samples.Any(s => s.Reason is { Length: > 300 })) throw new InvalidDataException("检测原因过长。");

                    // Publish only accepted frames, under the same statusGate as the engine mutation.
                    // A reason may change even if the measured value is unchanged.
                    void PublishReasons(UpdateResult result)
                    {
                        if (result.Status is not (UpdateStatus.Accepted or UpdateStatus.Unchanged))
                            throw new InvalidDataException("检测帧未被接收。");
                        HashSet<string>? processWarnings = null;
                        foreach (var sample in samples)
                        {
                            var key = mapping[sample.Resource];
                            if (sample.Quality != StateQuality.Known && !string.IsNullOrWhiteSpace(sample.Reason))
                            {
                                if (observationReasons.GetValueOrDefault(key) != sample.Reason)
                                {
                                    // One process notification failure can invalidate every watched
                                    // game. Keep each reason for status but log it once per frame.
                                    if (key.CapabilityId == "process.running")
                                    {
                                        if ((processWarnings ??= []).Add(sample.Reason))
                                            Record("检测暂不可用", "进程检测：" + sample.Reason, ActivityLevel.Warning);
                                    }
                                    else Record("检测暂不可用", (key.CapabilityId == ScreenContentCapabilities.Bright ? "主屏画面分析" : key.ResourceId) + "：" + sample.Reason, ActivityLevel.Warning);
                                }
                                observationReasons[key] = sample.Reason;
                            }
                            else if (key.CapabilityId == ConditionRestoreCapabilities.TrayVisibility && sample.Reason?.StartsWith("托盘跟随：", StringComparison.Ordinal) == true)
                            {
                                ObserveTrayFollow(key, sample);
                            }
                            else if (key.CapabilityId == HotkeyCapabilities.Pressed &&
                                key.ResourceId.StartsWith(HotkeyCapabilities.StreamPrefix, StringComparison.Ordinal) &&
                                sample.Reason == HotkeyCapabilities.WaitingForStream)
                                observationReasons[key] = HotkeyCapabilities.WaitingForStream;
                            else if (key.CapabilityId is OnceTimeCapabilities.Due or ScreenContentCapabilities.Bright && !string.IsNullOrWhiteSpace(sample.Reason)) observationReasons[key] = sample.Reason;
                            else observationReasons.Remove(key);
                        }
                    }

                    var observations = samples.Select(s => new Observation(mapping[s.Resource], s.Quality,
                        s.Quality == StateQuality.Known ? s.Boolean is { } b ? StateValue.From(new(s.SchemaId, s.SchemaVersion), b) :
                            s.Number is { } n ? StateValue.From(new(s.SchemaId, s.SchemaVersion), n) :
                            s.Text is { } t ? StateValue.From(new(s.SchemaId, s.SchemaVersion), t) : throw new InvalidDataException("检测值无效。") : null, DateTimeOffset.UtcNow)).ToArray();
                    if (response.Type == "snapshot")
                    {
                        if (observations.Length != keys.Length) throw new InvalidDataException("Provider 快照不完整。");
                        lock (statusGate)
                        {
                            token.ThrowIfCancellationRequested();
                            if (source is not null)
                                PublishReasons(engine.ApplySnapshot(source, currentWatch!.Sequence++, WindowSnapshot(currentWatch, observations)));
                            ObserveGameProcesses(observations, baseline: true);
                        }
                        // A live subscription can legitimately contain an unavailable individual resource.
                        // Keep unrelated rules working; Engine retains Unknown for that resource.
                        var plan = engine.GetObservationPlan();
                        var acknowledged = engine.AcknowledgeObservationPlan(plan.Version, plan.References.Keys, guarantees: plan.Requirements);
                        if (acknowledged)
                        {
                            token.ThrowIfCancellationRequested();
                            lock (statusGate)
                            {
                                if (input is not null) input.Ready = true;
                                if (!startupDispatched)
                                {
                                    startupDispatched = true;
                                    foreach (var key in local)
                                    {
                                        var task = tasks.SingleOrDefault(t => t.Id == key.ResourceId);
                                        if (task is null || task.Paused || !startupTasks.TryGetValue(task.Id, out var version) || version != task.Version) continue;
                                        if (task.Detection.Parameters["frequency"] == "firstBoot" && firstBoot != true)
                                        {
                                            if (firstBoot == false) Record("首次启动已跳过", "本次开机已启动过 Axiom 后台，等待下次开机。", ActivityLevel.Information, task.Title, [new(task.Id, task.Version)]);
                                            continue;
                                        }
                                        BeginTrayRun(task);
                                        firedStartupTasks.Add(task.Id);
                                        engine.Update(startupSource!, input!.Sequence++, new(key, StateQuality.Known, StateValue.From(new("axiom.bool", 1), true), DateTimeOffset.UtcNow));
                                        CheckTrayDecision(task);
                                        Record("启动条件已触发", task.Detection.Parameters["frequency"] == "firstBoot" ? "本次开机首次启动" : "Axiom 后台启动", ActivityLevel.Information, task.Title, [new(task.Id, task.Version)]);
                                    }
                                }
                            }
                        }
                        // Publish readiness after plan acknowledgement and startup dispatch.
                        // A concurrent refresh must not acknowledge this snapshot first and
                        // make the first connection silently skip eligible startup edges.
                        lastWatchError = null;
                        lock (statusGate) { connected = true; PublishRunStates(); }
                        if (acknowledged)
                        {
                            lock (statusGate) FlushTrayTrigger();
                            await RefreshKnownWindowTasksAsync(currentWatch, token);
                        }
                    }
                    else
                    {
                        if (!connected || observations.Length != 1) throw new InvalidDataException("检测事件无效。");
                        lock (statusGate)
                        {
                            token.ThrowIfCancellationRequested();
                            if (observations[0].Key.CapabilityId == WindowOnceCapabilities.Due && observations[0].Quality == StateQuality.Known)
                            {
                                var key = observations[0].Key;
                                var wasKnown = currentWatch!.ProviderKnown.Contains(key);
                                SetWindowProviderQuality(currentWatch, key, true);
                                if (!wasKnown)
                                    PublishReasons(engine.Update(source!, currentWatch.Sequence++, new(key, StateQuality.Known,
                                        StateValue.From(new("axiom.event-count", 1), currentWatch.Counters[key]), clock.UtcNow)));
                                OfferWindowOpportunity(currentWatch, key);
                            }
                            else
                            {
                                if (observations[0].Key.CapabilityId == WindowOnceCapabilities.Due)
                                    SetWindowProviderQuality(currentWatch!, observations[0].Key, false);
                                PublishReasons(engine.Update(source!, currentWatch!.Sequence++, observations[0]));
                            }
                            ObserveGameProcesses(observations, baseline: false);
                        }
                        if (observations[0].Key.CapabilityId == HotkeyCapabilities.Pressed && observations[0].Quality == StateQuality.Known)
                            Record("快捷键已按下", (samples[0].Reason ?? observations[0].Key.ResourceId), ActivityLevel.Information);
                        if (observations[0].Key.CapabilityId == SystemEventCapabilities.Event && observations[0].Quality == StateQuality.Known)
                            Record("系统通知已到达", TaskObservationPresentation.SystemEventName(observations[0].Key.ResourceId), ActivityLevel.Information);
                    }
                }
            }
            catch (Exception error) when (error is not (OutOfMemoryException or StackOverflowException))
            {
                if (!token.IsCancellationRequested && (connected || lastWatchError != error.Message))
                { lastWatchError = error.Message; Record("自动化检测中断", error.Message + " 尚未执行的动作已取消，后台会尝试重新连接。", ActivityLevel.Warning); }
            }
            finally
            {
                lock (statusGate)
                {
                    var preserve = input is { PreserveOnRebind: true } && token.IsCancellationRequested && !stopping;
                    if (!preserve)
                    {
                        if (ReferenceEquals(startupInput, input)) startupInput = null;
                        if (startupSource is not null) engine.ReleaseSource(startupSource);
                    }
                }
                lock (statusGate) { if (!token.IsCancellationRequested || stopping) { gameProcesses.Clear(); PublishGameMode(); } }
                EndWindowWatch(currentWatch);
                lock (statusGate)
                {
                    connected = false;
                    if (source is not null)
                    {
                        engine.ReleaseSource(source);
                        // A replacement source starts unknown even when it watches the same resources.
                        foreach (var key in keys) observationReasons.Remove(key);
                    }
                    PublishRunStates();
                }
            }
            try { await Task.Delay(TimeSpan.FromSeconds(5), token); } catch (OperationCanceledException) { break; }
        }
    }
    private Observation StartupBaseline(ResourceKey key)
    {
        var task = tasks.Single(t => t.Id == key.ResourceId);
        var unknown = task.Detection.Parameters["frequency"] == "firstBoot" && firstBoot is null;
        return new(key, unknown ? StateQuality.Unknown : StateQuality.Known,
            unknown ? null : StateValue.From(new("axiom.bool", 1), firedStartupTasks.Contains(task.Id)), DateTimeOffset.UtcNow);
    }
    private static ActivityRule[]? ActivityRules(ImmutableArray<CommandOrigin> origins) =>
        origins.IsDefaultOrEmpty ? null : [.. origins.Select(o => new ActivityRule(o.RuleId, o.RuleVersion))];
    private void Record(string title, string detail, ActivityLevel level, string? subject = null, ActivityRule[]? rules = null)
    {
        var now = DateTimeOffset.UtcNow;
        lock (statusGate)
        {
            reader.Record(title, detail, now);
            if (subject is null && rules is { Length: > 0 })
                subject = string.Join("、", tasks.Where(t => rules.Any(r => r.Id == t.Id && r.Version == t.Version)).Select(t => t.Title));
        }
        activity.RecordActivity(new(now, "自动化任务", title, detail, level, subject, rules));
    }
    public async Task EnsureSafeToStopAsync(CancellationToken token)
    {
        stopping = true;
        runLifetime.Cancel(); if (runMonitor is not null) await runMonitor.WaitAsync(token);
        await StopWheelMonitorAsync(token);
        await gate.WaitAsync(token);
        try
        {
            stopping = true;
            trayLifetime.Cancel();
            await RefreshTrayMonitorAsync(null, token);
            foreach (var task in tasks) engine.RemoveRule(task.Id);
            watchCancel?.Cancel(); if (watcher is not null) await watcher.WaitAsync(token);
            await engine.WaitForIdleAsync(token);
            await DrainPowerLeasesAsync(token);
            await DrainRestorableSettingsAsync(token);
            await DrainWindowRetriesAsync(token);
        }
        finally { gate.Release(); }
    }
    public async ValueTask DisposeAsync()
    {
        stopping = true; runLifetime.Cancel(); if (runMonitor is not null) await runMonitor;
        await StopWheelMonitorAsync(default);
        trayLifetime.Cancel(); await RefreshTrayMonitorAsync(null, default);
        watchCancel?.Cancel(); if (watcher is not null) await watcher;
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5)); await engine.StopAndWaitAsync(deadline.Token);
        await DrainPowerLeasesAsync(deadline.Token);
        await DrainRestorableSettingsAsync(deadline.Token);
        await DrainWindowRetriesAsync(deadline.Token);
        if (trayFlush is not null) try { await trayFlush; } catch (OperationCanceledException) { }
        engine.Dispose(); scheduler.Dispose(); watchCancel?.Dispose(); gate.Dispose(); trayToolGate.Dispose(); trayLifetime.Dispose(); runLifetime.Dispose();
    }
}

internal sealed class AutomationRuntimeLifetime(params IAutomationRuntimeLifetime[] runtimes) : IAutomationRuntimeLifetime
{
    public async Task EnsureSafeToStopAsync(CancellationToken token)
    { foreach (var runtime in runtimes) await runtime.EnsureSafeToStopAsync(token); }
}
