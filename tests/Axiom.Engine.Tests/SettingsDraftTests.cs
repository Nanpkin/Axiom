using Axiom.Contracts;
using Axiom.WinUI;

namespace Axiom.Engine.Tests;

public sealed class SettingsDraftTests
{
    private static ProcessGroup Group() => new(Guid.NewGuid().ToString("D"), 0, " 组 ", [new("Editor.exe", " 编辑器 ")]);

    [Fact]
    public void GroupSaveUsesNormalizedFieldsAndIgnoresDerivedMembership()
    {
        var sent = Group() with { IncludedGroupIds = [Guid.NewGuid().ToString("D")] };
        var saved = ProcessGroups.Normalize(sent) with { Version = 1, ResolvedEntries = [new("other.exe", "来源")] };
        Assert.Null(SettingsDraft.GroupSaved(sent, sent, [saved]).Remaining);
        var live = sent with { Name = "", Entries = [], IncludedGroupIds = [] };
        var result = SettingsDraft.GroupSaved(sent, live, [saved]);
        Assert.Same(saved, result.Saved);
        Assert.Equal(live with { Version = 1 }, result.Remaining);
        Assert.False(SettingsDraft.SameGroup(sent, sent with { IncludedGroupIds = [] }));
        Assert.False(SettingsDraft.SameGroup(sent, sent with { Entries = [] }));
    }

    [Fact]
    public void AnotherGroupOrAnotherWriterCannotConfirmSave()
    {
        var sent = Group() with { Version = 2 };
        var stored = ProcessGroups.Normalize(sent) with { Version = 3 };
        var sameName = stored with { Id = Guid.NewGuid().ToString("D") };
        foreach (var wrong in new[] { sameName, stored with { Version = 4 }, stored with { Name = "其他" },
            stored with { Entries = [] }, stored with { AutoManaged = true } })
            Assert.Throws<InvalidDataException>(() => SettingsDraft.GroupSaved(sent, sent, [wrong]));
        Assert.Throws<InvalidDataException>(() => SettingsDraft.GroupSaved(sent, sameName, [stored]));
    }

    [Fact]
    public void ConfirmedDeletionCanKeepSubsequentEditsOnlyAsANewDraft()
    {
        var sent = Group() with { Version = 2, ResolvedEntries = [new("inherited.exe", "来源")] };
        var other = Group();
        Assert.Throws<InvalidDataException>(() => SettingsDraft.GroupDeleted(sent, sent, [sent]));
        Assert.Throws<InvalidDataException>(() => SettingsDraft.GroupDeleted(sent, other, []));
        Assert.Null(SettingsDraft.GroupDeleted(sent, sent, [other]));
        var later = sent with { Name = "新名字" };
        var draft = Assert.IsType<ProcessGroup>(SettingsDraft.GroupDeleted(sent, later, [other]));
        Assert.NotEqual(sent.Id, draft.Id);
        Assert.NotEqual(other.Id, draft.Id);
        Assert.Equal(0, draft.Version);
        Assert.Null(draft.ResolvedEntries);
        Assert.Equal(later.Name, draft.Name);
        Assert.Equal(sent.Entries, draft.Entries);
    }

    [Fact]
    public void GameModeSavePreservesIncompleteFollowupAndRejectsConflicts()
    {
        var sent = new GameModeSettings(2, false, true, ["Music.exe"]);
        var saved = GameModeCapabilities.Normalize(sent) with { Version = 3 };
        Assert.Same(saved, SettingsDraft.GameModeSaved(sent, sent, saved));
        var later = sent with { ManualEnabled = true, ProcessNames = [] };
        Assert.Equal(later with { Version = 3 }, SettingsDraft.GameModeSaved(sent, later, saved));
        Assert.Throws<InvalidDataException>(() => SettingsDraft.GameModeSaved(sent, later, saved with { Version = 4 }));
        Assert.Throws<InvalidDataException>(() => SettingsDraft.GameModeSaved(sent, later, saved with { ManualEnabled = true }));
        Assert.Throws<InvalidDataException>(() => SettingsDraft.GameModeSaved(sent, saved, saved));
    }

    [Fact]
    public void GameModeReloadDiscardsOnlyWhatWasConfirmed()
    {
        var baseline = new GameModeSettings(2, false, false, []);
        var dirty = baseline with { ManualEnabled = true };
        var latest = new GameModeSettings(3, false, true, ["music.exe"]);
        var typed = dirty with { ProcessNames = ["editor.exe"] };
        Assert.Same(latest, SettingsDraft.GameModeRead(null, null, null, latest, false));
        Assert.Same(latest, SettingsDraft.GameModeRead(baseline, baseline, baseline, latest, false));
        Assert.Same(dirty, SettingsDraft.GameModeRead(baseline, dirty, dirty, latest, false));
        Assert.Same(latest, SettingsDraft.GameModeRead(baseline, dirty, dirty, latest, true));
        Assert.Same(typed, SettingsDraft.GameModeRead(baseline, dirty, typed, latest, true));
        Assert.Same(typed, SettingsDraft.GameModeRead(baseline, baseline, typed, latest, false));
        Assert.Throws<InvalidDataException>(() => SettingsDraft.GameModeRead(latest, latest, latest, baseline, true));
    }
}
