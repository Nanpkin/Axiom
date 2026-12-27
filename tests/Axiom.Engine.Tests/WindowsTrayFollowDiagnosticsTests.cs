using System.Collections.Immutable;
using System.IO.Pipes;
using Axiom.Contracts;
using Axiom.Domain;
using Axiom.Infrastructure;
using Axiom.Providers.Windows;
using Axiom.ServiceHost;
using Axiom.SessionAgent;

namespace Axiom.Engine.Tests;

public sealed class WindowsTrayFollowDiagnosticsTests
{
    [Theory]
    [InlineData("共享 GUID 隐藏后读回可见图标 0 个。", false, "已隐藏", ActivityLevel.Success)]
    [InlineData("共享 GUID 显示后读回可见图标 1 个。", true, "已显示", ActivityLevel.Success)]
    [InlineData("已核对可见图标 2 个。", true, "已显示", ActivityLevel.Success)]
    [InlineData("共享 GUID 隐藏后读回仍可见。", false, "仍可见", ActivityLevel.Warning)]
    [InlineData("存在多个候选进程，未操作。", false, "多个候选进程", ActivityLevel.Warning)]
    [InlineData("共享 GUID 已请求重建，等待图标出现。", true, "等待图标重建", ActivityLevel.Information)]
    [InlineData("共享 GUID 无唯一重建窗口所属进程，未操作。", true, "无法确认重建窗口", ActivityLevel.Warning)]
    [InlineData("等待目标进程启动。", false, "等待程序启动", ActivityLevel.Information)]
    [InlineData("未发现可见图标，继续监听。", false, "未发现可见图标", ActivityLevel.Information)]
    [InlineData("显示后读回可见图标 1 个。", false, "未确认", ActivityLevel.Warning)]
    [InlineData("显示后读回可见图标 0 个。", true, "未确认", ActivityLevel.Warning)]
    [InlineData("显示后读回可见图标 个。", true, "未确认", ActivityLevel.Warning)]
    [InlineData("private", true, "未确认", ActivityLevel.Warning)]
    public void OnlyExplicitReadbackConfirmsAnIcon(string detail, bool show, string result, ActivityLevel level)
    {
        var check = TrayCheck.Describe("托盘跟随：" + detail, show);
        Assert.Equal(result, check.Result);
        Assert.Equal(level, check.Level);
        Assert.DoesNotContain("private", check.Detail);
    }

    private static TaskInvocation Action => new(ConditionRestoreCapabilities.TrayVisibility, 1,
        ImmutableDictionary<string, string>.Empty.Add("executable", @"C:\Synthetic\Tray.exe")
            .Add("followCondition", "true").Add("delaySeconds", "0"));

    private sealed class FastPolicy : IRestorableSettingSession, ISettingProgress
    {
        public event Action<string>? Changed;
        public Task<RestorableSettingResult> ApplyAsync(IReadOnlyDictionary<string, string> parameters, CancellationToken token)
        {
            Changed?.Invoke("托盘跟随：存在多个候选进程，未操作。");
            return Task.FromResult(new RestorableSettingResult(true, "policy only", true));
        }
        public Task<RestorableSettingResult> ReleaseAsync(CancellationToken token) =>
            Task.FromResult(new RestorableSettingResult(true, "released", false));
        public ValueTask DisposeAsync() => default;
    }

    [Fact]
    public async Task EarlySessionProgressIsCorrelatedAndReleasedSnapshotsCarryNoLeaseId()
    {
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var leaseTarget = Action with { Parameters = Action.Parameters.Add("visible", "false") };
        var provider = new RestorableSettingCapabilityProvider(Action.CapabilityId,
            (_, _) => Task.FromResult<IRestorableSettingSession>(new FastPolicy()),
            ConditionRestoreCapabilities.Validate, ConditionRestoreCapabilities.ResourceId);
        List<ProviderSample> samples = [];
        var watching = provider.ObserveAsync([new(Action.CapabilityId, ConditionRestoreCapabilities.ResourceId(Action))],
            change => samples.AddRange(change.Samples), stop.Token);
        try
        {
            await using (await provider.AcquireAsync(leaseTarget, stop.Token, "lease-a"))
            {
                Assert.Equal("lease-a", samples[^1].LeaseRequestId);
                Assert.Contains("多个候选进程", samples[^1].Reason);
            }
            Assert.Null(samples[^1].LeaseRequestId);
            Assert.Equal("", samples[^1].Text);
        }
        finally { stop.Cancel(); await Assert.ThrowsAnyAsync<OperationCanceledException>(() => watching); }
    }

