namespace BTPlayer.Latency;

internal enum EstimateBasis { Waiting, Matching, AudioMatch, PeakMatch, RecentMatch }

internal readonly record struct OneWayEstimate(EstimateBasis Basis, double? RelayMs, int AgeSeconds = 0)
{
    public int? TotalMs(PlaybackBaseline baseline, LinkReading link = default) =>
        RelayMs is double relay && baseline.AdjustedMs(link) is double receiverMs
            ? RoundTotal(receiverMs + relay)
            : null;

    public static int RoundTotal(double ms) => (int)(Math.Round(ms / 5, MidpointRounding.AwayFromZero) * 5);
}

// Keep measuring the PC relay independently while waiting for a phone anchor.
internal sealed class OneWayTracker
{
    private double? relay;
    private double lastMatch;
    private EstimateBasis basis;

    public void Reset()
    {
        relay = null;
        basis = EstimateBasis.Waiting;
    }

    public void Observe(double now, double? audioMs, double? peakMs)
    {
        if (audioMs is >= 0 and <= 350)
        {
            basis = EstimateBasis.AudioMatch;
            relay = audioMs;
        }
        else if (peakMs is >= 0 and <= 350)
        {
            basis = EstimateBasis.PeakMatch;
            relay = peakMs;
        }
        else
        {
            if (relay != null) basis = EstimateBasis.RecentMatch;
            return;
        }
        lastMatch = now;
    }

    public OneWayEstimate Read(double now, bool outputActive, bool sourceActive, PlayerState? player)
    {
        if (!outputActive || player is PlayerState.Paused or PlayerState.Seeking)
        {
            Reset();
            return default;
        }

        if (relay != null && now - lastMatch <= 3600 && (sourceActive || player == PlayerState.Playing))
            return new(basis, relay, (int)((now - lastMatch) / 1000));

        Reset();
        return sourceActive || player == PlayerState.Playing
            ? new(EstimateBasis.Matching, null) : default;
    }
}
