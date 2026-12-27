using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Threading.Channels;
using Axiom.Providers.Windows;

namespace Axiom.Engine.Tests;

[SupportedOSPlatform("windows")]
[Collection("Native session observers")]
public sealed class WindowsExternalDisplayTests(Xunit.Abstractions.ITestOutputHelper output)
{
    [Fact(Timeout = 15000)]
    public async Task NativeReadOnlyBaselineReleasesAndCanReopenWithoutTouchingTheDisplay()
    {
        for (var attempt = 0; attempt < 2; attempt++)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var reports = Channel.CreateBounded<(bool? Value, bool Baseline)>(4);
            var run = WindowsExternalDisplay.ObserveAsync((value, baseline) => reports.Writer.TryWrite((value, baseline)), timeout.Token);
            try
            {
                var first = await reports.Reader.ReadAsync(timeout.Token);
                output.WriteLine("Active wired external output: {0}", first.Value?.ToString() ?? "unknown");
                Assert.True(first.Baseline);
                Assert.Equal(1, WindowsSessionEvents.ActiveConsumers);
            }
            finally
            {
                timeout.Cancel();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);
            }
            Assert.Equal(0, WindowsSessionEvents.ActiveConsumers);
        }
    }

    [Fact(Timeout = 15000)]
    public async Task SyntheticDeviceHintsAreClassFilteredAndReleasedSeparatelyFromTheSharedWindow()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var usb = new WindowsSessionEvents(usbOnly: true);
        using var logical = new WindowsSessionEvents(displayOnly: true);
        using var first = new WindowsSessionEvents(monitorOnly: true);
        using var second = new WindowsSessionEvents(monitorOnly: true);
        var window = usb.NotificationWindow;
        Assert.Equal(window, second.NotificationWindow);
        DeviceChange(window, 0x8000, new("E6F07B5F-EE97-4A90-B076-33F57BF4EAA7"));
        Assert.Equal("display-changed", await first.Events.ReadAsync(timeout.Token));
        Assert.Equal("display-changed", await second.Events.ReadAsync(timeout.Token));
        Assert.False(logical.Events.TryRead(out _));
        Assert.False(usb.Events.TryRead(out _));
        first.Dispose();
        DeviceChange(window, 0x8000, new("A5DCBF10-6530-11D2-901F-00C04FB951ED"));
        Assert.Equal("usb-arrived", await usb.Events.ReadAsync(timeout.Token));
        Assert.False(second.Events.TryRead(out _));
        DeviceChange(window, 0x8004, new("E6F07B5F-EE97-4A90-B076-33F57BF4EAA7"));
        Assert.Equal("display-changed", await second.Events.ReadAsync(timeout.Token));
        second.Dispose();
        using var again = new WindowsSessionEvents(monitorOnly: true);
        SendMessage(window, 0x02B1, 2, 0);
        Assert.Equal("monitor-detach", await again.Events.ReadAsync(timeout.Token));
        SendMessage(window, 0x02B1, 1, 0);
        Assert.Equal("monitor-attach", await again.Events.ReadAsync(timeout.Token));
        Assert.False(logical.Events.TryRead(out _));
        SendMessage(window, 0x007E, 32, 0);
        Assert.Equal("display-changed", await again.Events.ReadAsync(timeout.Token));
        Assert.Equal("display-changed", await logical.Events.ReadAsync(timeout.Token));
    }

    private static void DeviceChange(nint window, nint kind, Guid deviceClass)
    {
        var data = new byte[32];
        BitConverter.GetBytes(data.Length).CopyTo(data, 0);
        BitConverter.GetBytes(5).CopyTo(data, 4);
        deviceClass.ToByteArray().CopyTo(data, 12);
        var address = Marshal.AllocHGlobal(data.Length);
        try
        {
            Marshal.Copy(data, 0, address, data.Length);
            SendMessage(window, 0x0219, kind, address);
        }
        finally { Marshal.FreeHGlobal(address); }
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern nint SendMessage(nint window, uint message, nint w, nint l);
}
