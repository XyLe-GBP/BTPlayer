namespace BTPlayer.Latency;

// Three energy envelopes, without the waveform. The phone sends one 8 ms
// resolution snapshot. Slide it over the PC's 1 ms grid and reject ambiguous peaks.
internal sealed class MediaSignal(int rate)
{
    public const int BinMs = 8;
    public const int Bands = 3;
    public const int MaxBins = 64;
    private const int Capacity = 2400;
    public int SampleRate => rate;
    private readonly double lowGain = 1 - Math.Exp(-2 * Math.PI * 250 / rate);
    private readonly double highGain = 1 - Math.Exp(-2 * Math.PI * 1450 / rate);
    private readonly double[] totals = new double[(Capacity + 1) * Bands];
    private readonly byte[] levels = new byte[Capacity * Bands];
    private readonly double[] times = new double[Capacity];
    private readonly int[] contiguous = new int[Capacity];
    private readonly double[] scores = new double[Capacity];
    private int count, run, fraction;
    private double low, high, a, b, c, previousEnd;

    public void Clear()
    {
        count = 0;
        Break();
    }

    public void Break()
    {
        run = fraction = 0;
        low = high = a = b = c = previousEnd = 0;
    }

    public void Add(ReadOnlySpan<float> samples, int channels, double time)
    {
        if (Math.Abs(time - previousEnd) > 3) Break();
        int frames = samples.Length / channels;
        for (int i = 0; i < frames && count < Capacity; i++)
        {
            int p = i * channels;
            float x = channels == 1 ? samples[p] : (samples[p] + samples[p+1]) * .5f;
            if (!float.IsFinite(x)) x = 0;
            low += (x - low) * lowGain;
            high += (x - high) * highGain;
            a += low * low;
            b += (high - low) * (high - low);
            c += (x - high) * (x - high);
            fraction += 1000;
            if (fraction < rate) continue;
            fraction -= rate;
            int j = count * Bands;
            totals[j+3] = totals[j] + a;
            totals[j+4] = totals[j+1] + b;
            totals[j+5] = totals[j+2] + c;
            a = b = c = 0;
            times[count] = time + (i + 1) * 1000d / rate;
            contiguous[count++] = ++run;
            if (run < BinMs) continue;
            for (int band = 0; band < Bands; band++)
            {
                int k = j + Bands + band;
                double energy = (totals[k] - totals[k - BinMs * Bands]) * 1000 / (rate * BinMs);
                levels[j + band] = (byte)Math.Clamp(Math.Round(110 + 10 * Math.Log10(Math.Max(1e-11, energy))), 0, 110);
            }
        }
        previousEnd = time + frames * 1000d / rate;
    }

    // Take the same 8 ms bins locally on the A2DP sink, leaving room for
    // the render stream to catch up. Never straddle a discontinuity.
    public double? Snapshot(Span<byte> destination, double latestEnd)
    {
        if (destination.Length != MaxBins * Bands) throw new ArgumentException(nameof(destination));
        for (int end = count - 1; end >= MaxBins * BinMs - 1; end--)
        {
            if (times[end] > latestEnd || contiguous[end] < MaxBins * BinMs) continue;
            if (times[end] < latestEnd - 150) break;
            for (int i = 0; i < MaxBins; i++)
            {
                int offset = (end - (MaxBins - 1 - i) * BinMs) * Bands;
                levels.AsSpan(offset, Bands).CopyTo(destination[(i * Bands)..]);
            }
            return times[end];
        }
        return null;
    }

    // Compare local dB changes rather than absolute levels. Gain changes,
    // different sample rates and a constant channel EQ need not match.
    internal static int Contrast(ReadOnlySpan<byte> data, int index, int step)
        => Math.Clamp(2 * data[index] - data[index-step] - data[index+step], -24, 24);

    public double? Match(ReadOnlySpan<byte> reference, double from, double to, bool acoustic = false)
    {
        int n = reference.Length / Bands;
        if (n is < 20 or > MaxBins || reference.Length != n * Bands) return null;
        const int hop = BinMs * Bands;
        Span<int> changes = stackalloc int[MaxBins * Bands];
        double power = 0;
        int active = 0;
        for (int i = Bands; i < reference.Length - Bands; i++)
        {
            int d = Contrast(reference, i, Bands);
            changes[i] = d;
            power += d * d;
            if (Math.Abs(d) >= 3 && reference[i] >= 28) active++;
        }
        if (active < n / 3 || power < n * 10) return null;

        int best = -1;
        double peak = acoustic ? .52 : .66;
        for (int end = 0; end < count; end++)
        {
            scores[end] = 0;
            if (contiguous[end] < n * BinMs || times[end] < from || times[end] > to) continue;
            int j = (end - (n - 2) * BinMs) * Bands;
            double xy = 0, yy = 0;
            for (int i = Bands; i < reference.Length - Bands; i += Bands, j += hop)
            {
                for (int k = 0; k < Bands; k++)
                {
                    int y = Contrast(levels, j + k, hop);
                    xy += changes[i+k] * y;
                    yy += y * y;
                }
            }
            if (yy < n * 10) continue;
            double score = scores[end] = xy / Math.Sqrt(power * yy);
            if (score <= peak) continue;
            peak = score;
            best = end;
        }
        if (best < 0) return null;
        for (int i = 0; i < count; i++)
            if (Math.Abs(times[i] - times[best]) > 20 && scores[i] >= peak - .09) return null;
        return times[best];
    }
}
