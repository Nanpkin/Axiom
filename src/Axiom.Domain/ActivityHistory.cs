namespace Axiom.Domain;

public enum ActivityLevel { Information, Success, Warning, Error }

public sealed record ActivityRule(string Id, long Version);
public sealed record ActivityEvent(DateTimeOffset AtUtc, string Category, string Title,
    string Detail, ActivityLevel Level = ActivityLevel.Information, string? Subject = null,
    ActivityRule[]? Rules = null);

public sealed record ActivityRecord(long Id, ActivityEvent Event,
    string? DetailFingerprint = null);
public sealed record RuleStatus(long? Version, DateTimeOffset ReadAtUtc, string Detection, string Execution);
public sealed record RuleActivityResult(long RecordId, long Version, DateTimeOffset AtUtc, string Title, ActivityLevel Level);
public sealed record ActivityPage(ActivityRecord[] Records, long? BeforeId, string? Error = null)
{
    public RuleStatus? CurrentRule { get; init; }
    public RuleActivityResult? LatestAction { get; init; }
    public RuleActivityResult? LatestRelease { get; init; }
}
public sealed record ActivityCleanupResult(int DeletedCount, DateTimeOffset BeforeUtc);

public static class ActivityText
{
    public static string Summary(string detail, int maximumLength = 256)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maximumLength);
        var text = detail.AsSpan().Trim();
        var end = text.IndexOfAny('\r', '\n');
        if (end >= 0) text = text[..end];
        return text.Length <= maximumLength ? text.ToString() : text[..(maximumLength - 1)].ToString() + "…";
    }
}
