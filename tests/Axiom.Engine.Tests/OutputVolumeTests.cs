using System.Collections.Immutable;
using System.Text.Json;
using Axiom.Contracts;
using Axiom.Domain;
using Axiom.Infrastructure;
using Axiom.Providers.Windows;
using Axiom.ServiceHost;

namespace Axiom.Engine.Tests;

public sealed class OutputVolumeTests
{
    private sealed class Device(string id, string name = "Speaker") : IOutputDevice, IAudioPlaybackEndpoint
    {
        public string Id { get; set; } = id;
        public string FriendlyName => name;
        public bool Active { get; set; } = true;
        public float Volume { get; private set; } = .8f;
        public int Writes { get; private set; }
        public int Opens { get; private set; }
        public Action? OnOpen { get; set; }
        public Action? OnWrite { get; set; }
        public float? Override { get; set; }
        public IAudioPlaybackEndpoint OpenVolume() { Opens++; OnOpen?.Invoke(); return this; }
        public void SetVolume(float value) { Writes++; Volume = value; OnWrite?.Invoke(); }
        public float GetVolume() => Override ?? Volume;
        public bool GetMuted() => throw new NotSupportedException();
        public void SetMuted(bool value) => throw new NotSupportedException();
    }

    internal static TaskInvocation Action(string key, string percent = "31", string delay = "2") =>
        new(OutputVolumeCapabilities.Set, 1, ImmutableDictionary<string, string>.Empty
            .Add(OutputVolumeCapabilities.Field, key).Add("percent", percent).Add("delaySeconds", delay));

    [Fact]
    public void LocalKeysAndDuplicateLabelsAreStableWithoutDisclosingIds()
    {
        var first = new Device("private-device-A");
        var second = new Device("private-device-B", "speaker\r\n");
        var disabled = new Device("private-device-C") { Active = false };
        var catalog = OutputVolumeOperation.Catalog("owner", [first, second, disabled]);
        Assert.Equal(2, catalog.Length);
        Assert.Equal(catalog, OutputVolumeOperation.Catalog("owner", [second, first]));
        Assert.NotEqual(catalog[0].Label, catalog[1].Label, StringComparer.OrdinalIgnoreCase);
        Assert.All(catalog, choice =>
        {
            Assert.True(OutputVolumeCapabilities.IsKey(choice.Key));
            Assert.DoesNotContain("private", choice.Label);
            Assert.DoesNotContain("private", choice.Key);
        });
        Assert.NotEqual(OutputVolumeOperation.Key("owner", first.Id), OutputVolumeOperation.Key("other", first.Id));
        Assert.Equal(0, first.Opens + second.Opens + disabled.Opens);
    }

    [Fact]
    public void OnlyChosenOutputIsWrittenOnceRegardlessOfNameOrOrdering()
    {
        var first = new Device("A"); var target = new Device("B");
        var key = OutputVolumeOperation.Key("user", target.Id);
        var result = OutputVolumeOperation.Apply("user", key, 31, [first, target], default);
        Assert.True(result.Success);
        Assert.Equal(0, first.Opens);
        Assert.Equal(1, target.Writes);
        Assert.Equal(.31f, target.Volume);
        Assert.DoesNotContain(key, result.Reason);
        Assert.DoesNotContain(target.FriendlyName, result.Reason);
    }

