using System.Runtime.InteropServices.WindowsRuntime;
using System.Globalization;
using System.Text;
using Microsoft.Win32;
using Windows.Devices.Bluetooth;
using Windows.Devices.Bluetooth.GenericAttributeProfile;
using Windows.Devices.Enumeration;
using Windows.Storage.Streams;

namespace BTPlayer.Latency;

internal static class IPhoneSource
{
    // The Windows A2DP receiver is a separate capture endpoint, sometimes
    // hidden from MediaDevice. Require the exact PnP instance, never a name,
    // a substring of a Bluetooth address, or the default recording device.
    internal static bool Matches(string sourceId, string? driver, string? instance) =>
        string.Equals(driver, "BthA2dpSnk", StringComparison.OrdinalIgnoreCase) &&
        instance != null && instance.StartsWith(@"{1}.BTHENUM\{0000110A-0000-1000-8000-00805F9B34FB}",
            StringComparison.OrdinalIgnoreCase) &&
        sourceId.StartsWith(@"\\?\" + instance[4..].Replace('\\', '#') + "#", StringComparison.OrdinalIgnoreCase);

    internal static string? FindSink(string sourceId)
    {
        using var root = Registry.LocalMachine.OpenSubKey(
            @"SOFTWARE\Microsoft\Windows\CurrentVersion\MMDevices\Audio\Capture");
        if (root == null) return null;
        string? found = null;
        foreach (string name in root.GetSubKeyNames())
        {
            if (!Guid.TryParseExact(name, "B", out _)) continue;
            using var properties = root.OpenSubKey(name + @"\Properties");
            if (properties == null || !Matches(sourceId,
                properties.GetValue("{a8b865dd-2e3d-4094-ad97-e593a70c75d6},6") as string,
                properties.GetValue("{b3f8fa53-0004-438e-9003-51a46e139bfc},2") as string)) continue;
            if (found != null) return null;
            found = "{0.0.1.00000000}." + name;
        }
        return found;
    }

    // BLE and Classic Bluetooth addresses can differ. The Windows container
    // ties both interfaces to this exact paired device.
    internal static async Task<string?> FindPairedAsync(string sourceId, CancellationToken token)
    {
        const string container = "System.Devices.ContainerId";
        const string bleContainer = "System.Devices.Aep.ContainerId";
        var source = await DeviceInformation.CreateFromIdAsync(sourceId, [container]).AsTask(token);
        if (source?.Properties[container] is not Guid id || id == Guid.Empty) return null;
        var paired = await DeviceInformation.FindAllAsync(BluetoothLEDevice.GetDeviceSelectorFromPairingState(true),
            [bleContainer], DeviceInformationKind.AssociationEndpoint).AsTask(token);
        var matches = paired.Where(d => d.Properties.TryGetValue(bleContainer, out var value) &&
            value is Guid other && other == id).Take(2).ToArray();
        return matches.Length == 1 ? matches[0].Id : null;
    }
}

internal enum PlayerState { Paused, Playing, Seeking, Unavailable, PlayRequested, PlayAccepted, PlayRejected }

internal readonly record struct PlaybackNotice(PlayerState State, double When, double? PositionMs = null, double Rate = 0);

internal sealed class ApplePlayback(Action<PlaybackNotice> report)
{
    private static readonly Guid Service = new("89D3502B-0F36-433A-8EF4-C502AD55F8DC");
    private static readonly Guid EntityUpdate = new("2F7CABCE-808D-411F-9A0C-BB92BA96C102");
    private static readonly Guid EntityAttribute = new("C6B2F38C-23AB-46D8-A6AB-A3A870BBD5D7");
    private static readonly Guid RemoteCommand = new("9B3C81D8-57B1-4A8A-B8DF-0E56F7CA51C2");
    private GattCharacteristic? remote;
    private volatile bool paused;
    private bool sending;
    private int requestedRead;
    public void RequestPosition() => Interlocked.Exchange(ref requestedRead, 1);

    public bool CanPlay => paused && !sending && remote != null;

