using System.Collections.Immutable;
using Axiom.Contracts;
using Axiom.Domain;
using Axiom.Infrastructure;
using Axiom.WinUI;

namespace Axiom.Engine.Tests;

public sealed class RuleCopyTests
{
    private static readonly TaskCapability Running = new ProcessRunningTaskDetection().Descriptor;
    private static readonly TaskCapability Screen = ExternalDisplayCapabilities.Descriptor;
    private static readonly TaskCapability Restore = ConditionRestoreCapabilities.TrayVisibilityDescriptor with { SupportsCompositeDetection = true };
    private static readonly TaskCapability Volume = OutputVolumeCapabilities.Descriptor with { SupportsTimeWindow = true };

    private static AutomationTask Source()
    {
        var process = new TaskInvocation(Running.Id, Running.SchemaVersion, ImmutableDictionary<string, string>.Empty.Add("processNames", "app.exe"));
        var screen = new TaskInvocation(Screen.Id, Screen.SchemaVersion, ImmutableDictionary<string, string>.Empty.Add("state", "external"));
        var restore = new TaskInvocation(Restore.Id, Restore.SchemaVersion, ImmutableDictionary<string, string>.Empty.Add("executable", @"C:\Apps\tray.exe"));
        return new(Guid.NewGuid().ToString("D"), 9, "原规则", false, process, restore, SchemaVersion: 4,
            DetectionExpression: new("all", null, [new("leaf", process), new("not", null, [new("leaf", screen)])]),
            RunConditions: new("off", new(1080, 480, 127)));
    }

    private static AutomationSnapshot Catalog(AutomationTask task) => new([task], [Running, Screen, Restore, Volume],
        [new(Running.Id, Restore.Id), new(Screen.Id, Restore.Id), new(Running.Id, Volume.Id)],
        true, "", "", DateTimeOffset.UnixEpoch, [], 1, 1);

    [Theory]
    [InlineData(127, 32, false, true)]
    [InlineData(128, 1, false, false)]
    [InlineData(128, 31, true, true)]
    [InlineData(1, 32, true, false)]
    public void CopyChecksOnlyTheSelectedBackendAndKeepsInputOnRejection(int plugins, int gameRules, bool hdr, bool allowed)
    {
        var plugin = Source();
        var game = GameHdrTasks.FromLegacy(new(Guid.NewGuid().ToString("D"), 1, "Game", "game.exe", "display", true, true));
        var catalog = Catalog(plugin);
        var hdrAction = new HdrTaskAction().Descriptor;
        catalog = catalog with
        {
            Tasks = [plugin, game,
                .. Enumerable.Range(1, plugins - 1).Select(_ => plugin with { Id = Guid.NewGuid().ToString("D") }),
                .. Enumerable.Range(1, gameRules - 1).Select(_ => game with { Id = Guid.NewGuid().ToString("D") })],
            Capabilities = [.. catalog.Capabilities, hdrAction],
            Combinations = [.. catalog.Combinations, new(Running.Id, hdrAction.Id)]
        };
        var editor = new TaskEditorState { Title = "未保存" };
        var source = hdr ? game : plugin;
        void Copy() => editor.LoadPausedCopy(source, catalog, RuleCollections.Empty);
        if (allowed)
        {
            Copy();
            Assert.True(editor.Paused);
            Assert.NotEqual(source.Id, editor.Id);
            Assert.Equal(source.Action, editor.Build().Action);
        }
        else
        {
            var error = Assert.Throws<ArgumentException>(Copy);
            Assert.Contains(hdr ? "32" : "128", error.Message);
            Assert.Equal("未保存", editor.Title);
        }
    }

