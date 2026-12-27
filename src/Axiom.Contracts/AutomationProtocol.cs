using System.Buffers;
using System.Buffers.Binary;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Encodings.Web;
using System.Text.Unicode;
using Axiom.Domain;

namespace Axiom.Contracts;

public sealed record AutomationMessage(int Version, string Type, string RequestId,
    DateTimeOffset? DeadlineUtc = null, AutomationTask? Task = null, string? Id = null,
    long? ExpectedVersion = null, AutomationSnapshot? Snapshot = null, string? Error = null,
    bool? StartupEnabled = null, LoginStartupStatus? Startup = null,
    ShortcutBinding? Shortcut = null, ShortcutSnapshot? Shortcuts = null, ShortcutBinding[]? Bindings = null,
    long? ActivityBeforeId = null, int? ActivityPageSize = null, ActivityPage? Activity = null, ActivityCleanupResult? ActivityCleanup = null,
    ProcessGroup? Group = null, ProcessGroup[]? Groups = null, bool? RefreshSteam = null,
    int? SteamOffset = null, string? SteamScanId = null, SteamCatalogPage? Steam = null,
    SteamToolSettings? SteamSettings = null, SteamToolSnapshot? SteamTool = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] TrayCatalog? Tray = null, UsageRequest? Usage = null, UsageSnapshot? UsageSnapshot = null, string? ExportText = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] TrayToolSettings? TraySettings = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] TrayToolSnapshot? TrayTool = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] BrightnessWheelSettings? WheelSettings = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] BrightnessWheelSnapshot? Wheel = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] TaskRunStatus[]? RunStates = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] long? RunStatesSequence = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] GameModeSettings? GameModeSettings = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] GameModeSnapshot? GameMode = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ActivityRecord? ActivityDetail = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? DetectionAvailable = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? SnapshotBytes = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ConfigurationTransfer? Configuration = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] OutputDeviceChoice[]? OutputDevices = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] RuleConditionReport? Conditions = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? SaveBytes = null);

// Raised only on the client before the task body could reach the host.
public sealed class TaskSubmissionException(string message) : InvalidOperationException(message);

public sealed record RuleConditionReport(RuleStatus Status, bool? InsideWindow, bool Follow, RuleConditionRow[] Rows);
public sealed record RuleConditionRow(int Depth, string Label, TruthValue Value, string? Reason);

public sealed record LoginStartupStatus(bool Registered, bool CurrentLocation, bool LauncherAvailable, string? Error = null);

