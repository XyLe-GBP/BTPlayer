using System.Runtime.InteropServices;

namespace BTPlayer;

internal static class WindowsAudio
{
    // Minimal WASAPI projection in Windows SDK vtable order. Unused slots
    // are included up to the last method called on each interface.
    [ComImport, Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")]
    internal class MMDeviceEnumerator { }

    [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IMMDeviceEnumerator
    {
        void EnumAudioEndpoints(int flow, uint stateMask, out nint devices);
        void GetDefaultAudioEndpoint(int flow, int role, out IMMDevice device);
        void GetDevice([MarshalAs(UnmanagedType.LPWStr)] string id, out IMMDevice device);
    }

    [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IMMDevice
    {
        void Activate(ref Guid iid, uint context, nint parameters, [MarshalAs(UnmanagedType.IUnknown)] out object client);
        void OpenPropertyStore(uint access, out nint properties);
        void GetId([MarshalAs(UnmanagedType.LPWStr)] out string id);
    }

    internal static T Activate<T>(this IMMDevice device) where T : class
    {
        var iid = typeof(T).GUID;
        const uint clsctxAll = 23;
        device.Activate(ref iid, clsctxAll, 0, out object client);
        return (T)client;
    }

    [ComImport, Guid("C02216F6-8C67-4B5B-9D00-D008E73E0064"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IAudioMeterInformation
    {
        void GetPeakValue(out float peak);
    }

    // Check the default mix only while an initial compatibility action is
    // pending. Reading peak levels does not open a recording stream.
    internal static bool RemainedQuiet(TimeSpan delay, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var enumerator = (IMMDeviceEnumerator)new MMDeviceEnumerator();
        try
        {
            enumerator.GetDefaultAudioEndpoint(0, 0, out var device);
            try
            {
                var meter = device.Activate<IAudioMeterInformation>();
                try
                {
                    var clock = System.Diagnostics.Stopwatch.StartNew();
                    do
                    {
                        token.ThrowIfCancellationRequested();
                        meter.GetPeakValue(out float peak);
                        if (!float.IsFinite(peak) || peak > 0.0001f) return false;
                        var left = delay - clock.Elapsed;
                        if (left <= TimeSpan.Zero) return true;
                        token.WaitHandle.WaitOne((int)Math.Clamp(Math.Ceiling(left.TotalMilliseconds), 1, 60));
                    } while (true);
                }
                finally { Marshal.ReleaseComObject(meter); }
            }
            finally { Marshal.ReleaseComObject(device); }
        }
        finally { Marshal.ReleaseComObject(enumerator); }
    }

    [ComImport, Guid("7ED4EE07-8E67-4CD4-8C1A-2B7A5987AD42"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IAudioClient3
    {
        void Initialize(int mode, uint flags, long duration, long period, nint format, nint session);
        void GetBufferSize(out uint frames);
        void GetStreamLatency(out long latency);
        void GetCurrentPadding(out uint frames);
        void IsFormatSupported(int mode, nint format, out nint closest);
        void GetMixFormat(out nint format);
        void GetDevicePeriod(out long normal, out long minimum);
        void Start();
        void Stop();
        void Reset();
        void SetEventHandle(nint handle);
        void GetService(ref Guid iid, out IAudioCaptureClient service);
        void IsOffloadCapable(int category, out int capable);
        void SetClientProperties(nint properties);
        void GetBufferSizeLimits(nint format, int eventDriven, out long minimum, out long maximum);
        void GetSharedModeEnginePeriod(nint format, out uint normal, out uint step, out uint min, out uint max);
        void GetCurrentSharedModeEnginePeriod(out nint format, out uint frames);
    }

    [ComImport, Guid("C8ADBD64-E71E-48A0-A4DE-185C395CD317"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IAudioCaptureClient
    {
        void GetBuffer(out nint data, out uint frames, out uint flags, out ulong position, out ulong qpc100ns);
        void ReleaseBuffer(uint frames);
        void GetNextPacketSize(out uint frames);
    }
}
