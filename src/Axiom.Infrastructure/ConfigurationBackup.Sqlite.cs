using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using Axiom.Contracts;
using Axiom.Domain;
using Axiom.Engine;
using Microsoft.Data.Sqlite;

namespace Axiom.Infrastructure;

public sealed partial class ConfigurationBackup
{
    // All five databases live on the same volume. SQLite's multi-database commit requires
    // a file-backed main DB and rollback journals, never WAL or an in-memory main DB.
    private SqliteConnection Open()
    {
        var sources = new[] { ("main", "tasks.db", 4), ("hdr", "game-hdr.db", 2), ("drafts", "rules.db", 2),
            ("groupsdb", "process-groups.db", 3), ("keysdb", "shortcuts.db", 1) };
        string CheckedPath(string name)
        {
            var path = Path.Combine(directory, name);
            if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException("配置文件已重定向，无法操作。");
            return path;
        }
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = CheckedPath("tasks.db"), Mode = SqliteOpenMode.ReadWrite, Pooling = false, DefaultTimeout = 2
        }.ToString());
        try
        {
            connection.Open();
            foreach (var (alias, file, maximum) in sources)
            {
                using var cmd = connection.CreateCommand();
                if (alias != "main")
                {
                    cmd.CommandText = $"ATTACH DATABASE $file AS {alias}";
                    cmd.Parameters.AddWithValue("$file", CheckedPath(file)); cmd.ExecuteNonQuery();
                }
                cmd.CommandText = $"PRAGMA {alias}.user_version";
                var version = Convert.ToInt32(cmd.ExecuteScalar());
                if (version > maximum || version < (alias == "main" ? 2 : maximum)) throw new InvalidDataException("当前配置库版本不受支持。");
                cmd.CommandText = $"PRAGMA {alias}.journal_mode";
                if (cmd.ExecuteScalar() is not ("delete" or "truncate" or "persist"))
                    throw new InvalidDataException("配置库未使用回滚日志，无法安全替换。");
                cmd.CommandText = $"PRAGMA {alias}.synchronous=FULL"; cmd.ExecuteNonQuery();
            }
            return connection;
        }
        catch { connection.Dispose(); throw; }
    }

    private Archive Read()
    {
        using var connection = Open();
        using var tx = connection.BeginTransaction(deferred: true);
        var result = Read(tx);
        tx.Commit();
        return result;
    }

    private static Archive Read(SqliteTransaction tx)
    {
        T[] Rows<T>(string sql, Func<SqliteDataReader, T> read)
        {
            using var cmd = tx.Connection!.CreateCommand(); cmd.Transaction = tx; cmd.CommandText = sql;
            using var reader = cmd.ExecuteReader(); var rows = new List<T>();
            while (reader.Read()) rows.Add(read(reader));
            return [.. rows];
        }
        var tasks = Rows("SELECT configuration FROM main.automation_tasks ORDER BY id", r =>
        {
            var task = Parse<AutomationTask>(r.GetString(0));
            return task.Id == BrightnessWheelTool.TaskId
                ? task with { Detection = task.Detection with { Parameters = task.Detection.Parameters.Remove("manual") } } : task;
        });
        var hdr = Rows("SELECT id,version,title,process_name,display_path,hdr_enabled,paused,process_names FROM hdr.game_hdr_rules ORDER BY id",
            r => new GameHdrRuleDto(r.GetString(0), r.GetInt64(1), r.GetString(2), r.GetString(3), r.GetString(4), r.GetBoolean(5),
                r.GetBoolean(6), r.IsDBNull(7) ? null : r.GetString(7)));
        var drafts = Rows("SELECT id,version,title,condition_text,action_text,updated_at_utc FROM drafts.rule_drafts ORDER BY id",
            r => new RuleDraft(r.GetString(0), r.GetInt64(1), r.GetString(2), r.GetString(3), r.GetString(4),
                DateTimeOffset.Parse(r.GetString(5), CultureInfo.InvariantCulture)));
        var groups = Rows("SELECT id,version,name,entries,included_groups FROM groupsdb.process_groups ORDER BY rowid",
            r => new ProcessGroup(r.GetString(0), r.GetInt64(1), r.GetString(2), Parse<ProcessGroupEntry[]>(r.GetString(3)),
                IncludedGroupIds: Parse<string[]>(r.GetString(4))));
        var shortcuts = Rows("SELECT id,version,function_id,modifiers,key_name,enabled FROM keysdb.shortcuts ORDER BY rowid",
            r => new ShortcutBinding(r.GetString(0), r.GetInt64(1), r.GetString(2), new((ShortcutModifiers)r.GetInt32(3), r.GetString(4)), r.GetBoolean(5)));
        var steam = Rows("SELECT state FROM groupsdb.steam_tool WHERE id=1", r => Parse<SteamToolState>(r.GetString(0))).SingleOrDefault() ?? SteamToolState.Empty;
        var game = Rows("SELECT configuration FROM main.game_mode WHERE id=1", r => Parse<GameModeSettings>(r.GetString(0))).SingleOrDefault() ?? new();
        return new(1, tasks, hdr, drafts, groups, steam.Settings, steam.GroupId, game, shortcuts);
    }

    public void ApplyOffline(Plan plan)
    {
        using var connection = Open();
        using var tx = connection.BeginTransaction();
        if (!SHA256.HashData(Encode(Read(tx))).SequenceEqual(plan.Before))
            throw new InvalidOperationException("预览后本机配置发生变化。未替换，请重新打开 Axiom 后再次预览。");
        void Run(string sql, params object?[] values)
        {
            using var cmd = connection.CreateCommand(); cmd.Transaction = tx; cmd.CommandText = sql;
            for (var i = 0; i < values.Length; i++) cmd.Parameters.AddWithValue("$" + i, values[i] ?? DBNull.Value);
            cmd.ExecuteNonQuery();
        }
        var data = plan.Replacement;
        Run("DELETE FROM main.automation_tasks; DELETE FROM main.game_mode; DELETE FROM hdr.game_hdr_rules; " +
            "DELETE FROM drafts.rule_drafts; DELETE FROM groupsdb.process_groups; DELETE FROM groupsdb.steam_tool; DELETE FROM keysdb.shortcuts;");
        foreach (var item in data.Tasks)
        {
            var version = Math.Max(item.Version, SqliteAutomationTaskStore.NextCreatedVersion(tx, item.Id));
            var restored = item with { Version = version };
            if (item.Id == BrightnessWheelTool.TaskId && version != item.Version)
            {
                var settings = Parse<BrightnessWheelSettings>(item.Detection.Parameters["settings"]) with { Version = version };
                restored = restored with { Detection = item.Detection with
                    { Parameters = item.Detection.Parameters.SetItem("settings", JsonSerializer.Serialize(settings)) } };
            }
            Run("INSERT INTO main.automation_tasks(id,version,configuration) VALUES($0,$1,$2)", item.Id, version, SqliteAutomationTaskStore.EncodeTask(restored));
        }
        if (data.Tasks.Any(t => t.SchemaVersion >= 3)) Run("PRAGMA main.user_version=4");
        Run("INSERT INTO main.game_mode(id,configuration) VALUES(1,$0)", JsonSerializer.Serialize(data.Game));
        foreach (var item in data.Hdr)
            Run("INSERT INTO hdr.game_hdr_rules(id,version,title,process_name,display_path,hdr_enabled,paused,process_names) VALUES($0,$1,$2,$3,$4,$5,1,$6)",
                item.Id, item.Version, item.Title, item.ProcessName, item.DisplayPath, item.HdrEnabled, item.ProcessNamesText);
        foreach (var item in data.Drafts)
            Run("INSERT INTO drafts.rule_drafts(id,version,title,condition_text,action_text,updated_at_utc) VALUES($0,$1,$2,$3,$4,$5)",
                item.Id, item.Version, item.Title, item.ConditionText, item.ActionText, item.UpdatedAtUtc.ToUniversalTime().ToString("O"));
        foreach (var item in data.Groups)
            Run("INSERT INTO groupsdb.process_groups(id,version,name,entries,included_groups) VALUES($0,$1,$2,$3,$4)",
                item.Id, item.Version, item.Name, JsonSerializer.Serialize(item.Entries), JsonSerializer.Serialize(item.IncludedGroupIds));
        Run("INSERT INTO groupsdb.steam_tool(id,state) VALUES(1,$0)",
            JsonSerializer.Serialize(SteamToolState.Empty with { Settings = data.Steam, GroupId = data.SteamGroup }));
        foreach (var item in data.Shortcuts)
            Run("INSERT INTO keysdb.shortcuts(id,version,function_id,modifiers,key_name,enabled) VALUES($0,$1,$2,$3,$4,0)",
                item.Id, item.Version, item.FunctionId, (int)item.Chord.Modifiers, item.Chord.Key);
        tx.Commit();
    }
}
