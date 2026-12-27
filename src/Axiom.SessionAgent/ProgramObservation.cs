using System.ComponentModel;
using Axiom.Contracts;
using Axiom.Domain;
using Axiom.Providers.Windows;

namespace Axiom.SessionAgent;

// Keep healthy names on their existing subscription. A failed inspection detaches
// only its name, while loss of the native feed invalidates the whole affected lease.
internal sealed class ProgramObservation(ProviderResource[] resources, Action<ProviderUpdate> publish,
    CancellationToken token,
    Func<string[], Action<ProcessPresenceChange>, Func<string, bool>, IProcessObserver>? create = null,
    Func<TimeSpan, CancellationToken, Task>? delay = null)
{
    private sealed class Target(ProviderResource resource)
    {
        public readonly ProviderResource Resource = resource;
        public readonly HashSet<(int, DateTimeOffset)> Instances = [];
        public Lease? Owner;
        public string? Failure;
        public ProviderSample? Last;
    }

    private sealed class Lease(Target[] members)
    {
        public readonly Target[] Members = members;
        public IProcessObserver? Observer;
        public bool Ready;
    }

    private readonly Dictionary<string, Target> targets = resources.ToDictionary(r => r.ResourceId, r => new Target(r), StringComparer.OrdinalIgnoreCase);
    private readonly object gate = new();
    private readonly List<Lease> leases = [];
    private TaskCompletionSource? interrupted;
    private bool stopped;

    internal async Task RunAsync()
    {
        var seconds = 5;
        try
        {
            while (true)
            {
                token.ThrowIfCancellationRequested();
                Lease lease;
                lock (gate)
                {
                    lease = new([.. targets.Values.Where(t => t.Owner is null)]);
                    foreach (var target in lease.Members) target.Owner = lease;
                    leases.Add(lease);
                }
                // A still healthy lease can lose its last member during another lease's backoff.
                await RetireEmptyAsync();
                token.ThrowIfCancellationRequested();
                Start(lease);
                Task? ready = null;
                lock (gate)
                {
                    if (targets.Values.All(t => t.Owner is not null))
                    {
                        interrupted = new(TaskCreationOptions.RunContinuationsAsynchronously);
                        ready = interrupted.Task;
                    }
                }
                if (ready is not null)
                {
                    var since = Environment.TickCount64;
                    await ready.WaitAsync(token);
                    if (Environment.TickCount64 - since >= 120_000) seconds = 5;
                }
                await RetireEmptyAsync();
                await (delay ?? Task.Delay)(TimeSpan.FromSeconds(seconds), token);
                seconds = Math.Min(120, seconds * 2);
            }
        }
        finally
        {
            lock (gate) stopped = true;
            await Task.WhenAll(leases.Where(l => l.Observer is not null).Select(l => l.Observer!.DisposeAsync().AsTask()));
        }
    }

    // At most one retained lease per target. Never wait for native callbacks under gate.
    private async Task RetireEmptyAsync()
    {
        Lease[] retired;
        lock (gate) retired = [.. leases.Where(l => !l.Members.Any(t => t.Owner == l))];
        foreach (var item in retired)
        {
            leases.Remove(item);
            if (item.Observer is not null) await item.Observer.DisposeAsync();
        }
    }

    private void Start(Lease lease)
    {
        bool Accepts(string image)
        {
            lock (gate) return !stopped && !token.IsCancellationRequested && targets.TryGetValue(image, out var t) && t.Owner == lease;
        }
        void Changed(ProcessPresenceChange change)
        {
            lock (gate)
            {
                if (stopped || token.IsCancellationRequested) return;
                if (change.Instance is not { } instance)
                {
                    Fail(lease, change.FailedImage, change.AccessDenied);
                    return;
                }
                if (!targets.TryGetValue(Path.GetFileName(instance.ExecutablePath), out var target) || target.Owner != lease) return;
                var identity = (instance.ProcessId, instance.StartedAtUtc);
                if (change.Running) target.Instances.Add(identity);
                else target.Instances.Remove(identity);
                if (lease.Ready) Send([target], false);
            }
        }
        try
        {
            string[] names = [.. lease.Members.Select(t => t.Resource.ResourceId)];
            lease.Observer = create is null ? new WindowsGameProcessObserver(names, Changed, Accepts) : create(names, Changed, Accepts);
            lease.Observer.Start();
        }
        catch (Exception error) when (error is IOException or Win32Exception or UnauthorizedAccessException or InvalidOperationException)
        {
            lock (gate) Fail(lease, null, error is UnauthorizedAccessException or Win32Exception { NativeErrorCode: 5 });
        }
        lock (gate)
        {
            token.ThrowIfCancellationRequested();
            lease.Ready = true;
            foreach (var target in lease.Members)
                if (target.Owner == lease) target.Failure = null;
            // A rescan establishes a baseline, never an edge for a process already running.
            Send(lease.Members, true);
        }
    }

    private void Fail(Lease lease, string? image, bool denied)
    {
        var affected = image is not null && targets.TryGetValue(image, out var one) ? [one] : lease.Members;
        foreach (var target in affected)
        {
            if (target.Owner != lease) continue;
            target.Owner = null;
            target.Instances.Clear();
            target.Failure ??= (image is null, denied) switch
            {
                (true, true) => "Windows 进程通知访问受限，将自动重试。",
                (true, false) => "Windows 进程通知中断，将自动重新订阅。",
                (false, true) => "进程身份或访问权限无法确认，将自动重试。",
                _ => "进程状态无法确认，将自动重试。"
            };
            interrupted?.TrySetResult();
        }
        if (lease.Ready) Send(affected, true);
    }

    private void Send(Target[] members, bool snapshot)
    {
        var changes = new List<ProviderSample>();
        foreach (var target in members)
        {
            var sample = new ProviderSample(target.Resource, target.Failure is null ? StateQuality.Known : StateQuality.Unknown,
                "axiom.bool", 1, Boolean: target.Failure is null ? target.Instances.Count > 0 : null, Reason: target.Failure);
            if (snapshot && sample == target.Last) continue;
            changes.Add(sample);
            target.Last = sample;
        }
        if (changes.Count > 0) publish(new(snapshot, [.. changes]));
    }
}
