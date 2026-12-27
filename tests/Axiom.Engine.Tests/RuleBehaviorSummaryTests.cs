using System.Collections.Immutable;
using Axiom.Contracts;
using Axiom.Domain;
using Axiom.Infrastructure;
using Axiom.WinUI;

namespace Axiom.Engine.Tests;

public sealed class RuleBehaviorSummaryTests
{
    private static TaskInvocation Defaults(TaskCapability type) => new(type.Id, type.SchemaVersion,
        type.Fields.Where(f => f.DefaultValue is not null).ToImmutableDictionary(f => f.Id, f => f.DefaultValue!));

    private static AutomationSnapshot Catalog(TaskCapability detection, TaskCapability action) =>
        new([], [detection, action], [new(detection.Id, action.Id)], true, "", "private-reason", DateTimeOffset.UnixEpoch, [], 1, 1);

    private static readonly TaskCapability Clock = DailyTimeCapabilities.Descriptor;
    private static readonly TaskCapability Brightness = BuiltInBrightnessCapabilities.Descriptor with { SupportsTimeWindow = true };
    private static readonly TaskCapability Running = new ProcessRunningTaskDetection().Descriptor;

    [Theory]
    [InlineData("external", "有外接显示器参与显示")]
    [InlineData("internal-only", "仅内置显示器参与显示")]
    [InlineData("future", "外接显示器条件待确认")]
    public void SummarizesScreenAndVolumeWithoutIdentifiers(string state, string expected)
    {
        var screen = ExternalDisplayCapabilities.Descriptor;
        var volume = OutputVolumeCapabilities.Descriptor with { SupportsTimeWindow = true };
        var draft = new TaskEditorState();
        var catalog = Catalog(screen, volume);
        draft.Select(screen, catalog.Combinations);
        draft.Select(volume, catalog.Combinations);
        draft.SetParameter(TaskCapabilityKind.Detection, "state", state);
        var key = new string('A', 64);
        draft.SetParameter(TaskCapabilityKind.Action, OutputVolumeCapabilities.Field, key);
        var summary = RuleBehaviorSummary.Describe(draft, catalog);
        Assert.Contains(expected, summary);
        Assert.Contains("仅限所选设备", summary);
        Assert.Contains("30%", summary);
        Assert.DoesNotContain(key, summary);
        draft.SetParameter(TaskCapabilityKind.Action, OutputVolumeCapabilities.Field, OutputVolumeCapabilities.Unbound);
        Assert.Contains("需重新选择设备", RuleBehaviorSummary.Describe(draft, catalog));
    }

    [Fact]
    public void SummarizesDraftWithoutMutatingItAndSeparatesDetectionFromExecution()
    {
        var draft = new TaskEditorState();
        draft.Load(new("id", 1, "private-title", true, Defaults(Clock), Defaults(Brightness),
            TimeWindow: new(480, 600, 127), RunConditions: new("on", new(1080, 600, 65))));
        var catalog = Catalog(Clock, Brightness);
        var summary = RuleBehaviorSummary.Describe(draft, catalog);
        Assert.False(draft.Dirty);
        Assert.Contains("保存后先暂停", summary);
        Assert.Contains("主屏 HDR 开启", summary);
        Assert.Contains("周六和周日 18:00 至次日 10:00检测", summary);
        Assert.Contains("每天 08:00 至 10:00接受新触发", summary);
        Assert.Contains("周一至周五 09:00", summary);
        Assert.Contains("40%", summary);
        Assert.Contains("一次性", summary);
        Assert.DoesNotContain("private", summary);
        draft.Paused = false;
        draft.SetParameter(TaskCapabilityKind.Action, "delaySeconds", "12");
        draft.SetParameter(TaskCapabilityKind.Action, "percent", "56");
        summary = RuleBehaviorSummary.Describe(draft, catalog);
        Assert.Contains("等待 12 秒", summary);
        Assert.Contains("56%", summary);
        Assert.DoesNotContain("保存后先暂停", summary);
    }

    [Fact]
    public void UnknownCatalogBadNumbersAndInvalidWindowsRemainUnconfirmed()
    {
        var draft = new TaskEditorState();
        draft.Load(new("id", 1, "private", false, Defaults(Clock), Defaults(Brightness)));
        draft.SetParameter(TaskCapabilityKind.Detection, "hour", "private");
        draft.SetParameter(TaskCapabilityKind.Action, "percent", "private");
        draft.TimeWindow = new(480, 480, 0);
        var summary = RuleBehaviorSummary.Describe(draft, Catalog(Clock, Brightness), false);
        Assert.Contains("后台检测状态未确认", summary);
        Assert.Contains("定时参数待补齐", summary);
        Assert.Contains("请检查执行时段", summary);
        Assert.Contains("百分比待确认", summary);
        Assert.DoesNotContain("private", summary);
        Assert.Contains("动作类型未确认", RuleBehaviorSummary.Describe(draft, null));
        Assert.Contains("请选择动作", RuleBehaviorSummary.Describe(new(), null));
    }

