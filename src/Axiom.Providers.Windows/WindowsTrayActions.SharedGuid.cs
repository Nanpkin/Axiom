using System.Diagnostics;

namespace Axiom.Providers.Windows;

public static partial class WindowsTrayActions
{
    // A GUID identifies the registration independently of HWND. It does not tell us
    // which PID owns it, so never select one of the processes as the icon identity.
    internal static bool TrySharedGuid(string[] images, (string Path, Guid Guid)[] registrations, out Guid guid)
    {
        guid = Guid.Empty;
        if (images.Length != 2 || !Path.IsPathFullyQualified(images[0]) ||
            !StringComparer.OrdinalIgnoreCase.Equals(images[0], images[1])) return false;
        bool SameImage(string candidate) => StringComparer.OrdinalIgnoreCase.Equals(candidate, images[0]);
        var owned = registrations.Where(r => SameImage(r.Path)).ToArray();
        if (owned.Length is 0 or > 64) return false;
        var identity = owned[0].Guid;
        if (identity == Guid.Empty || owned.Any(r => r.Guid != identity) ||
            registrations.Any(r => r.Guid == identity && !SameImage(r.Path))) return false;
        guid = identity;
        return true;
    }

    internal static bool CanRebuildSharedGuid(int[] windowCounts) =>
        windowCounts is [0, > 0 and <= 256] or [> 0 and <= 256, 0];

    private sealed partial class Follower
    {
        private async Task<(string Message, bool Wrote, bool Retry)> FollowSharedGuidAsync(
            List<Process> pair, bool show, CancellationToken token)
        {
            var images = pair.Select(p => WindowsProcessIdentity.ReadImagePath(p.SafeHandle.DangerousGetHandle())).ToArray();
            bool Resolve(out Guid id) => TrySharedGuid(images,
                [.. ReadRegistrations().Select(r => (r.Path, r.Guid))], out id);
            if (!Resolve(out var guid)) return ("共享 GUID 归属不明，未操作。", false, true);
            var image = images[0];
            if (!string.IsNullOrEmpty(source))
            {
                ValidateVersionSource(path, source);
                // Both handles point to the same file. The cached hash only screens
                // observations. Never use it as authorization for a native change.
                if (!Verified(pair, image, source, token))
                    return ("版本内容不符，未操作。", false, true);
            }
            (nint Window, uint Id, Guid Guid) icon = (0, 0, guid);
            token.ThrowIfCancellationRequested();
            if ((ReadVisibility(icon, verifyHidden: false) == IconVisibility.Visible) == show)
                return (show ? "共享 GUID 已核对可见图标 1 个。" : "共享 GUID 未发现可见图标，继续监听。", false, false);

            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(TimeSpan.FromSeconds(6));
            var cancellation = deadline.Token;
            // Deny replacement and writes through the entire change and readback.
            using var binary = File.Open(image, FileMode.Open, FileAccess.Read, FileShare.Read);
            using var reference = string.IsNullOrEmpty(source) ? null : File.Open(source, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (reference is not null && !TrayBinaryHash(image, cancellation).SequenceEqual(TrayBinaryHash(source!, cancellation)))
                return ("版本内容不符，未操作。", false, true);
            using var events = new WindowsTrayEvents();
            var shell = FindWindowEx(0, 0, "Shell_TrayWnd", null);
            if (shell == 0 || GetWindowThreadProcessId(shell, out var shellPid) == 0) throw new IOException();
            using var explorer = Process.GetProcessById((int)shellPid);
            _ = explorer.SafeHandle;
            void Verify()
            {
                cancellation.ThrowIfCancellationRequested();
                var current = Candidates();
                try
                {
                    if (current.Count != pair.Count || current.Any(p => !pair.Any(original => original.Id == p.Id &&
                        original.StartTime == p.StartTime)) || !Resolve(out var now) || now != guid ||
                        pair.Any(p => p.HasExited) || explorer.HasExited || FindWindowEx(0, 0, "Shell_TrayWnd", null) != shell ||
                        GetWindowThreadProcessId(shell, out var owner) == 0 || owner != shellPid)
                        throw new IOException("共享图标或进程身份变化。");
                }
                finally { foreach (var p in current) p.Dispose(); }
                cancellation.ThrowIfCancellationRequested();
            }

            (int Pid, HashSet<nint> Windows)? RebuildTarget()
            {
                var groups = TrayWindowBatch.Collect(pair.Select(p => new[] { p.Id }), EnumerateWindows, cancellation);
                if (!CanRebuildSharedGuid([.. groups.Select(g => g.Count)])) return null;
                var index = groups.FindIndex(g => g.Count != 0);
                return (pair[index].Id, groups[index]);
            }

            Verify();
            var state = ReadVisibility(icon);
            Verify();
            var rebuilt = false;
            if (show && state == IconVisibility.Missing)
            {
                if (RebuildTarget() is not { } target)
                    return ("共享 GUID 无唯一重建窗口所属进程，未操作。", false, true);
                var message = RegisterWindowMessage("TaskbarCreated");
                if (message == 0) throw new IOException();
                Verify();
                foreach (var window in target.Windows)
                {
                    cancellation.ThrowIfCancellationRequested();
                    if (pair.Any(p => p.HasExited) || GetWindowThreadProcessId(window, out var owner) == 0 ||
                        owner != target.Pid || !PostMessage(window, message, 0, 0)) throw new IOException();
                }
                rebuilt = true;
                Report("共享 GUID 已请求重建，等待图标出现。");
                while (true)
                {
                    Verify();
                    if (ReadVisibility(icon) != IconVisibility.Missing) break;
                    await events.Events.Reader.ReadAsync(cancellation);
                }
            }
            void RequireRebuildTarget()
            {
                if (RebuildTarget() is null || RegisterWindowMessage("TaskbarCreated") == 0)
                    throw new IOException("无法定向请求目标重建共享图标。");
            }
            var result = await SetVisibilityAsync(image, [icon], pair, show, events, cancellation, Verify,
                removeOnUnconfirmedHide: !show, verifySharedGuidRemoval: RequireRebuildTarget);
            Verify();
            state = ReadVisibility(icon);
            Verify();
            if (!show && state == IconVisibility.Visible) return ("共享 GUID 隐藏后读回仍可见。", true, true);
            if (!result.Success || show && state != IconVisibility.Visible)
                return ("共享 GUID 写入或读回未确认，等待重新核对。", true, true);
            return (show ? "共享 GUID 显示后读回可见图标 1 个。" : state == IconVisibility.Hidden
                ? "共享 GUID 隐藏后读回可见图标 0 个。" : "共享 GUID 已核验移除原注册，读回可见图标 0 个。",
                rebuilt || !result.Skipped, true);
        }
    }
}
