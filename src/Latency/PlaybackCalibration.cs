namespace BTPlayer.Latency;

internal enum CalibrationSource { Waiting, TrackStart, Resume, LocalReference, History }

internal readonly record struct PlaybackBaseline(CalibrationSource Source, double? ReceiveMs,
    double? LinkAtStartMs, int AgeSeconds, bool HasPosition)
{
    // Transport is already present in the observed onset. Only the change
    // since this particular anchor may be applied, never another full RTT.
    public double? AdjustedMs(LinkReading link)
    {
        if (ReceiveMs is not double measured) return null;
        if (link.Status != LinkStatus.Live || link.OneWayMs is not double current ||
            LinkAtStartMs is not double initial) return measured;
        return Math.Max(current, measured + current - initial);
    }
}

// All times below are PC monotonic milliseconds. PlaybackInfo is the player's
// media timeline at the instant of a notification, not a codec timestamp.
// A clock alone has an arbitrary origin. Require a corresponding sound edge
// on the selected A2DP input and independent input/output correlation.
internal sealed class PlaybackCalibration
{
    private const double MaxPositionAgeMs = 2000;
    private const double MaxOnsetDelayMs = 900;
    private const double MaxLearnedAgeMs = 600000;
    private PlayerState? state;
    private PlaybackNotice? previous;
    public PlaybackNotice? Timeline => previous;
    public int Revision { get; private set; }
    private double lastEvent = double.NegativeInfinity;
    private double pausedAt;
    private double? pausedPosition;
    private CalibrationSource source;
    private double origin, startPosition, speed;
    private double? inputEdge, receive, linkAtEdge;
    private double lastOrigin;
    private int refinements;
    private readonly double[] origins = new double[3];

    public void Reset()
    {
        Revision++;
        state = null;
        previous = null;
        pausedPosition = null;
        ClearAnchor();
    }

    private void ClearAnchor()
    {
        source = CalibrationSource.Waiting;
        receive = inputEdge = linkAtEdge = null;
        refinements = 0;
    }

    private void Begin(PlaybackNotice info, double position, CalibrationSource kind)
    {
        Revision++;
        ClearAnchor();
        source = kind;
        speed = info.Rate;
        startPosition = position;
        origin = lastOrigin = info.When - (info.PositionMs!.Value - position) / speed;
        origins[refinements++] = origin;
    }

    public void Update(PlaybackNotice notice)
    {
        if (notice.State is PlayerState.PlayRequested or PlayerState.PlayAccepted or PlayerState.PlayRejected ||
            notice.When <= lastEvent) return;
        lastEvent = notice.When;
        if (notice.State == PlayerState.Paused)
        {
            Revision++;
            if (state != PlayerState.Paused)
            {
                pausedAt = notice.When;
                pausedPosition = null;
            }
            pausedPosition = notice.PositionMs ?? pausedPosition;
            previous = null;
            ClearAnchor();
            state = notice.State;
            return;
        }
        if (notice.State != PlayerState.Playing)
        {
            Reset();
            return;
        }
        state = PlayerState.Playing;
        // Truncated updates can be followed by an extended attribute read.
        if (notice.PositionMs is not double position || notice.Rate is not (>= .1 and <= 8)) return;
        double? expected = previous is { } last
            ? last.PositionMs + (notice.When - last.When) * last.Rate : null;
        bool restart = expected == null || expected - position > 2000;
        if (pausedPosition is double paused && notice.When - pausedAt >= 350 &&
            position >= paused && (position - paused) / notice.Rate <= MaxPositionAgeMs)
        {
            Begin(notice, paused, CalibrationSource.Resume);
        }
        else if (restart && position / notice.Rate <= MaxPositionAgeMs)
        {
            Begin(notice, 0, CalibrationSource.TrackStart);
        }
        else if (previous is { } earlier && (Math.Abs(earlier.Rate - notice.Rate) > .001 ||
            Math.Abs(position - expected!.Value) / notice.Rate > 350))
        {
            // A seek, unannounced stall or speed change breaks the mapping.
            Revision++;
            ClearAnchor();
        }
        else if (source != CalibrationSource.Waiting)
        {
            // Repeated position reports can refine the timeline zero, but
            // cannot certify a new onset or extend the age of the last one.
            double zero = notice.When - (position - startPosition) / speed;
            if (Math.Abs(zero - origin) <= 80)
            {
                origins[refinements++ % 3] = zero;
                if (refinements >= 3)
                {
                    Span<double> ordered = stackalloc double[3];
                    origins.CopyTo(ordered);
                    ordered.Sort();
                    lastOrigin = ordered[1];
                }
            }
        }
        previous = notice;
        pausedPosition = null;
    }

    public PlaybackBaseline Read(double now, double? sinkStart, double? outputStart,
        double? matchedInputEnd, OneWayEstimate relay, LinkReading link)
    {
        if (source != CalibrationSource.Waiting && receive == null && now - origin > 5000) ClearAnchor();
        if (source == CalibrationSource.Waiting)
            return new(CalibrationSource.Waiting, null, null, 0, previous != null);

        if (inputEdge == null && sinkStart is double edge && edge <= now &&
            edge - origin is >= 10 and <= MaxOnsetDelayMs)
        {
            inputEdge = edge;
            if (link.Status == LinkStatus.Live) linkAtEdge = link.OneWayMs;
        }

        if (receive == null && inputEdge is double start && matchedInputEnd >= start + 512 &&
            now - matchedInputEnd is >= 0 and <= 1800 &&
            relay.Basis is EstimateBasis.AudioMatch or EstimateBasis.PeakMatch &&
            relay.RelayMs is double local)
        {
            // The matching window must actually follow this onset. Require
            // agreement with a distinct render onset when one is visible.
            bool conflict = outputStart is double output && output >= start - 15 &&
                output <= start + 400 && Math.Abs(output - start - local) > 60;
            if (!conflict) receive = start - origin;
            else ClearAnchor();
        }

        if (inputEdge is double first && receive.HasValue)
        {
            if (now - first <= MaxLearnedAgeMs)
            {
                if (link.Status == LinkStatus.Live && now - first <= 6000) linkAtEdge ??= link.OneWayMs;
                double refined = first - lastOrigin;
                double ms = refined is >= 10 and <= MaxOnsetDelayMs ? refined : receive.Value;
                return new(source, ms, linkAtEdge, (int)((now - first) / 1000), true);
            }
            ClearAnchor();
        }

        return new(source, null, null, 0, previous != null);
    }
}
