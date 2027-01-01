namespace BTPlayer.Latency;

// Require a quiet lead-in and sustained audio. Keep this independent of
// the periodic fingerprint windows, including at their boundaries.
internal sealed class SoundOnset(double started)
{
    private double lastLoud = started;
    private double? candidate;
    private double previousEnd;
    public double? Latest { get; private set; }
    public double LastPacket { get; private set; }
    public double LastSound { get; private set; } = double.NegativeInfinity;

    // The meter reports one peak per device period. This coarser fallback
    // still requires a quiet lead-in and several consecutive active polls.
    public void AddPeak(float peak, double time)
    {
        if (time - LastPacket is <= 0 or > 45) candidate = null;
        LastPacket = time;
        if (!(peak > .001f))
        {
            candidate = null;
            return;
        }
        if (time - lastLoud >= 350) candidate = time;
        lastLoud = LastSound = time;
        if (candidate is double first && time - first >= 30)
        {
            Latest = first;
            candidate = null;
        }
    }

    public void Break()
    {
        candidate = null;
        previousEnd = 0;
    }

    public void Add(ReadOnlySpan<float> samples, int channels, int rate, double time, double observed)
    {
        LastPacket = observed;
        if (Math.Abs(time - previousEnd) > 4) Break();
        int frames = samples.Length / channels;
        int step = rate / 500;
        for (int i = 0; i < frames; i += step)
        {
            int stop = Math.Min(i + step, frames);
            double power = 0;
            for (int j = i * channels; j < stop * channels; j += channels)
            {
                float left = samples[j], right = channels > 1 ? samples[j + 1] : left;
                power += Math.Max(left * left, right * right);
            }
            double start = time + i * 1000d / rate;
            double end = time + stop * 1000d / rate;
            if (!(power > (stop - i) * .000001))
            {
                if (start - lastLoud > 5) candidate = null;
                continue;
            }
            LastSound = observed;
            if (start - lastLoud >= 350) candidate = start;
            else if (start - lastLoud > 6) candidate = null;
            lastLoud = end;
            if (candidate is double first && end - first >= 24)
            {
                Latest = first;
                candidate = null;
            }
        }
        previousEnd = time + frames * 1000d / rate;
    }
}

internal readonly record struct DirectReading(double? ResponseMs, double? LocalMs, int? AgeSeconds,
    PlayerState? State, bool HasSink, bool Checking, bool Corrected, double? RoundTripMs, bool CanRequest)
{
    public OneWayEstimate Estimate { get; init; }
    public LinkReading Link { get; init; }
    public PlaybackBaseline Baseline { get; init; }
    public ReferenceState Reference { get; init; }
    public RenderMatch? Render { get; init; }
}

internal sealed class DirectTiming
{
    private PlayerState? state;
    private double lastStateTime = double.NegativeInfinity;
    private double? pending, response, measured;
    private double? requested;
    private bool accepted;
    private bool renderOnly;
    private bool responseCorrected;

    public void Update(PlayerState value, double time)
    {
        if (value == PlayerState.PlayRequested)
        {
            requested = state == PlayerState.Paused && time - lastStateTime >= 350 ? time : null;
            accepted = false;
            return;
        }
        if (value is PlayerState.PlayAccepted or PlayerState.PlayRejected)
        {
            if (value == PlayerState.PlayRejected) requested = null;
            accepted = value == PlayerState.PlayAccepted;
            return;
        }
        if (time <= lastStateTime || state == value) return;
        pending = value == PlayerState.Playing && state == PlayerState.Paused && time - lastStateTime >= 350
            ? time : null;
        response = measured = null;
        if (pending == null || time - requested > 1500) requested = null;
        state = value;
        lastStateTime = time;
    }

    // This interval starts at BLE notification reception on the PC, not at
    // source encoding. Do not extrapolate it through the rest of a track.
    public DirectReading Read(double now, double? outputStart, double? sinkStart, double? localMs,
        bool hasSink, bool corrected)
    {
        if (measured == null && now - requested > 1550) requested = null;
        if (pending is double notice)
        {
            double origin = requested ?? notice;
            if (outputStart is double end && end > origin && end - origin <= 1500 && end <= now &&
                (hasSink ? sinkStart is double start && start > origin - 80 && end - start is >= -10 and <= 350
                    : now - end >= 150))
            {
                renderOnly = !hasSink;
                responseCorrected = corrected;
                measured = end;
                response = end > notice ? end - notice : null;
                pending = null;
            }
            else if (now - notice > 1550) pending = null;
        }
        if (measured is double at && now - at > 30000) measured = response = requested = null;
        return new(response, localMs, (int?)((now - measured) / 1000), state, hasSink && (measured == null || !renderOnly),
            pending != null, corrected || (measured != null && responseCorrected), accepted ? measured - requested : null,
            state == PlayerState.Paused && now - lastStateTime >= 1000 && requested == null);
    }
}
