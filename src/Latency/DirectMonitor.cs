using System.Collections.Concurrent;

namespace BTPlayer.Latency;

internal sealed class DirectMonitor
{
    private readonly ConcurrentQueue<PlaybackNotice> changes = new();
    private readonly ApplePlayback playback;
    private readonly ClassicLinkMonitor link = new();
    private volatile string[] files = [];
    public string[] ReferenceFiles { set => files = value; }
    public bool RememberRoute { get; init; } = true;
    public bool ObserveLink { get => link.Enabled; set => link.Enabled = value; }

    public DirectMonitor() => playback = new(changes.Enqueue);
    public bool CanPlay => playback.CanPlay;
    public Task<bool> PlayAsync(CancellationToken token) => playback.PlayAsync(token);

    internal async Task RunAsync(string sourceId, Action<DirectReading> report, CancellationToken token)
    {
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(token);
        var listener = playback.ListenAsync(sourceId, lifetime.Token);
        var sampling = Task.Run(() => link.RunAsync(sourceId, lifetime.Token));
        RouteHistory? history = null;
        try
        {
            if (RememberRoute) history = await Task.Run(() => RouteHistory.Load(), token);
            await Task.Factory.StartNew(() => Capture(sourceId, report, history, lifetime.Token),
                token, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        }
        finally
        {
            lifetime.Cancel();
            await Task.WhenAll(listener, sampling, Task.Run(() => history?.Save()));
        }
    }

    private static ProbeCapture? TryOpenSink(string sourceId, out string? id)
    {
        id = null;
        try
        {
            id = IPhoneSource.FindSink(sourceId);
            return id == null ? null : new ProbeCapture(false, useMedia: true, sinkId: id);
        }
        catch (Exception) { return null; } // Hidden or exclusive endpoint. No default input fallback.
    }

    private void Capture(string sourceId, Action<DirectReading> report, RouteHistory? history, CancellationToken token)
    {
        using var output = new ProbeCapture(false, useMedia: true);
        ProbeCapture? sink = null;
        PeakRelay? peaks = null;
        string? sinkId = null;
        try
        {
            var timing = new DirectTiming();
            var tracker = new OneWayTracker();
            var calibration = new PlaybackCalibration();
            var matcher = new ReferenceMatcher(token);
            string? route = null;
            double now = ProbeRunner.Now;
            var renderOnset = new SoundOnset(now);
            var sinkOnset = new SoundOnset(now);
            WaitHandle[] renderOnly = [token.WaitHandle, output.Ready];
            WaitHandle[] events = renderOnly;
            Span<byte> levels = stackalloc byte[MediaSignal.MaxBins * MediaSignal.Bands];
            double retryAt = now, retryPeaksAt = now, nextWindow = now + 1200, nextReport = now;
            double? localMs = null, matchedInputEnd = null;
            bool corrected = false;
            bool needPeaks = false;
            double lastPositionRequest = double.NegativeInfinity;
            double nextRefresh = now + 6000;
            DirectReading? previous = null;
            while (!token.IsCancellationRequested)
            {
                if (sink == null && now >= retryAt)
                {
                    string? oldId = sinkId;
                    sink = TryOpenSink(sourceId, out sinkId);
                    if (oldId != sinkId || sink != null)
                    {
                        route = sinkId == null ? null : RouteHistory.Route(sourceId, sink?.RouteKey ?? sinkId, output.RouteKey);
                        if (oldId != null)
                        {
                            peaks?.Dispose();
                            peaks = null;
                            tracker.Reset();
                            calibration.Reset();
                            localMs = matchedInputEnd = null;
                        }
                    }
                    retryAt = now + 10000;
                    if (sink != null)
                    {
                        events = [token.WaitHandle, output.Ready, sink.Ready];
                        sinkOnset = new SoundOnset(now);
                    }
                }
                if (peaks == null && sinkId != null && now >= retryPeaksAt && (sink == null || needPeaks))
                {
                    try { peaks = new PeakRelay(sinkId); }
                    catch (Exception) { retryPeaksAt = now + 10000; }
                }
                WaitHandle.WaitAny(events, 40);
                token.ThrowIfCancellationRequested();
                output.Drain(onset: renderOnset);
                if (sink != null)
                {
                    try { sink.Drain(onset: sinkOnset); }
                    catch (System.Runtime.InteropServices.COMException)
                    {
                        sink.Dispose();
                        sink = null;
                        route = null;
                        sinkId = null;
                        peaks?.Dispose();
                        peaks = null;
                        events = renderOnly;
                        localMs = null;
                        matchedInputEnd = null;
                        tracker.Reset();
                        calibration.Reset();
                        retryAt = now + 2000;
                    }
                }
                now = ProbeRunner.Now;
                try { peaks?.Poll(now); }
                catch (System.Runtime.InteropServices.COMException)
                {
                    peaks?.Dispose();
                    peaks = null;
                    retryPeaksAt = now + 10000;
                }
                while (changes.TryDequeue(out var change))
                {
                    timing.Update(change.State, change.When);
                    calibration.Update(change);
                    if (change.State is PlayerState.Paused or PlayerState.Seeking)
                    {
                        tracker.Reset();
                        localMs = null;
                        matchedInputEnd = null;
                    }
                }
                bool updated = false;
                double? referenceAt = null;
                bool outputOnly = false;
                if (now >= nextWindow)
                {
                    localMs = null;
                    matchedInputEnd = null;
                    corrected = output.Corrected || sink?.Corrected == true;
                    if (sink?.Snapshot(levels, now - 400) is double anchor &&
                        output.Match(levels, anchor - 20, anchor + 350) is double end && end >= anchor)
                    {
                        localMs = end - anchor;
                        matchedInputEnd = anchor;
                        referenceAt = anchor;
                    }
                    needPeaks = localMs == null;
                    double? peakMs = peaks?.EndWindow();
                    if (localMs == null && peakMs != null)
                        matchedInputEnd = now - peakMs;
                    if (localMs == null && files.Length != 0)
                    {
                        outputOnly = peakMs == null;
                        referenceAt = output.Snapshot(levels, now - 400) - (peakMs ?? 0);
                    }
                    tracker.Observe(now, localMs, peakMs);
                    if (localMs.HasValue && peaks != null)
                    {
                        peaks.Dispose();
                        peaks = null;
                    }
                    output.BeginProbe(continuous: true);
                    sink?.BeginProbe(continuous: true);
                    updated = true;
                    nextWindow = now + 1200;
                    nextReport = now;
                }
                if (now < nextReport) continue;
                // A shared stream can open successfully yet provide no usable
                // samples. Warn in the UI if only the render mix is available.
                bool hasSink = sink != null && sinkOnset.LastPacket > 0;
                var current = timing.Read(now, renderOnset.Latest, sinkOnset.Latest, localMs,
                    hasSink, corrected || output.Corrected);
                bool playing = now - renderOnset.LastSound < 800 || now - peaks?.LastOutput < 800;
                bool receiving = (sink != null && now - sinkOnset.LastSound < 800) || now - peaks?.LastSound < 800;
                var estimate = tracker.Read(now, playing, receiving, current.State);
                var radio = link.Read(estimate.Basis != EstimateBasis.Waiting, now);
                double? edge = sink == null ? null : sinkOnset.Latest;
                if (peaks?.InputOnset.Latest is double meterEdge && (!edge.HasValue || edge < meterEdge - 50))
                    edge = meterEdge;
                if (edge is double detected && detected > lastPositionRequest && now - detected < 800)
                {
                    lastPositionRequest = detected;
                    playback.RequestPosition();
                }
                var selection = files;
                bool canMatchOutput = playing && current.State == PlayerState.Playing && (receiving || !hasSink);
                if (selection.Length != 0 && (receiving || canMatchOutput) && now >= nextRefresh &&
                    (calibration.Timeline == null || now - calibration.Timeline.Value.When >= 6000))
                {
                    playback.RequestPosition();
                    nextRefresh = now + 6000;
                }
                matcher.Update(selection, calibration, now, playing);
                if (referenceAt is double at && (outputOnly ? canMatchOutput : estimate.RelayMs.HasValue && receiving))
                    matcher.Submit(calibration.Timeline, levels, at, radio, outputOnly);
                var onset = calibration.Read(now, edge, renderOnset.Latest, matchedInputEnd, estimate, radio);
                var reference = matcher.Read(now);
                current = current with
                {
                    Estimate = estimate,
                    Link = radio,
                    Reference = matcher.State,
                    Render = canMatchOutput ? matcher.ReadOutput(now) : null,
                    Baseline = history != null && route != null
                        ? history.Resolve(route, onset, reference, receiving, estimate, DateTimeOffset.UtcNow)
                        : reference ?? onset
                };
                if (updated || previous != current || current.CanRequest)
                {
                    report(current);
                    previous = current;
                }
                nextReport = now + (current.Checking ? 50 : 250);
            }
        }
        finally
        {
            peaks?.Dispose();
            sink?.Dispose();
        }
    }
}
