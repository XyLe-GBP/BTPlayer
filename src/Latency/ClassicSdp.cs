using System.Buffers.Binary;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace BTPlayer.Latency;

// An uncached SDP ServiceSearch for AudioSource on the already connected
// Classic link. No inquiry, pairing, audio commands or controller changes.
// Only time searches on an established SDP channel, never channel setup.
internal sealed class ClassicSdp : IDisposable
{
    private const uint Connect = 0x410200, Disconnect = 0x410204, Search = 0x410208;
    private readonly SafeFileHandle radio;
    private readonly ulong address;
    private readonly byte[] request = new byte[8 + 12 * 20];
    private readonly byte[] handles = new byte[64];
    private readonly byte[] connection = new byte[8];

    private ClassicSdp(SafeFileHandle radio, ulong address)
    {
        this.radio = radio;
        this.address = address;
        // bthioctl.h BTH_SDP_SERVICE_SEARCH_REQUEST. One SdpQueryUuid
        // with SDP_ST_UUID16, followed by eleven zeroed entries.
        BinaryPrimitives.WriteUInt16LittleEndian(request.AsSpan(8), 0x110a);
        BinaryPrimitives.WriteUInt16LittleEndian(request.AsSpan(24), 0x0130);
    }

    public static ulong? SourceAddress(string sourceId)
    {
        const string prefix = @"\\?\BTHENUM#{0000110a-0000-1000-8000-00805f9b34fb}";
        if (!sourceId.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return null;
        int separator = sourceId.IndexOf('#', prefix.Length);
        if (separator < 0) return null;
        var suffix = sourceId.AsSpan(separator + 1);
        int end = suffix.IndexOf('#');
        if (end < 23) return null;
        var instance = suffix[..end];
        int start = instance.LastIndexOf('&') + 1;
        if (start == 0 || end - start != 22 || !instance[(start+12)..].StartsWith("_C", StringComparison.OrdinalIgnoreCase))
            return null;
        if (!uint.TryParse(instance[^8..], NumberStyles.AllowHexSpecifier, null, out _)) return null;
        return ulong.TryParse(instance.Slice(start, 12), NumberStyles.AllowHexSpecifier, null, out var mac)
            && mac is > 0 and < 0xffffffffffff ? mac : null;
    }

    public static ClassicSdp? Open(string sourceId, CancellationToken token)
    {
        if (SourceAddress(sourceId) is not ulong address) return null;
        uint size = 4;
        nint find = BluetoothFindFirstRadio(ref size, out var radio);
        if (find == 0) return null;
        try
        {
            do
            {
                var probe = new ClassicSdp(radio, address);
                bool success = false;
                try
                {
                    token.ThrowIfCancellationRequested();
                    if (!probe.IsConnected()) continue;
                    using var stop = token.Register(probe.Cancel);
                    if (!probe.Start(token)) return null;
                    success = true;
                    return probe;
                }
                finally { if (!success) probe.Dispose(); }
            } while (BluetoothFindNextRadio(find, out radio));
            return null;
        }
        finally { BluetoothFindRadioClose(find); }
    }

    private bool IsConnected()
    {
        var info = new DeviceInfo { Size = 560, Address = address };
        return BluetoothGetDeviceInfo(radio, ref info) == 0 && info.Connected != 0 && info.Paired != 0;
    }

    private bool Start(CancellationToken token)
    {
        // BTH_SDP_CONNECT is byte-packed. Flags 0 disables both cache
        // and PIN prompts. Ten seconds is the Windows minimum timeout.
        byte[] query = new byte[21], result = new byte[21];
        BinaryPrimitives.WriteUInt64LittleEndian(query, address);
        query[20] = 10;
        token.ThrowIfCancellationRequested();
        if (!Call(Connect, query, result, out uint n) || n < 20) return false;
        result.AsSpan(12, 8).CopyTo(connection);
        if (BinaryPrimitives.ReadUInt64LittleEndian(connection) == 0) return false;
        connection.CopyTo(request, 0);
        return true;
    }

    public double? Measure(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!IsConnected()) return null;
        using var stop = token.Register(Cancel);
        token.ThrowIfCancellationRequested();
        long before = Stopwatch.GetTimestamp();
        bool ok = Call(Search, request, handles, out uint n);
        double elapsed = Stopwatch.GetElapsedTime(before).TotalMilliseconds;
        return ok && n >= 4 && n % 4 == 0 && BinaryPrimitives.ReadUInt32LittleEndian(handles) != 0
            ? elapsed : null;
    }

    private bool Call(uint code, byte[] input, byte[] output, out uint written) =>
        DeviceIoControl(radio, code, input, (uint)input.Length, output, (uint)output.Length, out written, 0);

    private void Cancel() => CancelIoEx(radio, 0);

    public void Dispose()
    {
        if (radio.IsClosed) return;
        try
        {
            if (BinaryPrimitives.ReadUInt64LittleEndian(connection) != 0)
                Call(Disconnect, connection, [], out _);
        }
        finally { radio.Dispose(); }
    }

    // BLUETOOTH_DEVICE_INFO from bluetoothapis.h. Remaining timestamps
    // and name are not used, retained by the fixed structure size.
    [StructLayout(LayoutKind.Explicit, Size = 560)]
    private struct DeviceInfo
    {
        [FieldOffset(0)] public uint Size;
        [FieldOffset(8)] public ulong Address;
        [FieldOffset(20)] public int Connected;
        [FieldOffset(28)] public int Paired;
    }

    [DllImport("bthprops.cpl")]
    private static extern nint BluetoothFindFirstRadio(ref uint parameters, out SafeFileHandle radio);
    [DllImport("bthprops.cpl")]
    private static extern bool BluetoothFindNextRadio(nint find, out SafeFileHandle radio);
    [DllImport("bthprops.cpl")]
    private static extern bool BluetoothFindRadioClose(nint find);
    [DllImport("bthprops.cpl")]
    private static extern uint BluetoothGetDeviceInfo(SafeFileHandle radio, ref DeviceInfo info);
    [DllImport("kernel32.dll")]
    private static extern bool DeviceIoControl(SafeFileHandle radio, uint code, byte[] input,
        uint inputSize, [Out] byte[] output, uint outputSize, out uint written, nint overlapped);
    [DllImport("kernel32.dll")]
    private static extern bool CancelIoEx(SafeFileHandle radio, nint overlapped);
}
