using System.Runtime.InteropServices;
using static BTPlayer.WindowsAudio;

namespace BTPlayer;

internal readonly record struct OutputPeriod(uint Frames, uint SampleRate)
{
    public double Milliseconds => Frames * 1000d / SampleRate;
}

// Read the shared engine's current period without initializing a stream or
// requesting a different audio format. Owned by a single background poller.
internal sealed class OutputPeriodReader : IDisposable
{
    private IMMDeviceEnumerator? enumerator;
    private IAudioClient3? client;
    private string? deviceId;

    public OutputPeriod? Read()
    {
        try
        {
            enumerator ??= (IMMDeviceEnumerator)new MMDeviceEnumerator();
            enumerator.GetDefaultAudioEndpoint(0, 0, out var device); // eRender, eConsole
            try
            {
                device.GetId(out var id);
                if (client == null || id != deviceId)
                {
                    ReleaseClient();
                    client = device.Activate<IAudioClient3>();
                    deviceId = id;
                }
            }
            finally { Marshal.ReleaseComObject(device); }

            client.GetCurrentSharedModeEnginePeriod(out var format, out uint frames);
            try
            {
                // WAVEFORMATEX.nSamplesPerSec follows two WORDs.
                int rate = format == 0 ? 0 : Marshal.ReadInt32(format, 4);
                return rate > 0 && frames > 0 ? new OutputPeriod(frames, (uint)rate) : null;
            }
            finally { Marshal.FreeCoTaskMem(format); }
        }
        catch (Exception ex) when (ex is COMException or InvalidCastException or InvalidOperationException
                                  or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            // The endpoint or the Windows audio service can disappear between calls.
            // Discard the stale client and try the current default on the next tick.
            Dispose();
            return null;
        }
    }

    private void ReleaseClient()
    {
        if (client != null) Marshal.ReleaseComObject(client);
        client = null;
        deviceId = null;
    }

    public void Dispose()
    {
        ReleaseClient();
        if (enumerator != null) Marshal.ReleaseComObject(enumerator);
        enumerator = null;
    }
}
