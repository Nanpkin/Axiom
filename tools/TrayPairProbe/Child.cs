using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading.Channels;

internal static partial class TrayPairProbe
{
    // The owner generates its own identity. Neither process accepts a target from the caller.
    private static void RunChild(bool owner)
    {
        var window = CreateWindowEx(0, "STATIC", "Axiom probe", 0, 0, 0, 0, 0, 0, 0, 0, 0);
        if (window == 0) throw new IOException("Test window creation failed.");
        var guid = Guid.NewGuid();
        var taskbarCreated = RegisterWindowMessage("TaskbarCreated");
        var commands = Channel.CreateUnbounded<string>();
        new Thread(() =>
        {
            try { while (Console.ReadLine() is { } line) commands.Writer.TryWrite(line); }
            finally { commands.Writer.TryComplete(); }
        }) { IsBackground = true }.Start();

        void Add()
        {
            var data = Identity(guid);
            data.Window = window; data.Id = 42; data.Flags |= 6; data.Icon = LoadIcon(0, 32512); data.Tip = "Axiom tray pair probe";
            if (!Shell_NotifyIcon(0, ref data)) throw new IOException("Cannot add test registration.");
        }
        void Remove()
        {
            var data = Identity(guid);
            Shell_NotifyIcon(2, ref data);
        }
        try
        {
            if (owner) Add();
            Console.WriteLine(owner ? guid.ToString() : "ready");
            var elapsed = Stopwatch.StartNew();
            while (!commands.Reader.Completion.IsCompleted && elapsed.Elapsed < TimeSpan.FromSeconds(75))
            {
                if (commands.Reader.TryRead(out var command))
                {
                    if (!owner && command == "close")
                    {
                        if (!DestroyWindow(window)) throw new IOException("Cannot release helper window.");
                        window = 0;
                        Console.WriteLine("closed");
                    }
                    else if (owner && command == "remove") { Remove(); Console.WriteLine("removed"); }
                    else if (owner && command == "reset") { Remove(); Add(); Console.WriteLine("reset"); }
                }
                while (PeekMessage(out var message, 0, 0, 0, 1))
                {
                    if (owner && message.Window == window && message.Id == taskbarCreated && !Registered(guid)) Add();
                    DispatchMessage(ref message);
                }
                Thread.Sleep(15);
            }
        }
        finally
        {
            if (owner) Remove();
            if (window != 0) DestroyWindow(window);
        }
    }

    private static Data Identity(Guid guid) => new()
    {
        Size = (uint)Marshal.SizeOf<Data>(), Flags = 32, Guid = guid, Tip = "", Info = "", Title = ""
    };

    private static bool Registered(Guid guid)
    {
        var data = Identity(guid);
        return Shell_NotifyIcon(1, ref data);
    }

    private static bool Visible(Guid guid)
    {
        var id = new Identifier { Size = (uint)Marshal.SizeOf<Identifier>(), Guid = guid };
        return Shell_NotifyIconGetRect(ref id, out var r) == 0 && r.Right > r.Left && r.Bottom > r.Top;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct Data
    {
        public uint Size; public nint Window; public uint Id, Flags, Message; public nint Icon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string Tip;
        public uint State, Mask;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string Info;
        public uint Version;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] public string Title;
        public uint InfoFlags; public Guid Guid; public nint Balloon;
    }

    [StructLayout(LayoutKind.Sequential)] private struct Identifier { public uint Size; public nint Window; public uint Id; public Guid Guid; }
    [StructLayout(LayoutKind.Sequential)] private struct Rect { public int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential)] private struct Msg { public nint Window; public uint Id; public nint W, L; public uint Time; public int X, Y; public uint Private; }
    [DllImport("shell32.dll", CharSet = CharSet.Unicode)] private static extern bool Shell_NotifyIcon(uint op, ref Data data);
    [DllImport("shell32.dll")] private static extern int Shell_NotifyIconGetRect(ref Identifier id, out Rect rect);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern nint CreateWindowEx(uint ex, string cls, string name, uint style, int x, int y, int w, int h, nint parent, nint menu, nint instance, nint parameter);
    [DllImport("user32.dll")] private static extern bool DestroyWindow(nint window);
    [DllImport("user32.dll")] private static extern nint LoadIcon(nint instance, nint id);
    [DllImport("user32.dll")] private static extern bool PeekMessage(out Msg msg, nint window, uint min, uint max, uint remove);
    [DllImport("user32.dll")] private static extern nint DispatchMessage(ref Msg msg);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern uint RegisterWindowMessage(string name);
}
