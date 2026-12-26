using Axiom.Contracts;
using Axiom.Domain;

namespace Axiom.WinUI;

internal enum ActivityMove { Refresh, Older, Newer }

// Each visit owns one rule filter and a fixed page size. Store cursors, never the
// full history. SQLite uses descending AUTOINCREMENT ids and an exclusive bound.
internal sealed class ActivityNavigation(string? ruleId = null)
{
    private readonly Stack<long?> newer = [];
    private long? before;
    private int pageSize;
    public string? RuleId => ruleId;
    public ActivityPage? Page { get; private set; }
    public bool HasNewer => newer.Count > 0;
    public bool HasOlder => Page?.BeforeId is not null;

    public async Task ReadAsync(ActivityMove move, int viewportSize, Func<AutomationMessage, Task<AutomationMessage>> send)
    {
        var limit = move == ActivityMove.Refresh ? viewportSize : pageSize;
        var bound = move switch
        {
            ActivityMove.Refresh => null,
            ActivityMove.Older when HasOlder => Page!.BeforeId,
            ActivityMove.Newer when HasNewer => newer.Peek(),
            _ => throw new InvalidOperationException("没有可切换的活动页。")
        };
        var request = new AutomationMessage(1, ruleId is null ? "read-activity" : "read-rule-diagnostics",
            Guid.NewGuid().ToString("N"), Id: ruleId, ActivityBeforeId: bound, ActivityPageSize: limit);
        var response = await send(request);
        if (ruleId is not null && response is { Type: "error", Error: "请求字段无效。" or "请求操作或字段无效。" })
            response = await send(request with { Type = "read-rule-activity", RequestId = Guid.NewGuid().ToString("N") });
        if (response.Type != "activity" || response.Activity is not { Records: { } rows } page ||
            rows.Length > limit || rows.Length == 0 && page.Error is not null && Page is not null ||
            page.BeforeId is long next && (rows.Length == 0 || next != rows[^1].Id))
            throw new InvalidDataException("活动记录回复未确认。");
        var upper = bound;
        foreach (var row in rows)
        {
            if (row is null || row.Event is null || row.Id <= 0 || row.Id >= upper)
                throw new InvalidDataException("活动记录位置无效。");
            upper = row.Id;
        }

        // Only commit a transition after a complete reply. Returning to the first
        // page must not let newer inserts push its oldest records into a gap.
        if (move == ActivityMove.Refresh)
        {
            newer.Clear();
            pageSize = limit;
            if (rows.Length > 0 && rows[0].Id < long.MaxValue) bound = rows[0].Id + 1;
        }
        else if (move == ActivityMove.Older) newer.Push(before);
        else newer.Pop();
        before = bound;
        Page = page;
    }
}