    [Fact]
    public void UnavailableAmbiguousChangedOrCancelledOutputNeverReroutes()
    {
        var fallback = new Device("other"); var target = new Device("chosen");
        var key = OutputVolumeOperation.Key("user", target.Id);
        Assert.False(OutputVolumeOperation.Apply("user", key, 20, [fallback], default).Success);
        Assert.False(OutputVolumeOperation.Apply("user", key, 20, [target, new Device("chosen")], default).Success);
        target.Active = false;
        Assert.False(OutputVolumeOperation.Apply("user", key, 20, [fallback, target], default).Success);
        Assert.Equal(0, target.Opens);
        target.Active = true;
        target.OnOpen = () => target.Id = "replaced";
        Assert.False(OutputVolumeOperation.Apply("user", key, 20, [fallback, target], default).Success);
        target.Id = "chosen";
        using var stop = new CancellationTokenSource();
        target.OnOpen = stop.Cancel;
        Assert.Throws<OperationCanceledException>(() => OutputVolumeOperation.Apply("user", key, 20, [target], stop.Token));
        Assert.Equal(0, target.Writes + fallback.Opens);
    }

    [Fact]
    public void ReadbackMismatchOrDisconnectAfterWriteNeverRetries()
    {
        var target = new Device("chosen") { Override = .4f };
        var key = OutputVolumeOperation.Key("user", target.Id);
        Assert.False(OutputVolumeOperation.Apply("user", key, 20, [target], default).Success);
        Assert.Equal(1, target.Writes);
        target.Override = null;
        target.OnWrite = () => target.Active = false;
        var disconnected = OutputVolumeOperation.Apply("user", key, 20, [target], default);
        Assert.False(disconnected.Success);
        Assert.Contains("未确认", disconnected.Reason);
        Assert.Equal(2, target.Writes);
    }

    [Fact]
    public void CompilationArbitratesPerKeyAndRejectsInvalidValues()
    {
        var action = new OutputVolumeTaskAction();
        var key = new string('A', 64);
        ResourceKey Resource(TaskInvocation invocation) => action.Compile(invocation, ResourceScope.Session("owner", 1)).Key;
        Assert.Equal(Resource(Action(key, "0")), Resource(Action(key, "100")));
        Assert.NotEqual(Resource(Action(key)), Resource(Action(new('B', 64))));
        Assert.Equal(TimeSpan.FromSeconds(2), action.Timing(Action(key)).MinimumDuration);
        foreach (var bad in new[] { Action("private-id"), Action(key.ToLowerInvariant()), Action(key, "101"), Action(key, "30.5"),
            Action(key, "1\0"), Action(key, delay: "-1"), Action(key, delay: "86401"), Action(key) with { SchemaVersion = 2 },
            Action(key) with { Parameters = Action(key).Parameters.Add("default", "true") } })
            Assert.Throws<ArgumentException>(() => Resource(bad));
        Assert.Throws<ArgumentException>(() => OutputVolumeCapabilities.Validate(Action(OutputVolumeCapabilities.Unbound)));
    }

    [Fact]
    public void ObservationExportsNeverCarryLocalBindingsOrFriendlyNames()
    {
        var key = new string('A', 64);
        const string label = "PRIVATE-SPEAKER";
        var descriptor = OutputVolumeCapabilities.Descriptor;
        var field = descriptor.Fields[0] with { DefaultValue = key, Choices = [new(key, label)] };
        var catalog = new AutomationSnapshot([], [descriptor with { Fields = descriptor.Fields.SetItem(0, field) }],
            [], true, "", "", DateTimeOffset.UtcNow, []);
        foreach (var readable in new[] { true, false })
        {
            var exported = UsageAnalysis.CapabilityCatalog(catalog, readable);
            Assert.Contains(OutputVolumeCapabilities.Set, exported);
            Assert.DoesNotContain(key, exported);
            Assert.DoesNotContain(label, exported);
        }
    }

