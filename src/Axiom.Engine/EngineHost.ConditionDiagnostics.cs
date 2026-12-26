using Axiom.Domain;

namespace Axiom.Engine;

public sealed record ConditionReading(ConditionKind Kind, TruthValue Value, StateQuality? InputQuality, ConditionReading[] Children);
public sealed record RuleConditionReading(RuleExecutionView Execution, DateTimeOffset AtUtc, bool? InsideWindow, bool Follow,
    ConditionReading Root);

public sealed partial class EngineHost
{
    // On-demand only. Read the current tree and arbitration under the same lock. The
    // evaluator's new hysteresis history is discarded, never advancing timers or edges.
    public RuleConditionReading? InspectConditions(string id, long version)
    {
        lock (gate)
        {
            RequireAutomation();
            if (!rules.TryGetValue(id, out var rule) || rule.Definition.Version != version) return null;
            var definition = rule.Definition;
            var root = definition.Condition;
            var view = ReadRuleExecution(id)!;
            var now = clock.UtcNow;
            var blocked = Eligibility(rule);
            var states = store.Read(root.Dependencies).States;
            if (definition.Timing.MaximumInputAge is { } age)
            {
                var stamp = clock.MonotonicNow;
                if (root.Dependencies.Any(key => !receivedAt.TryGetValue(key, out var at) || stamp - at >= age))
                    blocked ??= "InputStale";
            }
            var values = new Dictionary<RuleCondition, TruthValue>(ReferenceEqualityComparer.Instance);
            if (blocked is null) RuleEvaluator.Evaluate(root, states, rule.History, values);
            else view = view with { Value = TruthValue.Unknown, EvaluationReason = blocked, HasTarget = false };
            ConditionReading Read(RuleCondition node) => new(node.Kind, values.GetValueOrDefault(node, TruthValue.Unknown),
                blocked is null && node.Key is { } key ? states.GetValueOrDefault(key)?.Observation.Quality : null,
                [.. node.Children.Select(Read)]);
            return new(view, now, definition.Timing.TimeWindow?.Contains(now, clock.LocalTimeZone),
                definition.Action.WhenFalse is not null, Read(root));
        }
    }
}
