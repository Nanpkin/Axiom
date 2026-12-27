using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace Axiom.Providers.Windows;

public static partial class WindowsTrayActions
{
    private static readonly BoundedNativeCommand RestoreCommands = new("可恢复托盘图标", TimeSpan.FromSeconds(8));

    public static async Task<IRestorableSettingSession> CreateRestorableSessionAsync(string path, CancellationToken token, string? versionSource = null)
    {
        TrayVisibilitySession? captured = null;
        (bool Success, string Reason) result;
        try
        {
            result = await RestoreCommands.RunAsync(cancellation =>
            {
                var matches = string.IsNullOrEmpty(versionSource) ? WindowsProgramControl.Matching(path) : MatchVersionedTray(path, versionSource, cancellation);
                var transferred = false;
                try
                {
                    if (matches.Count != 1) throw new IOException("托盘恢复要求一个已运行的目标程序实例；不等待或控制后来的实例。");
                    var actualPath = string.IsNullOrEmpty(versionSource) ? path : WindowsProcessIdentity.ReadImagePath(matches[0].SafeHandle.DangerousGetHandle());
                    captured = new(path, actualPath, versionSource, matches[0]);
                    transferred = true; cancellation.ThrowIfCancellationRequested();
                    return (true, "已固定本轮程序身份并读取最初托盘可见性，尚未修改。");
                }
                finally { if (!transferred) foreach (var process in matches) process.Dispose(); }
            }, token);
        }
        catch (Exception error) when (error is not (OutOfMemoryException or StackOverflowException))
        {
            await RestoreCommands.DrainAsync(); if (captured is not null) await captured.DisposeAsync();
            throw new RestorableSettingNotAcquiredException("托盘初始基线未捕获；本轮未写入，原生资源已清理。", error);
        }
        if (result.Success && captured is not null) return captured;
        await RestoreCommands.DrainAsync(); if (captured is not null) await captured.DisposeAsync();
        throw new RestorableSettingNotAcquiredException("托盘初始基线未捕获；本轮未写入，原生资源已清理。", new IOException(result.Reason));
    }

    private static List<Process> MatchVersionedTray(string path, string source, CancellationToken token)
    {
        var root = ValidateVersionSource(path, source);
        var matches = WindowsProgramControl.MatchingImage(Path.GetFileNameWithoutExtension(path),
            candidate => IsVersionedTrayPath(candidate, root, Path.GetFileName(path)));
        try
        {
            if (matches.Count == 0) return matches;
            var reference = TrayBinaryHash(source, token);
            for (var index = matches.Count - 1; index >= 0; index--)
            {
                var candidate = matches[index];
                var image = WindowsProcessIdentity.ReadImagePath(candidate.SafeHandle.DangerousGetHandle());
                if (reference.SequenceEqual(TrayBinaryHash(image, token))) continue;
                matches.RemoveAt(index);
                candidate.Dispose();
            }
            return matches;
        }
        catch { foreach (var process in matches) process.Dispose(); throw; }
    }

    private static string ValidateVersionSource(string path, string source)
    {
        var root = Path.GetDirectoryName(Path.GetDirectoryName(path));
        if (root is null || !Path.IsPathFullyQualified(path) || !Path.IsPathFullyQualified(source) ||
            !IsVersionedTrayPath(path, root, Path.GetFileName(path)) ||
            !Path.GetFileName(source).Equals(Path.GetFileName(path), StringComparison.OrdinalIgnoreCase) ||
            IsWithinDirectory(source, root))
            throw new IOException("托盘版本来源必须在缓存目录之外，且与版本目标文件同名。");
        return root;
    }

    internal static bool IsVersionedTrayPath(string path, string root, string executable)
    {
        var parent = Path.GetDirectoryName(path);
        if (parent is null || !string.Equals(Path.GetDirectoryName(parent), root, StringComparison.OrdinalIgnoreCase) ||
            !Path.GetFileName(path).Equals(executable, StringComparison.OrdinalIgnoreCase)) return false;
        var version = Path.GetFileName(parent);
        return version.Length == 71 && version.StartsWith("sha256-", StringComparison.OrdinalIgnoreCase) &&
            version.Skip(7).All(Uri.IsHexDigit);
    }

