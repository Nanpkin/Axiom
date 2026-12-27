using Axiom.Contracts;
using Axiom.Domain;
using Axiom.Infrastructure;

namespace Axiom.ServiceHost;

internal static class TaskObservationPresentation
{
    internal static TaskObservation Describe(Observation observation, string? reason, AutomationTask[] tasks)
    {
        var key = observation.Key;
        var resource = key.ResourceId;
        var name = key.CapabilityId switch
        {
            GameModeCapabilities.State => "游戏模式",
            HdrStateCapabilities.State => "主屏HDR状态",
            ExternalDisplayCapabilities.Active => "外接显示器状态",
            ScreenContentCapabilities.Bright => "主屏画面分析",
            SunshineCapabilities.State => SunshineCapabilities.Label(resource),
            KeepAwakeCapabilities.Hold => resource == "display" ? "系统及屏幕保持唤醒" : "系统保持唤醒",
            AxiomStartupPlugin.CapabilityId => tasks.SingleOrDefault(t => t.Id == resource)?.Title ?? "Axiom 启动",
            SystemEventCapabilities.Event => SystemEventName(resource),
            AudioCapabilities.Changed => resource == "output" ? "默认播放设备变化" : "默认通信麦克风变化",
            OnceTimeCapabilities.Due => OnceTimeCapabilities.Label(resource),
            FileArrivalCapabilities.Arrived => FileArrivalCapabilities.Label(resource),
            WindowOnceCapabilities.Due => WindowOnceCapabilities.Label(resource),
            WindowedIntervalCapabilities.Due => WindowedIntervalCapabilities.Label(resource),
            MonthlyTimeCapabilities.Due => MonthlyTimeCapabilities.Label(resource),
            DailyTimeCapabilities.Due => DailyTimeCapabilities.Label(resource),
            IntervalCapabilities.Elapsed => "每隔 " + resource + " 分钟",
            _ => resource
        };
        return new(name, Value(observation, reason));
    }

    private static string Value(Observation observation, string? reason)
    {
        var on = observation.Value?.Boolean == true;
        return observation.Key.CapabilityId switch
        {
            ScreenContentCapabilities.Bright => reason ?? "正在等待主屏画面检测。",
            _ when observation.Quality != StateQuality.Known => reason ?? "状态未知",
            WindowOnceCapabilities.Due => reason ?? "等待选定时段，成功后本时段不再重复。",
            OnceTimeCapabilities.Due => reason ?? "等待指定日期和时刻",
            HotkeyCapabilities.Pressed when reason == HotkeyCapabilities.WaitingForStream => reason,
            HotkeyCapabilities.Pressed => "等待快捷键",
            _ when observation.Value?.Number is not null => "等待下一次事件",
            AxiomStartupPlugin.CapabilityId => on ? "已触发启动条件" : "等待下次启动",
            GameModeCapabilities.State or HdrStateCapabilities.State => on ? "已开启" : "已关闭",
            ExternalDisplayCapabilities.Active => on ? "有外接屏参与显示" : "仅内置屏",
            KeepAwakeCapabilities.Hold => on ? "Axiom 正持有唤醒请求" : "未持有唤醒请求",
            SunshineCapabilities.State => on ? "条件成立" : "条件不成立",
            BluetoothDeviceCapabilities.Connected => on ? "已连接" : "未连接",
            WindowPresenceCapabilities.Visible => on ? "窗口已显示" : "没有可见主窗口",
            SessionLockStateCapabilities.State => on ? "已锁定" : "未锁定",
            ForegroundCapabilities.Active => on ? "正在前台" : "不在前台",
            _ => on ? "正在运行" : "未运行"
        };
    }

    internal static string SystemEventName(string kind) =>
        SystemEventCapabilities.Descriptor.Fields[0].Choices.FirstOrDefault(c => c.Value == kind)?.Label ?? "系统事件";
}
