using System.Collections.Immutable;
using System.IO.Pipes;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Unicode;
using Axiom.Contracts;
using Axiom.Domain;
using Axiom.Infrastructure;

namespace Axiom.Engine.Tests;

[System.Runtime.Versioning.SupportedOSPlatform("windows")]
public sealed class SaveFrameTests
{
    private const int Frame = AutomationProtocol.MaximumFrame;
    private static readonly JsonSerializerOptions Options = new()
    {
        TypeInfoResolver = AutomationJson.CreateResolver(), Encoder = JavaScriptEncoder.Create(UnicodeRanges.All)
    };

    // Two legal combination leaves and their legacy anchor. Supplementary characters expand in JSON.
    internal static AutomationTask LargeTask(int bytes)
    {
        var id = Guid.NewGuid().ToString("D");
        AutomationTask Create(int padding, string title)
        {
            var names = string.Join('\n', Enumerable.Range(0, 124).Select(i =>
            {
                var extra = padding / 124 + (i < padding % 124 ? 1 : 0);
                return $"s{i:000}" + string.Concat(Enumerable.Repeat("😀", 56 + extra / 12)) + new string('p', extra % 12) + ".exe";
            }));
            var detection = new TaskInvocation("process.running", 2, ImmutableDictionary<string, string>.Empty.Add("processNames", names));
            var leaf = new TaskDetectionExpression("leaf", detection, []);
            return new(id, 1, title, true, detection, OutputVolumeTests.Action(OutputVolumeCapabilities.Unbound), 3,
                DetectionExpression: new("all", null, [leaf, leaf]));
        }
        var additional = bytes - JsonSerializer.SerializeToUtf8Bytes(Create(0, "T"), Options).Length;
        var task = Create(additional / 3, "T" + new string('s', additional % 3));
        Assert.Equal(bytes, JsonSerializer.SerializeToUtf8Bytes(task, Options).Length);
        return task;
    }

    private static AutomationMessage Save(AutomationTask task) => new(1, "save", "test", DateTimeOffset.UtcNow.AddSeconds(12), Task: task);