public static class AutomationProtocol
{
    public const int MaximumFrame = 262144;
    public const int MaximumTaskBytes = MaximumFrame + 2048;
    public const int MaximumSaveBytes = MaximumTaskBytes + 2048;
    // 128 plugin tasks, a saved copy, 32 independent HDR rules, observations and the capability catalog.
    public const int MaximumSnapshotBytes = 40 * 1024 * 1024;
    public static string PipeName(string sid, int? sessionId = null) => SessionPipeName.Create("axiom-tasks-v1-", sid, sessionId);
    // Local UTF-8 pipe payloads need no ASCII-only escaping; retain the same frame bound and strict reader.
    private static readonly JsonSerializerOptions Options = new() { UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        TypeInfoResolver = AutomationJson.CreateResolver(), Encoder = JavaScriptEncoder.Create(UnicodeRanges.All) };
    public static void ValidateRequest(AutomationMessage request, DateTimeOffset now, bool shortcutAgent = false)
    {
        if (request.SaveBytes is not null) throw new InvalidDataException("保存分帧字段无效。");
        if (request.OutputDevices is not null) throw new InvalidDataException("输出设备列表只用于后台回执。");
        if (request.Conditions is not null) throw new InvalidDataException("条件诊断只用于后台回执。");
        if (request.Type == "read-rule-conditions")
        {
            if (shortcutAgent || !Guid.TryParseExact(request.Id, "D", out _) || request.ExpectedVersion is not > 0 ||
                request.ActivityPageSize is not null || request.ActivityBeforeId is not null)
                throw new InvalidDataException("规则条件请求无效。");
            ValidateRequest(request with { Type = "read-activity", Id = null, ExpectedVersion = null }, now);
            return;
        }
        if (request.Type is "export-configuration" or "preview-configuration")
        {
            if (shortcutAgent || (request.Type == "export-configuration" ? request.Configuration is not null :
                request.Configuration is not { Bytes: > 0 and <= ConfigurationTransfer.MaximumBytes, Summary: null, Confirmation: null }))
                throw new InvalidDataException("备份操作无效。");
            ValidateRequest(request with { Type = "read-tray-tool", Configuration = null }, now);
            return;
        }
        if (request.Configuration is not null) throw new InvalidDataException("备份字段不属于此操作。");
        if (request.SnapshotBytes is not null) throw new InvalidDataException("快照分帧只用于后台回执。");
        if (request.ActivityDetail is not null) throw new InvalidDataException("活动详情只用于后台回执。");
        if (request.Type is "read-rule-activity" or "read-rule-diagnostics")
        {
            if (shortcutAgent || !Guid.TryParseExact(request.Id, "D", out _)) throw new InvalidDataException("规则标识无效。");
            ValidateRequest(request with { Type = "read-activity", Id = null }, now);
            return;
        }
        if (request.Type == "read-activity-detail")
        {
            if (shortcutAgent || !long.TryParse(request.Id, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var recordId) ||
                recordId <= 0 || recordId.ToString(System.Globalization.CultureInfo.InvariantCulture) != request.Id)
                throw new InvalidDataException("活动记录编号无效。");
            ValidateRequest(request with { Type = "read-tray-tool", Id = null }, now);
            return;
        }
        if (request.GameMode is not null || request.GameModeSettings is not null && request.Type != "save-game-mode") throw new InvalidDataException("游戏模式字段不属于此操作。");
        if (request.Type is "read-game-mode" or "save-game-mode")
        {
            if (shortcutAgent || request.Type == "save-game-mode" && request.GameModeSettings is null) throw new InvalidDataException("游戏模式操作无效。");
            ValidateRequest(request with { Type = "read-tray-tool", GameModeSettings = null }, now);
            if (request.GameModeSettings is not null) GameModeCapabilities.Normalize(request.GameModeSettings);
            return;
        }
        if (request.RunStates is not null || request.RunStatesSequence is not null || request.DetectionAvailable is not null) throw new InvalidDataException("运行状态只用于后台回执。");
        if (request.Type == "watch-run-states")
        {
            if (shortcutAgent) throw new InvalidDataException("运行状态只允许用户界面订阅。");
            ValidateRequest(request with { Type = "read-tray-tool" }, now); return;
        }
        if (request.Wheel is not null || request.WheelSettings is not null && request.Type != "save-brightness-wheel") throw new InvalidDataException("亮度工具字段不属于此操作。");
        if (request.Type is "read-brightness-wheel" or "save-brightness-wheel" or "resume-brightness-wheel")
        {
            if (shortcutAgent || request.Type == "save-brightness-wheel" && request.WheelSettings is null || request.Type == "resume-brightness-wheel" && request.ExpectedVersion is not > 0)
                throw new InvalidDataException("亮度工具操作无效。");
            // Reuse the closed empty read-request envelope to reject every unrelated existing field.
            ValidateRequest(request with { Type = "read-tray-tool", WheelSettings = null, ExpectedVersion = null }, now);
            if (request.Type != "resume-brightness-wheel" && request.ExpectedVersion is not null) throw new InvalidDataException("亮度工具版本字段无效。");
            if (request.WheelSettings is not null) BrightnessWheelTool.Validate(request.WheelSettings);
            return;
        }
        if (request.Version != 1 || string.IsNullOrWhiteSpace(request.RequestId) || request.RequestId.Length > 64 ||
            request.DeadlineUtc is not { } deadline || deadline <= now || deadline > now.AddSeconds(request.Type == "shutdown" ? 45 : 15) ||
            request.TrayTool is not null || request.Snapshot is not null || request.Error is not null || request.Startup is not null || request.Shortcuts is not null ||
            request.Activity is not null || request.ActivityCleanup is not null || request.Groups is not null || request.Steam is not null || request.SteamTool is not null || request.Tray is not null || request.UsageSnapshot is not null || request.ExportText is not null ||
            request.ActivityBeforeId is <= 0 || request.ActivityPageSize is < 1 or > 64) throw new InvalidDataException("请求格式无效。");
        if (request.TraySettings is not null && request.Type != "save-tray-tool") throw new InvalidDataException("托盘工具字段不属于此操作。");
        if (request.Type == "usage" && !shortcutAgent)
        {
            if (request.TraySettings is not null || request.Usage is null || request.Task is not null || request.Id is not null || request.ExpectedVersion is not null || request.StartupEnabled is not null || request.Shortcut is not null || request.Bindings is not null || request.Group is not null || request.SteamSettings is not null || request.RefreshSteam is not null || request.SteamOffset is not null || request.SteamScanId is not null || request.ActivityBeforeId is not null || request.ActivityPageSize is not null)
                throw new InvalidDataException("观察请求字段无效。");
            UsageValidation.Request(request.Usage); return;
        }
        if (request.Usage is not null) throw new InvalidDataException("观察字段不属于此操作。");
        if (request.Group is not null && request.Type != "save-group" ||
            request.SteamSettings is not null && request.Type != "save-steam-settings" ||
            request.RefreshSteam is not null && request.Type != "scan-steam" ||
            (request.SteamOffset is not null || request.SteamScanId is not null) && request.Type is not ("scan-steam" or "read-steam-tool") ||
            request.SteamOffset is < 0 or > 4096 || request.SteamScanId is not null && !Guid.TryParseExact(request.SteamScanId, "N", out _) ||
            request.SteamOffset is > 0 && (request.SteamScanId is null || request.RefreshSteam == true))
            throw new InvalidDataException("组或工具箱请求字段无效。");
        if (shortcutAgent)
        {
            if (request.TraySettings is not null || request.SteamSettings is not null || request.Group is not null || request.RefreshSteam is not null || request.SteamOffset is not null || request.SteamScanId is not null ||
                request.ActivityBeforeId is not null || request.ActivityPageSize is not null || request.Task is not null || request.Id is not null || request.ExpectedVersion is not null || request.StartupEnabled is not null || request.Shortcut is not null ||
                !(request.Type == "read-shortcuts" && request.Bindings is null || request.Type is "apply-shortcuts" or "restore-shortcuts" && request.Bindings is not null))
                throw new InvalidDataException("快捷键请求操作或字段无效。");
            if (request.Bindings is not null) KeyboardShortcuts.ValidateSet(request.Bindings);
            return;
        }
        if (request.Bindings is not null || request.Shortcut is not null && request.Type != "save-shortcut" ||
            request.ActivityBeforeId is not null && request.Type != "read-activity" || request.ActivityPageSize is not null && request.Type != "read-activity")
            throw new InvalidDataException("请求字段无效。");
        var valid = request.Type switch
        {
            "read-tray-tool" => request.Task is null && request.Id is null && request.ExpectedVersion is null && request.StartupEnabled is null && request.Shortcut is null && request.SteamSettings is null && request.Group is null && request.RefreshSteam is null && request.SteamOffset is null && request.SteamScanId is null && request.ActivityBeforeId is null && request.ActivityPageSize is null,
            "save-tray-tool" => request.TraySettings is not null && request.Task is null && request.Id is null && request.ExpectedVersion is null && request.StartupEnabled is null && request.Shortcut is null && request.SteamSettings is null && request.Group is null && request.RefreshSteam is null && request.SteamOffset is null && request.SteamScanId is null && request.ActivityBeforeId is null && request.ActivityPageSize is null,
            "run-tray-tool" => request.ExpectedVersion > 0 && request.Task is null && request.Id is null && request.StartupEnabled is null && request.Shortcut is null && request.SteamSettings is null && request.Group is null && request.RefreshSteam is null && request.SteamOffset is null && request.SteamScanId is null && request.ActivityBeforeId is null && request.ActivityPageSize is null,
            "read-output-devices" or "read-tray" or "read-steam-tool" or "refresh-steam-tool" => request.Task is null && request.Id is null && request.ExpectedVersion is null && request.StartupEnabled is null && request.Shortcut is null,
            "save-steam-settings" => request.SteamSettings is not null && request.Task is null && request.Id is null && request.ExpectedVersion is null && request.StartupEnabled is null && request.Shortcut is null,
            "read-groups" or "scan-steam" => request.Task is null && request.Id is null && request.ExpectedVersion is null && request.StartupEnabled is null,
            "save-group" => request.Group is not null && request.Task is null && request.Id is null && request.ExpectedVersion is null && request.StartupEnabled is null,
            "delete-group" => request.Task is null && Guid.TryParseExact(request.Id, "D", out _) && request.ExpectedVersion > 0 && request.StartupEnabled is null,
            "read-activity" => request.Task is null && request.Id is null && request.ExpectedVersion is null && request.StartupEnabled is null && request.Shortcut is null,
            "clear-old-activity" => request.Task is null && request.Id is null && request.ExpectedVersion is null && request.StartupEnabled is null && request.Shortcut is null && request.ActivityBeforeId is null && request.ActivityPageSize is null,
            "read-shortcuts" or "restore-shortcuts" => request.Task is null && request.Id is null && request.ExpectedVersion is null && request.StartupEnabled is null,
            "save-shortcut" => request.Shortcut is not null && request.Task is null && request.Id is null && request.ExpectedVersion is null && request.StartupEnabled is null,
            "delete-shortcut" => request.Task is null && Guid.TryParseExact(request.Id, "D", out _) && request.ExpectedVersion > 0 && request.StartupEnabled is null,
            "read" or "shutdown" or "read-startup" => request.Task is null && request.Id is null && request.ExpectedVersion is null && request.StartupEnabled is null,
            "set-startup" => request.Task is null && request.Id is null && request.ExpectedVersion is null && request.StartupEnabled is not null,
            "save" => request.Task is not null && request.Id is null && request.ExpectedVersion is null && request.StartupEnabled is null,
            "delete" => request.Task is null && Guid.TryParseExact(request.Id, "D", out _) && request.ExpectedVersion > 0 && request.StartupEnabled is null,
            _ => false
        };
        if (!valid) throw new InvalidDataException("请求操作或字段无效。");
        if (request.Type == "save" && (request.Task!.Id == Axiom.Contracts.TrayTool.TaskId || request.Task.Detection.CapabilityId == Axiom.Contracts.TrayTool.Trigger) ||
            request.Type == "delete" && request.Id == Axiom.Contracts.TrayTool.TaskId)
            throw new InvalidDataException("请在工具箱中管理托盘工具。");
        if (request.Type == "save-tray-tool") Axiom.Contracts.TrayTool.Validate(request.TraySettings!);
        if (request.Type == "save" && (request.Task!.Id == BrightnessWheelTool.TaskId || request.Task.Detection.CapabilityId == BrightnessWheelTool.Trigger) || request.Type == "delete" && request.Id == BrightnessWheelTool.TaskId)
            throw new InvalidDataException("请在工具箱中管理亮度滚轮工具。");
        if (request.Type == "save")
        {
            TaskDetectionExpressions.ValidateTask(request.Task!);
            RequireTaskCapacity(request.Task!);
        }
    }

