using System.Numerics;

namespace BTPlayer.Latency;

// A 40 ms sweep alternates direction so a late echo of the last probe cannot
// satisfy the next one. The sender uses the same phase and envelope.
internal sealed class ProbeSignal
{
    private readonly int rate;
    private readonly int stride;
    private readonly float[] samples;
    private readonly double[] timestamps;
    private readonly int[] contiguous;
    private readonly float[][] references;
    private int count;
    private int skip;
    private int run;
    private double end;

    public ProbeSignal(int sampleRate)
    {
        if (sampleRate is < 8000 or > 768000) throw new ArgumentOutOfRangeException(nameof(sampleRate));
        rate = sampleRate;
        stride = Math.Max(1, rate / 12000);
        samples = new float[2 * rate / stride];
        timestamps = new double[samples.Length];
        contiguous = new int[samples.Length];
        references = [Reference(false), Reference(true)];
    }

    private float[] Reference(bool reverse)
    {
        var result = new float[(int)(rate * 0.040 / stride)];
        for (int i = 0; i < result.Length; i++)
        {
            double t = (double)i * stride / rate;
            double phase = reverse ? 3300 * t - 30000 * t * t : 900 * t + 30000 * t * t;
            double fade = Math.Min(1, Math.Min(t, 0.040 - t) / 0.003);
            result[i] = (float)(fade * Math.Sin(2 * Math.PI * phase));
        }
        return result;
    }

    public void Clear()
    {
        Array.Clear(samples, 0, count);
        count = 0;
        Break();
    }

    public void Break()
    {
        skip = run = 0;
        end = 0;
    }

    public void Add(ReadOnlySpan<float> interleaved, int channels, double firstMs)
    {
        if (Math.Abs(firstMs - end) > 3) Break();
        int frames = interleaved.Length / channels;
        int frame = skip;
        for (; frame < frames && count < samples.Length; frame += stride)
        {
            int i = frame * channels;
            // The probe is mono, mapped to the front channels on surround outputs.
            float x = interleaved[i];
            if (channels > 1) x = (x + interleaved[i + 1]) * 0.5f;
            samples[count] = float.IsFinite(x) ? Math.Clamp(x, -1, 1) : 0;
            timestamps[count] = firstMs + frame * 1000d / rate;
            contiguous[count++] = ++run;
        }
        skip = frame - frames;
        end = firstMs + frames * 1000d / rate;
    }

    // Normalized correlation rejects silence, arbitrary clicks and unrelated audio.
    public double? Detect(bool reverse, double startMs, double endMs)
    {
        var pattern = references[reverse ? 1 : 0];
        int length = pattern.Length;
        double power = Dot(pattern, pattern);
        double energy = 0;
        double best = 0.38;
        double? arrival = null;
        for (int i = 0; i < count; ++i)
        {
            energy += (double)samples[i] * samples[i];
            if (i >= length) energy -= (double)samples[i - length] * samples[i - length];
            if (contiguous[i] < length || energy < 1e-10 * length) continue;
            int first = i - length + 1;
            if (timestamps[first] < startMs || timestamps[first] > endMs) continue;
            double correlation = Math.Abs(Dot(samples.AsSpan(first, length), pattern)) / Math.Sqrt(energy * power);
            if (correlation > best)
            {
                best = correlation;
                arrival = timestamps[first];
            }
        }
        return arrival;
    }

    private static float Dot(ReadOnlySpan<float> x, ReadOnlySpan<float> y)
    {
        int i = 0;
        var sum = Vector<float>.Zero;
        for (; i <= x.Length - Vector<float>.Count; i += Vector<float>.Count)
            sum += new Vector<float>(x[i..]) * new Vector<float>(y[i..]);
        float result = Vector.Sum(sum);
        for (; i < x.Length; i++) result += x[i] * y[i];
        return result;
    }
}

// On some render drivers the packet's QPC is seconds ahead of the PC clock.
// Use the earliest observed delivery of a packet's last frame as the reference
// for that probe. Later wake-ups and a backlog can only add to this difference.
internal sealed class PacketClock
{
    private double earliest = double.PositiveInfinity;
    public void Reset() => earliest = double.PositiveInfinity;

    public void Observe(double firstMs, double durationMs, double observedMs) =>
        earliest = Math.Min(earliest, observedMs - firstMs - durationMs);

    public double Correction => double.IsFinite(earliest) && (earliest < -50 || earliest > 100) ? earliest : 0;
}

internal readonly record struct ProbeResult(double? OutputMs, double? MicrophoneMs, double UncertaintyMs,
    bool Corrected = false, bool WaitingForMedia = false)
{
    public static ProbeResult Measure(double sent, double ack, double? output, double? microphone)
    {
        // The phone calls source.start() after receiving the command and before
        // sending its acknowledgement. Both boundaries are on the PC's QPC clock.
        double half = (ack - sent) / 2;
        double start = sent + half;
        if (half is < 0 or > 30 || output is not double arrival || arrival <= ack || arrival - start > 1450)
            return new(null, null, half);
        // Acoustic mode also requires the probe on the PC render endpoint.
        double? acoustic = microphone is double mic && mic > ack && mic - arrival is >= -20 and <= 250
            ? mic - start : null;
        return new(arrival - start, acoustic, half);
    }
}
