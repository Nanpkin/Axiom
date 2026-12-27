using System.Security.Cryptography;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Unicode;
using Axiom.Contracts;
using Axiom.Domain;
using Axiom.Engine;

namespace Axiom.Infrastructure;

// The archive contains values, never SQL, SQLite pages, file paths to attach, or runtime journals.
public sealed partial class ConfigurationBackup(string directory)
{
    internal sealed record Archive(int Format, AutomationTask[] Tasks, GameHdrRuleDto[] Hdr, RuleDraft[] Drafts,
        ProcessGroup[] Groups, SteamToolSettings Steam, string? SteamGroup, GameModeSettings Game, ShortcutBinding[] Shortcuts);
    public sealed class Plan
    {
        internal readonly Archive Replacement;
        internal readonly byte[] Before;
        public string Summary { get; }
        internal Plan(Archive replacement, byte[] before, string summary) => (Replacement, Before, Summary) = (replacement, before, summary);
    }

    private static readonly JsonSerializerOptions Strict = new()
    {
        TypeInfoResolver = AutomationJson.CreateResolver(),
        Encoder = JavaScriptEncoder.Create(UnicodeRanges.All), AllowDuplicateProperties = false,
        RespectNullableAnnotations = true, RespectRequiredConstructorParameters = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };
    private static T Parse<T>(string value) => JsonSerializer.Deserialize<T>(value, Strict) ?? throw new InvalidDataException("配置为空。");
    private static byte[] Encode(Archive archive)
    {
        var data = JsonSerializer.SerializeToUtf8Bytes(archive, Strict);
        if (data.Length > ConfigurationTransfer.MaximumBytes) throw new InvalidDataException("配置超出备份容量。");
        return data;
    }
    public byte[] Export()
    {
        var source = Read();
        RequireKnownLocalTasks(source.Tasks);
        foreach (var task in source.Tasks) AutomationProtocol.RequireTaskCapacity(task);
        // Only redact the portable archive. The in-memory concurrency check still covers the real binding.
        return Encode(source with { Tasks = [.. source.Tasks.Select(RemoveOutputBinding)] });
    }
    private static AutomationTask RemoveOutputBinding(AutomationTask task)
    {
        if (task.Action.CapabilityId != OutputVolumeCapabilities.Set) return task;
        OutputVolumeCapabilities.Validate(task.Action, allowUnbound: true);
        return task with { Paused = true, Action = task.Action with
        {
            Parameters = task.Action.Parameters.SetItem(OutputVolumeCapabilities.Field, OutputVolumeCapabilities.Unbound)
        } };
    }
    public Plan Preview(byte[] bytes, Action<AutomationTask> validateTask)
    {
        if (bytes.Length is < 1 or > ConfigurationTransfer.MaximumBytes) throw new InvalidDataException("备份大小无效。");
        var incoming = JsonSerializer.Deserialize<Archive>(bytes, Strict) ?? throw new InvalidDataException("备份为空。");
        var current = Read();
        RequireKnownLocalTasks(current.Tasks);
        var replacement = Prepare(incoming, current, validateTask);
        return new(replacement, SHA256.HashData(Encode(current)), Compare(current, replacement));
    }
    // A downgraded Host can still list and remove unknown rules. It cannot safely
    // redact their fields or replace them wholesale. Check declarations only,
    // without contacting the Agent, looking up devices or resolving local paths.
    private static void RequireKnownLocalTasks(AutomationTask[] tasks)
    {
        if (tasks.Length == 0) return;
        var descriptors = BuiltInAutomationPlugins.Create().Append(new TrayToolPlugin())
            .SelectMany(module => module.Detections.Select(d => d.Descriptor).Concat(module.Actions.Select(a => a.Descriptor)))
            .DistinctBy(d => (d.Kind, d.Id)).ToDictionary(d => (d.Kind, d.Id));
        void RequireKnown(TaskInvocation invocation, TaskCapabilityKind kind)
        {
            if (!descriptors.TryGetValue((kind, invocation.CapabilityId), out var capability) ||
                invocation.SchemaVersion != capability.SchemaVersion ||
                invocation.Parameters.Keys.Any(key => !capability.Fields.Any(field => field.Id == key)))
                throw new InvalidDataException("未知能力、版本或字段。");
        }
        foreach (var task in tasks)
        {
            try
            {
                var leaves = TaskDetectionExpressions.ValidateTask(task);
                if (task.Id == BrightnessWheelTool.TaskId)
                {
                    ValidateWheel(task);
                    continue;
                }
                foreach (var detection in leaves) RequireKnown(detection, TaskCapabilityKind.Detection);
                RequireKnown(task.Action, TaskCapabilityKind.Action);
                if (task.Action.CapabilityId == OutputVolumeCapabilities.Set)
                    OutputVolumeCapabilities.Validate(task.Action, allowUnbound: true);
            }
            catch (Exception error) when (error is ArgumentException or InvalidDataException or JsonException)
            {
                var title = new string(task.Title.Where(c => !char.IsControl(c)).Take(120).ToArray());
                throw new InvalidDataException($"无法安全处理本机规则“{title}”的版本或参数，未导出或替换配置。请使用支持该规则的版本，或在规则库核对并处理此规则后重试。", error);
            }
        }
    }

