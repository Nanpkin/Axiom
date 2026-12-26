using Axiom.Contracts;

namespace Axiom.WinUI;

// Compare persisted fields, not array identity, resolved group membership or live game state.
// Normalize only the submitted copy: inputs typed while waiting can still be incomplete.
internal static class SettingsDraft
{
    private static void RequireSave(long sentVersion, long savedVersion, bool same)
    {
        if (savedVersion <= 0 || savedVersion != sentVersion + 1 || !same)
            throw new InvalidDataException("保存回执与提交内容不一致，当前输入已保留，请刷新核对。");
    }

    private static void CheckGroupOrigin(ProcessGroup sent, ProcessGroup draft)
    {
        if (sent.Id != draft.Id || sent.Version != draft.Version || sent.AutoManaged || draft.AutoManaged)
            throw new InvalidDataException("程序组编辑对象已变更。");
    }

    public static bool SameGroup(ProcessGroup a, ProcessGroup b) =>
        a.Id == b.Id && a.Name == b.Name && a.AutoManaged == b.AutoManaged &&
        a.Entries.SequenceEqual(b.Entries) && (a.IncludedGroupIds ?? []).SequenceEqual(b.IncludedGroupIds ?? []);

    public static (ProcessGroup Saved, ProcessGroup? Remaining) GroupSaved(
        ProcessGroup sent, ProcessGroup draft, ProcessGroup[] groups)
    {
        CheckGroupOrigin(sent, draft);
        var normalized = ProcessGroups.Normalize(sent);
        var saved = groups.SingleOrDefault(g => g.Id == normalized.Id)
            ?? throw new InvalidDataException("回执中未找到本次保存的程序组，输入已保留。");
        RequireSave(sent.Version, saved.Version, !saved.AutoManaged && SameGroup(normalized, saved));
        return (saved, SameGroup(sent, draft) ? null : draft with { Version = saved.Version, ResolvedEntries = null });
    }

    public static ProcessGroup? GroupDeleted(ProcessGroup sent, ProcessGroup draft, ProcessGroup[] groups)
    {
        CheckGroupOrigin(sent, draft);
        if (groups.Any(g => g.Id.Equals(sent.Id, StringComparison.OrdinalIgnoreCase))) throw new InvalidDataException("原程序组仍在，删除未确认，输入已保留。");
        return SameGroup(sent, draft) ? null : draft with
        {
            Id = Guid.NewGuid().ToString("D"), Version = 0, ResolvedEntries = null
        };
    }

    public static bool SameSettings(GameModeSettings? a, GameModeSettings? b) => a is null || b is null ? a == b :
        a.ManualEnabled == b.ManualEnabled && a.AutomaticEnabled == b.AutomaticEnabled &&
        (a.ProcessNames ?? []).SequenceEqual(b.ProcessNames ?? [], StringComparer.OrdinalIgnoreCase);

    public static GameModeSettings GameModeSaved(GameModeSettings sent, GameModeSettings draft, GameModeSettings saved)
    {
        if (sent.Version != draft.Version) throw new InvalidDataException("游戏模式编辑版本已变更。");
        RequireSave(sent.Version, saved.Version, SameSettings(GameModeCapabilities.Normalize(sent), saved));
        return SameSettings(sent, draft) ? saved : draft with { Version = saved.Version };
    }

    public static GameModeSettings GameModeRead(GameModeSettings? baseline, GameModeSettings? before,
        GameModeSettings? draft, GameModeSettings saved, bool discard)
    {
        if (baseline is not null && saved.Version < baseline.Version)
            throw new InvalidDataException("读取的游戏模式版本已过期。");
        if (draft is null || SameSettings(draft, saved)) return saved;
        if (!SameSettings(before, draft)) return draft;
        return discard || SameSettings(baseline, draft) ? saved : draft;
    }
}
