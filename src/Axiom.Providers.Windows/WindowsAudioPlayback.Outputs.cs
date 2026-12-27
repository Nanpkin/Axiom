using System.Runtime.InteropServices;
using System.Security.Principal;

namespace Axiom.Providers.Windows;

public static partial class WindowsAudioPlayback
{
    // Reading the editor's list must not consume the single command slot used by playback and restoration.
    private static readonly BoundedNativeCommand CatalogReads = new("输出设备列表读取", TimeSpan.FromSeconds(5));

    public static async Task<(string Key, string Label)[]> ReadOutputsAsync(CancellationToken token)
    {
        (string Key, string Label)[]? devices = null;
        var result = await CatalogReads.RunAsync(cancellation => WithOutputs(cancellation, (owner, outputs) =>
        {
            devices = OutputVolumeOperation.Catalog(owner, outputs);
            return (true, "");
        }), token);
        if (!result.Success || devices is null) throw new IOException("无法读取本机播放设备，请稍后刷新或检查 Windows 音频服务。");
        return devices;
    }

    public static Task<(bool Success, string Reason)> SetOutputVolumeAsync(string key, int percent, CancellationToken token)
    {
        if (string.IsNullOrWhiteSpace(key) || percent is < 0 or > 100) throw new ArgumentException("输出设备或音量无效。");
        return Commands.RunAsync(cancellation => WithOutputs(cancellation, (owner, outputs) =>
            OutputVolumeOperation.Apply(owner, key, percent, outputs, cancellation)), token);
    }

    private static (bool Success, string Reason) WithOutputs(CancellationToken token,
        Func<string, IEnumerable<IOutputDevice>, (bool Success, string Reason)> action)
    {
        using var identity = WindowsIdentity.GetCurrent();
        var owner = identity.User?.Value ?? throw new UnauthorizedAccessException();
        IDeviceEnumerator? enumerator = null;
        IOutputCollection? collection = null;
        var devices = new List<OutputDevice>();
        Marshal.ThrowExceptionForHR(CoInitializeEx(0, 0));
        try
        {
            var cls = new Guid("BCDE0395-E52F-467C-8E3D-C4579291692E"); var iid = typeof(IDeviceEnumerator).GUID;
            Marshal.ThrowExceptionForHR(CoCreateInstance(ref cls, 0, 1, ref iid, out enumerator));
            // eRender, DEVICE_STATE_ACTIVE. Keep the exact COM objects until readback. Never resolve by name.
            Marshal.ThrowExceptionForHR(enumerator.EnumAudioEndpoints(0, 1, out collection));
            Marshal.ThrowExceptionForHR(collection.GetCount(out var count));
            if (count > 128) return (false, "播放设备过多，无法确认所选设备，本次未修改。");
            for (uint i = 0; i < count; i++)
            {
                token.ThrowIfCancellationRequested();
                Marshal.ThrowExceptionForHR(collection.Item(i, out var device));
                devices.Add(new(device));
            }
            token.ThrowIfCancellationRequested();
            return action(owner, devices);
        }
        finally
        {
            foreach (var device in devices) device.Dispose();
            if (collection is not null) Marshal.ReleaseComObject(collection);
            if (enumerator is not null) Marshal.ReleaseComObject(enumerator);
            CoUninitialize();
        }
    }

    private sealed class OutputDevice(IDevice device) : IOutputDevice, IDisposable
    {
        private object? activated;
        public string Id => ReadId(device);
        public bool Active => device.GetState(out var state) == 0 && state == 1;
        public string FriendlyName
        {
            get
            {
                if (device.OpenPropertyStore(0, out var store) < 0) return "";
                var value = new PropertyValue();
                try
                {
                    var key = new PropertyKey(new("A45C254E-DF1C-4EFD-8020-67D146A850E0"), 14); // PKEY_Device_FriendlyName
                    return store.GetValue(ref key, out value) == 0 && value.Type == 31 // VT_LPWSTR
                        ? Marshal.PtrToStringUni(value.Text) ?? "" : "";
                }
                finally { PropVariantClear(ref value); Marshal.ReleaseComObject(store); }
            }
        }
        public IAudioPlaybackEndpoint OpenVolume()
        {
            var iid = typeof(IEndpointVolume).GUID;
            Marshal.ThrowExceptionForHR(device.Activate(ref iid, 23, 0, out activated));
            return new Endpoint((IEndpointVolume)activated);
        }
        public void Dispose()
        {
            if (activated is not null) Marshal.ReleaseComObject(activated);
            Marshal.ReleaseComObject(device);
        }
    }

    [ComImport, Guid("0BD7A1BE-7A1A-44DB-8397-CC5392387B5E"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IOutputCollection
    {
        [PreserveSig] int GetCount(out uint count);
        [PreserveSig] int Item(uint index, [MarshalAs(UnmanagedType.Interface)] out IDevice device);
    }
    [ComImport, Guid("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IOutputProperties
    {
        [PreserveSig] int GetCount(out uint count);
        [PreserveSig] int GetAt(uint index, out PropertyKey key);
        [PreserveSig] int GetValue(ref PropertyKey key, out PropertyValue value);
    }
    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    private readonly record struct PropertyKey(Guid Id, uint Index);
    [StructLayout(LayoutKind.Explicit, Size = 24)]
    private struct PropertyValue
    {
        [FieldOffset(0)] public ushort Type;
        [FieldOffset(8)] public nint Text;
    }
    [DllImport("ole32.dll")] private static extern int PropVariantClear(ref PropertyValue value);
}
