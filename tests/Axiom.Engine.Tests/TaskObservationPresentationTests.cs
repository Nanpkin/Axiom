using Axiom.Contracts;
using Axiom.Domain;
using Axiom.ServiceHost;

namespace Axiom.Engine.Tests;

public sealed class TaskObservationPresentationTests
{
    [Fact]
    public void UnknownIsNotOffAndReportedReasonsTakePriority()
    {
        var game = new ResourceKey(GameModeCapabilities.State, "synthetic", ResourceScope.Machine);
        var unknown = new Observation(game, StateQuality.Unknown, null, DateTimeOffset.UnixEpoch);
        Assert.Equal(new TaskObservation("游戏模式", "状态未知"), TaskObservationPresentation.Describe(unknown, null, []));
        Assert.Equal("暂时断开", TaskObservationPresentation.Describe(unknown, "暂时断开", []).Value);
        var off = new Observation(game, StateQuality.Known, StateValue.From(AutomationFixture.Schema, false), DateTimeOffset.UnixEpoch);
        Assert.Equal("已关闭", TaskObservationPresentation.Describe(off, null, []).Value);
    }

    [Fact]
    public void IntervalAndHotkeyRetainTheirOwnPresentation()
    {
        TaskObservation Event(string capability, string resource) => TaskObservationPresentation.Describe(
            new(new(capability, resource, ResourceScope.Machine), StateQuality.Known, StateValue.From(new("event", 1), 1m), DateTimeOffset.UnixEpoch), null, []);
        Assert.Equal(new TaskObservation("每隔 30 分钟", "等待下一次事件"), Event(IntervalCapabilities.Elapsed, "30"));
        Assert.Equal("等待快捷键", Event(HotkeyCapabilities.Pressed, "synthetic").Value);
    }
}