    [Fact]
    public void CopyKeepsTreeRecoveryAndClassificationWithoutWritingOriginal()
    {
        var source = Source();
        var collections = RuleCollections.Empty.Rename(null, "工作").FileNew(source.Id) with { Selected = "" };
        var editor = new TaskEditorState();
        editor.LoadPausedCopy(source, Catalog(source), collections);
        var copy = editor.Build();
        Assert.NotEqual(source.Id, copy.Id);
        Assert.True(Guid.TryParseExact(copy.Id, "D", out _));
        Assert.Equal(source with { Id = copy.Id, Version = 0, Paused = true, Title = "原规则（副本）" }, copy);
        Assert.True(editor.Dirty);
        Assert.False(editor.RequiresCopy);
        Assert.Equal(RuleCollections.Unfiled, collections.CollectionOf(copy.Id));
        editor.MarkUnconfirmed(copy);
        editor.SetParameter(TaskCapabilityKind.Action, "executable", @"C:\Apps\other.exe");
        Assert.Equal(SaveCheck.Conflict, editor.CheckSave(source));
        Assert.Equal(SaveCheck.Confirmed, editor.CheckSave(copy with { Version = 1 }));
        Assert.True(editor.Dirty);
        Assert.Equal(@"C:\Apps\tray.exe", source.Action.Parameters["executable"]);
        var after = collections.FileNew(copy.Id, editor.CopyCollectionId);
        Assert.Equal(collections.CollectionOf(source.Id), after.CollectionOf(copy.Id));
        editor.Load(null);
        Assert.Null(editor.CopyCollectionId);
    }

    [Fact]
    public void CopiedPortableVolumeKeepsScheduleAndCannotRunWithoutDevice()
    {
        var source = Source() with
        {
            Title = new string('名', 115) + "😀测试",
            DetectionExpression = null, TimeWindow = new(480, 660, 127), Paused = true,
            Action = new(Volume.Id, Volume.SchemaVersion, ImmutableDictionary<string, string>.Empty
                .Add(OutputVolumeCapabilities.Field, OutputVolumeCapabilities.Unbound).Add("percent", "20").Add("delaySeconds", "0"))
        };
        var editor = new TaskEditorState();
        editor.LoadPausedCopy(source, Catalog(source), RuleCollections.Empty);
        var copy = editor.Build();
        Assert.Equal(source.TimeWindow, copy.TimeWindow);
        Assert.Equal(new string('名', 115) + "（副本）", copy.Title);
        editor.Paused = false;
        Assert.Throws<ArgumentException>(() => editor.Build());
    }

    [Fact]
    public void RefusesToolIdsAndOperationsEvenWhenListed()
    {
        var source = Source();
        foreach (var id in new[] { HostsCapabilities.TaskId, MinecraftTool.TaskId, BrightnessWheelTool.TaskId, TrayTool.TaskId })
        {
            var task = source with { Id = id.ToUpperInvariant() };
            Assert.Throws<ArgumentException>(() => new TaskEditorState().LoadPausedCopy(task, Catalog(task), RuleCollections.Empty));
        }
        foreach (var operation in new[] { HostsCapabilities.Update, MinecraftTool.Apply, BrightnessWheelTool.Command })
            Assert.True(TaskEditorState.IsToolTask(source with { Action = source.Action with { CapabilityId = operation } }));
    }

    [Fact]
    public void StaleUnsupportedOrMalformedSourcesNeverReplaceDraft()
    {
        var source = Source();
        var catalog = Catalog(source);
        var editor = new TaskEditorState { Title = "保留" };
        void Reject(AutomationSnapshot snapshot) =>
            Assert.Throws<ArgumentException>(() => editor.LoadPausedCopy(source, snapshot, RuleCollections.Empty));
        Reject(catalog with { Tasks = [source with { Version = 10 }] });
        Reject(catalog with { Tasks = [source with { SchemaVersion = 1 }] });
        Reject(catalog with { Capabilities = [Running, Screen, Restore with { SchemaVersion = 2 }] });
        Reject(catalog with { Capabilities = [Running, Screen with { IsStateCondition = false }, Restore] });
        Reject(catalog with { Combinations = [new(Running.Id, Restore.Id)] });
        Reject(catalog with { CompositeDetectionVersion = 0 });
        Reject(catalog with { RunConditionsVersion = 0 });
        Reject(catalog with { Tasks = [source with { TimeWindow = new(480, 660, 127) }] });
        Assert.Equal("保留", editor.Title);
    }
}
