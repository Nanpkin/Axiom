using System.Collections.Immutable;
using System.Text;
using Axiom.Contracts;
using Axiom.Domain;
using Axiom.ServiceHost;

namespace Axiom.Engine.Tests;

public sealed class CompositeDiagnosticTests
{
    private static readonly TaskInvocation Detection = new(ExternalDisplayCapabilities.Active, 1,
        ImmutableDictionary<string, string>.Empty.Add("private-target", @"C:\Private\device-key"));
    private static TaskDetectionExpression Leaf() => new("leaf", Detection);
    private static RuleCondition Match(ResourceKey key) => RuleCondition.Equal(key, StateValue.From(AutomationFixture.Schema, true));
    private static RuleConditionReport Report(AutomationFixture fixture, TaskDetectionExpression expression) =>
        RuleStatusPresentation.Conditions(expression, fixture.Engine.InspectConditions("rule", 1)!, [ExternalDisplayCapabilities.Descriptor]);

    [Fact]
    public async Task NestedThreeValuedLogicUsesEditorOrderAndHidesExpandedTargetsWithoutRearming()
    {
        var executor = new ControlledExecutor();
        using var f = new AutomationFixture(executor);
        var first = Match(AutomationFixture.Input);
        var second = Match(AutomationFixture.Noise);
        var rule = f.Rule(command: true);
        var expression = new TaskDetectionExpression("all", Children:
        [
            new("any", Children: [Leaf(), Leaf()]),
            new("not", Children: [Leaf()])
        ]);
        // One logical leaf can expand into multiple native dependencies.
        var condition = RuleCondition.All(RuleCondition.Any(first, second), RuleCondition.Not(RuleCondition.All(first, second)));
        f.Engine.SetRule(new(rule.Id, 1, "owner", rule.Scope, condition, rule.Action));
        f.Engine.StartExecution();
        f.Engine.Update(f.Source, ++f.Sequence, new(AutomationFixture.Noise, StateQuality.Unavailable, null, f.Clock.UtcNow));
        var before = f.Engine.GetRuleEvaluation("rule");
        var report = Report(f, expression);
        Assert.Equal([0, 1, 2, 2, 1, 2], report.Rows.Select(row => row.Depth));
        Assert.Equal(["全部满足", "任一满足", "条件 1 · 外接显示器状态", "条件 2 · 外接显示器状态", "取反", "条件 3 · 外接显示器状态"],
            report.Rows.Select(row => row.Label));
        Assert.Equal([TruthValue.Unknown, TruthValue.Unknown, TruthValue.False, TruthValue.Unknown, TruthValue.True, TruthValue.False],
            report.Rows.Select(row => row.Value));
        Assert.Equal("检测不可用", report.Rows[3].Reason);
        Assert.Equal(before, f.Engine.GetRuleEvaluation("rule"));
        Assert.Equal(0, executor.Count);
        f.Update(false, AutomationFixture.Noise);
        f.Update(true);
        var command = await executor.NextAsync().WaitAsync(TimeSpan.FromSeconds(4));
        try
        {
            for (var i = 0; i < 10; i++)
            {
                var observed = Report(f, expression);
                Assert.Equal(TruthValue.True, observed.Rows[0].Value);
                Assert.Contains("执行中", observed.Status.Execution);
            }
        }
        finally { command.Complete(); }
        await f.Engine.WaitForIdleAsync();
        Assert.Equal(1, executor.Count);
        f.Engine.SetRule(f.Rule(version: 2));
        Assert.Null(f.Engine.InspectConditions("rule", 1));
        f.Engine.RemoveRule("rule");
        Assert.Null(f.Engine.InspectConditions("rule", 2));
    }

    [Fact]
    public void FollowAndPausePreserveEligibilityAndNeverRevealValuesFromOtherActiveSubscribers()
    {
        using var f = new AutomationFixture();
        var rule = f.Rule();
        var expression = new TaskDetectionExpression("all", Children: [Leaf(), Leaf()]);
        var condition = RuleCondition.All(Match(AutomationFixture.Input), Match(AutomationFixture.Noise));
        var follow = RuleAction.Follow(rule.Action.Key, rule.Action.Value, StateValue.From(AutomationFixture.Schema, false));
        f.Engine.SetRule(new(rule.Id, 1, "owner", rule.Scope, condition, follow));
        var report = Report(f, expression);
        Assert.True(report.Follow);
        Assert.Contains("另一侧", report.Status.Detection);
        f.Authorization.AllowObserve = false;
        Assert.All(Report(f, expression).Rows, row => Assert.Equal(TruthValue.Unknown, row.Value));
        f.Authorization.AllowObserve = true;
        f.Engine.SetRuleAutomaticPause("rule", "private-automatic-pause");
        f.Update(true);
        var paused = Report(f, expression);
        Assert.All(paused.Rows, row => Assert.Equal(TruthValue.Unknown, row.Value));
        Assert.Contains("自动暂停", paused.Status.Execution);
        Assert.DoesNotContain("private", paused.Status.Execution);
        f.Engine.SetRuleAutomaticPause("rule", null);
        Assert.Contains("新快照", Report(f, expression).Status.Execution);
        f.Engine.SetRule(new(rule.Id, 2, "owner", rule.Scope, condition, follow, enabled: false));
        var disabled = f.Engine.InspectConditions("rule", 2)!;
        Assert.Equal(TruthValue.Unknown, disabled.Root.Value);
        Assert.Contains("已暂停", RuleStatusPresentation.Conditions(expression, disabled, []).Status.Execution);
    }

