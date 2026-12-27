using Axiom.Contracts;
using Axiom.Domain;
using Axiom.Infrastructure;
using Axiom.SessionAgent;

namespace Axiom.Providers.Windows.Tests;

public sealed class CapabilityRegistrationTests
{
    [Fact]
    public void ProductionSessionBindingsMatchAgentRoutesWithoutStartingNativeListeners()
    {
        var providers = BuiltInSessionProviders.Create("S-1-5-21-1001", () => throw new InvalidOperationException("Registration started keyboard input."));
        var routes = providers.SelectMany(p => p.Capabilities.Select(id => (id, provider: p)))
            .ToDictionary(pair => pair.id, pair => pair.provider, StringComparer.Ordinal);
        var bindings = BuiltInAutomationPlugins.Create().SelectMany(p => p.Bindings)
            .Where(b => b.Descriptor.Location == ExecutionLocation.SessionAgent).ToArray();

        // Bindings, not UI names: e.g. process.exited reuses process.running.
        // The automatic pause clock is a host subscription outside the plugin catalog.
        var expected = bindings.Select(b => b.Descriptor.Id).Append(SystemEventCapabilities.ClockEvents).ToHashSet(StringComparer.Ordinal);
        Assert.True(expected.SetEquals(routes.Keys),
            $"Missing providers: {string.Join(", ", expected.Except(routes.Keys))}. Unbound routes: {string.Join(", ", routes.Keys.Except(expected))}.");
        foreach (var binding in bindings.Where(b => b.Descriptor.DesiredState))
        {
            var id = binding.Descriptor.Id;
            if (RestorableSettingInvocations.IsRestorable(id))
                Assert.IsAssignableFrom<ISessionRestorableCapabilityProvider>(routes[id]);
            else
                Assert.IsAssignableFrom<ISessionDesiredCapabilityProvider>(routes[id]);
        }
    }

    [Fact]
    public void EveryPublicCombinationHasBothCompilersAndEveryActionHasAnExecutionBinding()
    {
        var modules = BuiltInAutomationPlugins.Create();
        var detections = modules.SelectMany(p => p.Detections).Select(d => d.Descriptor.Id).ToHashSet(StringComparer.Ordinal);
        var actions = modules.SelectMany(p => p.Actions).ToDictionary(a => a.Descriptor.Id, StringComparer.Ordinal);
        var bindings = modules.SelectMany(p => p.Bindings).Select(b => b.Descriptor)
            .Where(d => d.Command || d.DesiredState).Select(d => d.Id).ToHashSet(StringComparer.Ordinal);
        var combinations = modules.SelectMany(p => p.Combinations).ToArray();
        Assert.NotEmpty(combinations);
        Assert.Distinct(combinations);
        foreach (var pair in combinations)
        {
            Assert.Contains(pair.DetectionId, detections);
            Assert.Contains(pair.ActionId, actions.Keys);
        }
        foreach (var (id, action) in actions)
        {
            Assert.Contains(id, bindings);
            if (action.Descriptor.OriginalActionId is { } original)
                Assert.Contains(original, actions.Keys);
        }
    }
}
