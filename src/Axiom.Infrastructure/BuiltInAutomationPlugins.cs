using Axiom.Engine;

namespace Axiom.Infrastructure;

// Shared by the Host composition root and complete-catalog export/template checks.
// HDR retains its separate Desired State lifecycle adapter.
public static class BuiltInAutomationPlugins
{
    public static IAutomationPlugin[] Create()
    {
        var modules = CreateWithoutHosts();
        return [.. modules, new HostsPlugin(modules)];
    }

    internal static IAutomationPlugin[] CreateWithoutHosts()
    {
        IAutomationPlugin[] modules =
        [
            new MediaPlaybackPlugin(),
            new SessionDisplayPlugin(),
            new SessionPresencePlugin(),
            new DisplayCountPlugin(),
            new ExternalDisplayPlugin(),
            new HdrStatePlugin(),
            new NetworkCategoryPlugin(),
            new InternetConnectivityPlugin(),
            new ProgramPlugin(),
            new AxiomStartupPlugin(),
            new WindowPlugin(),
            new TrayPlugin(),
            new KeyboardPlugin(),
            new MinecraftPlugin(),
            new SystemEventPlugin(),
            new IntervalPlugin(),
            new DailyTimePlugin(),
            new MonthlyTimePlugin(),
            new WindowedIntervalPlugin(),
            new WindowOncePlugin(),
            new FileArrivalPlugin(),
            new AudioPlaybackPlugin(),
            new OutputVolumePlugin(),
            new AudioPlaybackAdjustPlugin(),
            new AudioPlaybackTogglePlugin(),
            new PowerStatePlugin(),
            new PowerSchemeStatePlugin(),
            new PowerSaverStatePlugin(),
            new BuiltInBrightnessPlugin(),
            new HardwareBrightnessPlugin(),
            new EndpointMutePlugin(),
            new SessionLockPlugin(),
            new SessionLockStatePlugin(),
            new DisplayOffPlugin(),
            new WindowMonitorPlugin(),
            new ForegroundWindowLayoutPlugin(),
            new ForegroundWindowMonitorPlugin(),
            new UsbDevicePlugin(),
            new BluetoothDevicePlugin(),
            new SunshinePlugin(),
            new PowerSchemePlugin(),
            new TaskbarAutoHidePlugin(),
            new TaskbarAutoHideRestorePlugin(),
            new WifiProfilePlugin(),
            new KeepAwakePlugin(),
            new ConditionRestorePlugin(),
            new ApplicationAudioPlugin(),
            new ApplicationAudioActivityPlugin(),
            new ProgramPriorityPlugin(),
            new CurrentMediaPlugin(),
            new MicrophonePlugin(),
            new MicrophoneTogglePlugin(),
            new NotificationPlugin(),
            new SystemSoundPlugin(),
            new OnceTimePlugin(),
            new AudioPlugin(),
            new OpenTargetPlugin(),
            new OpenTargetBatchPlugin(),
            new WorkPreparationPlugin(),
            new ForegroundPlugin(),
            new ForegroundScreenCoverPlugin(),
            new ScreenContentPlugin(),
            new WindowPresencePlugin(),
            new WindowStateDetectionPlugin(),
        ];
        return [.. modules, new GameModePlugin(modules.SelectMany(m => m.Actions).Select(a => a.Descriptor.Id))];
    }
}
