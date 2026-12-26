using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Threading.Channels;

namespace Axiom.Providers.Windows;

// Desktop events shared by window-presence rules and pending window commands.
[SupportedOSPlatform("windows")]
public sealed class WindowsWindowEvents : IDisposable
{
    private static readonly object Gate = new();
    private static Hub? shared;
    private readonly Hub owner;
    internal readonly Channel<nint> Events;
    public ChannelReader<nint> Reader => Events.Reader;
    private readonly bool lifecycleOnly;
    private readonly CapturedWindowLifetime? captureLifetime;
    internal bool TrackedWindowDestroyed => captureLifetime?.Invalid == true;
    internal void BindCapturedWindow(nint window)
    {
        lock (Gate) (captureLifetime ?? throw new InvalidOperationException("未开启捕获窗口跟踪。")).Bind(window);
    }
    private bool disposed;
    private volatile bool failed;
    public bool Failed => failed;
    private readonly Action<nint>? onDestroyed;
    private readonly bool requireCloakEvents;
    public WindowsWindowEvents(bool lifecycleOnly = false, bool requireMinimizeEvents = false, bool trackCaptureLifetime = false, Action<nint>? onDestroyed = null, bool requireCloakEvents = false, bool mergeHints = false, CancellationToken token = default)
    {
        // Long-lived setting leases need only a current-state hint; destruction still has its own latch.
        // Existing consumers retain their bounded edge queues and overflow failure behavior.
        Events = mergeHints ? Channel.CreateBounded<nint>(new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropOldest }) : Channel.CreateBounded<nint>(256);
        this.onDestroyed = onDestroyed; this.requireCloakEvents = requireCloakEvents;
        this.lifecycleOnly = lifecycleOnly; captureLifetime = trackCaptureLifetime ? new() : null;
        token.ThrowIfCancellationRequested();
        lock (Gate)
        {
            if (shared?.Ready.Abandoned == true)
            {
                if (!shared.Stopped.Task.IsCompleted) throw new IOException("窗口通知源仍在清理。");
                shared = null;
            }
            owner = shared ??= new Hub();
            owner.Clients.Add(this);
        }
        try
        {
            owner.Ready.Wait(token);
            if (owner.Stopped.Task.IsCompleted) throw new IOException("窗口通知已停止。");
            if (requireMinimizeEvents && !owner.MinimizeAvailable) throw new Win32Exception(owner.MinimizeError, "最小化窗口通知不可用，窗口状态检测未启动。");
            if (requireCloakEvents && !owner.CloakAvailable) throw new Win32Exception(owner.CloakError, "窗口cloaking通知不可用，前台覆盖屏幕检测未启动。");
        }
        catch { Dispose(); throw; }
    }
    public void Dispose()
    {
        Hub? last = null;
        lock (Gate)
        {
            if (disposed) return; disposed = true;
            Events.Writer.TryComplete();
            owner.Clients.Remove(this);
            if (owner.Clients.Count != 0 || owner.Ready.Abandon()) return;
            // Do not join under Gate: the callback may be waiting for it.
            last = owner; shared = null;
            if (!last.Stopped.Task.IsCompleted) PostThreadMessage(last.ThreadId, 0x0012, 0, 0);
        }
        last.Stopped.Task.Wait(TimeSpan.FromSeconds(5));
    }
    private sealed class Hub
    {
        internal readonly HashSet<WindowsWindowEvents> Clients = [];
        internal readonly NotificationStartup Ready = new();
        internal readonly TaskCompletionSource Stopped = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal uint ThreadId;
        internal bool MinimizeAvailable;
        internal int MinimizeError;
        internal bool CloakAvailable;
        internal int CloakError;
        private readonly Callback callback;
        internal Hub() { callback = OnEvent; new Thread(Run) { IsBackground = true, Name = "Axiom window commands" }.Start(); }
        private void Run()
        {
            ThreadId = GetCurrentThreadId(); PeekMessage(out _, 0, 0, 0, 0);
            var hook = SetWinEventHook(0x8000, 0x800B, 0, callback, 0, 0, 0);
            if (hook == 0) { Ready.TrySetException(new Win32Exception(Marshal.GetLastWin32Error())); Stopped.TrySetResult(); return; }
            var minimizeHook = SetWinEventHook(0x0016, 0x0017, 0, callback, 0, 0, 0);
            MinimizeAvailable = minimizeHook != 0;
            if (!MinimizeAvailable) MinimizeError = Marshal.GetLastWin32Error();
            // Optional additional hook: failure rejects only opt-in cover consumers, old queues remain unchanged.
            var cloakHook = SetWinEventHook(0x8017, 0x8018, 0, callback, 0, 0, 0);
            CloakAvailable = cloakHook != 0;
            if (!CloakAvailable) CloakError = Marshal.GetLastWin32Error();
            try { if (Ready.TrySetResult()) while (GetMessage(out _, 0, 0, 0) > 0) { } }
            finally { if (cloakHook != 0) UnhookWinEvent(cloakHook); if (minimizeHook != 0) UnhookWinEvent(minimizeHook); UnhookWinEvent(hook); lock (Gate) foreach (var client in Clients) { client.failed = true; client.Events.Writer.TryComplete(new IOException("窗口通知已停止。")); } Stopped.TrySetResult(); }
        }
        private void OnEvent(nint hook, uint kind, nint window, int objectId, int childId, uint thread, uint time)
        {
            if (kind is not (0x0016 or 0x0017 or 0x8000 or 0x8001 or 0x8002 or 0x8003 or 0x8004 or 0x800A or 0x800B or 0x8017 or 0x8018)) return;
            var minimize = kind is 0x0016 or 0x0017;
            // System minimize events name an HWND, unlike object notifications their object IDs are unspecified.
            if (window == 0 || !minimize && (objectId != 0 || childId != 0) ||
                (minimize || kind is 0x8000 or 0x8002 or 0x800A or 0x800B) && GetAncestor(window, 2) != window) return;
            lock (Gate)
                foreach (var client in Clients)
                {
                    if (kind is 0x8017 or 0x8018 && !client.requireCloakEvents) continue;
                    // A destroyed captured HWND is never reused by an in-flight foreground command.
                    if (kind == 0x8001) { client.captureLifetime?.Destroy(window); client.onDestroyed?.Invoke(window); }
                    if ((!client.lifecycleOnly || kind is 0x8000 or 0x8001 or 0x8002 or 0x8003) && !client.Events.Writer.TryWrite(window)) { client.failed = true; client.Events.Writer.TryComplete(new IOException("窗口事件队列已满，无法确认窗口操作；不会自动重试。")); }
                }
        }
    }
    private delegate void Callback(nint hook, uint kind, nint window, int objectId, int childId, uint thread, uint time);
    [StructLayout(LayoutKind.Sequential)] private struct Message { public nint Window; public uint Id; public nint WParam,LParam; public uint Time; public int X,Y; public uint Private; }
    [DllImport("user32.dll", SetLastError=true)] private static extern nint SetWinEventHook(uint min,uint max,nint module,Callback callback,uint pid,uint tid,uint flags);
    [DllImport("user32.dll")] private static extern bool UnhookWinEvent(nint hook);
    [DllImport("user32.dll")] private static extern int GetMessage(out Message message,nint window,uint min,uint max);
    [DllImport("user32.dll")] private static extern bool PeekMessage(out Message message,nint window,uint min,uint max,uint flags);
    [DllImport("user32.dll")] private static extern bool PostThreadMessage(uint thread,uint message,nint w,nint l);
    [DllImport("user32.dll")] private static extern nint GetAncestor(nint window,uint flags);
    [DllImport("kernel32.dll")] private static extern uint GetCurrentThreadId();
}