    // Reserve room for a future version, enabling and reselecting an output after a portable restore.
    public static void RequireTaskCapacity(AutomationTask task)
    {
        var size = JsonSerializer.SerializeToUtf8Bytes(task with { Version = long.MaxValue, Paused = false }, Options).Length;
        if (task.Action.CapabilityId == OutputVolumeCapabilities.Set &&
            task.Action.Parameters.GetValueOrDefault(OutputVolumeCapabilities.Field) == OutputVolumeCapabilities.Unbound)
            size += 64 - OutputVolumeCapabilities.Unbound.Length;
        if (size > MaximumTaskBytes) throw new InvalidDataException("单条任务超过容量，请缩短内容或减少选择的程序。");
    }

    public static async Task WriteSaveAsync(Stream stream, AutomationMessage request, CancellationToken token)
    {
        if (request.Type != "save" || request.Task is null) throw new InvalidDataException("保存请求无效。");
        var bytes = JsonSerializer.SerializeToUtf8Bytes(request, Options);
        if (bytes.Length <= MaximumFrame)
        {
            await WriteFrameAsync(stream, bytes, token);
            return;
        }
        try
        {
            ValidateRequest(request, DateTimeOffset.UtcNow);
            if (bytes.Length > MaximumSaveBytes) throw new InvalidDataException("保存请求过大，请缩短任务内容。");
        }
        catch (InvalidDataException error) { throw new TaskSubmissionException(error.Message); }

        // Old hosts reject the new header. Never send the body without explicit support.
        await WriteAsync(stream, new(1, "save-stream", request.RequestId, request.DeadlineUtc, SaveBytes: bytes.Length), token);
        if (await ReadAsync(stream, token) != new AutomationMessage(1, "save-ready", request.RequestId))
            throw new TaskSubmissionException("后台未接受大任务，请一起更新工作台和后台。");
        await WriteChunksAsync(stream, bytes, token);
    }