    // Explicit button only. Send Play (0), never Toggle, so a concurrent
    // resume on the iPhone cannot cause an unexpected pause.
    public async Task<bool> PlayAsync(CancellationToken token)
    {
        var command = remote;
        if (!CanPlay || command == null || token.IsCancellationRequested) return false;
        sending = true;
        bool accepted = false;
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(2));
            var play = new byte[] { 0 }.AsBuffer();
            report(new(PlayerState.PlayRequested, ProbeRunner.Now));
            accepted = await command.WriteValueAsync(play, GattWriteOption.WriteWithResponse)
                .AsTask(timeout.Token) == GattCommunicationStatus.Success;
            return accepted;
        }
        catch (Exception) { return false; }
        finally
        {
            sending = false;
            report(new(accepted ? PlayerState.PlayAccepted : PlayerState.PlayRejected, ProbeRunner.Now));
        }
    }

    // AMS Entity Update: Player, PlaybackInfo, flags, "state,rate,elapsed".
    // The elapsed field may be truncated and is never a sample timestamp.
    internal static PlayerState? Parse(ReadOnlySpan<byte> data)
    {
        if (data.Length < 5 || data[0] != 0 || data[1] != 1 || data[2] > 1 || data[4] != ',') return null;
        return data[3] switch
        {
            (byte)'0' => PlayerState.Paused,
            (byte)'1' => PlayerState.Playing,
            (byte)'2' or (byte)'3' => PlayerState.Seeking,
            _ => null
        };
    }

    internal static PlaybackNotice? Decode(ReadOnlySpan<byte> data, double time)
    {
        if (Parse(data) is not { } state) return null;
        var stateOnly = new PlaybackNotice(state, time);
        if (data[2] != 0 || data.Length > 96 || state == PlayerState.Seeking) return stateOnly;
        var fields = Encoding.ASCII.GetString(data[5..]).Split(',');
        if (fields.Length != 2 ||
            !double.TryParse(fields[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var rate) ||
            !double.TryParse(fields[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds) ||
            seconds is not (>= 0 and <= 604800) || rate is not (>= 0 and <= 8) ||
            (state == PlayerState.Playing && rate < .1)) return stateOnly;
        return new(state, time, seconds * 1000, rate);
    }

    // Apple's extended value is latched at the Entity Attribute write. Use
    // the midpoint of a short write, never the later read completion time.
    private static async Task<PlaybackNotice?> ReadFullAsync(GattDeviceService service, CancellationToken token)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(2));
        var ct = timeout.Token;
        var result = await service.GetCharacteristicsForUuidAsync(EntityAttribute, BluetoothCacheMode.Cached).AsTask(ct);
        if (result.Status != GattCommunicationStatus.Success || result.Characteristics.Count != 1) return null;
        var attribute = result.Characteristics[0];
        var playerInfo = new byte[] { 0, 1 }.AsBuffer();
        double before = ProbeRunner.Now;
        var write = await attribute.WriteValueWithResultAsync(playerInfo, GattWriteOption.WriteWithResponse)
            .AsTask(ct).ConfigureAwait(false);
        if (write.Status != GattCommunicationStatus.Success) return null;
        double after = ProbeRunner.Now;
        if (after - before > 120) return null;
        var value = await attribute.ReadValueAsync(BluetoothCacheMode.Uncached).AsTask(ct);
        if (value.Status != GattCommunicationStatus.Success || value.Value.Length is < 5 or > 93) return null;
        var data = new byte[value.Value.Length + 3];
        data[1] = 1;
        value.Value.ToArray().CopyTo(data, 3);
        return Decode(data, (before + after) / 2);
    }

    // Subscribe only to PlaybackInfo, never track identity or content.
    internal async Task ListenAsync(string sourceId, CancellationToken token)
    {
        int received = 0, sequence = 0, truncated = 0;
        void Changed(GattCharacteristic sender, GattValueChangedEventArgs args)
        {
            double now = ProbeRunner.Now;
            if (token.IsCancellationRequested) return;
            try
            {
                using var reader = DataReader.FromBuffer(args.CharacteristicValue);
                if (reader.UnconsumedBufferLength is < 5 or > 96) return;
                var data = new byte[reader.UnconsumedBufferLength];
                reader.ReadBytes(data);
                double dispatchMs = (DateTimeOffset.UtcNow - args.Timestamp).TotalMilliseconds;
                if (dispatchMs is >= 0 and <= 500) now -= dispatchMs;
                if (Decode(data, now) is { } notice)
                {
                    int version = Interlocked.Increment(ref sequence);
                    Interlocked.Exchange(ref received, 1);
                    paused = notice.State == PlayerState.Paused;
                    report(notice);
                    if (data[2] == 1) Interlocked.Exchange(ref truncated, version);
                }
            }
            catch (Exception)
            {
                paused = false;
                report(new(PlayerState.Unavailable, now));
            }
        }

        try
        {
            using var setup = CancellationTokenSource.CreateLinkedTokenSource(token);
            setup.CancelAfter(TimeSpan.FromSeconds(15));
            var ct = setup.Token;
            string? paired = await IPhoneSource.FindPairedAsync(sourceId, ct);
            if (paired == null) return;
            ct.ThrowIfCancellationRequested();
            using var phone = await BluetoothLEDevice.FromIdAsync(paired).AsTask(ct);
            if (phone == null) return;
            var result = await phone.GetGattServicesForUuidAsync(Service, BluetoothCacheMode.Cached).AsTask(ct);
            try
            {
                if (result.Status != GattCommunicationStatus.Success || result.Services.Count != 1) return;
                var service = result.Services[0];
                // Explicitly request shared access first. On Windows the
                // implicit open can fail even when the service is allowed.
                if (service.DeviceAccessInformation.CurrentStatus is DeviceAccessStatus.DeniedBySystem or DeviceAccessStatus.DeniedByUser ||
                    await service.RequestAccessAsync().AsTask(ct) != DeviceAccessStatus.Allowed) return;
                var opened = await service.OpenAsync(GattSharingMode.SharedReadAndWrite).AsTask(ct);
                if (opened is not (GattOpenStatus.Success or GattOpenStatus.AlreadyOpened)) return;
                var attributes = await service.GetCharacteristicsForUuidAsync(EntityUpdate, BluetoothCacheMode.Cached).AsTask(ct);
                if (attributes.Status != GattCommunicationStatus.Success || attributes.Characteristics.Count != 1) return;
                var updates = attributes.Characteristics[0];
                updates.ValueChanged += Changed;
                try
                {
                    var notify = await updates.WriteClientCharacteristicConfigurationDescriptorWithResultAsync(
                        GattClientCharacteristicConfigurationDescriptorValue.Notify).AsTask(ct);
                    if (notify.Status != GattCommunicationStatus.Success) return;
                    var subscribe = await updates.WriteValueWithResultAsync(new byte[] { 0, 1 }.AsBuffer(),
                        GattWriteOption.WriteWithResponse).AsTask(ct);
                    if (subscribe.Status != GattCommunicationStatus.Success) return;
                    setup.CancelAfter(Timeout.Infinite);
                    try
                    {
                        using var optional = CancellationTokenSource.CreateLinkedTokenSource(token);
                        optional.CancelAfter(TimeSpan.FromSeconds(4));
                        var commands = await service.GetCharacteristicsForUuidAsync(RemoteCommand, BluetoothCacheMode.Cached)
                            .AsTask(optional.Token);
                        if (commands.Status == GattCommunicationStatus.Success && commands.Characteristics.Count == 1)
                            remote = commands.Characteristics[0];
                    }
                    catch (Exception) when (!token.IsCancellationRequested)
                    {
                        // Missing remote control should not disable passive notifications.
                    }
                    double firstRead = ProbeRunner.Now + 1000;
                    double deadline = firstRead + 5500;
                    double nextRequestedRead = 0;
                    int attempts = 0;
                    while (phone.ConnectionStatus == BluetoothConnectionStatus.Connected)
                    {
                        token.ThrowIfCancellationRequested();
                        int version = Interlocked.Exchange(ref truncated, 0);
                        int currentVersion = Volatile.Read(ref sequence);
                        bool noInitialValue = attempts < 2 && ProbeRunner.Now >= firstRead && Volatile.Read(ref received) == 0;
                        // Some iPhones accept the subscription but omit the
                        // initial notification. Recheck on an input edge or
                        // when matching a reference needs a fresher clock.
                        bool requested = ProbeRunner.Now >= nextRequestedRead &&
                            Interlocked.Exchange(ref requestedRead, 0) != 0;
                        if (requested || noInitialValue || (version != 0 && version == currentVersion))
                        {
                            if (noInitialValue) attempts++;
                            firstRead = ProbeRunner.Now + 2000;
                            nextRequestedRead = ProbeRunner.Now + 4000;
                            try
                            {
                                var full = await ReadFullAsync(service, token);
                                if (full is { PositionMs: not null } info && currentVersion == Volatile.Read(ref sequence))
                                {
                                    Interlocked.Exchange(ref received, 1);
                                    paused = info.State == PlayerState.Paused;
                                    report(info);
                                }
                            }
                            catch (Exception) when (!token.IsCancellationRequested) { /* State remains available. */ }
                        }
                        if (ProbeRunner.Now >= deadline && Volatile.Read(ref received) == 0)
                        {
                            report(new(PlayerState.Unavailable, ProbeRunner.Now));
                            deadline = double.PositiveInfinity;
                        }
                        await Task.Delay(250, token);
                    }
                }
                finally
                {
                    remote = null;
                    updates.ValueChanged -= Changed;
                }
            }
            finally
            {
                foreach (var service in result.Services) service.Dispose();
            }
        }
        catch (Exception) { /* The independent PC measurement remains usable without AMS. */ }
        finally
        {
            if (!token.IsCancellationRequested) report(new(PlayerState.Unavailable, ProbeRunner.Now));
        }
    }
}
