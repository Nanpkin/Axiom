using System.Collections.Immutable;
using System.IO.Pipes;
using Axiom.Contracts;
using Axiom.Domain;
using Axiom.Infrastructure;
using Axiom.ServiceHost;

namespace Axiom.Engine.Tests;

public sealed partial class PluginRuntimeTests
{
    [Fact(Timeout = 15000)]
    public async Task RetainedHotkeyDoesNotInheritStreamReasonBeforeReplacementSnapshot()
    {
        var sid = "test-" + Guid.NewGuid().ToString("N");
        var directory = Directory.CreateTempSubdirectory("axiom-hotkey-rebind-");
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(12));
            var token = timeout.Token;
            using var identity = System.Security.Principal.WindowsIdentity.GetCurrent();
            NamedPipeServerStream Pipe() => LocalPipeFactory.Create(ProviderProtocol.PipeName(sid), identity.User!.Value);
            using var first = Pipe();
            using var fixture = new AutomationFixture();
            using var store = new SqliteAutomationTaskStore(Path.Combine(directory.FullName, "tasks.db"));
            var action = new TaskInvocation("program.start", 1, ProgramCapabilities.Describe(true).Fields.Where(f => f.DefaultValue is not null)
                .ToImmutableDictionary(f => f.Id, f => f.DefaultValue!).Add("executable", @"C:\Apps\target.exe"));
            AutomationTask Hotkey(string chord) => new(Guid.NewGuid().ToString("D"), 0, "synthetic", false,
                new(HotkeyCapabilities.Pressed, 1, ImmutableDictionary<string, string>.Empty
                    .Add("chords", chord).Add(HotkeyCapabilities.StreamOnly, "true")), action);
            var saved = await store.SaveAsync(Hotkey("Ctrl+Alt+K"), token);
            await using var runtime = new PluginTaskRuntime([new ProgramPlugin(), new KeyboardPlugin()], store, sid, fixture.Engine);
            await runtime.InitializeAsync();
            await first.WaitForConnectionAsync(token);
            var initial = await ProviderProtocol.ReadAsync(first, token);
            var key = Assert.Single(initial.Resources!);

            async Task Snapshot(NamedPipeServerStream pipe, ProviderMessage request, string? reason)
            {
                await using var states = runtime.WatchRunStatesAsync(token, includeDetectionChanges: true).GetAsyncEnumerator(token);
                Assert.True(await states.MoveNextAsync());
                Assert.False((await runtime.ReadAsync(token)).DetectionAvailable);
                await ProviderProtocol.WriteAsync(pipe, new(1, "snapshot", request.RequestId, Samples: [.. request.Resources!.Select(resource =>
                    new ProviderSample(resource, StateQuality.Known, "axiom.event-count", 1, Number: 0m, Reason: reason))]), token);
                Assert.True(await states.MoveNextAsync());
                Assert.True((await runtime.ReadAsync(token)).DetectionAvailable);
            }
            async Task Check(string observation, string diagnostic)
            {
                var snapshot = await runtime.ReadAsync(token);
                Assert.Equal(observation, Assert.Single(snapshot.Observations, item => item.Name == key.ResourceId).Value);
                Assert.Equal(diagnostic, (await runtime.ReadRuleStatusAsync(saved.Id, token))!.Detection);
            }

            await Snapshot(first, initial, HotkeyCapabilities.WaitingForStream);
            await Check(HotkeyCapabilities.WaitingForStream, HotkeyCapabilities.WaitingForStream);

            using var second = Pipe();
            await runtime.SaveAsync(Hotkey("Ctrl+Alt+J"), token);
            await second.WaitForConnectionAsync(token);
            var replacement = await ProviderProtocol.ReadAsync(second, token);
            Assert.Contains(key, replacement.Resources!);
            Assert.Equal(2, replacement.Resources!.Length);
            // The new source exists, but no observation from it can have arrived yet.
            await Check("状态未知", "条件未知");
            await Snapshot(second, replacement, null);
            await Check("等待快捷键", "等待事件");
            await runtime.EnsureSafeToStopAsync(token);
        }
        finally { directory.Delete(true); }
    }
}
