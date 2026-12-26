using Axiom.Contracts;

namespace Axiom.ServiceHost;

[System.Runtime.Versioning.SupportedOSPlatform("windows")]
internal static class OutputDeviceCatalogClient
{
    public static async Task<OutputDeviceChoice[]> ReadAsync(string sid, CancellationToken token)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        using var pipe = LocalUserPipe.Create(ProviderProtocol.PipeName(sid));
        await pipe.ConnectForUserAsync(3000, timeout.Token);
        var id = Guid.NewGuid().ToString("N");
        await ProviderProtocol.WriteAsync(pipe, new(1, "read-output-devices", id, DateTimeOffset.UtcNow.AddSeconds(7)), timeout.Token);
        var response = await ProviderProtocol.ReadAsync(pipe, timeout.Token);
        if (response.Version != 1 || response.RequestId != id || response.Type != "output-devices" || response.OutputDevices is null)
            throw new IOException("无法读取本机播放设备，请检查音频服务和会话后台后刷新。");
        OutputVolumeCapabilities.ValidateCatalog(response.OutputDevices);
        return response.OutputDevices;
    }
}
