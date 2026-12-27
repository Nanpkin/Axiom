using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;

namespace Axiom.Providers.Windows;

public sealed record ProgramControlResult(bool Success, string Reason)
{
    public bool Skipped { get; init; }
    public bool TrayHiddenConfirmed { get; init; }
    // A hide was accepted but the shell supplied no conclusive readback.
    // This is neither a confirmed hide nor permission to replay the batch.
    public bool TrayHideUnconfirmed { get; internal init; }
}

[SupportedOSPlatform("windows")]
public static class WindowsProgramControl
{
    public static ProgramControlResult Start(string path, string arguments, string workingDirectory, string window, bool skipRunning, CancellationToken token = default, int startupProtectionSeconds = 15)
    {
        token.ThrowIfCancellationRequested();
        if (!File.Exists(path)) return new(false, "目标程序不存在，请重新选择路径。");
        var directory = string.IsNullOrWhiteSpace(workingDirectory) ? Path.GetDirectoryName(path)! : workingDirectory;
        if (!Directory.Exists(directory)) return new(false, "工作目录不存在。");
        var existing = Matching(path);
        try
        {
            token.ThrowIfCancellationRequested();
            if (skipRunning && existing.Count > 0) return new(true, "程序已运行，按配置跳过启动。") { Skipped = true };
            if (window == "startup-hidden") return WindowsStartupWindowGuard.Start(path, arguments, directory, startupProtectionSeconds, token);
            using var started = Process.Start(new ProcessStartInfo(path, arguments)
            {
                UseShellExecute = false, WorkingDirectory = directory,
                WindowStyle = window switch { "hidden" => ProcessWindowStyle.Hidden, "minimized" => ProcessWindowStyle.Minimized, _ => ProcessWindowStyle.Normal },
                CreateNoWindow = window == "hidden"
            });
            return started is null ? new(false, "程序启动未返回进程信息。") : new(true, "已发出启动请求：" + Path.GetFileName(path) + "（PID " + started.Id + "）。");
        }
        finally { foreach (var process in existing) process.Dispose(); }
    }

    public static async Task<ProgramControlResult> CloseAsync(string path, bool force, bool latest, TimeSpan timeout, CancellationToken token)
    {
        var matches = Matching(path);
        try
        {
            if (matches.Count == 0) return new(true, "程序未运行，无需关闭。");
            var selected = latest ? matches.OrderByDescending(p => p.StartTime).Take(1).ToArray() : matches.ToArray();
            foreach (var process in selected)
            {
                token.ThrowIfCancellationRequested();
                if (process.HasExited) continue;
                if (force) process.Kill();
                else if (!process.CloseMainWindow()) return new(false, "程序没有可正常关闭的主窗口；如需结束后台程序，请明确选择强制结束。");
            }
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token); deadline.CancelAfter(timeout);
            try { await Task.WhenAll(selected.Select(p => p.WaitForExitAsync(deadline.Token))); }
            catch (OperationCanceledException) when (!token.IsCancellationRequested) { return new(false, "等待退出超时；程序可能正在询问是否保存，请查看目标窗口。"); }
            return new(true, $"已{(force ? "强制结束" : "关闭")} {selected.Length} 个程序实例：{Path.GetFileName(path)}。");
        }
        finally { foreach (var process in matches) process.Dispose(); }
    }

    internal static List<Process> Matching(string path) => MatchingImage(Path.GetFileNameWithoutExtension(path),
        candidate => candidate.Equals(path, StringComparison.OrdinalIgnoreCase));

    internal static List<Process> MatchingImage(string processName, Func<string, bool> matchesPath)
    {
        var result = new List<Process>();
        using var current = Process.GetCurrentProcess();
        using var identity = WindowsIdentity.GetCurrent();
        var sid = identity.User?.Value ?? throw new UnauthorizedAccessException();
        try
        {
            foreach (var process in Process.GetProcessesByName(processName))
            {
                var retained = false;
                try
                {
                    if (VerifiedImage(process, current.SessionId, sid, matchesPath) is null) continue;
                    result.Add(process); retained = true;
                }
                catch (InvalidOperationException) { /* exited before inspection */ }
                finally { if (!retained) process.Dispose(); }
            }
            return result;
        }
        catch { foreach (var process in result) process.Dispose(); throw; }
    }

    private static string? VerifiedImage(Process process, int session, string sid, Func<string, bool> matchesPath)
    {
        if (process.SessionId != session || process.HasExited) return null;
        // Pin the handle before checking identity; later operations use this process instance.
        var handle = process.SafeHandle;
        var buffer = new System.Text.StringBuilder(32768); uint length = (uint)buffer.Capacity;
        if (!QueryFullProcessImageName(handle, 0, buffer, ref length)) throw new Win32Exception(Marshal.GetLastWin32Error());
        var image = Path.GetFullPath(buffer.ToString());
        if (!matchesPath(image)) return null;
        if (!OpenProcessToken(handle, 8, out var ownerToken)) throw new Win32Exception(Marshal.GetLastWin32Error());
        using (ownerToken)
        using (var owner = new WindowsIdentity(ownerToken.DangerousGetHandle()))
            return owner.User?.Value == sid ? image : null;
    }

    // One candidate snapshot for this observation only. The caller owns the matched processes.
    internal static void CollectTrayProcesses(Dictionary<string, List<Process>> targets, CancellationToken token,
        Func<Process[]>? snapshot = null)
    {
        token.ThrowIfCancellationRequested();
        var names = targets.Keys.Select(Path.GetFileNameWithoutExtension).ToHashSet(StringComparer.OrdinalIgnoreCase);
        using var current = Process.GetCurrentProcess();
        using var identity = WindowsIdentity.GetCurrent();
        var sid = identity.User?.Value ?? throw new UnauthorizedAccessException();
        var processes = snapshot is not null ? snapshot() : targets.Count == 1
            ? Process.GetProcessesByName(names.Single()) : Process.GetProcesses();
        var index = 0;
        try
        {
            while (index < processes.Length)
            {
                var process = processes[index++];
                var retained = false;
                try
                {
                    token.ThrowIfCancellationRequested();
                    if (!names.Contains(process.ProcessName)) continue;
                    var path = VerifiedImage(process, current.SessionId, sid, targets.ContainsKey);
                    if (path is null) continue;
                    targets[path].Add(process);
                    retained = true;
                }
                catch (InvalidOperationException) { /* exited before inspection */ }
                finally { if (!retained) process.Dispose(); }
            }
        }
        finally { while (index < processes.Length) processes[index++].Dispose(); }
    }
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryFullProcessImageName(SafeProcessHandle process, uint flags, System.Text.StringBuilder path, ref uint length);
    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool OpenProcessToken(SafeProcessHandle process, uint access, out SafeAccessTokenHandle token);
}
