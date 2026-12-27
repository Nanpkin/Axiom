using System.Diagnostics;
using System.Threading.Channels;
using System.Runtime.Versioning;
using Axiom.Providers.Windows;

[assembly: SupportedOSPlatform("windows")]

internal static partial class TrayPairProbe
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    private static async Task Main(string[] args)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        if (args is ["owner"] or ["helper"]) { RunChild(args[0] == "owner"); return; }
        if (args.Length != 0) throw new ArgumentException("Run without arguments.");

        // The copied apphost still loads this assembly. Its unique executable path
        // isolates the pair from the driver, existing icons and earlier test runs.
        var original = Path.ChangeExtension(typeof(TrayPairProbe).Assembly.Location, ".exe");
        var path = Path.Combine(AppContext.BaseDirectory, $"TrayPair-{Guid.NewGuid():N}.exe");
        File.Copy(original, path);
        var children = new List<Process>();
        Process Start(string role)
        {
            var child = Process.Start(new ProcessStartInfo(path, role)
            {
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardOutput = true
            }) ?? throw new IOException("Could not launch test process.");
            children.Add(child);
            return child;
        }

        Guid icon = default;
        try
        {
            var helper = Start("helper");
            var owner = Start("owner");
            await Expect(helper, "ready");
            icon = Guid.Parse(await owner.StandardOutput.ReadLineAsync().WaitAsync(Timeout) ?? "");
            await Exercise(path, icon, owner, helper);
        }
        finally
        {
            // EOF stops both children even if the driver disappears.
            foreach (var child in children) child.StandardInput.Close();
            try { await Task.WhenAll(children.Select(c => c.WaitForExitAsync())).WaitAsync(Timeout); }
            finally
            {
                foreach (var child in children) child.Dispose();
                File.Delete(path);
            }
            if (icon != Guid.Empty && (Registered(icon) || Visible(icon)))
                throw new IOException("The test registration survived cleanup.");
        }
        Console.WriteLine("PASS: both processes exited and the test registration is gone.");
    }

    private static async Task Expect(Process child, string expected)
    {
        if (await child.StandardOutput.ReadLineAsync().WaitAsync(Timeout) != expected)
            throw new IOException($"Missing child acknowledgement: {expected}");
    }

    private static async Task Exercise(string path, Guid icon, Process owner, Process helper)
    {
        await using var policy = WindowsTrayActions.FollowVisibility(path, null);
        var blocked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var confirmations = Channel.CreateUnbounded<bool>();
        var settled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        ((ISettingProgress)policy).Changed += detail =>
        {
            Console.WriteLine(detail);
            if (detail.Contains("无唯一重建窗口所属进程")) blocked.TrySetResult();
            if (detail.Contains("未发现可见图标")) settled.TrySetResult();
            if (detail.Contains("读回可见图标 0 个")) confirmations.Writer.TryWrite(false);
            if (detail.Contains("读回可见图标 1 个")) confirmations.Writer.TryWrite(true);
        };
        async Task Follow(bool show)
        {
            var receipt = await policy.ApplyAsync(new Dictionary<string, string>
            {
                ["executable"] = path, ["followCondition"] = "true", ["visible"] = show ? "true" : "false"
            }, default);
            if (!receipt.Success) throw new IOException(receipt.Reason);
        }
        async Task Check(bool visible, string stage, bool changedByPolicy = false)
        {
            // Wait for the policy to finish reading back the result before deliberately
            // re-registering the icon. The independent Explorer check remains mandatory.
            if (changedByPolicy && await confirmations.Reader.ReadAsync().AsTask().WaitAsync(Timeout) != visible)
                throw new IOException($"Unexpected readback during {stage}.");
            var clock = Stopwatch.StartNew();
            while (Visible(icon) != visible)
            {
                if (clock.Elapsed > Timeout || owner.HasExited || helper.HasExited) throw new IOException(stage);
                await Task.Delay(40);
            }
            Console.WriteLine($"{stage} visible={visible}");
        }

        await Check(true, "initial");
        owner.StandardInput.WriteLine("remove");
        await Expect(owner, "removed");
        await Check(false, "removed by owner");
        await Follow(true);
        await blocked.Task.WaitAsync(Timeout);
        await policy.ReleaseAsync(default);
        if (Visible(icon)) throw new IOException("Ambiguous rebuild.");
        helper.StandardInput.WriteLine("close");
        await Expect(helper, "closed");
        await Follow(true);
        await Check(true, "rebuilt", changedByPolicy: true);
        await Follow(false);
        await Check(false, "hidden", changedByPolicy: true);
        await settled.Task.WaitAsync(Timeout);
        owner.StandardInput.WriteLine("reset");
        await Expect(owner, "reset");
        await Check(true, "re-registered");
        await Check(false, "hidden again", changedByPolicy: true);
        await Follow(true);
        await Check(true, "shown", changedByPolicy: true);
        await Follow(false);
        await Check(false, "disconnected", changedByPolicy: true);
        await policy.ReleaseAsync(default);
        owner.StandardInput.WriteLine("reset");
        await Expect(owner, "reset");
        await Task.Delay(1500);
        await Check(true, "released");
    }
}
