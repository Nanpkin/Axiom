using System.Collections.Immutable;
using Axiom.Contracts;
using Axiom.Domain;
using Axiom.Infrastructure;
using Axiom.WinUI;

namespace Axiom.Engine.Tests;

public sealed class RuleSearchTests
{
    private static readonly TaskCapability Process = new ProcessRunningTaskDetection().Descriptor;
    private static readonly TaskCapability Audio = ApplicationAudioActivityCapabilities.Descriptor;
    private static readonly TaskCapability Start = ProgramCapabilities.Describe(true);

    private static AutomationTask Rule()
    {
        var process = new TaskInvocation(Process.Id, Process.SchemaVersion,
            ImmutableDictionary<string, string>.Empty.Add("processNames", "launcher.exe\neditor.exe"));
        var audio = new TaskInvocation(Audio.Id, Audio.SchemaVersion,
            ImmutableDictionary<string, string>.Empty.Add("executable", "C:\\private\\chat.exe\nD:/private/radio.exe"));
        var start = new TaskInvocation(Start.Id, Start.SchemaVersion, ImmutableDictionary<string, string>.Empty
            .Add("executable", @"C:\private\Player.exe").Add("trayExecutable", @"D:\private\helper.exe")
            .Add("arguments", "--password secret.exe").Add("workingDirectory", @"C:\private\desktop")
            .Add("futurePath", "hidden.exe"));
        return new(Guid.NewGuid().ToString("D"), 1, "下班", true, process, start, SchemaVersion: 3,
            DetectionExpression: new("any", null, [new("leaf", process), new("not", null, [new("leaf", audio)])]));
    }

    private static AutomationSnapshot Catalog() => new([],
        [Process, Audio, Start, OutputVolumeCapabilities.Descriptor, TrayCapabilities.ShowDescriptor], [], true, "", "", DateTimeOffset.UnixEpoch, []);

    [Fact]
    public void FindsOnlyDeclaredProgramNamesAcrossNestedDetectionsAndActions()
    {
        var task = Rule();
        var collections = RuleCollections.Empty.Rename(null, "娱乐").FileNew(task.Id) with { Selected = "" };
        var snapshot = Catalog();
        foreach (var term in new[] { "下班", "娱乐", "launcher", "Editor", "chat", "radio.exe", "pLaYeR", "helper", Audio.Name, Start.Name })
            Assert.Single(new RuleListState(term).Visible([task], collections, _ => "", t => RuleListState.Names(t, collections, snapshot)));
        foreach (var term in new[] { "password", "secret", "hidden", "private", "desktop", "C:", task.Id })
            Assert.Empty(new RuleListState(term).Visible([task], collections, _ => "", t => RuleListState.Names(t, collections, snapshot)));
    }

    [Fact]
    public void SkipsDeviceKeysAndUnrecognizedFieldSchemas()
    {
        var action = OutputVolumeCapabilities.Descriptor;
        var task = Rule() with { Action = new(action.Id, action.SchemaVersion,
            ImmutableDictionary<string, string>.Empty.Add(OutputVolumeCapabilities.Field, "opaque.exe")) };
        var tray = TrayCapabilities.ShowDescriptor;
        var show = task with { Action = new(tray.Id, tray.SchemaVersion,
            ImmutableDictionary<string, string>.Empty.Add("executable", @"C:\private\chat-icon.exe")) };
        var future = show with { Action = show.Action with { SchemaVersion = 99 } };
        Assert.DoesNotContain("opaque.exe", RuleListState.Names(task, RuleCollections.Empty, Catalog()));
        Assert.Contains("chat-icon.exe", RuleListState.Names(show, RuleCollections.Empty, Catalog()));
        Assert.DoesNotContain("chat-icon.exe", RuleListState.Names(future, RuleCollections.Empty, Catalog()));
    }

    [Fact]
    public void TypeFiltersIntersectAndRevealClearsOnlyIncompatibleSelections()
    {
        var task = Rule();
        var other = task with { Id = "other", DetectionExpression = null, SchemaVersion = 1 };
        var group = RuleCollections.Empty.Rename(null, "娱乐").FileNew(task.Id).FileNew(other.Id);
        var state = new RuleListState("chat", 3, DetectionId: Audio.Id, ActionId: Start.Id);
        IEnumerable<string> Names(AutomationTask item) => RuleListState.Names(item, group, Catalog());
        Assert.Equal(task, Assert.Single(state.Visible([other, task], group, _ => "手动暂停", Names)));
        Assert.Empty(state.Visible([task], group, _ => "已启用", Names));
        Assert.Empty(state.Visible([task], group with { Selected = RuleCollections.Unfiled }, _ => "手动暂停", Names));
        Assert.Empty((state with { ActionId = "program.close" }).Visible([task], group, _ => "手动暂停", Names));
        Assert.Equal(state with { Highlight = task.Id }, state.Reveal(task, "手动暂停", Names));
        Assert.Equal(new RuleListState("", 3, other.Id, null, Start.Id), state.Reveal(other, "手动暂停", Names));
    }
}