    [Fact]
    public void ObservationImportsOnlyPausedDraftsWithoutDeviceKeys()
    {
        var now = DateTimeOffset.UtcNow;
        var session = new UsageRecorder(new(5, true, true, []), now).Session;
        var modules = BuiltInAutomationPlugins.Create();
        var compiler = new AutomationTaskCompiler();
        foreach (var module in modules)
        {
            foreach (var detection in module.Detections) compiler.Register(detection);
            foreach (var action in module.Actions) compiler.Register(action);
        }
        var catalog = new AutomationSnapshot([], compiler.Catalog, [.. modules.SelectMany(m => m.Combinations)], true, "", "", now, []);
        AutomationTask Import(TaskInvocation action)
        {
            var proposal = new UsageImport(1, session.Id, "existing", "Synthetic output", "Synthetic suggestion",
                new(SystemEventCapabilities.Event, 1, ImmutableDictionary<string, string>.Empty.Add("event", "locked")), action);
            return UsageAnalysis.Import(JsonSerializer.Serialize(proposal), session, catalog).Draft!;
        }
        Assert.Throws<ArgumentException>(() => Import(Action(new('A', 64))));
        Assert.Throws<ArgumentException>(() => Import(Action("", "3.5")));
        Assert.Throws<ArgumentException>(() => Import(Action("", delay: "86401")));
        var draft = Import(Action(""));
        Assert.True(draft.Paused);
        Assert.Empty(draft.Action.Parameters[OutputVolumeCapabilities.Field]);
        Assert.Equal("31", draft.Action.Parameters["percent"]);
    }

    [Fact]
    public void DeviceCatalogIsResponseOnlyAndFailsClosed()
    {
        var now = DateTimeOffset.UtcNow;
        var request = new AutomationMessage(1, "read-output-devices", "ask", now.AddSeconds(5));
        var provider = new ProviderMessage(1, request.Type, "ask", request.DeadlineUtc);
        AutomationProtocol.ValidateRequest(request, now);
        ProviderProtocol.Validate(provider, now);
        Assert.Throws<InvalidDataException>(() => AutomationProtocol.ValidateRequest(request with { OutputDevices = [] }, now));
        Assert.Throws<InvalidDataException>(() => AutomationProtocol.ValidateRequest(request, now, true));
        Assert.Throws<InvalidDataException>(() => ProviderProtocol.Validate(provider with { OutputDevices = [] }, now));
        Assert.Throws<InvalidDataException>(() => ProviderProtocol.Validate(provider with { Invocation = Action(new('A', 64)) }, now));
        var item = new OutputDeviceChoice(new('A', 64), "Desk");
        OutputVolumeCapabilities.ValidateCatalog([item]);
        Assert.Throws<InvalidDataException>(() => OutputVolumeCapabilities.ValidateCatalog([item, item with { Label = "Other" }]));
        Assert.Throws<InvalidDataException>(() => OutputVolumeCapabilities.ValidateCatalog([item, item with { Key = new('B', 64) }]));
        Assert.Throws<InvalidDataException>(() => OutputVolumeCapabilities.ValidateCatalog([item with { Label = "invalid\n" }]));
    }

    [Theory(Timeout = 12000)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task HostChecksAgentReplyAndDoesNotEchoUnknownReason(bool reject)
    {
        if (!OperatingSystem.IsWindows()) return;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        var token = timeout.Token;
        var sid = "test-" + Guid.NewGuid().ToString("N");
        using var identity = System.Security.Principal.WindowsIdentity.GetCurrent();
        using var server = LocalPipeFactory.Create(ProviderProtocol.PipeName(sid), identity.User!.Value);
        var read = OutputDeviceCatalogClient.ReadAsync(sid, token);
        await server.WaitForConnectionAsync(token);
        var request = await ProviderProtocol.ReadAsync(server, token);
        Assert.Equal("read-output-devices", request.Type);
        ProviderProtocol.Validate(request, DateTimeOffset.UtcNow);
        await ProviderProtocol.WriteAsync(server, new(1, "output-devices", reject ? "another" : request.RequestId,
            Reason: reject ? "private" : null, OutputDevices: [new(new('A', 64), "Speaker")]), token);
        if (reject) Assert.DoesNotContain("private", (await Assert.ThrowsAsync<IOException>(() => read)).Message);
        else Assert.Equal("Speaker", Assert.Single(await read).Label);
    }
}
