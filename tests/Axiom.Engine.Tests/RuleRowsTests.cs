using System.Collections.Immutable;
using Axiom.Contracts;
using Axiom.Domain;
using Axiom.WinUI;

namespace Axiom.Engine.Tests;

public sealed class RuleRowsTests
{
    private sealed record Row(AutomationTask Task, bool Highlighted);

    private static AutomationSnapshot Catalog()
    {
        var screen = ExternalDisplayCapabilities.Descriptor;
        var volume = OutputVolumeCapabilities.Descriptor;
        var detection = new TaskInvocation(screen.Id, 1, ImmutableDictionary<string, string>.Empty.Add("state", "external"));
        var action = new TaskInvocation(volume.Id, 1, ImmutableDictionary<string, string>.Empty
            .Add(OutputVolumeCapabilities.Field, new string('A', 64)).Add("percent", "30").Add("delaySeconds", "0"));
        return new([.. Enumerable.Range(0, 128).Select(i => new AutomationTask(Guid.NewGuid().ToString("D"), 1,
            $"规则 {i:D3}", false, detection, action, SchemaVersion: 4, RunConditions: new("off")))],
            [screen, volume], [new(screen.Id, volume.Id)], true, "", "", DateTimeOffset.UnixEpoch, [], 1, 1);
    }

    [Fact]
    public void FullPageReusesRowsAcrossStatusChangesAndNarrowingSearch()
    {
        var catalog = Catalog();
        var groups = new RuleCollections([.. Enumerable.Range(0, 32).Select(i => new RuleCollection($"id-{i}", $"分组 {i}"))], []);
        var states = catalog.Tasks.Select(t => new TaskRunStatus(t.Id, false, null)).ToArray();
        var created = 0;
        var changed = new List<(Row Row, RuleRowStatus State)>();
        var removed = new List<Row>();
        var rows = new RuleRows<Row>(catalog, groups,
            (task, highlighted) => { created++; return new(task, highlighted); },
            (row, state) => changed.Add((row, state)), removed.Add);
        var first = rows.Refresh(new(), states);
        Assert.Equal(128, created);
        Assert.Equal(128, changed.Count);
        changed.Clear();
        rows.Refresh(new(), states.Reverse());
        Assert.Empty(changed);
        states[42] = states[42] with { AutomaticallyPaused = true, Reason = "等待主屏HDR关闭。" };
        var updated = rows.Refresh(new(), states);
        Assert.Same(first[42], updated[42]);
        var change = Assert.Single(changed);
        Assert.Same(first[42], change.Row);
        Assert.Equal(new RuleRowStatus("自动暂停", states[42].Reason), change.State);
        changed.Clear();
        Assert.Equal(128, rows.Refresh(new("外接"), states).Length);
        Assert.Equal(100, rows.Refresh(new("规则 0"), states).Length);
        Assert.Equal(10, rows.Refresh(new("规则 04"), states).Length);
        Assert.Same(first[42], Assert.Single(rows.Refresh(new("规则 042", 2), states)));
        Assert.Empty(changed);
        Assert.Equal(128, created);
        Assert.Equal(127, removed.Count);
        var targets = groups.MoveTargets().ToArray();
        Assert.Equal(33, targets.Length);
        Assert.Equal(RuleCollections.Unfiled, targets[0].Id);
        Assert.Equal(groups.Collections, targets.Skip(1));
    }

    [Fact]
    public void StaleStatusDoesNotMasqueradeAsEnabledAndFilteredRowsAreReleased()
    {
        var catalog = Catalog();
        var task = catalog.Tasks[0];
        var state = new TaskRunStatus(task.Id, false, null);
        var removed = new List<Row>();
        var updates = new List<RuleRowStatus>();
        var rows = new RuleRows<Row>(catalog, RuleCollections.Empty, (t, h) => new(t, h), (_, s) => updates.Add(s), removed.Add);
        var first = Assert.Single(rows.Refresh(new(Filter: 1), [state]));
        Assert.Empty(rows.Refresh(new(Filter: 1), []));
        Assert.Same(first, Assert.Single(removed));
        var restored = Assert.Single(rows.Refresh(new("规则 000"), []));
        Assert.NotSame(first, restored);
        Assert.Equal("状态未确认", updates[^1].Label);
        Assert.Equal("手动暂停", RuleRowStatus.Describe(task with { Paused = true }, null).Label);
        var highlighted = rows.Refresh(new(Highlight: catalog.Tasks[^1].Id), [state]);
        Assert.True(highlighted[0].Highlighted);
        Assert.Same(restored, highlighted[1]);
        Assert.Equal(catalog.Tasks[0].Id, rows.Refresh(new(), [state])[0].Task.Id);
    }
}
