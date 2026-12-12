using System.IO.Pipes;
using Axiom.Contracts;
using Axiom.Domain;
using Axiom.Engine;
using Axiom.Infrastructure;

namespace Axiom.ServiceHost;

internal sealed partial class PluginTaskRuntime
{
    internal void ValidateRestoredTask(AutomationTask task)
    {
        if ((task.Id == TrayTool.TaskId || task.Detection.CapabilityId == TrayTool.Trigger) && !IsTrayToolTask(task) ||
            task.Detection.CapabilityId == BrightnessWheelTool.Trigger || task.Action.CapabilityId == BrightnessWheelTool.Command)
            throw new InvalidDataException("备份中的工具配置无效。");
        RequireSupportedTask(task);
        _ = compiler.Compile(task, sid, scope);
    }
}

[System.Runtime.Versioning.SupportedOSPlatform("windows")]
internal sealed class ConfigurationSession : IDisposable
{
    private readonly ConfigurationBackup store;
    private readonly string lockPath;
    private readonly FileStream shared;
    private readonly SemaphoreSlim gate = new(1, 1);
    private sealed record Restore(NamedPipeServerStream Pipe, string RequestId, ConfigurationBackup.Plan Plan);
    private Restore? pending;
    public bool Pending => pending is not null;
    public bool AgentStopUnconfirmed { get; set; }
    public bool Owns(NamedPipeServerStream pipe) => ReferenceEquals(pending?.Pipe, pipe);

    public ConfigurationSession(string directory)
    {
        store = new(directory);
        // Session mutexes are local, while all sessions for this user share the databases.
        lockPath = Path.Combine(directory, "configuration.lock");
        shared = File.Open(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.ReadWrite);
    }

    public async Task HandleAsync(NamedPipeServerStream pipe, AutomationMessage request, PluginTaskRuntime runtime,
        IAutomationRuntimeLifetime lifetime, CancellationTokenSource exit, CancellationTokenSource deadline)
    {
        if (!gate.Wait(0)) throw new InvalidOperationException("已有备份或预览正在进行。");
        try
        {
            if (request.Type == "export-configuration")
            {
                var bytes = store.Export();
                await AutomationProtocol.WriteAsync(pipe, new(1, "configuration", request.RequestId, Configuration: new(bytes.Length)), deadline.Token);
                await ConfigurationTransfer.WriteAsync(pipe, bytes, deadline.Token);
                return;
            }
            var data = await request.Configuration!.ReadAsync(pipe, deadline.Token);
            var plan = store.Preview(data, runtime.ValidateRestoredTask);
            var nonce = Guid.NewGuid().ToString("N");
            await AutomationProtocol.WriteAsync(pipe, new(1, "configuration-preview", request.RequestId,
                Configuration: new(0, plan.Summary, nonce)), deadline.Token);
            deadline.CancelAfter(TimeSpan.FromMinutes(5));
            // Only this pipe may approve the exact in-memory plan it just previewed.
            var confirmation = await AutomationProtocol.ReadAsync(pipe, deadline.Token);
            if (confirmation != new AutomationMessage(1, "confirm-configuration", request.RequestId, Configuration: new(0, Confirmation: nonce)))
                throw new InvalidDataException("恢复确认无效。");
            deadline.CancelAfter(TimeSpan.FromSeconds(40));
            await lifetime.EnsureSafeToStopAsync(deadline.Token);
            pending = new(pipe, request.RequestId, plan);
            exit.Cancel();
        }
        finally { gate.Release(); }
    }

    public async Task CompleteAsync()
    {
        if (pending is not { } restore) return;
        shared.Dispose();
        AutomationMessage result;
        try
        {
            if (AgentStopUnconfirmed) throw new InvalidOperationException("会话程序未确认停止，未替换配置。");
            using var exclusive = File.Open(lockPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            // Older hosts do not know the directory lock. Refuse to overwrite their active stores.
            foreach (var name in new[] { "tasks.db", "rules.db", "game-hdr.db", "process-groups.db", "shortcuts.db" })
            {
                using var check = File.Open(Path.Combine(Path.GetDirectoryName(lockPath)!, name), FileMode.Open, FileAccess.Read, FileShare.None);
            }
            store.ApplyOffline(restore.Plan);
            result = new(1, "configuration-restored", restore.RequestId);
        }
        catch (Exception error) when (error is not (OutOfMemoryException or StackOverflowException))
        {
            result = new(1, "error", restore.RequestId, Error: error is IOException
                ? "未能独占配置目录，请关闭其他会话中的 Axiom 再重试。" : "恢复未完成，请重新打开 Axiom 核对配置。" + error.Message);
        }
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        try { await AutomationProtocol.WriteAsync(restore.Pipe, result, timeout.Token); }
        catch (Exception error) when (error is IOException or OperationCanceledException) { Console.Error.WriteLine("Restore receipt unavailable."); }
    }

    public void Dispose()
    {
        pending?.Pipe.Dispose(); shared.Dispose(); gate.Dispose();
    }
}
