using System.Collections.Immutable;
using Axiom.Contracts;
using Axiom.Domain;
using Axiom.Engine;

namespace Axiom.Infrastructure;

public sealed class OutputVolumePlugin : IAutomationPlugin
{
    public string Id => "axiom.output-volume";
    public IEnumerable<ITaskDetectionCompiler> Detections => [];
    public IEnumerable<ITaskActionCompiler> Actions => [new OutputVolumeTaskAction()];
    public ImmutableArray<TaskCombination> Combinations => [.. new AudioPlaybackPlugin().Combinations
        .Select(pair => new TaskCombination(pair.DetectionId, OutputVolumeCapabilities.Set)),
        new(BluetoothDeviceCapabilities.Connected, OutputVolumeCapabilities.Set),
        new(UsbDeviceCapabilities.Present, OutputVolumeCapabilities.Set)];
    public IEnumerable<CapabilityBinding> Bindings => [new(new(OutputVolumeCapabilities.Set, TaskInvocationCommands.Schema, new("axiom.bool", 1),
        ScopeKind.Session, false, true, false, ExecutionLocation.SessionAgent, "same-user-session", true, "available", false,
        TimeSpan.FromSeconds(10), true, ConcurrencyScope.Resource, RetryCategory.Never, ConfirmationSource.ReceiptOnly,
        EventFidelity.EdgeSensitive, TimeSpan.Zero, TimeSpan.Zero, CostClass.Low, true, "active commands", "same user", []),
        ScalarKind.Text, ScalarKind.Boolean)];
}

public sealed class OutputVolumeTaskAction : ITaskActionCompiler
{
    public bool SupportsTimeWindow => true;
    public TaskCapability Descriptor => OutputVolumeCapabilities.Descriptor;
    public void ValidateActivation(TaskInvocation configuration) => OutputVolumeCapabilities.Validate(configuration);
    public RuleAction Compile(TaskInvocation configuration, ResourceScope scope)
    {
        var settings = OutputVolumeCapabilities.Validate(configuration, allowUnbound: true);
        return TaskInvocationCommands.Compile(configuration, Descriptor, scope, settings.Key);
    }
    public RuleTiming Timing(TaskInvocation configuration) =>
        new(minimumDuration: TimeSpan.FromSeconds(OutputVolumeCapabilities.Validate(configuration, allowUnbound: true).Delay));
}