    private static bool IsWithinDirectory(string path, string root)
    {
        var relative = Path.GetRelativePath(root, path);
        return !Path.IsPathRooted(relative) && relative != ".." && !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal);
    }

    private static byte[] TrayBinaryHash(string path, CancellationToken token)
    {
        for (string? part = path; part is not null; part = Path.GetDirectoryName(part))
        {
            token.ThrowIfCancellationRequested();
            if ((File.GetAttributes(part) & FileAttributes.ReparsePoint) != 0)
                throw new IOException("版本托盘路径包含重解析点，无法核验文件归属。");
        }
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (file.Length is <= 0 or > 32 * 1024 * 1024) throw new IOException("版本托盘文件大小超出核验范围。");
        var hash = SHA256.HashData(file);
        token.ThrowIfCancellationRequested();
        return hash;
    }

    private sealed class TrayVisibilitySession : SerializedRestorableSettingSession
    {
        private readonly string path;
        private readonly string configuredPath;
        private readonly string? versionSource;
        private readonly Process process;
        private readonly DateTime created;
        private readonly string sid;
        private readonly int session;
        private readonly Process shellProcess;
        private readonly DateTime shellCreated;
        private readonly nint shell;
        private readonly WindowsTrayEvents trayEvents;
        private readonly ConditionalSettingTransaction<bool> visibility;
        private readonly bool originallyVisible;
        private bool hideOnRelease;
        private string? hideDetail;
        private CancellationToken currentToken;

        internal TrayVisibilitySession(string configuredPath, string path, string? versionSource, Process process) : base(RestoreCommands)
        {
            this.configuredPath = configuredPath; this.path = path; this.versionSource = versionSource; this.process = process;
            created = process.StartTime.ToUniversalTime(); session = process.SessionId;
            sid = WindowsProcessIdentity.ReadOwnerSid(process.SafeHandle.DangerousGetHandle());
            WindowsTrayEvents? tray = null; Process? explorer = null;
            try
            {
                trayEvents = tray = new WindowsTrayEvents();
                shell = FindWindowEx(0, 0, "Shell_TrayWnd", null);
                if (shell == 0 || GetWindowThreadProcessId(shell, out var shellPid) == 0) throw new IOException("系统托盘身份未知。");
                shellProcess = explorer = Process.GetProcessById((int)shellPid);
                _ = shellProcess.SafeHandle; shellCreated = shellProcess.StartTime.ToUniversalTime();
                var windows = FindOwnedWindows([process], CancellationToken.None).ToDictionary(w => w, w => GetWindowThreadProcessId(w, out _));
                if (windows.Count == 0 || windows.Values.Any(t => t == 0)) throw new IOException("目标程序没有可核验的当前托盘窗口。");
                originallyVisible = Read(CancellationToken.None).Length > 0;
                visibility = new(originallyVisible, () => Read(currentToken).Length > 0, Write, "本轮固定程序托盘可见性");
            }
            catch { tray?.Dispose(); explorer?.Dispose(); throw; }
        }

        private void Verify()
        {
            if (process.HasExited || process.StartTime.ToUniversalTime() != created || process.SessionId != session ||
                !WindowsProcessIdentity.ReadImagePath(process.SafeHandle.DangerousGetHandle()).Equals(path, StringComparison.OrdinalIgnoreCase) ||
                WindowsProcessIdentity.ReadOwnerSid(process.SafeHandle.DangerousGetHandle()) != sid || shellProcess.HasExited ||
                shellProcess.StartTime.ToUniversalTime() != shellCreated || FindWindowEx(0, 0, "Shell_TrayWnd", null) != shell ||
                GetWindowThreadProcessId(shell, out var shellPid) == 0 || shellPid != shellProcess.Id)
                throw new IOException("本轮程序或系统托盘身份变化，未操作替代目标。");
        }

        private (nint Window, uint Id, Guid Guid)[] Read(CancellationToken token)
        {
            return [.. ReadRegistered(token).Where(i => i.Visibility == IconVisibility.Visible).Select(i => i.Identity)];
        }

        private RegisteredIcon[] ReadRegistered(CancellationToken token)
        {
            token.ThrowIfCancellationRequested(); Verify();
            var registered = FindRegistered(path, ReadRegistrations(), [process], token);
            Verify(); token.ThrowIfCancellationRequested(); return registered;
        }

        protected override RestorableSettingResult ApplyCore(IReadOnlyDictionary<string, string> parameters, CancellationToken token)
        {
            if (!Path.GetFullPath(parameters["executable"].Trim()).Equals(configuredPath, StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(parameters.GetValueOrDefault("versionSource") ?? "", versionSource ?? "", StringComparison.OrdinalIgnoreCase))
            { RelinquishCore(); return new(false, "托盘目标路径变化，未操作替代程序。", false); }
            currentToken = token;
            if (parameters.GetValueOrDefault("followCondition") == "true")
            {
                if (parameters.GetValueOrDefault("processId") != process.Id.ToString(System.Globalization.CultureInfo.InvariantCulture))
                    return new(false, "目标进程已变化。", false);
                var show = parameters["visible"] == "true";
                hideOnRelease = !show;
                if ((Read(token).Length > 0) != show) Write(show);
                var count = Read(token).Length;
                if ((count > 0) != show) return new(false, "托盘读回与目标不符。", false);
                return new(true, show ? $"显示后读回可见图标 {count} 个。" :
                    hideDetail?.Contains("移除", StringComparison.Ordinal) == true ? "已核验移除原注册，读回可见图标 0 个。" : "隐藏后读回可见图标 0 个。", false);
            }
            var result = visibility.Apply(true, token);
            if (!result.Success) return result;
            hideOnRelease = parameters.GetValueOrDefault("hideOnRelease") == "true";
            var original = originallyVisible ? "显示" : "隐藏";
            var ending = hideOnRelease ? "隐藏托盘图标" : $"恢复为本轮最初的{original}状态";
            return result with { Reason = $"已确认托盘图标显示，原状态为{original}。租约结束且仍持有控制时将{ending}。" };
        }
        protected override RestorableSettingResult ReleaseCore(CancellationToken token)
        {
            currentToken = token;
            try
            {
                token.ThrowIfCancellationRequested();
                // The retained process handle identifies this lease's original instance. Its
                // confirmed exit is a completed empty release, never permission to bind a new PID.
                if (process.HasExited)
                {
                    visibility.Relinquish();
                    return new(true, "本轮原程序实例已退出，已无可恢复的原托盘目标，无需恢复；未操作同路径的新实例。", false);
                }
            }
            catch (Exception error) when (error is not (OutOfMemoryException or StackOverflowException))
            {
                visibility.Relinquish();
                return new(false, "无法确认本轮原程序实例是否已退出，未恢复托盘，也未操作同路径的新实例。", false);
            }
            var ending = hideOnRelease ? "已读回确认托盘图标已隐藏。" :
                originallyVisible ? "本轮托盘原为显示，已确认保持显示。" : "已读回确认托盘图标恢复隐藏。";
            hideDetail = null;
            var result = visibility.Release(token, hideOnRelease ? false : null, ending);
            return hideDetail is null ? result : result with { Reason = result.Reason + " " + hideDetail };
        }

        private void Write(bool visible)
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(currentToken); deadline.CancelAfter(TimeSpan.FromSeconds(5));
            if (visible)
            {
                var registered = ReadRegistered(deadline.Token);
                if (registered.Length > 0)
                {
                    var shown = SetVisibilityAsync(path, [.. registered.Select(i => i.Identity)], [process], true, trayEvents, deadline.Token, Verify).GetAwaiter().GetResult();
                    if (!shown.Success) throw new IOException(shown.Reason);
                    return;
                }
                var message = RegisterWindowMessage("TaskbarCreated");
                if (message == 0) throw new Win32Exception(Marshal.GetLastWin32Error());
                // Visibility belongs to the pinned process. DSX may replace its tray owner/UID
                // during connection; these are valid same-process changes, not replacement processes.
                foreach (var window in FindOwnedWindows([process], deadline.Token))
                {
                    Verify(); deadline.Token.ThrowIfCancellationRequested();
                    if (GetWindowThreadProcessId(window, out var pid) == 0 || pid != process.Id) throw new IOException("目标窗口身份变化。");
                    if (!PostMessage(window, message, 0, 0)) throw new Win32Exception(Marshal.GetLastWin32Error());
                }
                while (true)
                {
                    registered = ReadRegistered(deadline.Token);
                    if (registered.Length > 0)
                    {
                        var recreated = SetVisibilityAsync(path, [.. registered.Select(i => i.Identity)], [process], true, trayEvents, deadline.Token, Verify).GetAwaiter().GetResult();
                        if (!recreated.Success) throw new IOException(recreated.Reason);
                        return;
                    }
                    trayEvents.Events.Reader.ReadAsync(deadline.Token).AsTask().GetAwaiter().GetResult();
                }
            }
            // Hide the current visible set of this fixed process once. A replacement during
            // confirmation fails rather than deleting registration or chasing the new identity.
            var current = Read(deadline.Token);
            var hidden = SetVisibilityAsync(path, current, [process], false, trayEvents, deadline.Token, Verify,
                removeOnUnconfirmedHide: hideOnRelease).GetAwaiter().GetResult();
            if (!hidden.Success)
            {
                hideDetail = hidden.Reason;
                throw new IOException(hidden.Reason);
            }
            if (Read(deadline.Token).Length != 0) throw new IOException("恢复后又发现可见图标，未重复隐藏。");
            if (hideOnRelease) hideDetail = hidden.Reason;
        }
        protected override void RelinquishCore() => visibility.Relinquish();
        protected override void DisposeCore() { trayEvents.Dispose(); shellProcess.Dispose(); process.Dispose(); }
    }
}
