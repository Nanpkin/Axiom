using Axiom.Contracts;
using Axiom.Domain;
using Axiom.Providers.Windows;

namespace Axiom.SessionAgent;

internal sealed class KeyboardCapabilityProvider(Func<ShortcutAgent> getShortcuts) : ISessionCapabilityProvider
{
    public IReadOnlyCollection<string> Capabilities => [HotkeyCapabilities.Pressed, HotkeyCapabilities.Send];
    public async Task ObserveAsync(ProviderResource[] resources, Action<ProviderUpdate> publish, CancellationToken token)
    {
        if (resources.Any(r => r.CapabilityId != HotkeyCapabilities.Pressed)) throw new ArgumentException("键盘检测资源无效。");
        var shortcuts = getShortcuts();
        var bindings = resources.Select(r => new RuleHotkey(shortcuts.Hotkeys, r, publish)).ToArray();
        var scoped = bindings.Where(b => b.StreamOnly).ToArray();
        try
        {
            await shortcuts.OnMessageThreadAsync(() =>
            {
                publish(new(true, [.. bindings.Select(b => b.SetActive(!b.StreamOnly, "正在确认 Sunshine 串流状态。"))]));
                return true;
            });
            if (scoped.Length == 0) await Task.Delay(Timeout.Infinite, token);
            else await SunshineStreamMonitor.ObserveAsync(connected =>
                shortcuts.OnMessageThreadAsync(() =>
                {
                    if (token.IsCancellationRequested) return false;
                    // A change in registration is a new baseline, never a press.
                    publish(new(true, [.. scoped.Select(b => b.ApplyStream(connected))]));
                    return true;
                }), token);
        }
        finally
        {
            await shortcuts.OnMessageThreadAsync(() =>
            {
                foreach (var binding in bindings) binding.Release();
                return true;
            });
        }
    }
    public async Task<(OutcomeStatus Status, string Reason)> InvokeAsync(TaskInvocation config, CancellationToken token)
    {
        if (config.CapabilityId != HotkeyCapabilities.Send) throw new ArgumentException("此检测能力不能作为动作执行。");
        var chords = HotkeyCapabilities.Validate(config);
        var shortcuts = getShortcuts();
        return await shortcuts.OnMessageThreadAsync(() =>
        {
            token.ThrowIfCancellationRequested();
            if (chords.Any(shortcuts.Hotkeys.Contains)) return (OutcomeStatus.Rejected, "发送组合键中包含 Axiom 当前监听的快捷键；请更换组合，避免触发循环。");
            if (chords.Any(c => WindowsKeyboardInput.IsHeld(HotkeyCapabilities.VirtualKey(c))))
                return (OutcomeStatus.Rejected, "要发送的按键当前正被按住，请松开后重新触发。");
            var held = WindowsKeyboardInput.HeldModifiers(); var strokes = new List<KeyboardStroke>();
            strokes.AddRange(held.Select(k => new KeyboardStroke(k, true)));
            var sequence = new List<KeyboardStroke>();
            foreach (var chord in chords)
            {
                ushort[] modifiers = [.. new (ShortcutModifiers Flag, ushort Key)[] { (ShortcutModifiers.Control, 0xA2), (ShortcutModifiers.Alt, 0xA4),
                    (ShortcutModifiers.Shift, 0xA0), (ShortcutModifiers.Windows, 0x5B) }.Where(m => chord.Modifiers.HasFlag(m.Flag)).Select(m => m.Key)];
                sequence.AddRange(modifiers.Select(k => new KeyboardStroke(k, false)));
                sequence.Add(new(HotkeyCapabilities.VirtualKey(chord), false)); sequence.Add(new(HotkeyCapabilities.VirtualKey(chord), true));
                sequence.AddRange(modifiers.Reverse().Select(k => new KeyboardStroke(k, true)));
            }
            for (var i = 0; i < HotkeyCapabilities.Repeat(config); i++) strokes.AddRange(sequence);
            strokes.AddRange(held.Select(k => new KeyboardStroke(k, false)));
            var result = WindowsKeyboardInput.Send(strokes, held);
            return (result.Success ? OutcomeStatus.Succeeded : OutcomeStatus.Failed, result.Reason);
        });
    }
}