    // Called by the Host only after checking the pipe peer and with its original read timeout.
    public static async Task<AutomationMessage> ReadSaveAsync(Stream stream, AutomationMessage header, CancellationToken token)
    {
        if (header.Type != "save-stream" || header.SaveBytes is not int total || total <= MaximumFrame || total > MaximumSaveBytes)
            throw new InvalidDataException("保存分帧声明无效。");
        ValidateRequest(header with { Type = "read-tray-tool", SaveBytes = null }, DateTimeOffset.UtcNow);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        var remaining = header.DeadlineUtc!.Value - DateTimeOffset.UtcNow;
        if (remaining <= TimeSpan.Zero) throw new InvalidDataException("保存请求已过期。");
        deadline.CancelAfter(remaining);
        await WriteAsync(stream, new(1, "save-ready", header.RequestId), deadline.Token);
        var request = await ReadChunksAsync(stream, total, deadline.Token);
        if (request.Type != "save" || request.RequestId != header.RequestId || request.DeadlineUtc != header.DeadlineUtc)
            throw new InvalidDataException("保存请求与分帧声明不匹配。");
        ValidateRequest(request, DateTimeOffset.UtcNow);
        return request;
    }
    public static Task WriteAsync(Stream stream, AutomationMessage message, CancellationToken token) =>
        WriteFrameAsync(stream, JsonSerializer.SerializeToUtf8Bytes(message, Options), token);

