using System.Runtime.InteropServices;
using static BTPlayer.WindowsAudio;

namespace BTPlayer.Latency;

// All WASAPI calls, including ReleaseBuffer and COM cleanup, run on the same
// dedicated thread. QPC timestamps refer to the first frame, not the UI callback.
internal sealed class ProbeCapture : IDisposable
{
    private readonly IMMDeviceEnumerator enumerator;
    private readonly int flow;
    private readonly bool specificInput;
    private readonly string endpoint;
    private readonly IAudioClient3? client;
    private readonly IAudioCaptureClient? capture;
    private readonly int channels;
    private readonly int sampleRate;
    internal string RouteKey => $"{endpoint}|{sampleRate}|{channels}";
    private readonly PacketClock clock = new();
    public bool Corrected => clock.Correction != 0;
    public AutoResetEvent Ready { get; } = new(false);
    private readonly float[] buffer = [];
    private readonly short[]? pcm;
    private readonly ProbeSignal? signal;
    private readonly MediaSignal? media;
    private bool started;

    public ProbeCapture(bool microphone, bool useMedia = false, string? sinkId = null)
    {
        specificInput = sinkId != null;
        flow = microphone || specificInput ? 1 : 0;
        enumerator = (IMMDeviceEnumerator)new MMDeviceEnumerator();
        try
        {
            IMMDevice device;
            if (sinkId != null) enumerator.GetDevice(sinkId, out device);
            else enumerator.GetDefaultAudioEndpoint(flow, 0, out device);
            try
            {
                device.GetId(out endpoint);
                client = device.Activate<IAudioClient3>();
            }
            finally { Marshal.ReleaseComObject(device); }

            client.GetMixFormat(out var format);
            try
            {
                int tag = (ushort)Marshal.ReadInt16(format);
                channels = Marshal.ReadInt16(format, 2);
                sampleRate = Marshal.ReadInt32(format, 4);
                int bits = Marshal.ReadInt16(format, 14);
                if (tag == 0xfffe && Marshal.ReadInt16(format, 16) >= 22)
                    tag = Marshal.ReadInt32(format, 24); // WAVEFORMATEXTENSIBLE.SubFormat
                bool isPcm = tag == 1 && bits == 16;
                if (channels is < 1 or > 32 || (!isPcm && !(tag == 3 && bits == 32)))
                    throw new NotSupportedException("Unsupported audio mix format.");
                if (sampleRate is < 8000 or > 768000) throw new NotSupportedException("Unsupported sample rate.");
                if (useMedia) media = new MediaSignal(sampleRate);
                else signal = new ProbeSignal(sampleRate);
                const uint loopback = 0x00020000, eventCallback = 0x00040000;
                client.Initialize(0, eventCallback | (flow == 1 ? 0 : loopback), 2_000_000, 0, format, 0);
                client.SetEventHandle(Ready.SafeWaitHandle.DangerousGetHandle());
                client.GetBufferSize(out uint frames);
                buffer = new float[checked(frames * channels)];
                if (isPcm) pcm = new short[buffer.Length];
            }
            finally { Marshal.FreeCoTaskMem(format); }

            var service = typeof(IAudioCaptureClient).GUID;
            client.GetService(ref service, out capture);
            client.Start();
            started = true;
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    public void BeginProbe(bool continuous = false)
    {
        if (!specificInput)
        {
            enumerator.GetDefaultAudioEndpoint(flow, 0, out var device);
            try
            {
                device.GetId(out string current);
                if (current != endpoint) throw new InvalidOperationException("Audio endpoint changed.");
            }
            finally { Marshal.ReleaseComObject(device); }
        }
        signal?.Clear();
        media?.Clear();
        clock.Reset();
        if (!continuous) Drain(discard: true);
    }

    public double? Snapshot(Span<byte> destination, double latestEnd) =>
        media!.Snapshot(destination, latestEnd - clock.Correction) + clock.Correction;

    public void Drain(bool discard = false, SoundOnset? onset = null)
    {
        const uint discontinuity = 1, silent = 2, timestampError = 4;
        while (true)
        {
            capture!.GetNextPacketSize(out var next);
            if (next == 0) return;
            capture.GetBuffer(out var data, out var frames, out var flags, out _, out var qpc);
            if (frames == 0) return;
            var observed = ProbeRunner.Now;
            int length = checked((int)frames * channels);
            try
            {
                if (discard || (flags & (silent | timestampError)) != 0 || qpc == 0 || data == 0)
                {
                    onset?.Break();
                    signal?.Break();
                    media?.Break();
                    continue;
                }
                if ((flags & discontinuity) != 0)
                {
                    onset?.Break();
                    signal?.Break();
                    media?.Break();
                }
                if (pcm == null)
                    Marshal.Copy(data, buffer, 0, length);
                else
                {
                    Marshal.Copy(data, pcm, 0, length);
                    for (int i = 0; i < length; i++) buffer[i] = pcm[i] / 32768f;
                }
            }
            finally { capture.ReleaseBuffer(frames); }
            clock.Observe(qpc / 10000d, frames * 1000d / sampleRate, observed);
            var samples = buffer.AsSpan(0, length);
            onset?.Add(samples, channels, sampleRate, qpc / 10000d + clock.Correction, observed);
            if (media != null) media.Add(samples, channels, qpc / 10000d);
            else signal!.Add(samples, channels, qpc / 10000d);
        }
    }

    public double? Detect(bool reverse, double sent)
    {
        double start = sent - clock.Correction;
        return signal!.Detect(reverse, start, start + 1500) + clock.Correction;
    }

    public double? Match(ReadOnlySpan<byte> levels, double from, double to) =>
        media!.Match(levels, from - clock.Correction, to - clock.Correction, flow == 1) + clock.Correction;

    public void Dispose()
    {
        if (started)
        {
            try { client!.Stop(); }
            catch (COMException) { }
            started = false;
        }
        if (capture != null) Marshal.ReleaseComObject(capture);
        if (client != null) Marshal.ReleaseComObject(client);
        Marshal.ReleaseComObject(enumerator);
        Ready.Dispose();
        signal?.Clear();
        Array.Clear(buffer);
        if (pcm != null) Array.Clear(pcm);
    }
}
