using Axiom.Domain;

namespace Axiom.WinUI;

internal readonly record struct RuleRowStatus(string Label, string? Hint = null)
{
    public static RuleRowStatus Describe(AutomationTask task, TaskRunStatus? state)
    {
        if (task.Paused) return new("手动暂停");
        if (state?.AutomaticallyPaused == true) return new("自动暂停", state.Reason ?? "等待运行条件满足");
        if (task.RunConditions is not null && state is null) return new("状态未确认", "刷新以确认运行条件");
        return new("已启用");
    }
}

// One list page owns an immutable task catalog. Only run states and filters change
// in place. A new host snapshot gets a fresh page and fresh command handlers.
internal sealed class RuleRows<T>(AutomationSnapshot? catalog, RuleCollections collections,
    Func<AutomationTask, bool, T> create, Action<T, RuleRowStatus> update, Action<T> remove) where T : class
{
    private sealed record Row(T View, bool Highlighted, RuleRowStatus Status);
    private readonly Dictionary<AutomationTask, string[]> terms = new(ReferenceEqualityComparer.Instance);
    private Dictionary<AutomationTask, Row> rows = new(ReferenceEqualityComparer.Instance);

    private string[] SearchTerms(AutomationTask task)
    {
        if (!terms.TryGetValue(task, out var names))
            terms[task] = names = RuleListState.Names(task, collections, catalog!).ToArray();
        return names;
    }

    public T[] Refresh(RuleListState filter, IEnumerable<TaskRunStatus> states)
    {
        var byId = new Dictionary<string, TaskRunStatus>(StringComparer.Ordinal);
        foreach (var state in states) byId.TryAdd(state.TaskId, state);
        RuleRowStatus Describe(AutomationTask task) => RuleRowStatus.Describe(task, byId.GetValueOrDefault(task.Id));

        var visible = filter.Visible(catalog?.Tasks ?? [], collections, t => Describe(t).Label, SearchTerms);
        var next = new Dictionary<AutomationTask, Row>(visible.Length, ReferenceEqualityComparer.Instance);
        var views = new T[visible.Length];
        for (var i = 0; i < visible.Length; i++)
        {
            var task = visible[i];
            var highlighted = task.Id == filter.Highlight;
            var state = Describe(task);
            if (!rows.TryGetValue(task, out var row) || row.Highlighted != highlighted)
            {
                row = new(create(task, highlighted), highlighted, state);
                update(row.View, state);
            }
            else
            {
                rows.Remove(task);
                if (row.Status != state)
                {
                    row = row with { Status = state };
                    update(row.View, state);
                }
            }
            next.Add(task, row);
            views[i] = row.View;
        }
        foreach (var stale in rows.Values) remove(stale.View);
        rows = next;
        return views;
    }
}
