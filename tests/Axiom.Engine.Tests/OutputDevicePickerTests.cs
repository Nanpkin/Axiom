using Axiom.Contracts;
using Axiom.WinUI;

namespace Axiom.Engine.Tests;

public sealed class OutputDevicePickerTests
{
    private static readonly OutputDeviceChoice Speakers = new(new string('A', 64), "音箱");
    private static readonly OutputDeviceChoice Headphones = new(new string('B', 64), "耳机");

    [Fact]
    public void OnlyExplicitSelectionChangesTheBinding()
    {
        var picker = new OutputDevicePicker(null);
        picker.Refresh([Speakers]);
        Assert.Equal(-1, picker.SelectedIndex);
        Assert.Null(picker.Key);
        Assert.Equal(Speakers.Key, picker.Select(0));
        picker.Refresh([Headphones, Speakers]);
        Assert.Equal(1, picker.SelectedIndex);
        Assert.Equal(["耳机", "音箱"], picker.Labels);
        picker.Refresh([Headphones]);
        Assert.Equal(-1, picker.SelectedIndex);
        Assert.Contains("不在线", picker.Status);
        Assert.DoesNotContain(Speakers.Key, picker.Status);
        Assert.Equal(Speakers.Key, picker.Key);
        Assert.Equal(Headphones.Key, picker.Select(0));
    }

    [Fact]
    public void FailedReadingNeverLeavesAStaleListOrClearsTheBinding()
    {
        var picker = new OutputDevicePicker(Headphones.Key);
        Assert.Contains("尚未核对", picker.Status);
        picker.Refresh([Headphones]);
        Assert.Throws<InvalidDataException>(() => picker.Refresh([Headphones, Headphones]));
        Assert.Contains("未能读取", picker.Status);
        Assert.Empty(picker.Labels);
        Assert.Throws<ArgumentOutOfRangeException>(() => picker.Select(0));
        Assert.Equal(Headphones.Key, picker.Key);
        picker.Refresh([]);
        Assert.Contains("没有可用", picker.Status);
    }

    [Fact]
    public void ImportedTasksCannotBeEnabledUntilRebound()
    {
        var screen = ExternalDisplayCapabilities.Descriptor;
        var volume = OutputVolumeCapabilities.Descriptor;
        var draft = new TaskEditorState();
        draft.Select(screen, []);
        draft.Select(volume, [new(screen.Id, volume.Id)]);
        Assert.Throws<ArgumentException>(() => draft.Build());
        draft.SetParameter(volume.Kind, OutputVolumeCapabilities.Field, OutputVolumeCapabilities.Unbound);
        var picker = new OutputDevicePicker(OutputVolumeCapabilities.Unbound);
        picker.Refresh([Speakers]);
        Assert.Contains("失效", picker.Status);
        Assert.Equal(-1, picker.SelectedIndex);
        Assert.Throws<ArgumentException>(() => draft.Build());
        draft.Paused = true;
        Assert.True(draft.Build().Paused);
        draft.Paused = false;
        draft.SetParameter(volume.Kind, OutputVolumeCapabilities.Field, picker.Select(0));
        Assert.Equal(Speakers.Key, OutputVolumeCapabilities.Validate(draft.Build().Action).Key);
    }
}
