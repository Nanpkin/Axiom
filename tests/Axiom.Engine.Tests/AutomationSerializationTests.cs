using System.Text;
using Axiom.Contracts;
using Axiom.Domain;

namespace Axiom.Engine.Tests;

public sealed class AutomationSerializationTests
{
    [Fact]
    public async Task LegacyFramesOmitOnlyExtensionsAndNewFramesRoundTripThem()
    {
        var at = DateTimeOffset.UnixEpoch;
        var record = new ActivityRecord(1, new(at, "category", "title", "detail"));
        var page = new ActivityPage([record], null);
        var frame = new AutomationMessage(1, "activity", "test", Activity: page);
        using var stream = new MemoryStream();
        await AutomationProtocol.WriteAsync(stream, frame, default);
        var wire = Encoding.UTF8.GetString(stream.ToArray(), sizeof(int), (int)stream.Length - sizeof(int));
        Assert.Contains("\"Subject\":null", wire);
        Assert.Contains("\"BeforeId\":null", wire);
        foreach (var extension in new[] { "Rules", "DetailFingerprint", "CurrentRule", "LatestAction", "LatestRelease" })
            Assert.DoesNotContain($"\"{extension}\":", wire);
        stream.Position = 0;
        Assert.Equal(record, Assert.Single((await AutomationProtocol.ReadAsync(stream, default)).Activity!.Records));

        var rule = new ActivityRule("synthetic", 1);
        var detailed = page with
        {
            Records = [new(1, record.Event with { Rules = [rule] }, "hash")],
            CurrentRule = new(1, at, "detection", "execution"),
            LatestAction = new(1, 1, at, "action", ActivityLevel.Success),
            LatestRelease = new(2, 1, at, "release", ActivityLevel.Warning)
        };
        stream.SetLength(0);
        await AutomationProtocol.WriteAsync(stream, frame with { Activity = detailed }, default);
        stream.Position = 0;
        var received = (await AutomationProtocol.ReadAsync(stream, default)).Activity!;
        Assert.Equal(detailed.CurrentRule, received.CurrentRule);
        Assert.Equal(detailed.LatestAction, received.LatestAction);
        Assert.Equal(detailed.LatestRelease, received.LatestRelease);
        var row = Assert.Single(received.Records);
        Assert.Equal("hash", row.DetailFingerprint);
        Assert.Equal(rule, Assert.Single(row.Event.Rules!));
    }
}