    private static async Task WriteFrameAsync(Stream stream, ReadOnlyMemory<byte> bytes, CancellationToken token)
    {
        if (bytes.Length > MaximumFrame) throw new InvalidDataException("请求过大。");
        var header = new byte[4]; BinaryPrimitives.WriteInt32LittleEndian(header, bytes.Length);
        await stream.WriteAsync(header, token); await stream.WriteAsync(bytes, token); await stream.FlushAsync(token);
    }
    private static async Task<int> ReadLengthAsync(Stream stream, CancellationToken token)
    {
        var header = new byte[4]; await stream.ReadExactlyAsync(header, token);
        var length = BinaryPrimitives.ReadInt32LittleEndian(header);
        if (length is < 1 or > MaximumFrame) throw new InvalidDataException("请求过大。");
        return length;
    }
    public static async Task<AutomationMessage> ReadAsync(Stream stream, CancellationToken token)
    {
        var length = await ReadLengthAsync(stream, token);
        var bytes = new byte[length]; await stream.ReadExactlyAsync(bytes, token);
        return JsonSerializer.Deserialize<AutomationMessage>(bytes, Options) ?? throw new InvalidDataException("空请求。");
    }

    // One request per ordered pipe. Split a single immutable reply, never re-read changing task data between frames.
    public static async Task WriteSnapshotAsync(Stream stream, AutomationMessage reply, CancellationToken token)
    {
        if (reply.Snapshot is null || reply.Type is not ("snapshot" or "saved" or "deleted") || reply.SnapshotBytes is not null || reply.SaveBytes is not null)
            throw new InvalidDataException("任务快照无效。");
        using var snapshot = new SnapshotFrames();
        await JsonSerializer.SerializeAsync(snapshot, reply, Options, token);
        if (snapshot.Length > MaximumFrame)
            await WriteAsync(stream, new(1, "snapshot-stream", reply.RequestId, SnapshotBytes: (int)snapshot.Length), token);
        foreach (var frame in snapshot.Frames)
            await WriteFrameAsync(stream, frame, token);
    }