    private sealed class Duplex(Stream input) : MemoryStream
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            input.ReadAsync(buffer, cancellationToken);
    }

    private static async Task<byte[]> SendAsync(AutomationMessage request)
    {
        using var ready = new MemoryStream();
        await AutomationProtocol.WriteAsync(ready, new(1, "save-ready", request.RequestId), default);
        ready.Position = 0;
        using var outgoing = new Duplex(ready);
        await AutomationProtocol.WriteSaveAsync(outgoing, request, default);
        return outgoing.ToArray();
    }

    [Fact]
    public async Task ExactFrameIsUnchangedAndOneByteOverRequiresHostAcknowledgement()
    {
        var request = Save(LargeTask(Frame));
        var envelope = JsonSerializer.SerializeToUtf8Bytes(request, Options).Length - Frame;
        var exact = request with { Task = LargeTask(Frame - envelope) };
        using var ordinary = new MemoryStream();
        await AutomationProtocol.WriteAsync(ordinary, exact, default);
        Assert.Equal(Frame + 4, ordinary.Length);
        Assert.Equal(ordinary.ToArray(), await SendAsync(exact));

        request = request with { Task = LargeTask(Frame - envelope + 1) };
        using var rejected = new MemoryStream();
        await AutomationProtocol.WriteAsync(rejected, new(1, "error", "rejected"), default);
        rejected.Position = 0;
        using var oldHost = new Duplex(rejected);
        await Assert.ThrowsAsync<TaskSubmissionException>(() => AutomationProtocol.WriteSaveAsync(oldHost, request, default));
        using var headerOnly = new MemoryStream(oldHost.ToArray());
        var header = await AutomationProtocol.ReadAsync(headerOnly, default);
        Assert.Equal(Frame + 1, header.SaveBytes);
        Assert.Equal(headerOnly.Length, headerOnly.Position);
        Assert.Throws<InvalidDataException>(() => AutomationProtocol.ValidateRequest(header, DateTimeOffset.UtcNow));
        Assert.Throws<InvalidDataException>(() => AutomationProtocol.ValidateRequest(exact with { SaveBytes = Frame + 1 }, DateTimeOffset.UtcNow));
        Assert.Throws<InvalidDataException>(() => AutomationProtocol.ValidateRequest(exact with { Type = "delete" }, DateTimeOffset.UtcNow));
        await Assert.ThrowsAsync<InvalidDataException>(() => AutomationProtocol.WriteAsync(ordinary, request, default));
    }

    [Fact]
    public async Task TruncatedReorderedOversizedExpiredAndUnrelatedSavesNeverReachDispatch()
    {
        var request = Save(LargeTask(Frame));
        using var input = new MemoryStream(await SendAsync(request));
        var header = await AutomationProtocol.ReadAsync(input, default);
        var body = input.ToArray()[(int)input.Position..];
        async Task<AutomationMessage> Read(AutomationMessage first, byte[] data, CancellationToken token = default)
        {
            using var incoming = new MemoryStream(data);
            using var host = new Duplex(incoming);
            return await AutomationProtocol.ReadSaveAsync(host, first, token);
        }
        foreach (var invalid in new[] { header with { SaveBytes = Frame }, header with { SaveBytes = AutomationProtocol.MaximumSaveBytes + 1 },
            header with { Type = "snapshot-stream" }, header with { Version = 2 }, header with { Id = "other" },
            header with { RequestId = "other" }, header with { DeadlineUtc = DateTimeOffset.UtcNow.AddSeconds(-1) },
            header with { DeadlineUtc = header.DeadlineUtc!.Value.AddSeconds(-1) } })
            await Assert.ThrowsAsync<InvalidDataException>(() => Read(invalid, body));
        await Assert.ThrowsAsync<EndOfStreamException>(() => Read(header, body[..^1]));
        await Assert.ThrowsAsync<InvalidDataException>(() => Read(header, [.. body[(Frame + 4)..], .. body[..(Frame + 4)]]));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Read(header, body, new(true)));
        var json = System.Text.Encoding.UTF8.GetString(body, 4, Frame);
        Assert.Contains("\"save\"", json);
        System.Text.Encoding.UTF8.GetBytes("\"read\"").CopyTo(body, 4 + json.IndexOf("\"save\"", StringComparison.Ordinal));
        await Assert.ThrowsAsync<InvalidDataException>(() => Read(header, body));
    }

    [Fact]
    public async Task RealIsolatedPipeConfirmsExactlyOneSaveAndRejectsStaleVersion()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        var token = timeout.Token;
        var task = LargeTask(Frame);
        var name = Guid.NewGuid().ToString("N");
        using var host = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        using var client = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous);
        await Task.WhenAll(host.WaitForConnectionAsync(token), client.ConnectAsync(token));
        var root = Directory.CreateTempSubdirectory("axiom-save-");
        try
        {
            using var store = new SqliteAutomationTaskStore(Path.Combine(root.FullName, "tasks.db"));
            var request = Save(task with { Version = 0 });
            async Task HandleAsync()
            {
                var first = await AutomationProtocol.ReadAsync(host, token);
                var decoded = await AutomationProtocol.ReadSaveAsync(host, first, token);
                var saved = await store.SaveAsync(decoded.Task!, token);
                await AutomationProtocol.WriteSnapshotAsync(host, new(1, "saved", first.RequestId, Task: saved, Snapshot:
                    new([saved], [], [], true, "", "", DateTimeOffset.UnixEpoch, [])), token);
            }
            var handle = HandleAsync();
            await AutomationProtocol.WriteSaveAsync(client, request, token);
            var receipt = await AutomationProtocol.ReadResponseAsync(client, request, token);
            await handle;
            Assert.Equal(1, receipt.Task!.Version);
            Assert.Equal(task.Id, Assert.Single(receipt.Snapshot!.Tasks).Id);
            await Assert.ThrowsAsync<InvalidOperationException>(() => store.SaveAsync(request.Task!, token));
            Assert.Equal(1, Assert.Single(await store.ListAsync()).Version);
        }
        finally { root.Delete(recursive: true); }
    }

    private sealed class BlockedPipe : MemoryStream
    {
        public readonly TaskCompletionSource ReachedWire = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            ReachedWire.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
        }
    }

    [Fact]
    public async Task SlowLargeReceiptsDoNotBlockSmallRepliesAndCancellationReleasesSlots()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        using var first = new BlockedPipe();
        using var second = new BlockedPipe();
        using var third = new BlockedPipe();
        var task = LargeTask(Frame);
        var large = new AutomationMessage(1, "snapshot", "test", Snapshot:
            new([.. Enumerable.Repeat(task, 5)], [], [], true, "", "", DateTimeOffset.UnixEpoch, []));
        using var release = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token);
        var a = AutomationProtocol.WriteSnapshotAsync(first, large, release.Token);
        var b = AutomationProtocol.WriteSnapshotAsync(second, large, timeout.Token);
        try
        {
            await Task.WhenAll(first.ReachedWire.Task, second.ReachedWire.Task).WaitAsync(timeout.Token);
            var c = AutomationProtocol.WriteSnapshotAsync(third, large, timeout.Token);
            using var waiting = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token);
            var d = AutomationProtocol.WriteSnapshotAsync(Stream.Null, large, waiting.Token);
            await AutomationProtocol.WriteSnapshotAsync(Stream.Null, large with { Snapshot = large.Snapshot! with { Tasks = [] } }, timeout.Token);
            Assert.False(third.ReachedWire.Task.IsCompleted);
            Assert.False(d.IsCompleted);
            waiting.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => d);
            release.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => a);
            await third.ReachedWire.Task.WaitAsync(timeout.Token);
            timeout.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => c);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => b);
        }
        finally { timeout.Cancel(); }
    }

    [Fact]
    public async Task RestoredTaskCanBeReboundAndItsVersionedReceiptSurvivesAFullMixedLibrary()
    {
        var task = LargeTask(Frame);
        var request = Save(task with { Paused = false, Action = OutputVolumeTests.Action(new string('A', 64)), Title = new string('测', 120) });
        using var input = new MemoryStream(await SendAsync(request));
        var header = await AutomationProtocol.ReadAsync(input, default);
        using var host = new Duplex(input);
        var decoded = await AutomationProtocol.ReadSaveAsync(host, header, default);
        Assert.Equal(input.Length, input.Position);
        using var ack = new MemoryStream(host.ToArray());
        Assert.Equal(new AutomationMessage(1, "save-ready", request.RequestId), await AutomationProtocol.ReadAsync(ack, default));
        Assert.Equal(JsonSerializer.Serialize(request.Task), JsonSerializer.Serialize(decoded.Task));
        var committed = decoded.Task! with { Version = decoded.Task.Version + 1 };
        var names = string.Join('\n', Enumerable.Range(0, 128).Select(i => $"a{i:000}" + string.Concat(Enumerable.Repeat("😀", 62)) + ".exe"));
        var hdr = GameHdrTasks.FromLegacy(new(Guid.NewGuid().ToString("D"), 1, "HDR", names.Split('\n')[0], "display", true, true, names));
        var snapshot = new AutomationSnapshot([committed, .. Enumerable.Range(1, 127).Select(_ => task with { Id = Guid.NewGuid().ToString("D") }),
            .. Enumerable.Range(0, 32).Select(_ => hdr with { Id = Guid.NewGuid().ToString("D") })], [], [], true, "", "", DateTimeOffset.UnixEpoch, []);
        using var wire = new MemoryStream(AutomationProtocol.MaximumSnapshotBytes + 1024);
        await AutomationProtocol.WriteSnapshotAsync(wire, new(1, "saved", request.RequestId, Task: committed, Snapshot: snapshot), default);
        Assert.InRange(wire.Length, 34 * 1024 * 1024 + 1, AutomationProtocol.MaximumSnapshotBytes);
        wire.Position = 0;
        var receipt = await AutomationProtocol.ReadResponseAsync(wire, request, default);
        Assert.Equal(2, receipt.Task!.Version);
        Assert.Equal(committed.Id, receipt.Snapshot!.Tasks[0].Id);
        Assert.Equal(160, receipt.Snapshot.Tasks.Length);
    }
}
