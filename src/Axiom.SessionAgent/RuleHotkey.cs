using Axiom.Contracts;
using Axiom.Domain;

namespace Axiom.SessionAgent;

// All registration changes and presses run on the shortcut message thread.
internal sealed class RuleHotkey(HotkeyRegistrationHub hub, ProviderResource resource, Action<ProviderUpdate> publish)
{
    private readonly List<string> owners = [];
    private decimal count;
    public bool StreamOnly => resource.ResourceId.StartsWith(HotkeyCapabilities.StreamPrefix, StringComparison.Ordinal);

    public ProviderSample ApplyStream(bool? connected) =>
        SetActive(connected == true, connected is null ? "无法确认 Sunshine 串流状态，已释放快捷键。" : null);

    public ProviderSample SetActive(bool active, string? error)
    {
        if (!active)
        {
            Release();
            return Sample(error, HotkeyCapabilities.WaitingForStream);
        }
        if (owners.Count != 0) return Sample();
        var keys = StreamOnly ? resource.ResourceId[HotkeyCapabilities.StreamPrefix.Length..] : resource.ResourceId;
        foreach (var chord in HotkeyCapabilities.ParseList(keys, true))
        {
            var owner = "rule:" + Guid.NewGuid().ToString("N");
            if (!hub.Register(owner, chord, () =>
            {
                count++;
                publish(new(false, [Sample(reason: chord.ToString())]));
            }))
            {
                Release();
                return Sample("快捷键已被其他程序或 Windows 占用；请更换组合，或暂停后重新启用重试。");
            }
            owners.Add(owner);
        }
        return Sample();
    }

    private ProviderSample Sample(string? error = null, string? reason = null) =>
        new(resource, error is null ? StateQuality.Known : StateQuality.Unknown, "axiom.event-count", 1,
            Number: error is null ? count : null, Reason: error ?? reason);

    public void Release()
    {
        foreach (var owner in owners) hub.Release(owner);
        owners.Clear();
    }
}
