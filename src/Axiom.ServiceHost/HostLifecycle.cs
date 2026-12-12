using Axiom.Domain;

namespace Axiom.ServiceHost;

internal sealed class HostLifecycle(Action<ActivityEvent> record, CancellationToken stopping)
{
    // Main may wait indefinitely for a shutdown request. Observe each listener as soon
    // as it ends, without polling, restarting it or changing the awaited failure.
    public async Task ObserveListenerAsync(string service, Task listener)
    {
        try { await listener.ConfigureAwait(false); }
        catch (OperationCanceledException) when (stopping.IsCancellationRequested) { throw; }
        catch (Exception error) when (error is not (OutOfMemoryException or StackOverflowException))
        {
            var phase = stopping.IsCancellationRequested ? "停止期间" : "运行期间";
            record(new(DateTimeOffset.UtcNow, "后台", "后台监听异常结束",
                $"{service}在{phase}发生异常（{error.GetType().Name}）。", ActivityLevel.Error));
            throw;
        }
        if (!stopping.IsCancellationRequested)
            record(new(DateTimeOffset.UtcNow, "后台", "后台监听意外结束",
                $"{service}在收到停止请求前结束，相关功能可能无法连接。", ActivityLevel.Error));
    }
}
