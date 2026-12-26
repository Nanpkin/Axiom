using Axiom.Contracts;

namespace Axiom.WinUI;

// Only labels reach the ComboBox. Refreshing the list never updates the draft's binding.
internal sealed class OutputDevicePicker(string? key)
{
    private OutputDeviceChoice[]? devices;
    private bool failed;
    public string? Key { get; private set; } = key;
    public string[] Labels => devices?.Select(d => d.Label).ToArray() ?? [];
    public int SelectedIndex => devices is null ? -1 : Array.FindIndex(devices, d => d.Key == Key);
    public string Status => (failed ? "未能读取列表，请重试。" : devices is { Length: 0 } ? "当前没有可用的播放设备。" : "") +
        (Key is null or "" ? "请选择输出设备。" :
         !OutputVolumeCapabilities.IsKey(Key) ? "设备绑定已失效，请重新选择后再启用。" :
         devices is null ? "保留已选设备，尚未核对是否在线。" :
         SelectedIndex < 0 ? "原设备不在线或已更换，仍保留原绑定。可重新连接并刷新，或手动另选。" :
         "仅控制所选设备，断开时不会改用默认设备。");

    public void Refresh(OutputDeviceChoice[]? choices)
    {
        Failed();
        OutputVolumeCapabilities.ValidateCatalog(choices);
        devices = choices;
        failed = false;
    }

    public void Failed()
    {
        devices = null;
        failed = true;
    }

    public string Select(int index)
    {
        if (devices is null || index < 0 || index >= devices.Length) throw new ArgumentOutOfRangeException(nameof(index));
        return Key = devices[index].Key;
    }
}
