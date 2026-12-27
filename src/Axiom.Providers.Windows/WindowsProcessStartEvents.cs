using System.Diagnostics;
using System.Management;
using System.Runtime.Versioning;
using System.Threading.Channels;

namespace Axiom.Providers.Windows;

public sealed record ProcessStartHint(int ProcessId, long EventTime)
{
    public string ExecutableName { get; init; } = "";
}

/// <summary>One native, non-polling WMI subscription per Agent, leased only while needed.</summary>
public sealed class WindowsProcessStartEvents : IDisposable
{
    private static readonly Hub Shared = new(() => OperatingSystem.IsWindows() ? new NativeSource() : throw new PlatformNotSupportedException());
    private readonly Hub hub;
    private readonly HashSet<string> names;
    private readonly Channel<ProcessStartHint> queue = Channel.CreateBounded<ProcessStartHint>(
        new BoundedChannelOptions(256) { SingleReader = true, SingleWriter = false, AllowSynchronousContinuations = false });
    private Exception? failure;

    public ChannelReader<ProcessStartHint> Events => queue.Reader;
    public void ThrowIfFailed()
    {
        if (Volatile.Read(ref failure) is { } error) throw new IOException(error.Message, error);
    }
    public static int ActiveConsumers => Shared.Count;
    public static bool IsSubscribed => Shared.Count != 0;
    public static (long Received, long Routed) Counters => Shared.Counters;

    [SupportedOSPlatform("windows")]
    public WindowsProcessStartEvents(IEnumerable<string> executableNames, bool observeAll = false)
        : this(Shared, executableNames, observeAll) { }

    internal WindowsProcessStartEvents(Hub hub, IEnumerable<string> executableNames, bool observeAll = false)
    {
        this.hub = hub;
        names = executableNames.ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (names.Count == 0 && !observeAll) throw new ArgumentException("At least one process name is required.", nameof(executableNames));
        if (observeAll) names.Clear(); // Subscribe to exactly one route even if names were also supplied.
        hub.Add(this);
    }

    private void FailClient(Exception error)
    {
        Interlocked.CompareExchange(ref failure, error, null);
        queue.Writer.TryComplete(error);
    }

    public void Dispose() => hub.Remove(this);

    internal async Task ConsumeAsync(Action<ProcessStartHint> inspect, CancellationToken token)
    {
        try
        {
            await foreach (var hint in Events.ReadAllAsync(token).ConfigureAwait(false))
            {
                ThrowIfFailed();
                inspect(hint);
            }
        }
        // Failed observers may remain alive to report Unknown and track old exits.
        // Do not let them pin a failed WMI subscription until their owner shuts down.
        finally { Dispose(); }
    }

    internal interface ISource : IDisposable { void Start(Hub target); }

    internal sealed class Hub(Func<ISource> create)
    {
        private readonly object gate = new();
        private readonly HashSet<WindowsProcessStartEvents> clients = [];
        private readonly HashSet<WindowsProcessStartEvents> all = [];
        private readonly Dictionary<string, HashSet<WindowsProcessStartEvents>> byName = new(StringComparer.OrdinalIgnoreCase);
        private ISource? source;
        private Exception? sourceFailure;
        private long received, routed;
        internal int Count { get { lock (gate) return clients.Count; } }
        internal (long Received, long Routed) Counters { get { lock (gate) return (received, routed); } }

        internal void Add(WindowsProcessStartEvents client)
        {
            ISource? failed = null;
            try
            {
                lock (gate)
                {
                    if (sourceFailure is not null) throw new InvalidOperationException("Process event source is reconnecting.", sourceFailure);
                    var first = source is null;
                    source ??= create();
                    clients.Add(client);
                    if (client.names.Count == 0) all.Add(client);
                    foreach (var name in client.names)
                    {
                        if (!byName.TryGetValue(name, out var group)) byName.Add(name, group = []);
                        group.Add(client);
                    }
                    if (!first) return;
                    try { source.Start(this); }
                    catch { failed = Detach(client); throw; }
                }
            }
            finally { failed?.Dispose(); }
        }

