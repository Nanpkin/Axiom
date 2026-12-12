using System.Text.Json.Serialization.Metadata;
using Axiom.Domain;

namespace Axiom.Contracts;

public static class AutomationJson
{
    // Older strict readers reject even null-valued extension fields. Other nulls are part of v1.
    public static DefaultJsonTypeInfoResolver CreateResolver()
    {
        var resolver = new DefaultJsonTypeInfoResolver();
        resolver.Modifiers.Add(info =>
        {
            foreach (var property in info.Properties)
            {
                if (info.Type == typeof(TaskCapability) && property.Name == nameof(TaskCapability.OriginalActionId) ||
                    info.Type == typeof(AutomationTask) && property.Name == nameof(AutomationTask.RunConditions) ||
                    info.Type == typeof(ActivityEvent) && property.Name == nameof(ActivityEvent.Rules) ||
                    info.Type == typeof(ActivityRecord) && property.Name == nameof(ActivityRecord.DetailFingerprint) ||
                    info.Type == typeof(ActivityPage) && property.Name is nameof(ActivityPage.CurrentRule)
                        or nameof(ActivityPage.LatestAction) or nameof(ActivityPage.LatestRelease))
                    property.ShouldSerialize = static (_, value) => value is not null;
            }
        });
        return resolver;
    }
}
