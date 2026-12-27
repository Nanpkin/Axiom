using System.Diagnostics;
using System.Threading.Channels;

namespace Axiom.Providers.Windows;

// Ownership here is the live policy subscription. Its last native result is reported separately.
public interface ISettingProgress
{
    event Action<string>? Changed;
}

public static partial class WindowsTrayActions
{
    public static IRestorableSettingSession FollowVisibility(string path, string? source) => new Follower(path, source);

    private sealed partial class Follower(string path, string? source) : IRestorableSettingSession, ISettingProgress
    {
        private CancellationTokenSource? stop;
        private Task worker = Task.CompletedTask;
        public event Action<string>? Changed;
        private string? last;
        private void Report(string message)
        {
            if (last == message) return;
            last = message;
            Changed?.Invoke("托盘跟随：" + message);
        }

        public async Task<RestorableSettingResult> ApplyAsync(IReadOnlyDictionary<string, string> parameters, CancellationToken token)
        {
            await StopAsync();
            token.ThrowIfCancellationRequested();
            if (!string.Equals(path, parameters["executable"], StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(source ?? "", parameters.GetValueOrDefault("versionSource") ?? "", StringComparison.OrdinalIgnoreCase) ||
                parameters.GetValueOrDefault("followCondition") != "true" || parameters.GetValueOrDefault("visible") is not ("true" or "false"))
                return new(false, "托盘跟随目标或方向无效。", false);
            var show = parameters["visible"] == "true";
            stop = new();
            var lifetime = stop.Token;
            last = null;
            worker = Task.Run(() => RunAsync(show, lifetime));
            return new(true, show ? "已接管持续显示策略，图标结果另行记录。" : "已接管持续隐藏策略，图标结果另行记录。", true);
        }

        private async Task StopAsync()
        {
            if (stop is null) return;
            stop.Cancel();
            try { await worker; }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
            finally { stop.Dispose(); stop = null; }
        }
        public async Task<RestorableSettingResult> ReleaseAsync(CancellationToken token)
        {
            await StopAsync();
            return new(true, "已停止托盘跟随，未额外更改图标。", false);
        }
        public async ValueTask DisposeAsync() => await StopAsync();

        private async Task RunAsync(bool show, CancellationToken token)
        {
            var failures = 0;
            while (!token.IsCancellationRequested)
            {
                try { await ObserveAsync(show, token); }
                catch (Exception e) when (e is not (OutOfMemoryException or StackOverflowException))
                {
                    token.ThrowIfCancellationRequested();
                    Report($"通知中断（{e.GetType().Name}），等待重新订阅。");
                    await Task.Delay(TimeSpan.FromSeconds(Math.Min(60, 1 << Math.Min(6, failures++))), token);
                }
            }
        }

        private WindowsProcessStartEvents? TrySubscribeStarts()
        {
            try { return new WindowsProcessStartEvents([Path.GetFileName(path)]); }
            catch (Exception error) when (error is IOException or InvalidOperationException or UnauthorizedAccessException)
            {
                Report("进程启动通知不可用，仍监听托盘注册。");
                return null;
            }
        }

        private async Task ObserveAsync(bool show, CancellationToken token)
        {
            using var tray = new WindowsTrayEvents();
            // Lack of Win32_ProcessStartTrace permission must never suppress the initial
            // snapshot or the independent shell registration stream.
            using var starts = TrySubscribeStarts();
            using var system = new WindowsSessionEvents();
            using var cycle = CancellationTokenSource.CreateLinkedTokenSource(token);
            var signals = Channel.CreateBounded<bool>(1);
            async Task Forward<T>(ChannelReader<T> reader, Func<T, bool> filter)
            {
                try
                {
                    await foreach (var item in reader.ReadAllAsync(cycle.Token))
                        if (filter(item)) signals.Writer.TryWrite(true);
                }
                catch (OperationCanceledException) when (cycle.IsCancellationRequested) { }
                catch (Exception error) { signals.Writer.TryComplete(error); }
                finally { signals.Writer.TryComplete(); }
            }
            var pumps = new[] { Forward(tray.Events.Reader, _ => true),
                starts is null ? Task.CompletedTask : Forward(starts.Events, _ => true),
                Forward(system.Events, kind => kind == "resumed") };
            using var exits = new ExitSignals(signals.Writer);
            var attempts = 0;
            var changes = new Queue<long>();
            try
            {
                signals.Writer.TryWrite(true);
                while (await signals.Reader.ReadAsync(token))
                {
                    await Task.Delay(250, token);
                    signals.Reader.TryRead(out _);
                    token.ThrowIfCancellationRequested();
                    var now = Environment.TickCount64;
                    while (changes.TryPeek(out var at) && now - at >= 30000) changes.Dequeue();
                    if (changes.Count >= 6)
                    {
                        Report("图标反复变化，已限制写入频率。");
                        await Task.Delay((int)(30000 - (now - changes.Peek())), token);
                        signals.Writer.TryWrite(true);
                        continue;
                    }
                    bool retry;
                    try
                    {
                        var result = await ReconcileAsync(show, exits, token);
                        token.ThrowIfCancellationRequested();
                        Report(result.Message);
                        if (result.Wrote) changes.Enqueue(Environment.TickCount64);
                        retry = result.Retry;
                    }
                    catch (Exception error) when (error is not (OutOfMemoryException or StackOverflowException))
                    {
                        token.ThrowIfCancellationRequested();
                        Report("身份或图标读回未确认，等待重新核对。");
                        retry = true;
                    }
                    if (!retry) attempts = 0;
                    else if (attempts < 3)
                    {
                        await Task.Delay(500 << attempts++, token);
                        signals.Writer.TryWrite(true);
                    }
                }
            }
            finally
            {
                cycle.Cancel();
                await Task.WhenAll(pumps);
            }
        }

        // Detect the last competing instance exiting even if it never registered a tray icon.
        // Exit events only invalidate the snapshot. No event grants permission to write.
        private sealed class ExitSignals(ChannelWriter<bool> signals) : IDisposable
        {
            private readonly Dictionary<int, Process> watched = [];
            public void Update(List<Process> candidates)
            {
                foreach (var pair in watched.ToArray())
                    if (pair.Value.HasExited || !candidates.Any(p => p.Id == pair.Key))
                    {
                        watched.Remove(pair.Key);
                        pair.Value.Dispose();
                    }
                foreach (var candidate in candidates.Take(16))
                {
                    if (watched.ContainsKey(candidate.Id)) continue;
                    var handle = Process.GetProcessById(candidate.Id);
                    watched.Add(candidate.Id, handle);
                    handle.Exited += (_, _) => signals.TryWrite(true);
                    handle.EnableRaisingEvents = true;
                }
            }
            public void Dispose()
            {
                foreach (var process in watched.Values) process.Dispose();
            }
        }

        private List<Process> Candidates() => !string.IsNullOrEmpty(source)
            ? WindowsProgramControl.MatchingImage(Path.GetFileNameWithoutExtension(path),
                image => IsVersionedTrayPath(image, Path.GetDirectoryName(Path.GetDirectoryName(path))!, Path.GetFileName(path)))
            : WindowsProgramControl.Matching(path);

        private async Task<(string Message, bool Wrote, bool Retry)> ReconcileAsync(bool show, ExitSignals exits, CancellationToken token)
        {
            // Cheap visible-only read for unrelated shell notifications. Never authorize a write
            // from this snapshot. Capture below repeats matching and verifies the version hashes.
            var versioned = !string.IsNullOrEmpty(source);
            var candidates = Candidates();
            try
            {
                exits.Update(candidates);
                if (candidates.Count == 0) return ("等待目标进程启动。", false, false);
                if (candidates.Count == 2)
                {
                    try { return await FollowSharedGuidAsync(candidates, show, token); }
                    catch (Exception error) when (!token.IsCancellationRequested && error is not (OutOfMemoryException or StackOverflowException))
                    {
                        // Identity loss or a reconstruction timeout can follow a successful
                        // native call. Charge it to the same write budget as a confirmed change.
                        return ("共享 GUID 写入或读回未确认，等待重新核对。", true, true);
                    }
                }
                if (candidates.Count != 1) return ("存在多个候选进程，未操作。", false, true);
                var process = candidates[0];
                var image = WindowsProcessIdentity.ReadImagePath(process.SafeHandle.DangerousGetHandle());
                if (versioned && !Verified(candidates, image, source!, token))
                    return ("版本内容不符，未操作。", false, true);
                var count = FindActive(image, ReadRegistrations(), candidates, token).Length;
                if ((count > 0) == show)
                {
                    return (show ? $"已核对可见图标 {count} 个。" : "未发现可见图标，继续监听。", false, false);
                }
                await using var session = await CreateRestorableSessionAsync(path, token, source);
                var receipt = await session.ApplyAsync(new Dictionary<string, string>
                {
                    ["executable"] = path, ["versionSource"] = source ?? "",
                    ["followCondition"] = "true", ["visible"] = show ? "true" : "false",
                    ["processId"] = process.Id.ToString(System.Globalization.CultureInfo.InvariantCulture)
                }, token);
                return (receipt.Success ? receipt.Reason : "写入或读回未确认，等待重新核对。", true, true);
            }
            finally { foreach (var candidate in candidates) candidate.Dispose(); }
        }

        private ((int, DateTime) First, (int, DateTime) Second, string Path, DateTime Image, DateTime Source)? verified;
        private bool Verified(List<Process> processes, string image, string reference, CancellationToken token)
        {
            var instances = processes.Select(p => (p.Id, p.StartTime)).Order().ToArray();
            var stamp = (instances[0], instances.ElementAtOrDefault(1), image, File.GetLastWriteTimeUtc(image), File.GetLastWriteTimeUtc(reference));
            if (stamp == verified) return true;
            if (!TrayBinaryHash(image, token).SequenceEqual(TrayBinaryHash(reference, token))) return false;
            verified = stamp;
            return true;
        }
    }
}