    [Fact]
    public void StateCommandsNeedAnEdgeAndAllowFractionalProgramDelays()
    {
        var action = ProgramCapabilities.Describe(true) with { SupportsTimeWindow = true };
        var draft = new TaskEditorState();
        draft.Load(new("id", 1, "private", false, Defaults(Running), Defaults(action)));
        draft.SetParameter(TaskCapabilityKind.Detection, "processNames", "private.exe");
        draft.SetParameter(TaskCapabilityKind.Action, "delaySeconds", "0.5");
        draft.SetParameter(TaskCapabilityKind.Action, "arguments", "private");
        var summary = RuleBehaviorSummary.Describe(draft, Catalog(Running, action));
        Assert.Contains("从不成立变为成立", summary);
        Assert.Contains("首次检测时条件已成立，不补执行", summary);
        Assert.Contains("持续成立 0.5 秒后", summary);
        Assert.DoesNotContain("private", summary);
        draft.Load(new("id", 1, "private", false, Defaults(Running), Defaults(Brightness)));
        draft.SetParameter(TaskCapabilityKind.Action, "delaySeconds", "0.5");
        Assert.Contains("延迟时间待确认", RuleBehaviorSummary.Describe(draft, Catalog(Running, Brightness)));
    }

    [Fact]
    public void EventsAndContinuousControlsDoNotClaimARequiredTransition()
    {
        foreach (var (detection, action) in new[]
        {
            (Clock, Brightness), (HotkeyCapabilities.Detection, Brightness),
            (Running, BuiltInBrightnessRestoreCapabilities.Descriptor), (Running, KeepAwakeCapabilities.Descriptor),
            (Running, new HdrTaskAction().Descriptor)
        })
        {
            var draft = new TaskEditorState();
            draft.Load(new("id", 1, "private", false, Defaults(detection), Defaults(action)));
            var summary = RuleBehaviorSummary.Describe(draft, Catalog(detection, action));
            Assert.DoesNotContain("从不成立变为成立", summary);
            Assert.DoesNotContain("首次检测时条件已成立", summary);
        }
    }

    [Fact]
    public void CountsUseValidatedThresholdAndNeverEchoInvalidInput()
    {
        var draft = new TaskEditorState();
        var screens = DisplayCountCapabilities.Descriptor;
        var catalog = Catalog(screens, Brightness);
        draft.Load(new("id", 1, "private", false, Defaults(screens), Defaults(Brightness)));
        Assert.Contains("至少为 2 个", RuleBehaviorSummary.Describe(draft, catalog));
        draft.SetParameter(TaskCapabilityKind.Detection, "count", "private-count");
        var summary = RuleBehaviorSummary.Describe(draft, catalog);
        Assert.Contains("显示器数量条件待确认", summary);
        Assert.DoesNotContain("private", summary);
    }

    [Fact]
    public void HdrShowsOnlyCountAndIntentWithoutResourceLabelsOrProgramNames()
    {
        var action = new HdrTaskAction().Descriptor;
        action = action with { Fields = [action.Fields[0] with { Choices = [new("private-display", "private-monitor")] }, action.Fields[1]] };
        var draft = new TaskEditorState();
        draft.Load(GameHdrTasks.FromLegacy(new(Guid.NewGuid().ToString("D"), 1, "private", "private.exe", "private-display", true, false)));
        draft.SetParameter(TaskCapabilityKind.Detection, "processNames", "private.exe\nPRIVATE.exe\nprivate2.exe");
        var summary = RuleBehaviorSummary.Describe(draft, Catalog(Running, action));
        Assert.DoesNotContain("private", summary);
        Assert.Contains("2 个程序", summary);
        Assert.Contains("打开所选显示器的 HDR", summary);
        Assert.Contains("不会补接管", summary);
        Assert.Contains("尝试恢复本轮", summary);
    }

    [Fact]
    public void CompositeAndRestorationPreserveUnknownAndNegation()
    {
        var restore = BuiltInBrightnessRestoreCapabilities.Descriptor;
        var leaf = new TaskDetectionExpression("leaf", Defaults(Running));
        var draft = new TaskEditorState();
        draft.Load(new("id", 1, "private", false, Defaults(Running), Defaults(restore), 3,
            DetectionExpression: new("all", Children: [leaf, new("not", Children: [new("any", Children: [leaf, leaf])])])));
        var summary = RuleBehaviorSummary.Describe(draft, Catalog(Running, restore));
        Assert.Contains("并且确认不满足", summary);
        Assert.Contains("或者", summary);
        Assert.Contains("状态未知不等于条件不成立", summary);
        Assert.Contains("尝试恢复原状态", summary);
        Assert.DoesNotContain("一次性", summary);
    }

    [Fact]
    public void TrayFollowTakesPriorityAndKeepAwakeReleasesItsOwnRequest()
    {
        var tray = ConditionRestoreCapabilities.TrayVisibilityDescriptor;
        var draft = new TaskEditorState();
        draft.Load(new("id", 1, "private", false, Defaults(Running), Defaults(tray)));
        draft.SetParameter(TaskCapabilityKind.Action, "executable", "private.exe");
        draft.SetParameter(TaskCapabilityKind.Action, "hideOnRelease", "true");
        Assert.Contains("控制结束时尝试隐藏", RuleBehaviorSummary.Describe(draft, Catalog(Running, tray)));
        draft.SetParameter(TaskCapabilityKind.Action, "followCondition", "true");
        var summary = RuleBehaviorSummary.Describe(draft, Catalog(Running, tray));
        Assert.Contains("确认不成立时尝试隐藏", summary);
        Assert.DoesNotContain("控制结束时尝试隐藏", summary);
        Assert.DoesNotContain("private", summary);
        var awake = KeepAwakeCapabilities.Descriptor;
        draft.Load(new("id", 1, "private", false, Defaults(Running), Defaults(awake)));
        Assert.Contains("释放本任务的唤醒请求", RuleBehaviorSummary.Describe(draft, Catalog(Running, awake)));
    }
}
