using System.Collections.Immutable;
using Axiom.Contracts;
using Axiom.Domain;
using Axiom.Infrastructure;
using Axiom.ServiceHost;

namespace Axiom.Engine.Tests;

[System.Runtime.Versioning.SupportedOSPlatform("windows")]
public sealed class TaskSnapshotRecoveryTests
{
    private static AutomationTask ProgramTask() => new(Guid.NewGuid().ToString("D"), 0, "Synthetic task", true,
        new("process.running", 2, ImmutableDictionary<string, string>.Empty.Add("processNames", "trigger.exe")),
        new("program.start", 1, ProgramCapabilities.Describe(true).Fields.Where(f => f.DefaultValue is not null)
            .ToImmutableDictionary(f => f.Id, f => f.DefaultValue!).SetItem("executable", @"C:\Apps\example.exe")
            .SetItem("arguments", new string('测', 4096))));

    private static async Task<AutomationMessage> ReceiveAsync(PluginTaskRuntime runtime, string operation, AutomationTask? saved = null)
    {
        using var wire = new MemoryStream();
        var type = operation switch { "save" => "saved", "delete" => "deleted", _ => "snapshot" };
        var reply = new AutomationMessage(1, type, "test", Task: saved, Snapshot: await runtime.ReadAsync(default));
        await Assert.ThrowsAsync<InvalidDataException>(() => AutomationProtocol.WriteAsync(wire, reply, default));
        await AutomationProtocol.WriteSnapshotAsync(wire, reply, default);
        wire.Position = 0;
        var result = await AutomationProtocol.ReadResponseAsync(wire, new(1, operation, "test"), default);
        Assert.Equal(wire.Length, wire.Position);
        return result;
    }

