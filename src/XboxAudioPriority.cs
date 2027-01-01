using System.Runtime.Versioning;
using Windows.Devices.Bluetooth;
using Windows.Devices.Enumeration;

namespace BTPlayer;

// Only touch paired, already connected Xbox LE controllers. No GATT reads,
// input polling, pairing or persistent system changes. All mutations run on UI.
[SupportedOSPlatform("windows10.0.22000")]
internal sealed class XboxAudioPriority(Action<Action> post, Action<string> log, Action controllerFound)
{
    private readonly Dictionary<string, (BluetoothLEDevice Device, BluetoothLEPreferredConnectionParametersRequest Request)> leases = new();
    private int generation;
    public bool HasController { get; private set; }

    public void Refresh(bool enabled)
    {
        int ticket = ++generation;
        if (enabled)
        {
            _ = UpdateAsync(ticket);
            return;
        }
        HasController = false;
        foreach (string id in leases.Keys.ToArray()) Release(id);
    }

    private async Task UpdateAsync(int ticket)
    {
        try
        {
            await Task.Delay(300); // Coalesce duplicate gamepad arrival notifications.
            if (ticket != generation) return;
            string filter = BluetoothLEDevice.GetDeviceSelectorFromConnectionStatus(BluetoothConnectionStatus.Connected);
            var paired = await DeviceInformation.FindAllAsync(filter, [], DeviceInformationKind.AssociationEndpoint);
            if (ticket != generation) return;
            var controllers = paired.Where(info => PlaybackSettings.IsXboxController(info.Name) && info.Pairing.IsPaired)
                .Select(info => info.Id).ToHashSet();
            HasController = controllers.Count > 0;
            if (HasController) controllerFound();
            else log("Xbox BLE: 接続済みの対応機器がありません。");
            foreach (string id in leases.Keys.Where(id => !controllers.Contains(id)).ToArray()) Release(id);

            foreach (string id in controllers)
            {
                if (leases.ContainsKey(id)) continue;
                var device = await BluetoothLEDevice.FromIdAsync(id);
                BluetoothLEPreferredConnectionParametersRequest? request = null;
                try
                {
                    if (ticket != generation) return;
                    if (device?.ConnectionStatus != BluetoothConnectionStatus.Connected)
                    {
                        log("Xbox BLE: 機器が切断されたかアクセスできません。");
                        continue;
                    }
                    string before = Parameters(device);
                    request = device.RequestPreferredConnectionParameters(BluetoothLEPreferredConnectionParameters.PowerOptimized);
                    log($"Xbox BLE: PowerOptimized {request.Status} · 要求前 {before}");
                    if (request.Status != BluetoothLEPreferredConnectionParametersRequestStatus.Success) continue;
                    device.ConnectionParametersChanged += Changed;
                    device.ConnectionStatusChanged += Disconnected;
                    leases.Add(id, (device, request));
                    log("Xbox BLE: 現在 " + Parameters(device));
                    device = null;
                    request = null;
                }
                finally
                {
                    request?.Dispose();
                    device?.Dispose();
                }
            }
        }
        catch (Exception ex)
        {
            if (ticket == generation) log($"Xbox BLE: request unavailable (0x{ex.HResult:X8})");
        }
    }

    private static string Parameters(BluetoothLEDevice device)
    {
        try
        {
            var p = device.GetConnectionParameters();
            return $"接続間隔 {p.ConnectionInterval * 1.25:0.##} ms, latency={p.ConnectionLatency}";
        }
        catch (Exception) { return "parameters unavailable"; }
    }

    private void Changed(BluetoothLEDevice sender, object args) => post(() =>
    {
        if (leases.Values.Any(pair => ReferenceEquals(pair.Device, sender)))
            log("Xbox BLE: " + Parameters(sender));
    });

    private void Disconnected(BluetoothLEDevice sender, object args) => post(() =>
    {
        foreach (var pair in leases)
        {
            if (!ReferenceEquals(pair.Value.Device, sender)) continue;
            try
            {
                if (sender.ConnectionStatus == BluetoothConnectionStatus.Connected) return;
            }
            catch (Exception) { /* A removed BLE device may already be unavailable. */ }
            Release(pair.Key);
            HasController = leases.Count > 0;
            return;
        }
    });

    private void Release(string id)
    {
        if (!leases.Remove(id, out var pair)) return;
        try
        {
            try
            {
                pair.Device.ConnectionParametersChanged -= Changed;
                pair.Device.ConnectionStatusChanged -= Disconnected;
            }
            finally
            {
                try { pair.Request.Dispose(); }
                finally { pair.Device.Dispose(); }
            }
            log("Xbox BLE: 音声優先の要求を解除しました。");
        }
        catch (Exception ex) { log($"Xbox BLE: cleanup (0x{ex.HResult:X8})"); }
    }
}
