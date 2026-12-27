using System.Collections.Immutable;
using System.IO.Pipes;
using Axiom.Contracts;
using Axiom.Domain;
using Axiom.Infrastructure;
using Axiom.ServiceHost;

namespace Axiom.Engine.Tests;

[System.Runtime.Versioning.SupportedOSPlatform("windows")]
public sealed partial class PluginRuntimeTests
{
    [Fact(Timeout = 10000)]
    public async Task InitialObservationDistinguishesTimeoutFromCancellationAndRequiresSnapshot()
    {
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        var token = stop.Token;
        var id = Guid.NewGuid().ToString("N");
        using var server = LocalPipeFactory.Create(id, System.Security.Principal.WindowsIdentity.GetCurrent().User!.Value);
        using var client = new NamedPipeClientStream(".", id, PipeDirection.InOut, PipeOptions.Asynchronous);
        await Task.WhenAll(server.WaitForConnectionAsync(token), client.ConnectAsync(token));
        await Assert.ThrowsAsync<TimeoutException>(() =>
            PluginTaskRuntime.ReadInitialObservationAsync(client, TimeSpan.FromMilliseconds(50), token));
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(token);
        var pending = PluginTaskRuntime.ReadInitialObservationAsync(client, TimeSpan.FromSeconds(5), cancel.Token);
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
        await ProviderProtocol.WriteAsync(server, new(1, "update", id, Samples: []), token);
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            PluginTaskRuntime.ReadInitialObservationAsync(client, TimeSpan.FromSeconds(5), token));
        await ProviderProtocol.WriteAsync(server, new(1, "snapshot", id, Samples: []), token);
        Assert.Equal("snapshot", (await PluginTaskRuntime.ReadInitialObservationAsync(client, TimeSpan.FromSeconds(5), token)).Type);
    }

    [Fact(Timeout = 10000)]
    public async Task ScopedHotkeyWaitsForStreamOnlyWhileDisconnected()
    {
        var sid = "test-" + Guid.NewGuid().ToString("N");
        var directory = Directory.CreateTempSubdirectory("axiom-hotkey-state-");
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
            var token = timeout.Token;
            using var identity = System.Security.Principal.WindowsIdentity.GetCurrent();
            using var pipe = LocalPipeFactory.Create(ProviderProtocol.PipeName(sid), identity.User!.Value);
            using var fixture = new AutomationFixture();
            using var store = new SqliteAutomationTaskStore(Path.Combine(directory.FullName, "tasks.db"));
            var action = new TaskInvocation("program.start", 1, ProgramCapabilities.Describe(true).Fields.Where(f => f.DefaultValue is not null)
                .ToImmutableDictionary(f => f.Id, f => f.DefaultValue!).Add("executable", @"C:\Apps\target.exe"));
            var detection = new TaskInvocation(HotkeyCapabilities.Pressed, 1, ImmutableDictionary<string, string>.Empty
                .Add("chords", "Ctrl+Alt+K").Add(HotkeyCapabilities.StreamOnly, "true"));
            var saved = await store.SaveAsync(new(Guid.NewGuid().ToString("D"), 0, "synthetic", false, detection, action), token);
            await using var runtime = new PluginTaskRuntime([new ProgramPlugin(), new KeyboardPlugin()], store, sid, fixture.Engine);
            await runtime.InitializeAsync();
            await pipe.WaitForConnectionAsync(token);
            var request = await ProviderProtocol.ReadAsync(pipe, token);
            var key = Assert.Single(request.Resources!);
            Assert.StartsWith(HotkeyCapabilities.StreamPrefix, key.ResourceId);
            Assert.False((await runtime.ReadAsync(token)).DetectionAvailable);
            long sequence = 0;
            async Task CheckAsync(StateQuality quality, string? reason, string expected, string diagnostic)
            {
                await ProviderProtocol.WriteAsync(pipe, new(1, "snapshot", request.RequestId, Sequence: sequence++,
                    Samples: [new(key, quality, "axiom.event-count", 1, Number: quality == StateQuality.Known ? 0m : null, Reason: reason)]), token);
                string? observed = null;
                for (var i = 0; i < 100; i++)
                {
                    var snapshot = await runtime.ReadAsync(token);
                    observed = snapshot.DetectionAvailable
                        ? snapshot.Observations.SingleOrDefault(o => o.Name == key.ResourceId)?.Value : null;
                    if (observed == expected) break;
                    await Task.Delay(10, token);
                }
                Assert.Equal(expected, observed);
                Assert.Equal(diagnostic, (await runtime.ReadRuleStatusAsync(saved.Id, token))!.Detection);
            }
            await CheckAsync(StateQuality.Known, HotkeyCapabilities.WaitingForStream, HotkeyCapabilities.WaitingForStream, HotkeyCapabilities.WaitingForStream);
            await CheckAsync(StateQuality.Known, null, "等待快捷键", "等待事件");
            await CheckAsync(StateQuality.Unknown, "连接状态未知", "连接状态未知", "条件未知");
            await CheckAsync(StateQuality.Known, HotkeyCapabilities.WaitingForStream, HotkeyCapabilities.WaitingForStream, HotkeyCapabilities.WaitingForStream);
            await runtime.EnsureSafeToStopAsync(token);
        }
        finally { directory.Delete(true); }
    }

    [Theory(Timeout = 10000)]
    [InlineData("snapshot")]
    [InlineData("update")]
    public async Task RejectedFrameDoesNotPublishPartialDetectionWarnings(string type)
    {
        var sid = "test-" + Guid.NewGuid().ToString("N");
        var directory = Directory.CreateTempSubdirectory("axiom-rejected-frame-");
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
            var token = timeout.Token;
            using var identity = System.Security.Principal.WindowsIdentity.GetCurrent();
            using var pipe = LocalPipeFactory.Create(ProviderProtocol.PipeName(sid), identity.User!.Value);
            using var fixture = new AutomationFixture();
            using var store = new SqliteAutomationTaskStore(Path.Combine(directory.FullName, "tasks.db"));
            using var history = new SqliteActivityStore(Path.Combine(directory.FullName, "activity.db"));
            await using var journal = new ActivityJournal(history);
            fixture.Engine.ConfigureActivityHistory(journal, sid);
            await store.SaveGameModeSettingsAsync(new(AutomaticEnabled: true, ProcessNames: ["first.exe", "second.exe"]), token);
            await using var runtime = new PluginTaskRuntime([new ProgramPlugin(), new GameModePlugin(["program.start"])], store, sid, fixture.Engine);
            await runtime.InitializeAsync();
            await pipe.WaitForConnectionAsync(token);
            var request = await ProviderProtocol.ReadAsync(pipe, token);
            var keys = request.Resources!;
            Assert.Equal(2, keys.Length);
            await using var states = runtime.WatchRunStatesAsync(token, includeDetectionChanges: true).GetAsyncEnumerator(token);
            Assert.True(await states.MoveNextAsync());
            await ProviderProtocol.WriteAsync(pipe, new(1, "snapshot", request.RequestId, Samples: [.. keys.Select(key =>
                new ProviderSample(key, StateQuality.Known, "axiom.bool", 1, Boolean: false))]), token);
            Assert.True(await states.MoveNextAsync());
            Assert.True((await runtime.ReadAsync(token)).DetectionAvailable);

            // A bad second value invalidates the entire snapshot. An update can carry only one sample.
            await ProviderProtocol.WriteAsync(pipe, new(1, type, request.RequestId, Sequence: 1, Samples: [
                new(keys[0], StateQuality.Unknown, "axiom.bool", 1, Reason: "rejected frame"),
                new(keys[1], StateQuality.Known, "axiom.bool", 1, Boolean: type == "update" ? false : null)]), token);
            Assert.True(await states.MoveNextAsync());
            Assert.False((await runtime.ReadAsync(token)).DetectionAvailable);
            await runtime.EnsureSafeToStopAsync(token);
            var activity = await fixture.Engine.ReadActivityAsync(sid, null, 64, token);
            Assert.Contains(activity.Records, row => row.Event.Title == "自动化检测中断");
            Assert.DoesNotContain(activity.Records, row => row.Event.Title == "检测暂不可用");
        }
        finally { directory.Delete(true); }
    }

    [Fact(Timeout = 15000)]
    public async Task DetectionReadinessPushesRecoveryAfterCreatePauseAndProviderDisconnect()
    {
        var sid = "test-" + Guid.NewGuid().ToString("N");
        var directory = Path.Combine(Path.GetTempPath(), "axiom-readiness-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(directory);
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(12)); var token = timeout.Token;
            var userSid = System.Security.Principal.WindowsIdentity.GetCurrent().User!.Value;
            NamedPipeServerStream Pipe() => LocalPipeFactory.Create(ProviderProtocol.PipeName(sid), userSid);
            using var fixture = new AutomationFixture();
            using var store = new SqliteAutomationTaskStore(Path.Combine(directory, "tasks.db"));
            var action = new TaskInvocation("program.start", 1, ProgramCapabilities.Describe(true).Fields.Where(f => f.DefaultValue is not null)
                .ToImmutableDictionary(f => f.Id, f => f.DefaultValue!).Add("executable", @"C:\Apps\target.exe"));
            AutomationTask Config(string process) => new(Guid.NewGuid().ToString("D"), 0, "synthetic", false,
                new("process.running", 2, ImmutableDictionary<string, string>.Empty.Add("processNames", process)), action);
            await using var runtime = new PluginTaskRuntime([new ProgramPlugin()], store, sid, fixture.Engine);
            await runtime.InitializeAsync();
            await using var states = runtime.WatchRunStatesAsync(token, includeDetectionChanges: true).GetAsyncEnumerator(token);
            Assert.True(await states.MoveNextAsync()); Assert.True((await runtime.ReadAsync(token)).DetectionAvailable);
            async Task Expect(bool available)
            {
                Assert.True(await states.MoveNextAsync());
                Assert.Equal(available, (await runtime.ReadAsync(token)).DetectionAvailable);
            }
            async Task Ready(NamedPipeServerStream pipe)
            {
                await pipe.WaitForConnectionAsync(token);
                var request = await ProviderProtocol.ReadAsync(pipe, token);
                var next = states.MoveNextAsync().AsTask();
                await ProviderProtocol.WriteAsync(pipe, new(1, "snapshot", request.RequestId, Samples: [.. request.Resources!.Select(resource =>
                    new ProviderSample(resource, StateQuality.Known, "axiom.bool", 1, Boolean: false))]), token);
                Assert.True(await next); Assert.True((await runtime.ReadAsync(token)).DetectionAvailable);
            }
            using var first = Pipe();
            await runtime.SaveAsync(Config("first.exe"), token); await Expect(false); await Ready(first);
            using var second = Pipe();
            var created = await runtime.SaveAsync(Config("second.exe"), token); await Expect(false); await Ready(second);
            using var third = Pipe();
            await runtime.SaveAsync(created with { Paused = true }, token); await Expect(false); await Ready(third);
            var unchanged = states.Current;
            third.Dispose(); await Expect(false);
            using var reconnected = Pipe(); await Ready(reconnected);
            Assert.Equal(unchanged, states.Current);
            await runtime.EnsureSafeToStopAsync(token);
        }
        finally { Directory.Delete(directory, true); }
    }

    [Fact(Timeout = 10000)]
    public async Task UnavailableHotkeyDoesNotDisconnectOrBlockUnrelatedProgramRule()
    {
        var sid = "test-" + Guid.NewGuid().ToString("N");
        var directory = Path.Combine(Path.GetTempPath(), "axiom-hotkey-gap-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(directory);
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8)); var token = timeout.Token;
            var userSid = System.Security.Principal.WindowsIdentity.GetCurrent().User!.Value;
            using var observation = LocalPipeFactory.Create(ProviderProtocol.PipeName(sid), userSid); var accepted = observation.WaitForConnectionAsync(token);
            using var fixture = new AutomationFixture(); using var store = new SqliteAutomationTaskStore(Path.Combine(directory, "tasks.db"));
            using var history = new SqliteActivityStore(Path.Combine(directory, "activity.db"));
            await using var journal = new ActivityJournal(history);
            fixture.Engine.ConfigureActivityHistory(journal, sid);
            var action = new TaskInvocation("program.start", 1, ProgramCapabilities.Describe(true).Fields.Where(f => f.DefaultValue is not null)
                .ToImmutableDictionary(f => f.Id, f => f.DefaultValue!).Add("executable", @"C:\Apps\target.exe"));
            await store.SaveAsync(new(Guid.NewGuid().ToString("D"), 0, "occupied hotkey", false,
                new(HotkeyCapabilities.Pressed, 1, ImmutableDictionary<string,string>.Empty.Add("chords", "Ctrl+Alt+K")), action), token);
            await store.SaveAsync(new(Guid.NewGuid().ToString("D"), 0, "process", false,
                new("process.running", 2, ImmutableDictionary<string,string>.Empty.Add("processNames", "trigger.exe")), action), token);
            await using var runtime = new PluginTaskRuntime([new ProgramPlugin(), new KeyboardPlugin()], store, sid, fixture.Engine);
            await runtime.InitializeAsync(); await accepted.WaitAsync(TimeSpan.FromSeconds(2));
            var request = await ProviderProtocol.ReadAsync(observation, token);
            var process = request.Resources!.Single(r => r.CapabilityId == "process.running"); var hotkey = request.Resources!.Single(r => r.CapabilityId == HotkeyCapabilities.Pressed);
            await ProviderProtocol.WriteAsync(observation, new(1, "snapshot", request.RequestId, Samples: [
                new(process, StateQuality.Known, "axiom.bool", 1, Boolean: false),
                new(hotkey, StateQuality.Unknown, "axiom.event-count", 1, Reason: "快捷键被占用")]), token);
            for (var i = 0; i < 100 && !(await runtime.ReadAsync(token)).DetectionAvailable; i++) await Task.Delay(10, token);
            var snapshot = await runtime.ReadAsync(token); Assert.True(snapshot.DetectionAvailable);
            Assert.Contains(snapshot.Observations, o => o.Value == "快捷键被占用");
            using var invoked = LocalPipeFactory.Create(ProviderProtocol.PipeName(sid), userSid); var called = invoked.WaitForConnectionAsync(token);
            await ProviderProtocol.WriteAsync(observation, new(1, "update", request.RequestId, Sequence: 1,
                Samples: [new(process, StateQuality.Known, "axiom.bool", 1, Boolean: true)]), token);
            await called.WaitAsync(TimeSpan.FromSeconds(2)); var command = await ProviderProtocol.ReadAsync(invoked, token);
            Assert.Equal("program.start", command.Invocation!.CapabilityId);
            await ProviderProtocol.WriteAsync(invoked, new(1, "result", command.RequestId, CommandId: command.CommandId, Status: OutcomeStatus.Failed, Reason: "synthetic launch failure"), token);
            await runtime.EnsureSafeToStopAsync(token);
            var activity = await fixture.Engine.ReadActivityAsync(sid, null, 64, token);
            var failure = Assert.Single(activity.Records, row => row.Event.Title == "自动化动作未完成");
            Assert.Equal("process", failure.Event.Subject);
            Assert.Equal("synthetic launch failure", failure.Event.Detail);
        }
        finally { Directory.Delete(directory, true); }
    }
    [Fact(Timeout = 30000)]
    public async Task AllSupportedWaitingRulesLeaveRoomForLastWindowRuleAndPauseCancelsWaitingCall()
    {
        var sid = "test-" + Guid.NewGuid().ToString("N");
        var directory = Path.Combine(Path.GetTempPath(), "axiom-wait-runtime-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(directory);
        try
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(25));
            var token = deadline.Token;
            var userSid = System.Security.Principal.WindowsIdentity.GetCurrent().User!.Value;
            NamedPipeServerStream Pipe() => LocalPipeFactory.Create(ProviderProtocol.PipeName(sid), userSid, AutomationTaskLimits.MaximumTasks + 2);
            using var observation = Pipe();
            var accepted = observation.WaitForConnectionAsync(token);
            using var fixture = new AutomationFixture();
            using var store = new SqliteAutomationTaskStore(Path.Combine(directory, "tasks.db"));
            TaskInvocation Detection(string name) => new("process.running", 2, ImmutableDictionary<string,string>.Empty.Add("processNames", name));
            TaskInvocation Action(TaskCapability descriptor, string path) => new(descriptor.Id, descriptor.SchemaVersion,
                descriptor.Fields.Where(f => f.DefaultValue is not null).ToImmutableDictionary(f => f.Id, f => f.DefaultValue!).Add("executable", path));
            var waitingTasks = new List<AutomationTask>();
            for (var i = 0; i < AutomationTaskLimits.MaximumTasks - 1; i++)
                waitingTasks.Add(await store.SaveAsync(new(Guid.NewGuid().ToString("D"), 0, $"wait for tray {i}", false, Detection($"wait{i}.exe"),
                    Action(TrayCapabilities.Descriptor, $@"C:\Apps\missing-tray{i}.exe")), token));
            await store.SaveAsync(new(Guid.NewGuid().ToString("D"), 0, "close window", false, Detection("close.exe"),
                Action(WindowCapabilities.Descriptor, @"C:\Apps\headset.exe")), token);
            await using var runtime = new PluginTaskRuntime([new ProgramPlugin(), new TrayPlugin(), new WindowPlugin()], store, sid, fixture.Engine);
            await runtime.InitializeAsync(); await accepted.WaitAsync(TimeSpan.FromSeconds(2));
            var request = await ProviderProtocol.ReadAsync(observation, token);
            ProviderSample Sample(string name, bool value) => new(request.Resources!.Single(r => r.ResourceId == name), StateQuality.Known, "axiom.bool", 1, Boolean: value);
            await ProviderProtocol.WriteAsync(observation, new(1, "snapshot", request.RequestId,
                Samples: [.. Enumerable.Range(0, waitingTasks.Count).Select(i => Sample($"wait{i}.exe", false)), Sample("close.exe", false)]), token);
            for (var i=0; i<100 && !(await runtime.ReadAsync(token)).DetectionAvailable; i++) await Task.Delay(10, token);
            Assert.True((await runtime.ReadAsync(token)).DetectionAvailable);
            var waitPipes = new List<NamedPipeServerStream>();
            try
            {
                for (var i = 0; i < waitingTasks.Count; i++)
                {
                    var pipe = Pipe(); waitPipes.Add(pipe);
                    var called = pipe.WaitForConnectionAsync(token);
                    await ProviderProtocol.WriteAsync(observation, new(1, "update", request.RequestId, Sequence: i + 1,
                        Samples: [Sample($"wait{i}.exe", true)]), token);
                    await called.WaitAsync(TimeSpan.FromSeconds(2));
                    var tray = await ProviderProtocol.ReadAsync(pipe, token);
                    Assert.Equal(TrayCapabilities.Hide, tray.Invocation!.CapabilityId);
                    Assert.Equal($@"C:\Apps\missing-tray{i}.exe", tray.Invocation.Parameters["executable"]);
                }
                // All 127 commands remain genuinely in flight without receipts; even the last supported rule can run.
                using var windowPipe = Pipe();
                var windowCall = windowPipe.WaitForConnectionAsync(token);
                await ProviderProtocol.WriteAsync(observation, new(1, "update", request.RequestId, Sequence: waitingTasks.Count + 1, Samples: [Sample("close.exe", true)]), token);
                await windowCall.WaitAsync(TimeSpan.FromSeconds(2));
                var window = await ProviderProtocol.ReadAsync(windowPipe, token);
                Assert.Equal(WindowCapabilities.Close, window.Invocation!.CapabilityId);
                Assert.Equal(@"C:\Apps\headset.exe", window.Invocation.Parameters["executable"]);
                await ProviderProtocol.WriteAsync(windowPipe, new(1, "result", window.RequestId, CommandId: window.CommandId, Status: OutcomeStatus.Succeeded, Reason: "window closed while tray waits"), token);
                var waiting = waitingTasks[0];
                var disconnected = ProviderProtocol.ReadAsync(waitPipes[0], token);
                await runtime.SaveAsync(waiting with { Paused = true }, token);
                await Assert.ThrowsAnyAsync<IOException>(() => disconnected.WaitAsync(TimeSpan.FromSeconds(2)));
                await runtime.EnsureSafeToStopAsync(token);
                Assert.True((await store.ListAsync(token)).Single(t => t.Id == waiting.Id).Paused);
            }
            finally { foreach (var pipe in waitPipes) pipe.Dispose(); }
        }
        finally { Directory.Delete(directory, true); }
    }
    [Fact(Timeout = 15000)]
    public async Task RecoveredProcessSnapshotReacquiresDesiredStateWithoutReplayingProgramAndReleasesWhenUnknown()
    {
        var sid = "test-" + Guid.NewGuid().ToString("N");
        var directory = Directory.CreateTempSubdirectory("axiom-process-recovery-");
        try
        {
            using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var token = stop.Token;
            var userSid = System.Security.Principal.WindowsIdentity.GetCurrent().User!.Value;
            NamedPipeServerStream Open() => LocalPipeFactory.Create(ProviderProtocol.PipeName(sid), userSid);
            using var observation = Open();
            var accepted = observation.WaitForConnectionAsync(token);
            using var fixture = new AutomationFixture();
            using var store = new SqliteAutomationTaskStore(Path.Combine(directory.FullName, "tasks.db"));
            using var history = new SqliteActivityStore(Path.Combine(directory.FullName, "activity.db"));
            await using var journal = new ActivityJournal(history);
            fixture.Engine.ConfigureActivityHistory(journal, sid);
            await store.SaveGameModeSettingsAsync(new(AutomaticEnabled: true, ProcessNames: ["trigger.exe", "other.exe"]), token);
            var detection = new TaskInvocation("process.running", 2, ImmutableDictionary<string, string>.Empty.Add("processNames", "trigger.exe"));
            var action = new TaskInvocation("program.start", 1, ProgramCapabilities.Describe(true).Fields.Where(f => f.DefaultValue is not null)
                .ToImmutableDictionary(f => f.Id, f => f.DefaultValue!).Add("executable", @"C:\Apps\target.exe"));
            await store.SaveAsync(new(Guid.NewGuid().ToString("D"), 0, "command", false, detection, action), token);
            await store.SaveAsync(new(Guid.NewGuid().ToString("D"), 0, "hold", false, detection,
                new(KeepAwakeCapabilities.Hold, 1, ImmutableDictionary<string, string>.Empty.Add("target", "system"))), token);
            await using var runtime = new PluginTaskRuntime([new ProgramPlugin(), new KeepAwakePlugin(), new GameModePlugin(["program.start"])],
                store, sid, fixture.Engine);
            await runtime.InitializeAsync();
            await accepted.WaitAsync(token);
            var request = await ProviderProtocol.ReadAsync(observation, token);
            var process = request.Resources!.Single(r => r.ResourceId == "trigger.exe");
            var other = request.Resources!.Single(r => r.ResourceId == "other.exe");
            var power = request.Resources!.Single(r => r.CapabilityId == KeepAwakeCapabilities.Hold);
            long sequence = 0;
            async Task Baseline(bool? running)
            {
                await ProviderProtocol.WriteAsync(observation, new(1, "snapshot", request.RequestId, Sequence: sequence++, Samples: [
                    new(process, running.HasValue ? StateQuality.Known : StateQuality.Unknown, "axiom.bool", 1,
                        Boolean: running, Reason: running.HasValue ? null : "检测中断，正在重试。"),
                    new(other, running.HasValue ? StateQuality.Known : StateQuality.Unknown, "axiom.bool", 1,
                        Boolean: running, Reason: running.HasValue ? null : "检测中断，正在重试。"),
                    new(power, StateQuality.Known, "axiom.bool", 1, Boolean: false)]), token);
                while (runtime.ReadGameMode().Active != running || !(await runtime.ReadAsync(token)).DetectionAvailable)
                    await Task.Delay(10, token);
            }
            await Baseline(false);
            await Baseline(null);
            await Baseline(null); // a duplicate baseline during the same outage must not spam history
            Assert.Equal(2, (await runtime.ReadAsync(token)).Observations.Count(o => o.Value == "检测中断，正在重试。"));
            using var lease = Open();
            var acquired = lease.WaitForConnectionAsync(token);
            await Baseline(true);
            await acquired.WaitAsync(token);
            var hold = await ProviderProtocol.ReadAsync(lease, token);
            Assert.Equal("lease", hold.Type);
            Assert.Equal(KeepAwakeCapabilities.Hold, hold.Invocation!.CapabilityId);
            using var command = Open();
            var invoked = command.WaitForConnectionAsync(token);
            await ProviderProtocol.WriteAsync(lease, new(1, "result", hold.RequestId, Status: OutcomeStatus.Succeeded, Reason: "synthetic lease"), token);
            await Baseline(null);
            Assert.Equal(0, await lease.ReadAsync(new byte[1], token));
            await runtime.EnsureSafeToStopAsync(token);
            Assert.False(invoked.IsCompleted);
            var activity = await fixture.Engine.ReadActivityAsync(sid, null, 64, token);
            var outages = activity.Records.Where(r => r.Event.Title == "检测暂不可用").ToArray();
            Assert.Equal(2, outages.Length);
            Assert.All(outages, r => Assert.Equal("进程检测：检测中断，正在重试。", r.Event.Detail));
        }
        finally { directory.Delete(true); }
    }

    [Fact(Timeout = 10000)]
    public async Task SharedRuntimeSubscribesOnlyObservationsExecutesCommandAndCanStopAfterLastWatchReleased()
    {
        var sid = "test-" + Guid.NewGuid().ToString("N");
        var directory = Path.Combine(Path.GetTempPath(), "axiom-runtime-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(directory);
        try
        {
            using var cancel = new CancellationTokenSource();
            var userSid = System.Security.Principal.WindowsIdentity.GetCurrent().User!.Value;
            using var observation = LocalPipeFactory.Create(ProviderProtocol.PipeName(sid), userSid);
            var accepted = observation.WaitForConnectionAsync(cancel.Token);
            using var fixture = new AutomationFixture();
            using var store = new SqliteAutomationTaskStore(Path.Combine(directory,"tasks.db"));
            await using var runtime = new PluginTaskRuntime([new ProgramPlugin()],store,sid,fixture.Engine);
            await runtime.InitializeAsync();
            var parameters=ProgramCapabilities.Describe(true).Fields.Where(f=>f.DefaultValue is not null)
                .ToImmutableDictionary(f=>f.Id,f=>f.DefaultValue!).Add("executable", @"C:\Apps\target.exe");
            var task = new AutomationTask(Guid.NewGuid().ToString("D"),0,"integration",false,
                new("process.running",2,ImmutableDictionary<string,string>.Empty.Add("processNames","trigger.exe")),new("program.start",1,parameters));
            var saved = await runtime.SaveAsync(task,default); await accepted.WaitAsync(TimeSpan.FromSeconds(2));
            var request=await ProviderProtocol.ReadAsync(observation,cancel.Token);
            Assert.Equal("observe",request.Type);
            Assert.Equal([new ProviderResource("process.running","trigger.exe")],request.Resources!);
            Assert.Contains("program.start",request.RequiredCapabilities!);
            await ProviderProtocol.WriteAsync(observation,new(1,"snapshot",request.RequestId,Samples:[new(request.Resources![0],StateQuality.Known,"axiom.bool",1,Boolean:false)]),cancel.Token);
            // Snapshot processing is asynchronous; wait on exposed state rather than relying on fixed startup sleep.
            for (var i=0;i<100 && !(await runtime.ReadAsync(default)).DetectionAvailable;i++) await Task.Delay(10);
            Assert.True((await runtime.ReadAsync(default)).DetectionAvailable);
            using var invoke = LocalPipeFactory.Create(ProviderProtocol.PipeName(sid), userSid);
            var called=invoke.WaitForConnectionAsync(cancel.Token);
            await ProviderProtocol.WriteAsync(observation,new(1,"update",request.RequestId,Sequence:1,Samples:[new(request.Resources[0],StateQuality.Known,"axiom.bool",1,Boolean:true)]),cancel.Token);
            await called.WaitAsync(TimeSpan.FromSeconds(2)); var command=await ProviderProtocol.ReadAsync(invoke,cancel.Token);
            Assert.Equal("invoke",command.Type);Assert.Equal("program.start",command.Invocation!.CapabilityId);
            await ProviderProtocol.WriteAsync(invoke,new(1,"result",command.RequestId,CommandId:command.CommandId,Status:OutcomeStatus.Succeeded,Reason:"test receipt"),cancel.Token);
            await runtime.SaveAsync(saved with {Paused=true},default);
            Assert.True((await runtime.ReadAsync(default)).DetectionAvailable);
            await runtime.EnsureSafeToStopAsync(default);
            Assert.True((await store.ListAsync()).Single().Paused);
        }
        finally { Directory.Delete(directory,true); }
    }
}
