using System.Collections.Immutable;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using Axiom.Contracts;
using Axiom.Domain;
using Axiom.Infrastructure;
using Axiom.ServiceHost;
using Microsoft.Data.Sqlite;

namespace Axiom.Engine.Tests;

[System.Runtime.Versioning.SupportedOSPlatform("windows")]
public sealed class ConfigurationBackupTests
{
    private sealed class Fixture : IDisposable
    {
        public readonly string Root = Directory.CreateTempSubdirectory("axiom-backup-").FullName;
        public string FilePath(string name) => Path.Combine(Root, name + ".db");
        public ConfigurationBackup Backup => new(Root);
        public Fixture()
        {
            using var tasks = new SqliteAutomationTaskStore(FilePath("tasks"));
            using var hdr = new SqliteGameHdrStore(FilePath("game-hdr"));
            using var drafts = new SqliteRuleDraftStore(FilePath("rules"));
            using var groups = new SqliteProcessGroupStore(FilePath("process-groups"));
            using var keys = new SqliteShortcutStore(FilePath("shortcuts"));
        }

        public void Execute(string name, string sql)
        {
            using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = FilePath(name), Pooling = false }.ToString());
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = sql;
            command.ExecuteNonQuery();
        }

        public async Task Seed()
        {
            using var tasks = new SqliteAutomationTaskStore(FilePath("tasks"));
            var action = new TaskInvocation("program.start", 1, ProgramCapabilities.Describe(true).Fields.Where(f => f.DefaultValue is not null)
                .ToImmutableDictionary(f => f.Id, f => f.DefaultValue!).SetItem("executable", @"C:\Apps\example.exe"));
            await tasks.SaveAsync(new(Guid.NewGuid().ToString("D"), 0, "Synthetic command", false,
                new("process.running", 2, ImmutableDictionary<string, string>.Empty.Add("processNames", "trigger.exe")), action), default);
            await tasks.SaveAsync(new(BrightnessWheelTool.TaskId, 0, BrightnessWheelTool.Name, false,
                new(BrightnessWheelTool.Trigger, 1, ImmutableDictionary<string, string>.Empty
                    .Add("settings", JsonSerializer.Serialize(new BrightnessWheelSettings(Enabled: true))).Add("manual", "true")),
                new(BrightnessWheelTool.Command, 1, ImmutableDictionary<string, string>.Empty)), default);
            await tasks.SaveGameModeSettingsAsync(new(0, true, true, ["game.exe"]), default);
            using var hdr = new SqliteGameHdrStore(FilePath("game-hdr"));
            await hdr.SaveAsync(new(Guid.NewGuid().ToString("D"), 0, "Synthetic HDR", "game.exe", "display", true, false));
            using var drafts = new SqliteRuleDraftStore(FilePath("rules"));
            await drafts.SaveAsync(new(Guid.NewGuid().ToString("D"), 0, "Draft", "when", "then"), DateTimeOffset.UnixEpoch, default);
            using var groups = new SqliteProcessGroupStore(FilePath("process-groups"));
            var group = groups.Save(new(Guid.NewGuid().ToString("D"), 0, "Group", [new("game.exe", "Game")]));
            groups.Save(new(Guid.NewGuid().ToString("D"), 0, "Parent", [], IncludedGroupIds: [group.Id]));
            groups.SaveSteamTool(SteamToolState.Empty with { Settings = new(1, true, ["exclude.exe"]), Error = "SCANNED-STATE" });
        }
        public void Dispose() => Directory.Delete(Root, recursive: true);
    }

    [Fact]
    public async Task SingleTaskLimitMatchesExportPreviewAndRebindingAfterOfflineRestore()
    {
        using var source = new Fixture();
        using var target = new Fixture();
        var compiler = new AutomationTaskCompiler(true, true);
        compiler.Register(new ProcessRunningTaskDetection());
        compiler.Register(new OutputVolumeTaskAction());
        foreach (var pair in new OutputVolumePlugin().Combinations) compiler.RegisterCombination(pair);
        void Validate(AutomationTask task) => compiler.Compile(task, "test", ResourceScope.Machine);

        const int reserve = 18 + 1 + 64 - 15; // version, enabling and replacing "needs-selection"
        var task = SaveFrameTests.LargeTask(AutomationProtocol.MaximumTaskBytes - reserve);
        using (var store = new SqliteAutomationTaskStore(source.FilePath("tasks")))
            await store.SaveAsync(task with { Version = 0 }, default);
        var bytes = source.Backup.Export();
        target.Backup.ApplyOffline(target.Backup.Preview(bytes, Validate));
        using (var store = new SqliteAutomationTaskStore(target.FilePath("tasks")))
        {
            var restored = Assert.Single(await store.ListAsync());
            var rebound = restored with { Paused = false, Action = OutputVolumeTests.Action(new string('A', 64)) };
            AutomationProtocol.RequireTaskCapacity(rebound);
            Validate(rebound);
            var saved = await store.SaveAsync(rebound, default);
            Assert.Equal(2, saved.Version);
            await store.SaveAsync(saved with { Title = saved.Title + "x" }, default);
        }
        Assert.Throws<InvalidDataException>(() => target.Backup.Export());
        var oversized = System.Text.Json.Nodes.JsonNode.Parse(bytes)!;
        oversized["Tasks"]![0]!["Title"] = task.Title + "x";
        Assert.Throws<InvalidDataException>(() => target.Backup.Preview(JsonSerializer.SerializeToUtf8Bytes(oversized), Validate));
        await Assert.ThrowsAsync<TaskSubmissionException>(() => AutomationProtocol.WriteSaveAsync(Stream.Null,
            new(1, "save", "test", DateTimeOffset.UtcNow.AddSeconds(10), Task: task with { Title = task.Title + "x" }), default));
    }

    [Fact]
    public async Task OutputDeviceBindingsAreLocalAndRestoreRequiresExplicitReselection()
    {
        using var source = new Fixture(); using var target = new Fixture();
        var key = new string('A', 64);
        var task = new AutomationTask(Guid.NewGuid().ToString("D"), 0, "Synthetic output", false,
            new("process.running", 2, ImmutableDictionary<string, string>.Empty.Add("processNames", "example.exe")),
            OutputVolumeTests.Action(key));
        using (var store = new SqliteAutomationTaskStore(source.FilePath("tasks")))
            await store.SaveAsync(task, default);

        var archive = Encoding.UTF8.GetString(source.Backup.Export());
        Assert.DoesNotContain(key, archive);
        Assert.Contains(OutputVolumeCapabilities.Unbound, archive);
        using (var original = new SqliteAutomationTaskStore(source.FilePath("tasks")))
        {
            var saved = Assert.Single(await original.ListAsync());
            Assert.False(saved.Paused);
            Assert.Equal(key, OutputVolumeCapabilities.Validate(saved.Action).Key);
        }

        // A modified backup cannot preselect a local device, even if its token is valid here.
        using var fixture = new AutomationFixture();
        ConfigurationBackup.Plan plan;
        using (var store = new SqliteAutomationTaskStore(target.FilePath("tasks")))
        {
            await using var runtime = new PluginTaskRuntime([new ProgramPlugin(), new OutputVolumePlugin()], store, "synthetic", fixture.Engine);
            var originalPlan = target.Backup.Preview(Encoding.UTF8.GetBytes(archive), runtime.ValidateRestoredTask);
            Assert.Contains("重新选择", originalPlan.Summary);
            plan = target.Backup.Preview(Encoding.UTF8.GetBytes(archive.Replace(OutputVolumeCapabilities.Unbound, key)), runtime.ValidateRestoredTask);
        }
        target.Backup.ApplyOffline(plan);
        var reexport = Encoding.UTF8.GetString(target.Backup.Export());
        Assert.DoesNotContain(key, reexport);
        Assert.Contains(OutputVolumeCapabilities.Unbound, reexport);
        using var restored = new SqliteAutomationTaskStore(target.FilePath("tasks"));
        var paused = Assert.Single(await restored.ListAsync());
        Assert.True(paused.Paused);
        var settings = OutputVolumeCapabilities.Validate(paused.Action, allowUnbound: true);
        Assert.Equal((OutputVolumeCapabilities.Unbound, 31, 2), settings);
        var compiler = new AutomationTaskCompiler();
        compiler.Register(new ProcessRunningTaskDetection()); compiler.Register(new OutputVolumeTaskAction());
        var scope = ResourceScope.Session("owner", 1);
        Assert.Throws<ArgumentException>(() => compiler.Compile(paused with { Paused = false }, "owner", scope));
        var selected = paused with { Paused = false, Action = OutputVolumeTests.Action(new('B', 64)) };
        Assert.True(compiler.Compile(selected, "owner", scope).Enabled);
    }

    [Theory]
    [InlineData(OutputVolumeCapabilities.Set, 2)]
    [InlineData("future-output-device", 1)]
    [InlineData("program.start", 1)]
    public async Task UnknownLocalFieldsOrVersionsBlockExportAndReplacementButNotDeletion(string action, int version)
    {
        using var source = new Fixture();
        var empty = source.Backup.Export();
        var key = new string('A', 64);
        using var fixture = new AutomationFixture();
        using var store = new SqliteAutomationTaskStore(source.FilePath("tasks"));
        var old = await store.SaveAsync(new(Guid.NewGuid().ToString("D"), 0, "Future rule", true,
            new("process.running", 2, ImmutableDictionary<string, string>.Empty.Add("processNames", "example.exe")),
            OutputVolumeTests.Action(key) with { CapabilityId = action, SchemaVersion = version }), default);
        await using var runtime = new PluginTaskRuntime([new ProgramPlugin(), new OutputVolumePlugin()], store, "synthetic", fixture.Engine);
        await runtime.InitializeAsync();
        var failure = Assert.Throws<InvalidDataException>(() => source.Backup.Export());
        Assert.Contains(old.Title, failure.Message);
        Assert.DoesNotContain(key, failure.Message);
        Assert.Throws<InvalidDataException>(() => source.Backup.Preview(empty, runtime.ValidateRestoredTask));
        var unchanged = Assert.Single(await store.ListAsync());
        Assert.Equal(key, unchanged.Action.Parameters[OutputVolumeCapabilities.Field]);
        Assert.Equal(old.Id, Assert.Single((await runtime.ReadAsync(default)).Tasks).Id);
        await runtime.DeleteAsync(old.Id, old.Version, default);
        Assert.Equal(empty, source.Backup.Export());
    }

    [Fact]
    public async Task FullLibraryWithOfflineHardwareAndNestedGroupsRoundTripsAndRejectsInvalidInput()
    {
        using var source = new Fixture();
        await source.Seed();
        var key = new string('A', 64);
        ConfigurationBackup.Plan plan;
        using (var fixture = new AutomationFixture())
        using (var store = new SqliteAutomationTaskStore(source.FilePath("tasks")))
        {
            var seed = (await store.ListAsync()).Single(t => t.Action.CapabilityId == "program.start");
            var program = seed.Action with { Parameters = seed.Action.Parameters.SetItem("arguments", new string('测', 4096)) };
            for (var i = 2; i < AutomationTaskLimits.MaximumTasks; i++)
            {
                await store.SaveAsync(seed with
                {
                    Id = Guid.NewGuid().ToString("D"), Version = 0, Title = $"Synthetic {i}",
                    Action = i == 2 ? OutputVolumeTests.Action(key) : program,
                    Detection = i == 3 ? new(ExternalDisplayCapabilities.Active, 1,
                        ImmutableDictionary<string, string>.Empty.Add("state", "external")) : seed.Detection
                }, default);
            }
            // Compile the preview without starting any provider or enabling saved rules.
            await using var runtime = new PluginTaskRuntime(BuiltInAutomationPlugins.Create(), store, "synthetic", fixture.Engine);
            var bytes = source.Backup.Export();
            Assert.True(bytes.Length > AutomationProtocol.MaximumFrame);
            Assert.DoesNotContain(key, Encoding.UTF8.GetString(bytes));
            using var wire = new MemoryStream();
            await ConfigurationTransfer.WriteAsync(wire, bytes, default);
            wire.Position = 0;
            var received = await new ConfigurationTransfer(bytes.Length).ReadAsync(wire, default);
            plan = source.Backup.Preview(received, runtime.ValidateRestoredTask);
            Assert.Throws<JsonException>(() => source.Backup.Preview(bytes[..^1], runtime.ValidateRestoredTask));
            var changed = System.Text.Json.Nodes.JsonNode.Parse(bytes)!;
            changed["Tasks"]![0]!["future"] = true;
            Assert.Throws<JsonException>(() => source.Backup.Preview(JsonSerializer.SerializeToUtf8Bytes(changed), runtime.ValidateRestoredTask));
            Assert.Equal(bytes, source.Backup.Export());
        }
        source.Backup.ApplyOffline(plan);
        using var reopened = new SqliteAutomationTaskStore(source.FilePath("tasks"));
        var tasks = await reopened.ListAsync();
        Assert.Equal(AutomationTaskLimits.MaximumTasks, tasks.Length);
        Assert.All(tasks, t => Assert.True(t.Paused));
        Assert.Equal(OutputVolumeCapabilities.Unbound,
            tasks.Single(t => t.Action.CapabilityId == OutputVolumeCapabilities.Set).Action.Parameters[OutputVolumeCapabilities.Field]);
        using var groups = new SqliteProcessGroupStore(source.FilePath("process-groups"));
        Assert.Equal("game.exe", Assert.Single(groups.Read().Single(g => g.Name == "Parent").EffectiveEntries).ProcessName);
        using var hdr = new SqliteGameHdrStore(source.FilePath("game-hdr"));
        Assert.Equal("display", Assert.Single(await hdr.ListAsync()).DisplayPath);
    }

    [Fact]
    public async Task LegacyTaskJsonKeepsItsShapeAcrossSaveExportAndRestore()
    {
        using var fixture = new Fixture();
        var task = MinecraftTool.Configure("PCL2.exe", true, 0);
        using (var store = new SqliteAutomationTaskStore(fixture.FilePath("tasks")))
            await store.SaveAsync(task, default);

        void CheckStorage()
        {
            using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
                { DataSource = fixture.FilePath("tasks"), Pooling = false }.ToString());
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT configuration FROM automation_tasks";
            var json = Assert.IsType<string>(command.ExecuteScalar());
            Assert.DoesNotContain("\"RunConditions\":", json);
            Assert.Contains("\"TimeWindow\":null", json);
        }
        CheckStorage();
        var bytes = fixture.Backup.Export();
        Assert.DoesNotContain("\"RunConditions\":", Encoding.UTF8.GetString(bytes));
        fixture.Backup.ApplyOffline(fixture.Backup.Preview(bytes, _ => { }));
        CheckStorage();
    }

    [Fact]
    public async Task RestoringAfterDeletionOrReplacementNeverReusesAStaleTaskVersion()
    {
        using var fixture = new Fixture();
        var empty = fixture.Backup.Export();
        await fixture.Seed();
        var original = MinecraftTool.Configure("PCL2.exe", true, 0);
        using (var store = new SqliteAutomationTaskStore(fixture.FilePath("tasks")))
        {
            var saved = await store.SaveAsync(original, default);
            await store.DeleteAsync(saved.Id, saved.Version, default);
        }
        using (var reopened = new SqliteAutomationTaskStore(fixture.FilePath("tasks")))
            Assert.Equal(2, (await reopened.SaveAsync(original, default)).Version);
        var snapshot = fixture.Backup.Export();
        fixture.Backup.ApplyOffline(fixture.Backup.Preview(empty, _ => { }));
        Assert.DoesNotContain(original.Id, Encoding.UTF8.GetString(fixture.Backup.Export()));
        fixture.Backup.ApplyOffline(fixture.Backup.Preview(snapshot, _ => { }));
        using var restored = new SqliteAutomationTaskStore(fixture.FilePath("tasks"));
        var tasks = await restored.ListAsync();
        Assert.Equal(3, tasks.Single(t => t.Id == original.Id).Version);
        var wheel = tasks.Single(t => t.Id == BrightnessWheelTool.TaskId);
        Assert.Equal(2, wheel.Version);
        Assert.Equal(wheel.Version, JsonSerializer.Deserialize<BrightnessWheelSettings>(wheel.Detection.Parameters["settings"])!.Version);
        await Assert.ThrowsAsync<InvalidOperationException>(() => restored.DeleteAsync(original.Id, 2, default));
        Assert.Equal(4, (await restored.SaveAsync(original with { Version = 3 }, default)).Version);
    }

    [Fact]
    public async Task PreviewIsReadOnlyAndRestorePausesTasksAndPreservesLocalHistory()
    {
        using var source = new Fixture(); using var target = new Fixture();
        await source.Seed();
        using (var store = new SqliteAutomationTaskStore(target.FilePath("tasks"))) Assert.True(await store.ClaimBootStartAsync(42));
        File.WriteAllText(target.FilePath("activity"), "local history");
        File.WriteAllText(target.FilePath("usage"), "local observations");
        var bytes = source.Backup.Export();
        Assert.DoesNotContain("SCANNED-STATE", Encoding.UTF8.GetString(bytes));
        Assert.DoesNotContain("manual", Encoding.UTF8.GetString(bytes));
        var before = target.Backup.Export();
        using var fixture = new AutomationFixture();
        using (var store = new SqliteAutomationTaskStore(target.FilePath("tasks")))
        {
            await using var runtime = new PluginTaskRuntime([new ProgramPlugin()], store, "synthetic", fixture.Engine);
            var preview = target.Backup.Preview(bytes, runtime.ValidateRestoredTask);
            Assert.Contains("新增 Synthetic command", preview.Summary);
            Assert.Contains("移除", preview.Summary);
            Assert.Equal(before, target.Backup.Export());
            Assert.Throws<ArgumentException>(() => target.Backup.Preview(Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(bytes)
                .Replace("program.start", "unsupported.command")), runtime.ValidateRestoredTask));
        }
        var plan = target.Backup.Preview(bytes, _ => { });
        target.Backup.ApplyOffline(plan);
        using var tasks = new SqliteAutomationTaskStore(target.FilePath("tasks"));
        Assert.False(await tasks.ClaimBootStartAsync(42));
        var all = await tasks.ListAsync();
        Assert.Equal(2, all.Length); Assert.All(all, t => Assert.True(t.Paused));
        var wheel = all.Single(t => t.Id == BrightnessWheelTool.TaskId);
        Assert.Equal("false", wheel.Detection.Parameters["manual"]);
        Assert.False(JsonSerializer.Deserialize<BrightnessWheelSettings>(wheel.Detection.Parameters["settings"])!.Enabled);
        Assert.False(tasks.ReadGameModeSettings().ManualEnabled); Assert.False(tasks.ReadGameModeSettings().AutomaticEnabled);
        using var keys = new SqliteShortcutStore(target.FilePath("shortcuts"));
        Assert.False(Assert.Single(keys.Read()).Enabled);
        using var hdr = new SqliteGameHdrStore(target.FilePath("game-hdr"));
        Assert.True(Assert.Single(await hdr.ListAsync()).Paused);
        using var drafts = new SqliteRuleDraftStore(target.FilePath("rules"));
        Assert.Equal("Draft", Assert.Single(await drafts.ListAsync(default)).Title);
        using var groups = new SqliteProcessGroupStore(target.FilePath("process-groups"));
        Assert.Equal("game.exe", Assert.Single(groups.Read().Single(g => g.Name == "Parent").EffectiveEntries).ProcessName);
        Assert.False(groups.ReadSteamTool().Settings.Enabled);
        Assert.Equal("exclude.exe", Assert.Single(groups.ReadSteamTool().Settings.ExcludedProcesses));
        Assert.Equal("local history", File.ReadAllText(target.FilePath("activity")));
        Assert.Equal("local observations", File.ReadAllText(target.FilePath("usage")));
    }

    [Fact]
    public async Task RejectsReservedToolIdsAssignedToOrdinaryOrHdrRules()
    {
        using var source = new Fixture(); await source.Seed();
        var bytes = source.Backup.Export();
        foreach (var id in new[] { HostsCapabilities.TaskId, MinecraftTool.TaskId, TrayTool.TaskId, BrightnessWheelTool.TaskId })
        {
            var json = System.Text.Json.Nodes.JsonNode.Parse(bytes)!;
            var tasks = json["Tasks"]!.AsArray();
            tasks.Remove(tasks.Single(node => node!["Id"]!.GetValue<string>() == BrightnessWheelTool.TaskId));
            json["Hdr"]![0]!["Id"] = id;
            Assert.Throws<InvalidDataException>(() => source.Backup.Preview(JsonSerializer.SerializeToUtf8Bytes(json), _ => { }));
            if (id is HostsCapabilities.TaskId or MinecraftTool.TaskId)
            {
                json["Hdr"]![0]!["Id"] = Guid.NewGuid().ToString("D");
                tasks[0]!["Id"] = id;
                Assert.Throws<InvalidDataException>(() => source.Backup.Preview(JsonSerializer.SerializeToUtf8Bytes(json), _ => { }));
            }
        }
    }

    [Fact]
    public async Task RejectsStalePreviewAndRollsBackAllDatabasesWhenLastInsertFails()
    {
        using var source = new Fixture(); using var target = new Fixture();
        await source.Seed();
        var incoming = source.Backup.Export();
        var plan = target.Backup.Preview(incoming, _ => { });
        target.Execute("shortcuts", "UPDATE shortcuts SET version=version+1");
        Assert.Throws<InvalidOperationException>(() => target.Backup.ApplyOffline(plan));
        var before = target.Backup.Export();
        target.Execute("shortcuts", "CREATE TRIGGER refuse BEFORE INSERT ON shortcuts BEGIN SELECT RAISE(ABORT,'failure'); END");
        var valid = target.Backup.Preview(incoming, _ => { });
        Assert.Throws<SqliteException>(() => target.Backup.ApplyOffline(valid));
        Assert.Equal(before, target.Backup.Export());
        target.Execute("game-hdr", "PRAGMA journal_mode=WAL");
        Assert.Throws<InvalidDataException>(() => target.Backup.ApplyOffline(valid));
    }

    [Fact]
    public async Task TransferIsBoundedAndConfirmationIsNeverAnInitialRequest()
    {
        var now = DateTimeOffset.UtcNow;
        var request = new AutomationMessage(1, "preview-configuration", "id", now.AddSeconds(10), Configuration: new(123));
        AutomationProtocol.ValidateRequest(request, now);
        Assert.Throws<InvalidDataException>(() => AutomationProtocol.ValidateRequest(request with { Type = "confirm-configuration" }, now));
        Assert.Throws<InvalidDataException>(() => AutomationProtocol.ValidateRequest(request with { Configuration = new(ConfigurationTransfer.MaximumBytes + 1) }, now));
        Assert.Throws<InvalidDataException>(() => AutomationProtocol.ValidateRequest(request, now, true));
        Assert.Throws<InvalidDataException>(() => AutomationProtocol.ValidateRequest(request with { Type = "read" }, now));
        var data = new byte[AutomationProtocol.MaximumFrame + 3]; data[^1] = 42;
        using var stream = new MemoryStream();
        await ConfigurationTransfer.WriteAsync(stream, data, default); stream.Position = 0;
        Assert.Equal(data, await new ConfigurationTransfer(data.Length).ReadAsync(stream, default));
        stream.Position = 0;
        await Assert.ThrowsAsync<InvalidDataException>(() => new ConfigurationTransfer(12).ReadAsync(stream, default));
    }

    [Fact]
    public async Task AgentMustAcknowledgeShutdownBeforeReplacingConfiguration()
    {
        using var target = new Fixture();
        using var activity = new AutomationFixture();
        using var store = new SqliteGameHdrStore(target.FilePath("game-hdr"));
        var accepted = false;
        using var runtime = new GameHdrRuntime(activity.Engine, store, "synthetic", (request, _) =>
            Task.FromResult(new GameHdrMessage(1, accepted ? "stopping" : "error", request.RequestId)));
        await Assert.ThrowsAsync<IOException>(runtime.StopAgentAsync);
        accepted = true;
        await runtime.StopAgentAsync();
    }

    private sealed class Lifetime : IAutomationRuntimeLifetime
    {
        public bool Stopped { get; private set; }
        public Task EnsureSafeToStopAsync(CancellationToken token) { Stopped = true; return Task.CompletedTask; }
    }

    [Theory(Timeout = 15000)]
    [InlineData(false, false, false)]
    [InlineData(true, true, false)]
    [InlineData(true, false, true)]
    [InlineData(true, false, false)]
    public async Task OnlyConfirmedPlanCanCommitAfterShutdownWithExclusiveDirectory(bool confirm, bool otherSession, bool agentFailed)
    {
        using var source = new Fixture(); using var target = new Fixture();
        await source.Seed();
        using var host = new ConfigurationSession(target.Root);
        using var second = otherSession ? new ConfigurationSession(target.Root) : null;
        using var exit = new CancellationTokenSource();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var activity = new AutomationFixture();
        var lifetime = new Lifetime();
        var name = $"axiom-test-config-{Guid.NewGuid():N}";
        using var server = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
        using var client = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous);
        var wait = server.WaitForConnectionAsync(timeout.Token);
        await client.ConnectAsync(timeout.Token); await wait;
        var original = target.Backup.Export();
        var bytes = source.Backup.Export();
        using (var db = new SqliteAutomationTaskStore(target.FilePath("tasks")))
        {
            await using var runtime = new PluginTaskRuntime([new ProgramPlugin()], db, "synthetic", activity.Engine);
            var request = new AutomationMessage(1, "preview-configuration", "test", Configuration: new(bytes.Length));
            var processing = host.HandleAsync(server, request, runtime, lifetime, exit, timeout);
            await ConfigurationTransfer.WriteAsync(client, bytes, timeout.Token);
            var preview = await AutomationProtocol.ReadAsync(client, timeout.Token);
            Assert.Equal("configuration-preview", preview.Type);
            Assert.False(lifetime.Stopped);
            await AutomationProtocol.WriteAsync(client, new(1, "confirm-configuration", "test",
                Configuration: new(0, Confirmation: confirm ? preview.Configuration!.Confirmation : "mismatch")), timeout.Token);
            if (!confirm)
            {
                await Assert.ThrowsAsync<InvalidDataException>(() => processing);
                Assert.False(host.Pending); Assert.False(lifetime.Stopped);
                Assert.Equal(original, target.Backup.Export());
                return;
            }
            await processing;
            Assert.True(lifetime.Stopped); Assert.True(exit.IsCancellationRequested);
            Assert.Equal(original, target.Backup.Export());
        }
        var receipt = AutomationProtocol.ReadAsync(client, timeout.Token);
        host.AgentStopUnconfirmed = agentFailed;
        await host.CompleteAsync();
        var result = await receipt;
        Assert.Equal(otherSession || agentFailed ? "error" : "configuration-restored", result.Type);
        Assert.Equal(otherSession || agentFailed, original.SequenceEqual(target.Backup.Export()));
    }
}
