namespace BTPlayer.Latency;

internal enum LinkStatus { Idle, Off, Sampling, Live, Unavailable }

internal readonly record struct LinkReading(LinkStatus Status, double? RoundTripMs = null,
    double? OneWayMs = null, int Samples = 0);

// SDP and A2DP use different L2CAP channels on the same BR/EDR link.
// Host scheduling and the remote service contribute to this proxy too.
internal sealed class LinkHistory
{
    private readonly double[] samples = new double[3];
    private int count;
    public LinkReading? Add(double? elapsed)
    {
        // Reject local-cache-like results and long stalls/timeouts. A single
        // large response inside this range cannot drive the rolling median.
        if (elapsed is not (>= 1 and <= 250)) return null;
        samples[count++ % samples.Length] = elapsed.Value;
        if (count < 3) return new(LinkStatus.Sampling, elapsed, Samples: count);
        Span<double> sorted = stackalloc double[3];
        samples.CopyTo(sorted);
        sorted.Sort();
        double proxy = sorted[1] / 2;
        return new(LinkStatus.Live, elapsed, proxy, 3);
    }
}

// The capture thread only updates demand and reads an immutable snapshot.
// A slow Bluetooth query must not delay WASAPI, the UI, or the next buffer.
internal sealed class ClassicLinkMonitor
{
    private sealed record Snapshot(int Generation, double Time, LinkReading Value);
    private volatile Snapshot? latest;
    private volatile bool enabled = true;
    private volatile bool playing;
    private int generation;

    public bool Enabled
    {
        get => enabled;
        set
        {
            if (enabled == value) return;
            enabled = value;
            Interlocked.Increment(ref generation);
        }
    }

    public LinkReading Read(bool active, double now)
    {
        if (playing != active)
        {
            playing = active;
            Interlocked.Increment(ref generation);
        }
        if (!enabled) return new(LinkStatus.Off);
        if (!playing) return default;
        var sample = latest;
        if (sample == null || sample.Generation != Volatile.Read(ref generation))
            return new(LinkStatus.Sampling);
        return now - sample.Time > 3600 ? new(LinkStatus.Unavailable) : sample.Value;
    }

    private bool Requested(int epoch) => enabled && playing && epoch == Volatile.Read(ref generation);

    public async Task RunAsync(string sourceId, CancellationToken token)
    {
        try
        {
            while (!token.IsCancellationRequested)
            {
                int epoch = Volatile.Read(ref generation);
                if (!Requested(epoch))
                {
                    await Task.Delay(250, token).ConfigureAwait(false);
                    continue;
                }
                try
                {
                    await SampleAsync(sourceId, epoch, token).ConfigureAwait(false);
                }
                catch (Exception) when (!token.IsCancellationRequested)
                {
                    // Unsupported adapter, busy service or disconnected link.
                }
                if (!Requested(epoch) || token.IsCancellationRequested) continue;
                latest = new(epoch, ProbeRunner.Now, new(LinkStatus.Unavailable));
                // Avoid a loop of channel setup attempts when unavailable.
                for (int i = 0; i < 30 && Requested(epoch); i++)
                    await Task.Delay(500, token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
    }

    private async Task SampleAsync(string sourceId, int epoch, CancellationToken token)
    {
        using var channel = ClassicSdp.Open(sourceId, token);
        if (channel == null) return;
        var history = new LinkHistory();
        while (Requested(epoch))
        {
            double sent = ProbeRunner.Now;
            var sample = history.Add(channel.Measure(token));
            if (!sample.HasValue) return;
            latest = new(epoch, ProbeRunner.Now, sample.Value);
            // At most one small AudioSource request per 1.2 s. Do not
            // issue catch-up requests after a delayed response.
            int wait = (int)Math.Max(1000, 1200 - (ProbeRunner.Now - sent));
            await Task.Delay(wait, token).ConfigureAwait(false);
        }
    }
}
