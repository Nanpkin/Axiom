using Axiom.Contracts;
using Axiom.Domain;
using Axiom.SessionAgent;

namespace Axiom.Providers.Windows.Tests;

public sealed class TrayBatchOutcomeTests
{
    private static ProgramControlResult Ambiguous => new(false, "Windows 接受隐藏，但只返回折叠区位置。")
        { TrayHideUnconfirmed = true };

    [Fact]
    public async Task MixedUnconfirmedAndFailedRemainsNonReplayableWithoutConcealingFailures()
    {
        var batch = await WindowsProgramBatch.ExecuteAsync(["ok", "waiting", "denied", "skip", "other"], (path, _) =>
            Task.FromResult(path switch
            {
                "ok" => new(true, "已隐藏") { TrayHiddenConfirmed = true },
                "denied" => new(false, "权限不足"),
                "skip" => new(true, "无目标") { Skipped = true },
                _ => Ambiguous
            }), default);

        Assert.False(batch.Success);
        Assert.False(batch.Skipped);
        Assert.True(batch.TrayHideUnconfirmed);
        Assert.Equal(OutcomeStatus.Unknown, TrayCapabilityProvider.Status(TrayCapabilities.Hide, batch));
        Assert.Equal("完成 1 个，无需处理 1 个，失败 1 个，未确认 2 个。", batch.Reason.Split('\n')[0]);
        Assert.Contains("2. 【未确认】waiting", batch.Reason);
        Assert.Contains("3. 【失败】denied", batch.Reason);
        Assert.Contains("【失败】权限不足\n对应第 3 项", batch.Reason);
        Assert.Contains("【未确认】" + Ambiguous.Reason + "\n对应第 2、5 项", batch.Reason);
    }

    [Fact]
    public async Task OnlyHideAcceptsTheExplicitUnconfirmedFlagAndNeverInfersItFromText()
    {
        var unknown = await Batch(Ambiguous);
        Assert.Equal(OutcomeStatus.Unknown, TrayCapabilityProvider.Status(TrayCapabilities.Hide, unknown));
        Assert.Equal(OutcomeStatus.Failed, TrayCapabilityProvider.Status(TrayCapabilities.Show, unknown));
        Assert.DoesNotContain("失败", unknown.Reason);
        Assert.False(unknown.Success);
        var failure = await Batch(new(false, Ambiguous.Reason));
        Assert.Equal(OutcomeStatus.Failed, TrayCapabilityProvider.Status(TrayCapabilities.Hide, failure));
        Assert.False(failure.TrayHideUnconfirmed);
        Assert.Contains("失败 1 个", failure.Reason);
        var confirmed = await Batch(new(true, "已隐藏") { TrayHiddenConfirmed = true });
        Assert.Equal(OutcomeStatus.Succeeded, TrayCapabilityProvider.Status(TrayCapabilities.Hide, confirmed));
        var skipped = await Batch(new(true, "没有图标") { Skipped = true });
        Assert.True(skipped.Success);
        Assert.True(skipped.Skipped);
        Assert.False(skipped.TrayHideUnconfirmed);
        Assert.Equal("无需处理 1 个目标。", skipped.Reason.Split('\n')[0]);

        static Task<ProgramControlResult> Batch(ProgramControlResult item) =>
            WindowsProgramBatch.ExecuteAsync(["sample"], (_, _) => Task.FromResult(item), default);
    }
}
