using System.Security.Cryptography;
using System.Text;

namespace Axiom.Providers.Windows;

internal interface IOutputDevice
{
    string Id { get; }
    string FriendlyName { get; }
    bool Active { get; }
    IAudioPlaybackEndpoint OpenVolume();
}

internal static class OutputVolumeOperation
{
    internal static string Key(string owner, string id)
    {
        if (string.IsNullOrWhiteSpace(owner) || string.IsNullOrWhiteSpace(id))
            throw new IOException("无法核验音频输出设备。");
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(owner + "\0" + id)));
    }

    internal static (string Key, string Label)[] Catalog(string owner, IEnumerable<IOutputDevice> devices)
    {
        var items = devices.Where(d => d.Active).Select(d =>
        {
            var name = new string(d.FriendlyName.Where(c => !char.IsControl(c)).Take(120).ToArray()).Trim();
            return (Key: Key(owner, d.Id), Name: name.Length == 0 ? "未命名输出设备" : name);
        }).ToArray();
        var counts = items.CountBy(d => d.Name, StringComparer.OrdinalIgnoreCase).ToDictionary(StringComparer.OrdinalIgnoreCase);
        return [.. items.OrderBy(d => d.Name, StringComparer.CurrentCultureIgnoreCase).ThenBy(d => d.Key, StringComparer.Ordinal)
            .Select(d => (d.Key, counts[d.Name] == 1 ? d.Name : $"{d.Name} · {d.Key[..8]}"))];
    }

    internal static (bool Success, string Reason) Apply(string owner, string key, int percent,
        IEnumerable<IOutputDevice> devices, CancellationToken token)
    {
        const string missing = "所选输出设备已断开、停用或身份变化，本次未写入。请连接原设备或重新选择。";
        token.ThrowIfCancellationRequested();
        var matches = devices.Where(d => d.Active && Key(owner, d.Id) == key).Take(2).ToArray();
        if (matches.Length != 1) return (false, missing);
        var device = matches[0];
        token.ThrowIfCancellationRequested();
        var volume = device.OpenVolume();
        if (!device.Active || Key(owner, device.Id) != key) return (false, missing);
        var result = AudioPlaybackOperation.Apply(volume, "volume", percent, token, "指定输出设备");
        if (!device.Active || Key(owner, device.Id) != key)
            return (false, "写入后设备已断开或身份变化，音量未确认，不自动重试。");
        return result;
    }
}