    [Fact]
    public void TimeGuardAndPendingDurationAreNotMistakenForTheRawCondition()
    {
        using var f = new AutomationFixture();
        var rule = f.Rule(command: true);
        var expression = new TaskDetectionExpression("any", Children: [Leaf(), Leaf()]);
        var condition = RuleCondition.Any(Match(AutomationFixture.Input), Match(AutomationFixture.Noise));
        f.Engine.SetRule(new(rule.Id, 1, "owner", rule.Scope, condition, rule.Action, timing: new(timeWindow: new(30, 60, 127))));
        f.Update(true);
        var outside = Report(f, expression);
        Assert.False(outside.InsideWindow);
        Assert.Equal(TruthValue.True, outside.Rows[0].Value);
        Assert.Contains("时段", outside.Status.Execution);
        f.Clock.Advance(TimeSpan.FromMinutes(31));
        Assert.True(Report(f, expression).InsideWindow);
        Assert.Contains("已跳过", Report(f, expression).Status.Execution);
        f.Engine.SetRule(new(rule.Id, 2, "owner", rule.Scope, condition, rule.Action, timing: new(minimumDuration: TimeSpan.FromSeconds(30))));
        var waiting = RuleStatusPresentation.Conditions(expression, f.Engine.InspectConditions("rule", 2)!, []);
        Assert.Equal(TruthValue.True, waiting.Rows[0].Value);
        Assert.Contains("仍在确认", waiting.Status.Detection);
        Assert.Contains("持续", waiting.Status.Execution);
    }

    [Fact]
    public async Task SeparateVersionBoundRequestDoesNotExpandHistoryOrTransmitPrivateParameters()
    {
        var now = DateTimeOffset.UtcNow;
        var request = new AutomationMessage(1, "read-rule-conditions", "request", now.AddSeconds(6),
            Id: Guid.NewGuid().ToString("D"), ExpectedVersion: 1);
        AutomationProtocol.ValidateRequest(request, now);
        foreach (var invalid in new[] { request with { Id = "not-guid" }, request with { ExpectedVersion = null },
            request with { ExpectedVersion = 0 }, request with { ActivityBeforeId = 1 }, request with { ActivityPageSize = 1 } })
            Assert.Throws<InvalidDataException>(() => AutomationProtocol.ValidateRequest(invalid, now));
        Assert.Throws<InvalidDataException>(() => AutomationProtocol.ValidateRequest(request, now, shortcutAgent: true));
        using var f = new AutomationFixture();
        var expression = new TaskDetectionExpression("all", Children: [.. Enumerable.Range(1, 16).Select(_ =>
            new TaskDetectionExpression("not", Children: [new("not", Children: [Leaf()])]))]);
        var condition = RuleCondition.All([.. Enumerable.Range(1, 16).Select(_ =>
            RuleCondition.Not(RuleCondition.Not(Match(AutomationFixture.Input))))]);
        f.Engine.SetRule(new("rule", 1, "owner", ResourceScope.Machine, condition, f.Rule().Action));
        f.Engine.SetRuleAutomaticPause("rule", "private-automatic-pause");
        var result = Report(f, expression);
        Assert.Equal(49, result.Rows.Length);
        Assert.Throws<InvalidDataException>(() => AutomationProtocol.ValidateRequest(request with { Conditions = result }, now));
        using var wire = new MemoryStream();
        await AutomationProtocol.WriteAsync(wire, new(1, "rule-conditions", request.RequestId, Conditions: result), default);
        Assert.True(wire.Length < AutomationProtocol.MaximumFrame);
        var text = Encoding.UTF8.GetString(wire.ToArray());
        foreach (var fragment in new[] { "private", "device-key", "active-paths", "Parameters", "ResourceId", "noise" })
            Assert.DoesNotContain(fragment, text, StringComparison.OrdinalIgnoreCase);
        wire.Position = 0;
        var reply = await AutomationProtocol.ReadResponseAsync(wire, request, default);
        Assert.Equal(result.Rows, reply.Conditions!.Rows);
        using var legacy = new MemoryStream();
        await AutomationProtocol.WriteAsync(legacy, new(1, "activity", "legacy", Activity: new([], null)), default);
        Assert.DoesNotContain("\"Conditions\"", Encoding.UTF8.GetString(legacy.ToArray()));
    }
}