    [Fact(Timeout = 20000)]
    public async Task BluetoothSwitchAndEditKeepEarlyReportsOnTheOwningVersionOnly()
    {
        if (!OperatingSystem.IsWindows()) return;
        var sid = "synthetic-follow-" + Guid.NewGuid().ToString("N");
        var user = System.Security.Principal.WindowsIdentity.GetCurrent().User!.Value;
        var directory = Directory.CreateTempSubdirectory("axiom-follow-");
        try
        {
            using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            var token = stop.Token;
            using var activity = new AutomationFixture();
            using var history = new SqliteActivityStore(Path.Combine(directory.FullName, "history.db"));
            await using var journal = new ActivityJournal(history);
            activity.Engine.ConfigureActivityHistory(journal, "owner");
            using var store = new SqliteAutomationTaskStore(Path.Combine(directory.FullName, "tasks.db"));
            var input = new TaskInvocation(BluetoothDeviceCapabilities.Connected, 1,
                ImmutableDictionary<string, string>.Empty.Add("deviceNames", "Synthetic"));
            var task = await store.SaveAsync(new(Guid.NewGuid().ToString("D"), 0, "sample", false, input, Action), token);
            var other = await store.SaveAsync(task with { Id = Guid.NewGuid().ToString("D"), Version = 0, Paused = true }, token);
            NamedPipeServerStream Pipe() => LocalPipeFactory.Create(ProviderProtocol.PipeName(sid), user, 8);
            using var observer = Pipe();
            var connected = observer.WaitForConnectionAsync(token);
            await using var runtime = new PluginTaskRuntime([new BluetoothDevicePlugin(), new ConditionRestorePlugin()], store, sid, activity.Engine);
            await runtime.InitializeAsync();
            await connected;
            var request = await ProviderProtocol.ReadAsync(observer, token);
            Assert.StartsWith(ProviderProtocol.LeaseProgressPrefix, request.RequestId);
            var device = request.Resources!.Single(r => r.CapabilityId == input.CapabilityId);
            var resource = request.Resources!.Single(r => r.CapabilityId == Action.CapabilityId);
            long sequence = 0;
            Task Send(params ProviderSample[] samples) => ProviderProtocol.WriteAsync(observer,
                new(1, sequence == 0 ? "snapshot" : "update", request.RequestId, Sequence: sequence++, Samples: samples), token);
            ProviderSample Bluetooth(bool value) => new(device, StateQuality.Known, "axiom.bool", 1, Boolean: value);
            ProviderSample Owned(string text) => new(resource, StateQuality.Known, RestorableSettingInvocations.Schema.Id, 1, Text: text);
            Task Reply(Stream pipe, ProviderMessage message) => ProviderProtocol.WriteAsync(pipe,
                new(1, "lease-setting-result", message.RequestId, Sequence: message.Sequence, Status: OutcomeStatus.Succeeded, Reason: "policy only"), token);
            Task<ActivityPage> Page() => activity.Engine.ReadActivityAsync("owner", null, 64, token, task.Id, true);
            async Task WaitFor(string expected)
            {
                for (var i = 0; i < 150; i++)
                {
                    if ((await runtime.ReadRuleStatusAsync(task.Id, token))?.Execution.Contains(expected) == true) return;
                    await Task.Delay(15, token);
                }
                Assert.Contains(expected, (await runtime.ReadRuleStatusAsync(task.Id, token))?.Execution);
            }

            ProviderSample? stale = null;
            for (var i = 0; i < 3; i++)
            {
                using var lease = Pipe();
                var accepted = lease.WaitForConnectionAsync(token);
                if (i == 0) await Send(Bluetooth(false), Owned(""));
                else await Send(Bluetooth(i == 1));
                await accepted;
                var acquire = await ProviderProtocol.ReadAsync(lease, token);
                Assert.Equal(i == 1 ? "true" : "false", acquire.Invocation!.Parameters["visible"]);
                var sample = Owned(RestorableSettingInvocations.Encode(acquire.Invocation)) with
                {
                    LeaseRequestId = acquire.RequestId,
                    Reason = "托盘跟随：" + (i switch
                    {
                        0 => "存在多个候选进程，未操作。",
                        1 => "显示后读回可见图标 1 个。",
                        _ => "隐藏后读回可见图标 0 个。"
                    })
                };
                if (i == 0) stale = sample;
                if (i == 2) await Send(stale!);
                await Send(sample);
                if (i == 0) await Task.Delay(50, token);
                await Reply(lease, acquire);
                await Send(sample);
                await WaitFor(i switch { 0 => "多个候选进程", 1 => "显示后读回", _ => "隐藏后读回" });
                if (i == 2)
                {
                    await Send(stale!);
                    await Send(sample with { LeaseRequestId = null, Reason = stale!.Reason });
                    await Send(sample with { Reason = "托盘跟随：共享 GUID 隐藏后读回仍可见。" });
                    await WaitFor("仍可见");
                }
                var page = await Page();
                Assert.Equal(task.Version, page.LatestAction!.Version);
                Assert.Equal(i == 1 ? ActivityLevel.Success : ActivityLevel.Warning, page.LatestAction.Level);
                Assert.Equal(i == 2 ? 4 : i + 1, page.Records.Count(r => r.Event.Title.StartsWith("托盘核对 · ", StringComparison.Ordinal)));
                Assert.All(page.Records.Where(r => r.Event.Title == "托盘跟随已启用"), r => Assert.Equal(ActivityLevel.Information, r.Event.Level));
                Assert.Null((await activity.Engine.ReadActivityAsync("owner", null, 1, token, other.Id, true)).LatestAction);
                if (i == 1) task = await runtime.SaveAsync(task with { Title = "renamed" }, token);
                var stopping = i == 2 ? runtime.EnsureSafeToStopAsync(token) : Task.CompletedTask;
                if (i < 2) await Send(Bluetooth(i == 0));
                var release = await ProviderProtocol.ReadAsync(lease, token);
                Assert.Equal("lease-setting-release", release.Type);
                if (i < 2) await Send(Owned(""));
                await Reply(lease, release);
                await stopping;
            }
        }
        finally { directory.Delete(true); }
    }
}
