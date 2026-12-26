using Axiom.Contracts;
using Axiom.Domain;
using Axiom.Providers.Windows;

namespace Axiom.SessionAgent;

internal sealed class ExternalDisplayCapabilityProvider(
    Func<Action<bool?, bool>, CancellationToken, Task>? observe = null) : ISessionCapabilityProvider
{
    public IReadOnlyCollection<string> Capabilities => [ExternalDisplayCapabilities.Active];

    public async Task ObserveAsync(ProviderResource[] resources, Action<ProviderUpdate> publish, CancellationToken token)
    {
        if (resources.Length != 1 || resources[0] != new ProviderResource(ExternalDisplayCapabilities.Active, ExternalDisplayCapabilities.Resource))
            throw new ArgumentException("外接显示器检测资源无效。");
        var first = true;
        try
        {
            await (observe ?? WindowsExternalDisplay.ObserveAsync)((value, baseline) =>
            {
                token.ThrowIfCancellationRequested();
                publish(new(first || baseline, [new(resources[0], value.HasValue ? StateQuality.Known : StateQuality.Unknown,
                    "axiom.bool", 1, Boolean: value, Reason: value.HasValue ? null : "无法确认当前会话的活动显示输出。")]));
                first = false;
            }, token);
            if (!token.IsCancellationRequested) throw new IOException("显示通知已结束。");
        }
        catch (Exception error) when (!token.IsCancellationRequested && error is not (OutOfMemoryException or StackOverflowException))
        {
            publish(new(first, [new(resources[0], StateQuality.Unknown, "axiom.bool", 1,
                Reason: "无法继续接收显示通知，请暂停后重新启用规则。")]));
            await Task.Delay(Timeout.Infinite, token);
        }
    }

    public Task<(OutcomeStatus Status, string Reason)> InvokeAsync(TaskInvocation invocation, CancellationToken token) =>
        throw new ArgumentException("外接显示器状态仅用于检测。");
}
