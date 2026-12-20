using System.Diagnostics;
using System.Globalization;
using System.Threading.Channels;

namespace Axiom.SessionAgent;

// Follow only the current Sunshine instance. Never emit or store log text.
internal sealed class SunshineStreamMonitor
{
    private int clients;
    private long position;
    private string partial = "";
    private DateTime creation;
    private bool initialized;

    internal void Accept(string line, DateTime started)
    {
        if (line.Length < 26 || line[0] != '[' ||
            !DateTime.TryParseExact(line.AsSpan(1, 23), "yyyy-MM-dd HH:mm:ss.fff",
                CultureInfo.InvariantCulture, DateTimeStyles.None, out var stamp) || stamp < started) return;
        switch (line[24..].TrimEnd())
        {
            case "]: Info: CLIENT CONNECTED": clients++; break;
            case "]: Info: CLIENT DISCONNECTED": if (clients > 0) clients--; break;
        }
    }

    internal bool Connected => clients > 0;

    internal bool? Read(string path, DateTime started)
    {
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var created = File.GetCreationTimeUtc(file.SafeFileHandle);
        if (creation != created || file.Length < position)
        {
            creation = created;
            clients = 0;
            position = 0;
            partial = "";
            initialized = false;
        }
        file.Position = position;
        using var reader = new StreamReader(file);
        var buffer = new char[4096];
        int read;
        while ((read = reader.Read(buffer)) > 0)
        {
            var lines = (partial + new string(buffer, 0, read)).Split('\n');
            foreach (var line in lines.AsSpan(0, lines.Length - 1))
            {
                if (!initialized && line.StartsWith('[')) initialized = true;
                Accept(line, started);
            }
            partial = lines[^1].Length > 1024 ? "" : lines[^1];
        }
        position = file.Position;
        return initialized ? Connected : null;
    }

    public static async Task ObserveAsync(Func<bool?, Task> changed, CancellationToken token)
    {
        var path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Sunshine", "config", "sunshine.log");

        bool? last = null;
        var reported = false;
        async Task Report(bool? value)
        {
            if (reported && last == value) return;
            reported = true;
            await changed(value);
            last = value;
        }

        while (!token.IsCancellationRequested)
        {
            try
            {
                var wake = Channel.CreateBounded<bool>(1);
                void Signal(object? sender, EventArgs e) => wake.Writer.TryWrite(true);
                using var watcher = new FileSystemWatcher(Path.GetDirectoryName(path)!, Path.GetFileName(path));
                watcher.Changed += Signal;
                watcher.Created += Signal;
                watcher.Deleted += Signal;
                watcher.Renamed += Signal;
                watcher.Error += (_, _) => wake.Writer.TryComplete(new IOException());
                watcher.EnableRaisingEvents = true;
                var processes = Process.GetProcessesByName("sunshine");
                using var process = processes.FirstOrDefault();
                foreach (var other in processes.Skip(1)) other.Dispose();
                if (process is null || processes.Length != 1)
                {
                    await Report(processes.Length == 0 ? false : null);
                    await wake.Reader.ReadAsync(token);
                    continue;
                }
                process.Exited += Signal;
                process.EnableRaisingEvents = true;
                var started = process.StartTime;
                var monitor = new SunshineStreamMonitor();
                while (!process.HasExited)
                {
                    var state = monitor.Read(path, started);
                    if (process.HasExited) break;
                    await Report(state);
                    await wake.Reader.ReadAsync(token);
                }
                await Report(false);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException or System.ComponentModel.Win32Exception)
            {
                await Report(null);
                await Task.Delay(TimeSpan.FromSeconds(3), token);
            }
        }
    }
}