    // Keep one bounded set of frames, not both the serializer's growing buffer and a full byte[] copy.
    private sealed class SnapshotFrames : Stream
    {
        // Avoid retaining up to 40 MiB on every slow pipe. Small replies never acquire a slot.
        private static readonly SemaphoreSlim largeReplies = new(2, 2);
        private bool large;
        private readonly List<byte[]> pages = [];
        private int size;
        public IEnumerable<ReadOnlyMemory<byte>> Frames => pages.Select((page, index) =>
            (ReadOnlyMemory<byte>)page.AsMemory(0, Math.Min(MaximumFrame, size - index * MaximumFrame)));
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken token) =>
            WriteAsync(buffer.AsMemory(offset, count), token).AsTask();
        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> data, CancellationToken cancellationToken = default)
        {
            if (data.Length > MaximumSnapshotBytes - size) throw new InvalidDataException("任务快照超过总容量。");
            if (!large && size + data.Length > 4 * MaximumFrame)
            {
                await largeReplies.WaitAsync(cancellationToken);
                large = true;
            }
            while (!data.IsEmpty)
            {
                var offset = size % MaximumFrame;
                if (offset == 0) pages.Add(ArrayPool<byte>.Shared.Rent(MaximumFrame));
                var count = Math.Min(data.Length, MaximumFrame - offset);
                data.Span[..count].CopyTo(pages[^1].AsSpan(offset));
                data = data[count..];
                size += count;
            }
        }
        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                foreach (var page in pages) ArrayPool<byte>.Shared.Return(page, clearArray: true);
                pages.Clear();
                if (large) { large = false; largeReplies.Release(); }
            }
            base.Dispose(disposing);
        }
        public override long Length => size;
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Position { get => size; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private static async Task WriteChunksAsync(Stream stream, byte[] bytes, CancellationToken token)
    {
        for (var offset = 0; offset < bytes.Length; offset += MaximumFrame)
            await WriteFrameAsync(stream, bytes.AsMemory(offset, Math.Min(MaximumFrame, bytes.Length - offset)), token);
    }

    public static async Task<AutomationMessage> ReadResponseAsync(Stream stream, AutomationMessage request, CancellationToken token)
    {
        var reply = await ReadAsync(stream, token);
        if (reply.SaveBytes is not null || reply.Version != 1 || reply.RequestId != request.RequestId) throw new InvalidDataException("回执标识不匹配。");
        if (reply.Type != "snapshot-stream" && reply.SnapshotBytes is null) return reply;
        var expected = request.Type switch { "read" => "snapshot", "save" => "saved", "delete" => "deleted", _ => null };
        if (expected is null || reply.Type != "snapshot-stream" || reply.SnapshotBytes is not int total ||
            total <= MaximumFrame || total > MaximumSnapshotBytes) throw new InvalidDataException("任务快照分帧声明无效。");
        var result = await ReadChunksAsync(stream, total, token);
        if (result.Snapshot is null || result.Version != 1 || result.Type != expected || result.RequestId != request.RequestId ||
            result.SnapshotBytes is not null || result.SaveBytes is not null) throw new InvalidDataException("任务快照回执不匹配。");
        return result;
    }

    private static async Task<AutomationMessage> ReadChunksAsync(Stream stream, int total, CancellationToken token)
    {
        var bytes = new byte[total];
        for (var offset = 0; offset < total; offset += MaximumFrame)
        {
            var length = await ReadLengthAsync(stream, token);
            if (length != Math.Min(MaximumFrame, total - offset)) throw new InvalidDataException("分帧长度无效。");
            await stream.ReadExactlyAsync(bytes.AsMemory(offset, length), token);
        }
        return JsonSerializer.Deserialize<AutomationMessage>(bytes, Options) ?? throw new InvalidDataException("分帧内容为空。");
    }
}