    [Fact]
    public async Task FullTaskLibraryCanSaveReopenReadAndDeleteWithMultiFrameResponses()
    {
        var path = Path.Combine(Path.GetTempPath(), $"axiom-snapshot-{Guid.NewGuid():N}.db");
        try
        {
            using var activity = new AutomationFixture();
            AutomationTask saved;
            using (var store = new SqliteAutomationTaskStore(path))
            {
                for (var i = 1; i < AutomationTaskLimits.MaximumTasks; i++) await store.SaveAsync(ProgramTask(), default);
                await using var runtime = new PluginTaskRuntime([new ProgramPlugin()], store, "synthetic", activity.Engine);
                await runtime.InitializeAsync();
                saved = await runtime.SaveAsync(ProgramTask(), default);
                var response = await ReceiveAsync(runtime, "save", saved);
                Assert.Equal(saved.Id, response.Task!.Id);
                Assert.Equal(AutomationTaskLimits.MaximumTasks, response.Snapshot!.Tasks.Length);
                Assert.All(response.Snapshot.RunStates, state => Assert.Null(state.Reason));
            }
            using var reopened = new SqliteAutomationTaskStore(path);
            await using var restored = new PluginTaskRuntime([new ProgramPlugin()], reopened, "synthetic", activity.Engine);
            await restored.InitializeAsync();
            var snapshot = (await ReceiveAsync(restored, "read")).Snapshot!;
            Assert.Equal(saved.Action.Parameters["arguments"], snapshot.Tasks.Single(t => t.Id == saved.Id).Action.Parameters["arguments"]);
            await restored.DeleteAsync(saved.Id, saved.Version, default);
            var after = (await ReceiveAsync(restored, "delete")).Snapshot!;
            Assert.Equal(AutomationTaskLimits.MaximumTasks - 1, after.Tasks.Length);
            Assert.DoesNotContain(after.Tasks, t => t.Id == saved.Id);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public async Task MissingDetectionWithTimeWindowRemainsVisibleAndDeletableWithoutBlockingOtherTasks()
    {
        var path = Path.Combine(Path.GetTempPath(), $"axiom-missing-{Guid.NewGuid():N}.db");
        try
        {
            using var activity = new AutomationFixture();
            using var store = new SqliteAutomationTaskStore(path);
            var old = await store.SaveAsync(ProgramTask() with
            {
                Paused = false, SchemaVersion = 2, TimeWindow = new(540, 1080, 62),
                Detection = new("missing.detection", 1, ImmutableDictionary<string, string>.Empty)
            }, default);
            await using var runtime = new PluginTaskRuntime([new ProgramPlugin()], store, "synthetic", activity.Engine);
            await runtime.InitializeAsync();
            var router = new AutomationTaskRouter([runtime]);
            Assert.Throws<ArgumentException>(() => router.Resolve(old));
            var healthy = await runtime.SaveAsync(ProgramTask(), default);
            var snapshot = await runtime.ReadAsync(default);
            Assert.True(snapshot.DetectionAvailable);
            Assert.Equal(2, snapshot.Tasks.Length);
            Assert.Equal(old.TimeWindow, snapshot.Tasks.Single(t => t.Id == old.Id).TimeWindow);
            var state = snapshot.RunStates.Single(t => t.TaskId == old.Id);
            Assert.True(state.AutomaticallyPaused);
            Assert.Contains("暂不可用", state.Reason);
            Assert.Contains("暂不可用", (await runtime.ReadRuleStatusAsync(old.Id, default))!.Detection);
            Assert.Contains("已暂停", (await runtime.ReadRuleStatusAsync(healthy.Id, default))!.Execution);
            var owner = await router.FindOwnerAsync(old.Id, default);
            Assert.Same(runtime, owner);
            await Assert.ThrowsAsync<InvalidOperationException>(() => owner!.DeleteAsync(old.Id, old.Version + 1, default));
            await owner!.DeleteAsync(old.Id, old.Version, default);
            Assert.Null(await runtime.ReadRuleStatusAsync(old.Id, default));
            Assert.Null(await router.FindOwnerAsync(old.Id, default));
            Assert.Equal(healthy.Id, Assert.Single((await runtime.ReadAsync(default)).Tasks).Id);
            Assert.Equal(healthy.Id, Assert.Single(await store.ListAsync()).Id);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public async Task SmallRepliesRemainByteCompatibleAndInvalidStreamsAreRejectedBeforeAllocationOrDispatch()
    {
        var request = new AutomationMessage(1, "read", "test", DateTimeOffset.UtcNow.AddSeconds(10));
        var reply = new AutomationMessage(1, "snapshot", request.RequestId, Snapshot: new([], [], [], true, "", "", DateTimeOffset.UnixEpoch, []));
        using var legacy = new MemoryStream();
        using var wire = new MemoryStream();
        await AutomationProtocol.WriteAsync(legacy, reply, default);
        await AutomationProtocol.WriteSnapshotAsync(wire, reply, default);
        Assert.Equal(legacy.ToArray(), wire.ToArray());
        wire.Position = 0;
        Assert.NotNull((await AutomationProtocol.ReadAsync(wire, default)).Snapshot);
        Assert.Throws<InvalidDataException>(() => AutomationProtocol.ValidateRequest(request with { SnapshotBytes = 1 }, DateTimeOffset.UtcNow));
        async Task RejectAsync(int length, AutomationMessage read)
        {
            using var bad = new MemoryStream();
            await AutomationProtocol.WriteAsync(bad, new(1, "snapshot-stream", request.RequestId, SnapshotBytes: length), default);
            bad.Write(BitConverter.GetBytes(1));
            bad.Position = 0;
            await Assert.ThrowsAsync<InvalidDataException>(() => AutomationProtocol.ReadResponseAsync(bad, read, default));
        }
        await RejectAsync(AutomationProtocol.MaximumSnapshotBytes + 1, request);
        await RejectAsync(AutomationProtocol.MaximumFrame + 1, request with { Type = "shutdown" });
        await RejectAsync(AutomationProtocol.MaximumFrame + 1, request);
    }
}
