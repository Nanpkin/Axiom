using Axiom.Contracts;
using Axiom.Domain;
using Axiom.Infrastructure;
using Axiom.WinUI;

namespace Axiom.Engine.Tests;

public sealed class ActivityNavigationTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StableReturnAcrossResizeInsertsFailuresAndCleanup(bool filtered)
    {
        var rule = Guid.NewGuid().ToString("D");
        var nav = new ActivityNavigation(filtered ? rule : null);
        var now = DateTimeOffset.UtcNow;
        var path = Path.Combine(Path.GetTempPath(), "axiom-navigation-" + Guid.NewGuid().ToString("N") + ".db");
        try
        {
            using var store = new SqliteActivityStore(path);
            var sample = new ActivityEvent(now, "任务", "已完成", "示例", Rules: [new(rule, 1)]);
            store.Append([.. Enumerable.Range(1, 10).Select(i => i % 2 == 1 ? sample : sample with { Rules = null })]);
            var sends = 0;
            Task<AutomationMessage> Send(AutomationMessage request)
            {
                sends++;
                Assert.Equal(filtered ? "read-rule-diagnostics" : "read-activity", request.Type);
                Assert.Equal(filtered ? rule : null, request.Id);
                var result = store.Read(request.ActivityBeforeId, request.ActivityPageSize!.Value, request.Id);
                return Task.FromResult(new AutomationMessage(1, "activity", request.RequestId, Activity: result));
            }
            long[] Ids() => [.. nav.Page!.Records.Select(r => r.Id)];
            await nav.ReadAsync(ActivityMove.Refresh, 2, Send);
            Assert.Equal(1, sends);
            var first = Ids();
            Assert.Equal(filtered ? new long[] { 9, 7 } : [10, 9], first);
            await nav.ReadAsync(ActivityMove.Older, 1, Send);
            var second = Ids();
            Assert.Equal(filtered ? new long[] { 5, 3 } : [8, 7], second);
            store.Append([sample, sample]);
            var route = new WorkbenchNavigation();
            route.Open(Page.Activity);
            var details = 0;
            await route.RefreshOnActivationAsync(true,
                () => nav.ReadAsync(ActivityMove.Refresh, 64, Send),
                () => { details++; return Task.CompletedTask; });
            Assert.Equal(1, details);
            Assert.Equal(2, sends);
            Assert.True(nav.HasNewer);
            Assert.Equal(second, Ids());
            await nav.ReadAsync(ActivityMove.Older, 60, Send);
            var third = Ids();
            Assert.Equal(filtered ? new long[] { 1 } : [6, 5], third);
            foreach (var move in new[] { ActivityMove.Newer, ActivityMove.Refresh })
            {
                await Assert.ThrowsAsync<IOException>(() => nav.ReadAsync(move, 64, _ => throw new IOException()));
                await Assert.ThrowsAsync<InvalidDataException>(() => nav.ReadAsync(move, 64, request =>
                    Task.FromResult(new AutomationMessage(1, "activity", request.RequestId, Activity: new([], null, "不可用")))));
                Assert.Equal(third, Ids());
            }
            await nav.ReadAsync(ActivityMove.Newer, 1, Send);
            Assert.Equal(second, Ids());
            await nav.ReadAsync(ActivityMove.Newer, 1, Send);
            Assert.Equal(first, Ids());
            Assert.False(nav.HasNewer);
            await route.RefreshOnActivationAsync(false,
                () => nav.ReadAsync(ActivityMove.Refresh, 3, Send),
                () => throw new InvalidOperationException("列表页不应请求详情。"));
            Assert.Equal(filtered ? new long[] { 12, 11, 9 } : [12, 11, 10], Ids());
            store.ClearBefore(now.AddSeconds(1));
            await nav.ReadAsync(ActivityMove.Older, 1, Send);
            Assert.Empty(Ids());
            Assert.True(nav.HasNewer);
            Assert.False(nav.HasOlder);
            store.Append([sample]);
            await nav.ReadAsync(ActivityMove.Newer, 1, Send);
            Assert.Empty(Ids());
            await nav.ReadAsync(ActivityMove.Refresh, 3, Send);
            Assert.Equal(13, Assert.Single(Ids()));
        }
        finally { foreach (var file in Directory.GetFiles(Path.GetDirectoryName(path)!, Path.GetFileName(path) + "*")) File.Delete(file); }
    }

    [Fact]
    public async Task LegacyRuleHistoryKeepsFilterAndDoesNotPopOnInvalidReply()
    {
        var nav = new ActivityNavigation(Guid.NewGuid().ToString("D"));
        var row = new ActivityRecord(3, new(DateTimeOffset.UnixEpoch, "任务", "测试", ""));
        await nav.ReadAsync(ActivityMove.Refresh, 1, request =>
        {
            Assert.Equal(nav.RuleId, request.Id);
            return Task.FromResult(request.Type == "read-rule-diagnostics"
                ? new AutomationMessage(1, "error", request.RequestId, Error: "请求字段无效。")
                : new AutomationMessage(1, "activity", request.RequestId, Activity: new([row], 3)));
        });
        await Assert.ThrowsAsync<InvalidDataException>(() => nav.ReadAsync(ActivityMove.Older, 10, request =>
            Task.FromResult(new AutomationMessage(1, "activity", request.RequestId, Activity: new([row], 3)))));
        Assert.False(nav.HasNewer);
        Assert.True(nav.HasOlder);
    }
}
