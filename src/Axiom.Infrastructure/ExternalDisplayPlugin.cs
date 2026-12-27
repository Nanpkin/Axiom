using System.Collections.Immutable;
using Axiom.Contracts;
using Axiom.Domain;
using Axiom.Engine;

namespace Axiom.Infrastructure;

public sealed class ExternalDisplayPlugin : IAutomationPlugin, ITaskDetectionCompiler
{
    public string Id => "axiom.external-display";
    public IEnumerable<ITaskDetectionCompiler> Detections => [this];
    public IEnumerable<ITaskActionCompiler> Actions => [];
    public ImmutableArray<TaskCombination> Combinations => [.. new[] { "program.start", "program.close", WindowCapabilities.State,
        WindowMonitorCapabilities.Move, OpenTargetCapabilities.Open, NotificationCapabilities.Show, KeepAwakeCapabilities.Hold,
        BuiltInBrightnessRestoreCapabilities.Set, HardwareBrightnessRestoreCapabilities.Set }
        .Select(action => new TaskCombination(ExternalDisplayCapabilities.Active, action))];

    public IEnumerable<CapabilityBinding> Bindings => [new(new(ExternalDisplayCapabilities.Active, new("axiom.bool", 1), new("axiom.bool", 1),
        ScopeKind.Session, true, false, false, ExecutionLocation.SessionAgent, "same-user-session", true, "available", false,
        TimeSpan.FromSeconds(40), true, ConcurrencyScope.Resource, RetryCategory.Never, ConfirmationSource.Observation, EventFidelity.EdgeSensitive,
        TimeSpan.Zero, TimeSpan.Zero, CostClass.Low, true, "active display paths", "same user", []), ScalarKind.Boolean, ScalarKind.Boolean)];

    public TaskCapability Descriptor => ExternalDisplayCapabilities.Descriptor;
    public RuleCondition Compile(TaskInvocation configuration, ResourceScope scope) =>
        RuleCondition.Equal(new(ExternalDisplayCapabilities.Active, ExternalDisplayCapabilities.Resource, scope),
            StateValue.From(new("axiom.bool", 1), ExternalDisplayCapabilities.Validate(configuration)));
}
