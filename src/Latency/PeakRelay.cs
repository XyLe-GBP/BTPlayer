using System.Runtime.InteropServices;
using static BTPlayer.WindowsAudio;

namespace BTPlayer.Latency;

// Some Windows A2DP endpoints cannot be opened as a second WASAPI stream.
// In this case the two endpoint meters can still expose the preceding device
// period's peak. This lower resolution path never opens a default input.
internal sealed class PeakRelay : IDisposable
{
    private readonly IAudioMeterInformation input;
    private readonly IAudioMeterInformation output;
    private readonly PeakEnvelope envelope = new();
    private double lastSample;
    public SoundOnset InputOnset { get; } = new(ProbeRunner.Now);
    public double LastSound => InputOnset.LastSound;
    public double LastOutput { get; private set; } = double.NegativeInfinity;

    public PeakRelay(string sinkId)
    {
        var enumerator = (IMMDeviceEnumerator)new MMDeviceEnumerator();
        try
        {
            enumerator.GetDevice(sinkId, out var sink);
            try { input = sink.Activate<IAudioMeterInformation>(); }
            finally { Marshal.ReleaseComObject(sink); }
            try
            {
                enumerator.GetDefaultAudioEndpoint(0, 0, out var render);
                try { output = render.Activate<IAudioMeterInformation>(); }
                finally { Marshal.ReleaseComObject(render); }
            }
            catch
            {
                Marshal.ReleaseComObject(input);
                throw;
            }
        }
        finally { Marshal.ReleaseComObject(enumerator); }
    }

    public void Poll(double now)
    {
        if (now - lastSample < 6) return;
        lastSample = now;
        input.GetPeakValue(out float a);
        output.GetPeakValue(out float b);
        InputOnset.AddPeak(a, now);
        if (b > .001f) LastOutput = now;
        envelope.Add(now, a, b);
    }

    public double? EndWindow()
    {
        var result = envelope.Match();
        envelope.Clear();
        return result;
    }

    public void Dispose()
    {
        Marshal.ReleaseComObject(input);
        Marshal.ReleaseComObject(output);
    }
}

internal sealed class PeakEnvelope
{
    private readonly double[] times = new double[240];
    private readonly double[] source = new double[240];
    private readonly double[] render = new double[240];
    private int count;

    public void Clear() => count = 0;

    public void Add(double ms, float input, float output)
    {
        if (count != 0 && ms - times[count - 1] is <= 0 or > 45) Clear();
        if (count == times.Length) return;
        times[count] = ms;
        source[count] = Decibels(input);
        render[count++] = Decibels(output);
    }

    private static double Decibels(float peak) =>
        float.IsFinite(peak) && peak > .001f ? 20 * Math.Log10(peak) : -60;

    // Correlate changes in level, using actual observation times so that
    // delayed wake-ups do not silently compress the time axis.
    public double? Match()
    {
        if (count < 60 || times[count-1] - times[0] < 800) return null;
        Span<double> scores = stackalloc double[38];
        int best = -1;
        double max = .72;
        for (int k = 0; k < scores.Length; k++)
        {
            int lag = (k - 2) * 10;
            double xx = 0, yy = 0, xy = 0;
            int pairs = 0, changes = 0;
            for (int i = 2, j = 2; i < count; i++)
            {
                double target = times[i] + lag;
                while (j + 1 < count && times[j+1] - target <= target - times[j]) j++;
                if (Math.Abs(times[j] - target) > 6 || Math.Abs(times[j-2] - times[i-2] - lag) > 6) continue;
                double x = Math.Clamp(source[i] - source[i-2], -12, 12);
                double y = Math.Clamp(render[j] - render[j-2], -12, 12);
                xx += x*x;
                yy += y*y;
                xy += x*y;
                pairs++;
                if (Math.Abs(x) >= 1.5 && Math.Abs(y) >= 1.5) changes++;
            }
            double score = scores[k] = pairs >= 45 && changes >= 12 && xx > pairs && yy > pairs
                ? xy / Math.Sqrt(xx * yy) : 0;
            if (score <= max) continue;
            best = k;
            max = score;
        }
        if (best < 2) return null;
        for (int i = 0; i < scores.Length; i++)
            if (Math.Abs(i - best) > 2 && scores[i] >= max - .12) return null;
        return (best - 2) * 10;
    }
}
