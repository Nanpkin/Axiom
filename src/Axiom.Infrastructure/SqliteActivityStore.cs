using Axiom.Domain;
using Microsoft.Data.Sqlite;

namespace Axiom.Infrastructure;

// Called only by ActivityJournal's single consumer.
public sealed class SqliteActivityStore : IDisposable
{
    public const int DefaultPageSize = 30;
    // Kept for callers compiled against the first activity-history preview.
    public const int PageSize = DefaultPageSize;
    public const int MaximumPageSize = 64;
    private readonly SqliteConnection connection;

    public SqliteActivityStore(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        connection = new(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false, DefaultTimeout = 2 }.ToString());
        try
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "PRAGMA busy_timeout=2000; PRAGMA synchronous=FULL;";
            command.ExecuteNonQuery();
            command.CommandText = "PRAGMA user_version;";
            var version = Convert.ToInt32(command.ExecuteScalar());
            if (version > 1) throw new InvalidDataException("活动记录数据库版本较新，无法读取。");
            command.CommandText = "CREATE TABLE IF NOT EXISTS activity_records (id INTEGER PRIMARY KEY AUTOINCREMENT, at_utc INTEGER NOT NULL, category TEXT NOT NULL, title TEXT NOT NULL, detail TEXT NOT NULL, level INTEGER NOT NULL, subject TEXT); CREATE INDEX IF NOT EXISTS activity_by_time ON activity_records(at_utc); PRAGMA user_version=1;";
            command.ExecuteNonQuery();
            // Keep v1 rows readable in both directions. The trigger also covers cleanup by an older host.
            command.CommandText = """
                CREATE TABLE IF NOT EXISTS activity_rules (
                    activity_id INTEGER NOT NULL, rule_id TEXT NOT NULL, version INTEGER NOT NULL,
                    PRIMARY KEY(activity_id,rule_id)) WITHOUT ROWID;
                CREATE INDEX IF NOT EXISTS activity_by_rule ON activity_rules(rule_id,activity_id);
                CREATE TRIGGER IF NOT EXISTS activity_rules_cleanup AFTER DELETE ON activity_records
                BEGIN DELETE FROM activity_rules WHERE activity_id=OLD.id; END;
                """;
            command.ExecuteNonQuery();
        }
        catch { connection.Dispose(); throw; }
    }

    public void Append(IReadOnlyList<ActivityEvent> entries)
    {
        using var transaction = connection.BeginTransaction();
        foreach (var entry in entries)
        {
            using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = "INSERT INTO activity_records(at_utc,category,title,detail,level,subject) VALUES ($at,$category,$title,$detail,$level,$subject);";
            command.Parameters.AddWithValue("$at", entry.AtUtc.UtcTicks);
            command.Parameters.AddWithValue("$category", entry.Category);
            command.Parameters.AddWithValue("$title", entry.Title);
            command.Parameters.AddWithValue("$detail", entry.Detail);
            command.Parameters.AddWithValue("$level", (int)entry.Level);
            command.Parameters.AddWithValue("$subject", (object?)entry.Subject ?? DBNull.Value);
            command.ExecuteNonQuery();
            if (entry.Rules is not { Length: > 0 }) continue;
            using var link = connection.CreateCommand();
            link.Transaction = transaction;
            // activity_rules is WITHOUT ROWID, so these inserts preserve the activity's rowid.
            link.CommandText = "INSERT INTO activity_rules VALUES(last_insert_rowid(),$rule,$version);";
            var id = link.Parameters.Add("$rule", SqliteType.Text);
            var version = link.Parameters.Add("$version", SqliteType.Integer);
            foreach (var origin in entry.Rules)
            {
                id.Value = origin.Id; version.Value = origin.Version;
                link.ExecuteNonQuery();
            }
        }
        transaction.Commit();
    }

    public ActivityPage Read(long? beforeId, int pageSize = DefaultPageSize, string? ruleId = null, bool includeResults = false)
    {
        if (pageSize is < 1 or > MaximumPageSize) throw new ArgumentOutOfRangeException(nameof(pageSize));
        using var command = connection.CreateCommand();
        // Match before pagination. Keep multi-rule provenance out of summary frames but
        // include it in the grouping fingerprint so different versions never coalesce.
        command.CommandText = "SELECT id,at_utc,category,title,detail,level,subject," +
            "(SELECT group_concat(rule_id || ':' || version) FROM activity_rules WHERE activity_id=r.id) FROM " +
            (ruleId is null ? "activity_records r WHERE 1 " :
                "activity_rules a JOIN activity_records r ON r.id=a.activity_id WHERE a.rule_id=$rule ") +
            (beforeId is null ? "" : "AND r.id < $before ") + "ORDER BY r.id DESC LIMIT $limit;";
        if (ruleId is not null) command.Parameters.AddWithValue("$rule", ruleId);
        if (beforeId is not null) command.Parameters.AddWithValue("$before", beforeId.Value);
        command.Parameters.AddWithValue("$limit", pageSize + 1);
        using var reader = command.ExecuteReader();
        var result = new List<ActivityRecord>();
        while (reader.Read()) result.Add(ReadRecord(reader, summary: true));
        var more = result.Count > pageSize;
        if (more) result.RemoveAt(pageSize);
        var page = new ActivityPage([.. result], more ? result[^1].Id : null);
        if (!includeResults || ruleId is null) return page;
        reader.Close();
        return page with { LatestAction = Latest(ruleId, false), LatestRelease = Latest(ruleId, true) };
    }

    // Read independently of the page cursor. Only known outcomes linked by rule ID
    // qualify, never a task name or an arbitrary match in the free-form detail.
    private RuleActivityResult? Latest(string ruleId, bool release)
    {
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT a.activity_id,a.version,r.at_utc,r.title,r.level
            FROM activity_rules a JOIN activity_records r ON r.id=a.activity_id
            WHERE a.rule_id=$rule AND (
            """ + (release ? """
            (r.category='自动化任务' AND r.title IN ('条件设置已释放','条件设置释放未确认','条件设置连接中断','保持唤醒连接中断'))
            OR (r.category='自动化' AND r.title IN ('已恢复','恢复失败','已让出控制'))
            """ : """
            (r.category='自动化任务' AND r.title IN ('自动化动作已完成','自动化动作未完成','自动化动作未确认',
            '定时Hosts已完成','定时Hosts未完成','托盘检查完成','托盘处理未完成','托盘隐藏未确认','动作已跳过','首次启动已跳过',
            '保持唤醒未完成','已保持唤醒','托盘跟随已启用','条件设置已确认','条件设置未完成','条件设置未确认','新范围未执行'))
            OR (r.category='自动化任务' AND r.title GLOB '托盘核对 · *')
            OR (r.category='自动化' AND r.title IN ('已切换','切换失败'))
            """) + ") ORDER BY a.activity_id DESC LIMIT 1;";
        command.Parameters.AddWithValue("$rule", ruleId);
        using var reader = command.ExecuteReader();
        return reader.Read() ? new(reader.GetInt64(0), reader.GetInt64(1), new(reader.GetInt64(2), TimeSpan.Zero),
            reader.GetString(3), (ActivityLevel)reader.GetInt32(4)) : null;
    }

    public ActivityRecord? ReadDetail(long id)
    {
        if (id <= 0) throw new ArgumentOutOfRangeException(nameof(id));
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT id,at_utc,category,title,detail,level,subject FROM activity_records WHERE id=$id;";
        command.Parameters.AddWithValue("$id", id);
        using var reader = command.ExecuteReader();
        if (!reader.Read()) return null;
        var record = ReadRecord(reader, summary: false);
        reader.Close();
        command.CommandText = "SELECT rule_id,version FROM activity_rules WHERE activity_id=$id ORDER BY rule_id;";
        using var links = command.ExecuteReader();
        var rules = new List<ActivityRule>();
        while (links.Read()) rules.Add(new(links.GetString(0), links.GetInt64(1)));
        return rules.Count == 0 ? record : record with { Event = record.Event with { Rules = [.. rules] } };
    }

    private static ActivityRecord ReadRecord(SqliteDataReader reader, bool summary)
    {
        var detail = reader.GetString(4);
        var entry = new ActivityEvent(new DateTimeOffset(reader.GetInt64(1), TimeSpan.Zero), reader.GetString(2),
            reader.GetString(3), detail, (ActivityLevel)reader.GetInt32(5), reader.IsDBNull(6) ? null : reader.GetString(6));
        if (!summary) return new(reader.GetInt64(0), entry);
        var preview = ActivityText.Summary(detail);
        var identity = reader.IsDBNull(7) ? detail : reader.GetString(7) + "\0" + detail;
        var fingerprint = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(identity)));
        return new(reader.GetInt64(0), entry with { Detail = preview }, fingerprint);
    }

    public ActivityCleanupResult ClearBefore(DateTimeOffset beforeUtc)
    {
        using var command = connection.CreateCommand();
        command.CommandText = "DELETE FROM activity_records WHERE at_utc < $before;";
        command.Parameters.AddWithValue("$before", beforeUtc.UtcTicks);
        return new(command.ExecuteNonQuery(), beforeUtc);
    }

    public void Dispose() => connection.Dispose();
}