    private static BrightnessWheelSettings ValidateWheel(AutomationTask task)
    {
        if (task.Title != BrightnessWheelTool.Name || task.SchemaVersion != 1 || task.Detection.CapabilityId != BrightnessWheelTool.Trigger ||
            task.Detection.SchemaVersion != 1 || task.Action.CapabilityId != BrightnessWheelTool.Command || task.Action.SchemaVersion != 1 ||
            task.Action.Parameters.Count != 0 || task.Detection.Parameters.Keys.Any(k => k is not ("manual" or "settings")) ||
            !task.Detection.Parameters.TryGetValue("settings", out var json) || string.IsNullOrEmpty(json))
            throw new InvalidDataException("亮度滚轮配置无效。");
        var settings = Parse<BrightnessWheelSettings>(json);
        BrightnessWheelTool.Validate(settings);
        return settings;
    }

    private static Archive Prepare(Archive input, Archive local, Action<AutomationTask> validateTask)
    {
        if (input.Format != 1 || input.Tasks.Length > AutomationTaskLimits.MaximumTasks || input.Hdr.Length > GameHdrProtocol.MaximumRules ||
            input.Drafts.Length > 64 || input.Groups.Length > ProcessGroups.MaximumGroups || input.Shortcuts.Length > KeyboardShortcuts.MaximumBindings)
            throw new InvalidDataException("备份版本或配置数量不受支持。");
        static void Unique(IEnumerable<string> ids)
        {
            var seen = new HashSet<Guid>();
            foreach (var id in ids)
                if (!Guid.TryParseExact(id, "D", out var key) || !seen.Add(key)) throw new InvalidDataException("备份存在重复或无效标识。");
        }
        Unique(input.Tasks.Select(t => t.Id).Concat(input.Hdr.Select(t => t.Id)));
        static bool Reserved(string id) => id.ToLowerInvariant() is TrayTool.TaskId or BrightnessWheelTool.TaskId
            or HostsCapabilities.TaskId or MinecraftTool.TaskId;
        if (input.Hdr.Any(rule => Reserved(rule.Id)) || input.Tasks.Any(task =>
            Reserved(task.Id) && task.Id != task.Id.ToLowerInvariant() ||
            task.Id == HostsCapabilities.TaskId && task.Action.CapabilityId != HostsCapabilities.Update ||
            task.Id == MinecraftTool.TaskId && (task.Detection.CapabilityId != MinecraftTool.Launch || task.Action.CapabilityId != MinecraftTool.Apply)))
            throw new InvalidDataException("备份中的规则占用了其他工具的专用标识。");
        Unique(input.Drafts.Select(t => t.Id));
        Unique(input.Shortcuts.Select(t => t.Id));
        static long Next(long? old) => checked((old ?? 0) + 1);
        var tasks = input.Tasks.Select(t =>
        {
            var paused = RemoveOutputBinding(t) with { Paused = true, Version = Next(local.Tasks.SingleOrDefault(a => a.Id == t.Id)?.Version) };
            TaskDetectionExpressions.ValidateTask(paused);
            if (t.Id == BrightnessWheelTool.TaskId)
            {
                var settings = ValidateWheel(t);
                paused = paused with { Detection = t.Detection with { Parameters = t.Detection.Parameters.SetItem("manual", "false")
                    .SetItem("settings", JsonSerializer.Serialize(settings with { Enabled = false, Version = paused.Version })) } };
            }
            else validateTask(paused);
            AutomationProtocol.RequireTaskCapacity(paused);
            return paused;
        }).ToArray();
        var compiler = GameHdrTasks.CreateCompiler();
        var hdr = input.Hdr.Select(t =>
        {
            var normalized = GameHdrTasks.FromLegacy(t);
            _ = compiler.Compile(normalized, "backup", ResourceScope.Session("backup", 1));
            return GameHdrTasks.ToLegacy(normalized) with { Paused = true, Version = Next(local.Hdr.SingleOrDefault(a => a.Id == t.Id)?.Version) };
        }).ToArray();
        var resolved = ProcessGroups.Resolve(input.Groups);
        if (resolved.Select(g => g.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count() != resolved.Length ||
            JsonSerializer.SerializeToUtf8Bytes(resolved).Length > AutomationProtocol.MaximumFrame - 8192 ||
            input.SteamGroup is not null && !resolved.Any(g => g.Id == input.SteamGroup && g.Name == SteamTool.GroupName))
            throw new InvalidDataException("程序组名称、大小或 Steam 组引用无效。");
        var groups = resolved.Select(g => g with { Version = Next(local.Groups.SingleOrDefault(a => a.Id == g.Id)?.Version),
            AutoManaged = false, ResolvedEntries = null }).ToArray();
        KeyboardShortcuts.ValidateSet(input.Shortcuts);
        var shortcuts = input.Shortcuts.Select(k => k with { Version = Next(local.Shortcuts.SingleOrDefault(a => a.Id == k.Id)?.Version), Enabled = false }).ToArray();
        var drafts = input.Drafts.Select(d =>
        {
            static bool Valid(string text, int limit) => !string.IsNullOrWhiteSpace(text) && text.Length <= limit &&
                !text.Any(ch => char.IsControl(ch) && ch is not ('\r' or '\n' or '\t'));
            if (!Valid(d.Title, 120) || !Valid(d.ActionText, 2000) || !Valid(d.ConditionText, 2000)) throw new InvalidDataException("草稿内容无效。");
            return d with { Version = Next(local.Drafts.SingleOrDefault(a => a.Id == d.Id)?.Version) };
        }).ToArray();
        return new(1, tasks, hdr, drafts, groups,
            SteamTool.Normalize(input.Steam) with { Enabled = false, Version = Next(local.Steam.Version) }, input.SteamGroup,
            GameModeCapabilities.Normalize(input.Game) with { ManualEnabled = false, AutomaticEnabled = false, Version = Next(local.Game.Version) }, shortcuts);
    }

    private static string Compare(Archive current, Archive next)
    {
        var lines = new List<string>();
        if (next.Tasks.Any(t => t.Action.CapabilityId == OutputVolumeCapabilities.Set))
            lines.Add("指定输出设备音量的规则需在本机重新选择耳机或音箱后才能启用。");
        void CompareItems<T>(string label, T[] old, T[] replacement, Func<T, string> id, Func<T, string> name, Func<T, T> comparable)
        {
            var previous = old.ToDictionary(id);
            var changes = new List<string>();
            foreach (var item in replacement)
            {
                if (!previous.Remove(id(item), out var original)) changes.Add("新增 " + name(item));
                else if (JsonSerializer.Serialize(comparable(original), Strict) != JsonSerializer.Serialize(comparable(item), Strict))
                    changes.Add("变更 " + name(item));
            }
            changes.AddRange(previous.Values.Select(x => "移除 " + name(x)));
            lines.Add($"{label}  {old.Length} → {replacement.Length} 项，{changes.Count} 项变化");
            lines.AddRange(changes.Select(value => "  " + new string(value.Where(c => !char.IsControl(c)).Take(126).ToArray())));
        }
        CompareItems("自动化与工具", current.Tasks, next.Tasks, x => x.Id, x => x.Title, x => x with { Version = 0 });
        CompareItems("HDR 规则", current.Hdr, next.Hdr, x => x.Id, x => x.Title, x => x with { Version = 0 });
        CompareItems("程序组", current.Groups, next.Groups, x => x.Id, x => x.Name, x => x with { Version = 0 });
        CompareItems("快捷键", current.Shortcuts, next.Shortcuts, x => x.Id, x => x.Chord.ToString(), x => x with { Version = 0 });
        CompareItems("草稿", current.Drafts, next.Drafts, x => x.Id, x => x.Title, x => x with { Version = 0 });
        CompareItems<GameModeSettings>("游戏模式", [current.Game], [next.Game], _ => "game", _ => "开关或程序名单", x => x with { Version = 0 });
        CompareItems<SteamToolSettings>("Steam 同步", [current.Steam], [next.Steam], _ => "steam", _ => "开关或排除名单", x => x with { Version = 0 });
        return string.Join("\n", lines);
    }
}
