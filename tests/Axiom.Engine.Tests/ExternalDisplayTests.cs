using System.Collections.Immutable;
using System.Threading.Channels;
using Axiom.Contracts;
using Axiom.Domain;
using Axiom.Infrastructure;
using Axiom.Providers.Windows;
using Axiom.ServiceHost;

namespace Axiom.Engine.Tests;

public sealed class ExternalDisplayTests
{
    private static TaskInvocation Detection(string state = "external") =>
        new(ExternalDisplayCapabilities.Active, 1, ImmutableDictionary<string, string>.Empty.Add("state", state));

    [Fact]
    public async Task PausedCompositeRoundTripsAndBothStatesShareTheSameSessionResource()
    {
        var detector = new ExternalDisplayPlugin();
        Assert.True(detector.Descriptor.IsStateCondition);
        var field = Assert.Single(detector.Descriptor.Fields);
        Assert.Equal("external", field.DefaultValue);
        Assert.Equal(["external", "internal-only"], field.Choices.Select(c => c.Value));
        Assert.Contains(new(ExternalDisplayCapabilities.Active, KeepAwakeCapabilities.Hold), detector.Combinations);
        var compiler = new AutomationTaskCompiler(supportsCompositeDetection: true);
        foreach (var module in BuiltInAutomationPlugins.Create())
        {
            foreach (var detection in module.Detections) compiler.Register(detection);
            foreach (var action in module.Actions) compiler.Register(action);
            foreach (var pair in module.Combinations) compiler.RegisterCombination(pair);
        }
        var scope = ResourceScope.Session("owner", 1);
        var hdr = new TaskInvocation(HdrStateCapabilities.State, 1, ImmutableDictionary<string, string>.Empty.Add("state", "on"));
        var task = new AutomationTask(Guid.NewGuid().ToString("D"), 0, "synthetic", true, Detection(),
            new(KeepAwakeCapabilities.Hold, 1, ImmutableDictionary<string, string>.Empty.Add("target", "system")), 3,
            DetectionExpression: new("all", Children: [new("leaf", Detection()), new("leaf", hdr)]));
        var path = Path.Combine(Path.GetTempPath(), "axiom-external-" + Guid.NewGuid().ToString("N") + ".db");
        try
        {
            using (var store = new SqliteAutomationTaskStore(path)) await store.SaveAsync(task, default);
            using var reopened = new SqliteAutomationTaskStore(path);
            var rule = compiler.Compile(Assert.Single(await reopened.ListAsync()), "owner", scope);
            Assert.False(rule.Enabled);
            Assert.Equal(2, rule.Condition.Dependencies.Count);
            Assert.Contains(detector.Compile(Detection("internal-only"), scope).Key!, rule.Condition.Dependencies);
            Assert.False(ExternalDisplayCapabilities.Validate(Detection("internal-only")));
            Assert.True(ExternalDisplayCapabilities.Validate(Detection()));
        }
        finally { foreach (var file in Directory.GetFiles(Path.GetDirectoryName(path)!, Path.GetFileName(path) + "*")) File.Delete(file); }
        foreach (var invalid in new[] { Detection("internal"), Detection(""), Detection("EXTERNAL"), Detection() with { SchemaVersion = 2 },
            Detection() with { CapabilityId = DisplayCountCapabilities.Count }, Detection() with { Parameters = Detection().Parameters.Add("path", "secret") } })
            Assert.Throws<ArgumentException>(() => detector.Compile(invalid, scope));
    }

    [Fact]
    public void ActiveTargetsIncludeSingleDesktopAndClonesButDoNotGuessFromIndirectOrUnavailableOutputs()
    {
        Assert.True(WindowsExternalDisplay.IsLocalConsole(1, 1, false));
        Assert.False(WindowsExternalDisplay.IsLocalConsole(1, 1, true));
        Assert.False(WindowsExternalDisplay.IsLocalConsole(2, 1, false));
        Assert.False(WindowsExternalDisplay.IsLocalConsole(1, uint.MaxValue, false));
        Assert.Null(WindowsExternalDisplay.Classify([]));
        foreach (uint panel in new uint[] { 6, 11, 13, 0x80000000 })
        {
            Assert.False(WindowsExternalDisplay.Classify([(panel, true)]));
            foreach (uint external in new uint[] { 0, 4, 5, 10, 12, 18 })
            {
                Assert.True(WindowsExternalDisplay.Classify([(external, true)]));
                Assert.True(WindowsExternalDisplay.Classify([(panel, true), (external, true)]));
                Assert.Null(WindowsExternalDisplay.Classify([(panel, true), (external, false)]));
            }
        }
        foreach (uint uncertain in new uint[] { 15, 16, 17, 99, uint.MaxValue })
        {
            Assert.Null(WindowsExternalDisplay.Classify([(uncertain, true)]));
            Assert.Null(WindowsExternalDisplay.Classify([(11, true), (uncertain, true)]));
            Assert.True(WindowsExternalDisplay.Classify([(uncertain, true), (5, true)]));
        }
    }