        internal void Route<T>(ISource sender, string name, T item, Func<T, string, ProcessStartHint> read)
        {
            lock (gate)
            {
                if (!ReferenceEquals(source, sender) || sourceFailure is not null) return;
                received++;
                if (!byName.TryGetValue(name, out var selected) && all.Count == 0) return;
                // Unrelated process starts need no additional WMI property reads.
                var hint = read(item, name);
                if (selected is not null) Deliver(selected, hint);
                Deliver(all, hint);
            }
        }

        private void Deliver(HashSet<WindowsProcessStartEvents> group, ProcessStartHint hint)
        {
            foreach (var client in group)
            {
                if (client.failure is not null) continue;
                routed++;
                if (!client.queue.Writer.TryWrite(hint))
                    client.FailClient(new IOException("Windows 进程通知队列已溢出，检测状态未知。"));
            }
        }

        internal void Fail(ISource sender, Exception error)
        {
            lock (gate)
            {
                if (!ReferenceEquals(source, sender)) return;
                sourceFailure = error;
                foreach (var client in clients) client.FailClient(error);
            }
        }

        internal void Remove(WindowsProcessStartEvents client)
        {
            ISource? release;
            lock (gate) release = Detach(client);
            // Stop may await a callback. Detach first so it cannot reach a new generation.
            release?.Dispose();
        }

        private ISource? Detach(WindowsProcessStartEvents client)
        {
            if (!clients.Remove(client)) return null;
            all.Remove(client);
            foreach (var name in client.names)
            {
                var group = byName[name];
                group.Remove(client);
                if (group.Count == 0) byName.Remove(name);
            }
            client.queue.Writer.TryComplete();
            if (clients.Count != 0) return null;
            var release = source;
            source = null;
            sourceFailure = null;
            return release;
        }
    }

    [SupportedOSPlatform("windows")]
    private sealed class NativeSource : ISource
    {
        private readonly ManagementEventWatcher watcher;
        private Hub hub = null!;
        private bool started;
        public NativeSource()
        {
            using var process = Process.GetCurrentProcess();
            var query = $"SELECT * FROM Win32_ProcessStartTrace WHERE SessionID = {process.SessionId}";
            watcher = new(new ManagementScope(@"\\.\root\cimv2"), new WqlEventQuery(query));
        }

        public void Start(Hub target)
        {
            hub = target;
            watcher.EventArrived += Arrived;
            watcher.Stopped += Stopped;
            try { watcher.Start(); started = true; }
            catch (Exception error)
            {
                if (error is UnauthorizedAccessException || error is ManagementException { ErrorCode: ManagementStatus.AccessDenied })
                    throw new UnauthorizedAccessException("无法订阅 Windows 进程通知，请以管理员身份启动 Axiom。", error);
                throw new IOException("无法订阅 Windows 原生进程通知，检测状态未知。", error);
            }
        }

        private void Arrived(object sender, EventArrivedEventArgs args)
        {
            try
            {
                using var item = args.NewEvent;
                if (item["ProcessName"] is not string { Length: > 0 } name) throw new InvalidCastException();
                hub.Route(this, name, item, static (data, image) =>
                {
                    if (data["ProcessID"] is not uint pid || data["TIME_CREATED"] is not ulong time)
                        throw new InvalidCastException();
                    return new(checked((int)pid), checked((long)time)) { ExecutableName = image };
                });
            }
            catch (Exception error) when (error is ManagementException or InvalidCastException or OverflowException or ArgumentException)
            { hub.Fail(this, new IOException("Windows 进程通知无法解析，检测状态未知。", error)); }
        }

        private void Stopped(object sender, StoppedEventArgs args) =>
            hub.Fail(this, new IOException($"Windows 进程通知停止：{args.Status}，检测状态未知。"));

        public void Dispose()
        {
            watcher.EventArrived -= Arrived;
            watcher.Stopped -= Stopped;
            try { if (started) watcher.Stop(); }
            catch (ManagementException) { }
            finally { watcher.Dispose(); }
        }
    }
}
