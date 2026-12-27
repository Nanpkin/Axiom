using Axiom.Contracts;
using Axiom.Domain;
using Axiom.Infrastructure;
using Axiom.WinUI;

namespace Axiom.Engine.Tests;

public sealed class RuleEditingTests
{
    private static AutomationTask Game() => GameHdrTasks.FromLegacy(
        new(Guid.NewGuid().ToString("D"), 1, "Game", "game.exe", "screen", true, false));

    [Fact]
    public void NewRulesStartEnabledAndRespectExplicitPauseAndDraftPause()
    {
        var editor = new TaskEditorState();
        editor.Load(null);
        Assert.False(editor.Paused);
        editor.Paused = true;
        Assert.True(editor.Dirty);
        editor.LoadDraft(Game() with { Version = 0, Paused = true });
        Assert.True(editor.Build().Paused);
        editor.Load(Game() with { Paused = true });
        Assert.True(editor.Build().Paused);
    }

    [Fact]
    public void NewRuleIsFiledLocallyAndRevealedAboveOtherRulesWithoutClearingMatchingFilters()
    {
        var saved = Game(); var peer = Game();
        var original = RuleCollections.Empty.Rename(null, "游戏");
        var filed = original.FileNew(peer.Id).FileNew(saved.Id);
        Assert.False(original.Includes(saved.Id));
        Assert.Equal(original.Selected, filed.CollectionOf(saved.Id));
        var all = filed with { Selected = "" };
        Assert.Same(all, all.FileNew("unfiled"));
        var unfiled = filed with { Selected = RuleCollections.Unfiled };
        Assert.Same(unfiled, unfiled.FileNew("unfiled"));
        var state = new RuleListState("hdr", 3).Reveal(saved, "已启用", _ => ["设置 HDR"]);
        Assert.Equal("hdr", state.Search);
        Assert.Equal(0, state.Filter);
        Assert.Equal(new[] { saved, peer }, state.Visible([peer, saved, Game()], filed, _ => "已启用", _ => ["设置 HDR"]));
        var paused = new RuleListState("unknown", 3).Reveal(saved, "手动暂停", _ => []);
        Assert.Empty(paused.Search);
        Assert.Equal(3, paused.Filter);
        Assert.Equal(saved.Id, paused.Highlight);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AdapterChangeCreatesPausedCopyWithDifferentIdentity(bool fromHdr)
    {
        var task = Game();
        var generic = new HdrTaskAction().Descriptor with { Id = "synthetic.action" };
        if (!fromHdr) task = task with { Action = task.Action with { CapabilityId = generic.Id } };
        var editor = new TaskEditorState();
        editor.Load(task);
        Assert.False(editor.RequiresCopy);
        var next = fromHdr ? generic : new HdrTaskAction().Descriptor;
        editor.Select(next, [new(task.Detection.CapabilityId, next.Id)]);
        Assert.True(editor.RequiresCopy);
        editor.PreparePausedCopy();
        var copy = editor.Build();
        Assert.NotEqual(task.Id, copy.Id);
        Assert.Equal(0, copy.Version);
        Assert.True(copy.Paused);
        Assert.False(task.Paused);
        Assert.Equal(next.Id, copy.Action.CapabilityId);
        Assert.False(editor.RequiresCopy);
    }

    [Fact]
    public void DirectSaveKeepsLaterEditsAndAdoptsOnlyTheConfirmedRevision()
    {
        var editor = new TaskEditorState();
        editor.LoadDraft(Game() with { Version = 0 });
        var sent = editor.Build();
        var committed = sent with { Version = 1 };
        var before = editor.Session;
        editor.Title = "Later";
        editor.Paused = true;
        editor.SetParameter(TaskCapabilityKind.Action, "enabled", "false");
        Assert.True(editor.AcceptReceipt(sent, committed, committed));
        Assert.True(editor.Dirty);
        Assert.Equal(before, editor.Session);
        var next = editor.Build();
        Assert.Equal(1, next.Version);
        Assert.Equal("Later", next.Title);
        Assert.True(next.Paused);
        Assert.Equal("false", next.Action.Parameters["enabled"]);
        editor.Load(committed);
        Assert.NotEqual(before, editor.Session);
    }

    [Fact]
    public void DirectSaveKeepsInProgressTreeWithoutRecompilingIt()
    {
        var editor = new TaskEditorState();
        editor.Load(Game());
        var sent = editor.Build();
        var committed = sent with { Version = 2 };
        editor.EnableComposite([new ProcessRunningTaskDetection().Descriptor], []);
        Assert.False(editor.Complete);
        Assert.True(editor.AcceptReceipt(sent, committed, committed));
        Assert.True(editor.Composite);
        Assert.False(editor.Complete);
        Assert.True(editor.Dirty);
        Assert.Equal(2, editor.Version);
    }

    [Fact]
    public void DirectSaveCannotAdoptNewerOrUnrelatedDataAndAllowsHdrPathNormalization()
    {
        var editor = new TaskEditorState();
        editor.Load(Game());
        editor.Title = " Game ";
        var sent = editor.Build();
        var committed = sent with { Version = 2,
            Action = sent.Action with { Parameters = sent.Action.Parameters.SetItem("display", "normalized") } };
        Assert.Throws<InvalidDataException>(() => editor.AcceptReceipt(sent, null, committed));
        Assert.Throws<InvalidDataException>(() => editor.AcceptReceipt(sent, Game(), committed));
        Assert.Throws<InvalidDataException>(() => editor.AcceptReceipt(sent, committed, committed with { Version = 3 }));
        Assert.Throws<InvalidDataException>(() => editor.AcceptReceipt(sent, committed, committed with { Title = "other" }));
        Assert.Equal(1, editor.Version);
        Assert.False(editor.AcceptReceipt(sent, committed, committed));
        Assert.Equal(2, editor.Version);
    }

    [Fact]
    public void ConsistentRepliesCannotSubstituteAnotherDeviceOrHdrTargetState()
    {
        var editor = new TaskEditorState();
        var volume = new TaskInvocation(OutputVolumeCapabilities.Set, 1,
            System.Collections.Immutable.ImmutableDictionary<string, string>.Empty
                .Add(OutputVolumeCapabilities.Field, new string('A', 64)).Add("percent", "30").Add("delaySeconds", "0"));
        foreach (var sent in new[] { Game() with { Action = volume }, Game() })
        {
            editor.Load(sent);
            var edited = sent.Action.CapabilityId == OutputVolumeCapabilities.Set
                ? sent.Action.Parameters.SetItem(OutputVolumeCapabilities.Field, new string('B', 64))
                : sent.Action.Parameters.SetItem("enabled", "false");
            var other = sent with { Version = 2, Action = sent.Action with { Parameters = edited } };
            Assert.Throws<InvalidDataException>(() => editor.AcceptReceipt(sent, other, other));
            Assert.Equal(sent.Version, editor.Version);
            Assert.False(editor.Dirty);
        }
    }

    [Fact]
    public void VerifyUnknownSaveKeepsLaterEditsAndNeverAdoptsUnrelatedOrNewerRevisions()
    {
        var sent = Game() with { Version = 0 };
        var editor = new TaskEditorState();
        editor.LoadDraft(sent);
        editor.MarkUnconfirmed(sent);
        editor.Title = "Later";
        var committed = sent with { Version = 1 };
        Assert.Equal(SaveCheck.Conflict, editor.CheckSave(Game()));
        Assert.Equal(SaveCheck.Conflict, editor.CheckSave(committed with { Version = 2 }));
        Assert.Equal(SaveCheck.Conflict, editor.CheckSave(committed with { Paused = true }));
        Assert.Equal(0, editor.Version);
        Assert.Same(sent, editor.UnconfirmedSave);
        Assert.Equal(SaveCheck.Confirmed, editor.CheckSave(committed));
        Assert.Null(editor.UnconfirmedSave);
        Assert.Equal("Later", editor.Title);
        Assert.Equal(1, editor.Version);
        Assert.True(editor.Dirty);
    }

    [Fact]
    public void RecreatedFixedToolCanConfirmLaterVersionOnlyWithMatchingContent()
    {
        var minecraft = MinecraftTool.Configure(MinecraftTool.DefaultLauncher, true, 0);
        var hosts = minecraft with { Id = HostsCapabilities.TaskId, Action = minecraft.Action with { CapabilityId = HostsCapabilities.Update } };
        var editor = new TaskEditorState();
        foreach (var task in new[] { minecraft, hosts })
        {
            editor.LoadDraft(task);
            editor.MarkUnconfirmed(task);
            Assert.Equal(SaveCheck.Conflict, editor.CheckSave(task with { Version = 9, Title = "different" }));
            Assert.Equal(SaveCheck.Confirmed, editor.CheckSave(task with { Version = 9 }));
            editor.MarkUnconfirmed(editor.Build());
            Assert.Equal(SaveCheck.Conflict, editor.CheckSave(task with { Version = 11 }));
        }
    }

    [Fact]
    public void MissingNewTaskCanBeRetriedWithSameIdentityAndNoLostInput()
    {
        var sent = Game() with { Version = 0 };
        var editor = new TaskEditorState();
        editor.LoadDraft(sent);
        editor.MarkUnconfirmed(sent);
        Assert.Equal(SaveCheck.NotFound, editor.CheckSave(null));
        Assert.Equal(sent, editor.Build());
        Assert.Null(editor.UnconfirmedSave);
        editor.MarkUnconfirmed(sent);
        Assert.Equal(SaveCheck.Confirmed, editor.CheckSave(sent with { Version = 1 }));
        Assert.False(editor.Dirty);
    }
}