    [Fact(Timeout = 10000)]
    public async Task CoalescesMonitorBurstsAndRebaselinesAfterAccessLossSuspendAndDetach()
    {
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var changes = Channel.CreateBounded<string>(64);
        var results = Channel.CreateBounded<(bool? Value, bool Baseline)>(16);
        var calls = 0;
        for (var i = 0; i < 64; i++) Assert.True(changes.Writer.TryWrite("display-changed"));
        var run = WindowsExternalDisplay.ObserveAsync(changes.Reader, () => ++calls switch
        {
            1 => false, 2 => true, 3 => changes.Writer.TryWrite("display-changed"), 4 => throw new UnauthorizedAccessException(), _ => false
        }, (value, baseline) => Assert.True(results.Writer.TryWrite((value, baseline))), stop.Token);
        async Task Check(bool? value, bool baseline, params string[] hints)
        {
            foreach (var hint in hints) Assert.True(changes.Writer.TryWrite(hint));
            Assert.Equal((value, baseline), await results.Reader.ReadAsync(stop.Token));
        }
        await Check(false, true);
        await Check(true, false);
        Assert.Equal(2, calls);
        await Check(null, false, "locked", "display-changed");
        await Check(false, true, "display-changed");
        await Check(null, true, "monitor-detach");
        await Check(null, true, "monitor-suspend");
        await Check(null, true, "monitor-attach");
        await Check(false, true, "resumed");
        Assert.Equal(6, calls); // baseline, burst, duplicate, denied, recovery and final resume
        stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);
    }

    [Fact]
    public async Task LossDuringReadOrCancellationNeverPublishesStaleState()
    {
        var changes = Channel.CreateBounded<string>(1);
        var lost = false;
        using var stop = new CancellationTokenSource();
        await Assert.ThrowsAsync<IOException>(() => WindowsExternalDisplay.ObserveAsync(changes.Reader,
            () => lost = true, (_, _) => Assert.Fail(), stop.Token, () => lost));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => WindowsExternalDisplay.ObserveAsync(changes.Reader,
            () => { stop.Cancel(); return false; }, (_, _) => Assert.Fail(), stop.Token));
    }

    [Theory(Timeout = 10000)]
    [InlineData("external", true)]
    [InlineData("internal-only", false)]
    public async Task CommandFiresOnNewEdgeOnlyAndPauseReleasesTheSubscription(string state, bool match)
    {
        var executor = new ControlledExecutor();
        using var fixture = new AutomationFixture(executor);
        var schema = new ValueSchema("axiom.bool", 1);
        fixture.Engine.RegisterCapability(AutomationFixture.Binding(ExternalDisplayCapabilities.Active, schema: schema));
        var condition = new ExternalDisplayPlugin().Compile(Detection(state), ResourceScope.Machine);
        var key = condition.Key!;
        var source = fixture.Engine.RegisterSource("synthetic", [key]);
        long sequence = 0;
        void Set(bool? value, bool baseline = false)
        {
            var sample = new Observation(key, value.HasValue ? StateQuality.Known : StateQuality.Unknown,
                value.HasValue ? StateValue.From(schema, value.Value) : null, fixture.Clock.UtcNow);
            Assert.Equal(value switch { true => "有外接屏参与显示", false => "仅内置屏", null => "状态未知" },
                TaskObservationPresentation.Describe(sample, null, []).Value);
            if (baseline) fixture.Engine.ApplySnapshot(source, ++sequence, [sample]);
            else fixture.Engine.Update(source, ++sequence, sample);
        }
        var rule = new RuleDefinition("synthetic", 1, "owner", ResourceScope.Machine, condition,
            RuleAction.Command(AutomationFixture.Output, StateValue.From(AutomationFixture.Schema, true)));
        Set(match, true);
        fixture.Engine.SetRule(rule);
        fixture.Engine.StartExecution();
        Set(null);
        Set(match, true);
        await fixture.Engine.WaitForIdleAsync();
        Assert.Equal(0, executor.Count);
        Set(!match);
        Set(match);
        (await executor.NextAsync()).Complete();
        await fixture.Engine.WaitForIdleAsync();
        Assert.Equal(1, executor.Count);
        fixture.Engine.SetRule(new(rule.Id, 2, rule.Principal, rule.Scope, condition, rule.Action, enabled: false));
        Assert.DoesNotContain(key, fixture.Engine.GetObservationPlan().References.Keys);
        Set(!match);
        Set(match);
        fixture.Engine.SetRule(new(rule.Id, 3, rule.Principal, rule.Scope, condition, rule.Action));
        await fixture.Engine.WaitForIdleAsync();
        Assert.Equal(1, executor.Count);
    }
}
