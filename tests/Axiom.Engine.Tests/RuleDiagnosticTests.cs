using Axiom.Contracts;
using Axiom.Domain;
using Axiom.Infrastructure;
using Axiom.ServiceHost;

namespace Axiom.Engine.Tests;

public sealed class RuleDiagnosticTests
{
    [Fact]
    public void CurrentEvaluationSeparatesPriorityConflictOverrideAndAutomaticPauseWithoutEchoingReasons()
    {
        using var f = new AutomationFixture();
        RuleStatus Read(long version = 1) => RuleStatusPresentation.Describe(f.Engine.ReadRuleExecution("rule"), version, f.Clock.UtcNow);
        f.Engine.SetRule(f.Rule());
        Assert.Equal("条件不成立", Read().Detection);
        f.Engine.SetRule(f.Rule("other", target: false));
        f.Update(true);
        Assert.Contains("冲突", Read().Execution);
        f.Engine.SetRule(f.Rule("other", priority: 2, target: false, version: 2));
        Assert.Contains("未被选中", Read().Execution);
        f.Engine.TakeOverride(AutomationFixture.Output, "owner", "private");
        Assert.Contains("接管", Read().Execution);
        f.Engine.SetRuleAutomaticPause("rule", "private");
        Assert.DoesNotContain("private", Read().ToString());
        Assert.Contains("自动暂停", Read().Execution);
        Assert.Contains("暂无", Read(2).Detection);
        f.Engine.RemoveRule("rule");
        Assert.Null(f.Engine.ReadRuleExecution("rule"));
    }

    [Fact]
    public async Task ReplacedVersionDoesNotClaimAnEarlierFlightOnTheSameResource()
    {
        var executor = new ControlledExecutor();
        using var f = new AutomationFixture(executor);
        f.Engine.SetRule(f.Rule(command: true)); f.Engine.StartExecution(); f.Update(true);
        var call = await executor.NextAsync().WaitAsync(TimeSpan.FromSeconds(5));
        try
        {
            Assert.Equal(DecisionStatus.Running, f.Engine.ReadRuleExecution("rule")!.OwnWork);
            f.Engine.SetRule(f.Rule(command: true, version: 2));
            Assert.Null(f.Engine.ReadRuleExecution("rule")!.OwnWork);
        }
        finally { call.Complete(); }
    }

    [Fact]
    public void FollowUsesItsSecondTargetOnFalseAndWaitsOnUnknown()
    {
        using var f = new AutomationFixture();
        var rule = f.Rule();
        f.Engine.SetRule(new(rule.Id, rule.Version, rule.Principal, rule.Scope, rule.Condition,
            RuleAction.Follow(rule.Action.Key, rule.Action.Value, StateValue.From(AutomationFixture.Schema, false)), priority: 0));
        RuleStatus Read() => RuleStatusPresentation.Describe(f.Engine.ReadRuleExecution(rule.Id), rule.Version, f.Clock.UtcNow);
        Assert.Contains("另一侧目标", Read().Detection);
        f.Engine.SetRuleAutomaticPause(rule.Id, "等待主屏HDR开启。");
        Assert.Contains("等待主屏HDR开启", Read().Execution);
        Assert.Contains("未知", Read().Detection);
    }

    [Fact]
    public async Task OptInOutcomesSpanPagesWithoutExposingDetailsOrChangingLegacyResponses()
    {
        var path = Path.Combine(Path.GetTempPath(), $"axiom-diagnostic-{Guid.NewGuid():N}.db");
        var at = DateTimeOffset.UtcNow;
        var id = Guid.NewGuid().ToString("D");
        var request = new AutomationMessage(1, "read-rule-diagnostics", "query", at.AddSeconds(5), Id: id, ActivityPageSize: 1);
        AutomationProtocol.ValidateRequest(request, at);
        Assert.Throws<InvalidDataException>(() => AutomationProtocol.ValidateRequest(request with { Id = null }, at));
        Assert.Throws<InvalidDataException>(() => AutomationProtocol.ValidateRequest(request, at, true));
        try
        {
            using var store = new SqliteActivityStore(path);
            await using var journal = new ActivityJournal(store);
            using var fixture = new Fixture(); fixture.Engine.ConfigureActivityHistory(journal, "owner");
            var entry = new ActivityEvent(at, "自动化任务", "条件设置已确认", "private", Rules: [new(id, 1)]);
            journal.Record(entry);
            journal.Record(entry with { Title = "条件设置释放未确认", Level = ActivityLevel.Warning });
            journal.Record(entry with { Title = "任务已保存", Rules = [new(id, 2)] });
            journal.Record(entry with { Title = "自动化动作未完成", Rules = [new(Guid.NewGuid().ToString("D"), 1)] });
            var legacy = await fixture.Engine.ReadActivityAsync("owner", null, 1, default, id);
            using var stream = new MemoryStream();
            await AutomationProtocol.WriteAsync(stream, new(1, "activity", "query", Activity: legacy), default);
            var json = System.Text.Encoding.UTF8.GetString(stream.ToArray(), 4, (int)stream.Length - 4);
            Assert.DoesNotContain("LatestAction", json, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("LatestRelease", json, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("CurrentRule", json, StringComparison.OrdinalIgnoreCase);
            var page = await fixture.Engine.ReadActivityAsync("owner", 2, 1, default, id, true);
            Assert.Equal("条件设置已确认", page.LatestAction!.Title);
            Assert.Equal(1, page.LatestAction.Version);
            Assert.DoesNotContain("private", page.LatestAction.ToString());
            Assert.Equal(ActivityLevel.Warning, page.LatestRelease!.Level);
            Assert.Equal(2, page.LatestRelease.RecordId);
            var empty = await fixture.Engine.ReadActivityAsync("owner", null, 1, default, Guid.NewGuid().ToString("D"), true);
            Assert.Null(empty.LatestAction);
            Assert.Null(empty.LatestRelease);
        }
        finally { File.Delete(path); }
    }
}
