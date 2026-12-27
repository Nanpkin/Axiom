using Axiom.Contracts;
using Axiom.Domain;
using Axiom.Providers.Windows;

namespace Axiom.SessionAgent;

internal sealed class TrayCapabilityProvider : ISessionCapabilityProvider
{
    public IReadOnlyCollection<string> Capabilities => [TrayCapabilities.Hide, TrayCapabilities.Show];
    public Task ObserveAsync(ProviderResource[] resources, Action<ProviderUpdate> publish, CancellationToken token) =>
        throw new ArgumentException("托盘动作不提供进程检测。");
    public async Task<(OutcomeStatus Status, string Reason)> InvokeAsync(TaskInvocation invocation, CancellationToken token)
    {
        var paths = TrayCapabilities.ValidateTargets(invocation);
        var wait = TimeSpan.FromSeconds((double)TrayCapabilities.Number(invocation, "waitSeconds"));
        var result = await WindowsProgramBatch.ExecuteAsync(paths, (path, cancellation) => invocation.CapabilityId == TrayCapabilities.Show
            ? WindowsTrayActions.ShowAsync(path, wait, cancellation) : WindowsTrayActions.HideAsync(path, wait, cancellation), token);
        return (Status(invocation.CapabilityId, result), result.Reason);
    }

    // Window-once rules can retry explicit failures. A batch with any unconfirmed
    // hide must not repeat writes, even if another target failed conclusively.
    internal static OutcomeStatus Status(string capability, ProgramControlResult result) =>
        capability == TrayCapabilities.Hide && result.TrayHideUnconfirmed ? OutcomeStatus.Unknown :
        result.Success ? OutcomeStatus.Succeeded : OutcomeStatus.Failed;
}
