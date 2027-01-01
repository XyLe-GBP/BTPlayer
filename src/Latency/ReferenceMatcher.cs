namespace BTPlayer.Latency;

// One outstanding decode at most. A file change, seek, gapless restart or
// disconnect invalidates even work that has already left the audio thread.
internal sealed class ReferenceMatcher(CancellationToken token)
{
    private readonly record struct Window(int Version, double At, double Position, double? Link,
        ReferenceHit Hit, bool OutputOnly);
    private Task<Window>? pending;
    private readonly ReferenceAudio.Scratch scratch = new();
    private Window? previous;
    private Window? confirmed;
    private string[] files = [];
    private int revision, version;
    private bool audible;
    public ReferenceState State { get; private set; }

    public void Update(string[] selection, PlaybackCalibration calibration, double now, bool playing = true)
    {
        if (selection != files || revision != calibration.Revision || audible && !playing)
        {
            version++;
            previous = confirmed = null;
            files = selection;
            revision = calibration.Revision;
            State = files.Length == 0 ? ReferenceState.Off : ReferenceState.Listening;
        }
        audible = playing;

        if (pending is { IsCompleted: true } task)
        {
            pending = null;
            if (task.IsCompletedSuccessfully)
            {
                var result = task.Result;
                if (result.Version == version && now - result.At <= 3000 &&
                    Position(calibration.Timeline, result.At) is double predicted &&
                    Math.Abs(predicted - result.Position) <= 35)
                    Accept(result.At, result.Link, result.Hit, result.OutputOnly);
            }
        }
        if ((State == ReferenceState.Matched && (confirmed == null || now - confirmed.Value.At > 3600)) ||
            (State == ReferenceState.Confirming && (previous == null || now - previous.Value.At > 3000)))
            State = ReferenceState.Listening;
    }

    internal static double? Position(PlaybackNotice? info, double at) =>
        info is { State: PlayerState.Playing, PositionMs: double position, Rate: 1 } notice &&
        at - notice.When is >= -1000 and <= 12000 ? position + at - notice.When : null;

    public void Submit(PlaybackNotice? info, ReadOnlySpan<byte> levels, double at, LinkReading link,
        bool outputOnly = false)
    {
        if (!audible || files.Length == 0 || pending != null || token.IsCancellationRequested) return;
        if (Position(info, at) is not double position)
        {
            State = info is { Rate: not 1 } ? ReferenceState.UnsupportedSpeed : ReferenceState.Listening;
            return;
        }
        var selected = files;
        var copy = levels.ToArray();
        int id = version;
        double? radio = link.Status == LinkStatus.Live ? link.OneWayMs : null;
        pending = Task.Run(() => new Window(id, at, position, radio,
            ReferenceAudio.Find(selected, copy, position, token, outputOnly, scratch), outputOnly), token);
    }

    internal void Accept(double at, double? link, ReferenceHit hit, bool outputOnly = false)
    {
        if (hit.State != ReferenceState.Matched)
        {
            State = hit.State;
            previous = null;
            return;
        }
        var current = new Window(version, at, 0, link, hit, outputOnly);
        if (previous is { } first && at - first.At is >= 512 and <= 3000 &&
            first.OutputOnly == outputOnly && first.Hit.File == hit.File &&
            Math.Abs(hit.DelayMs - first.Hit.DelayMs) <= 35)
        {
            confirmed = current;
            State = ReferenceState.Matched;
        }
        else State = ReferenceState.Confirming;
        previous = current;
    }

    public PlaybackBaseline? Read(double now)
    {
        if (confirmed is not { OutputOnly: false } match || now - match.At is < 0 or > 3600) return null;
        return new(CalibrationSource.LocalReference, match.Hit.DelayMs, match.Link,
            (int)((now - match.At) / 1000), true);
    }

    // Already covers phone to render mix. Never treat it as an input
    // baseline or add a relay/link term on top of this interval.
    public RenderMatch? ReadOutput(double now)
    {
        if (confirmed is not { OutputOnly: true } match || now - match.At is < 0 or > 3600) return null;
        return new(OneWayEstimate.RoundTotal(match.Hit.DelayMs), (int)((now - match.At) / 1000));
    }
}

internal readonly record struct RenderMatch(int TotalMs, int AgeSeconds);
