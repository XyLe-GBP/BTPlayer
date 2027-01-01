using Windows.Devices.Enumeration;
using Windows.Media.Audio;
using Windows.Media.Devices;
using Windows.Media.Render;

namespace BTPlayer;

// AudioPlaybackConnection owns the A2DP stream. An output-only graph requests a
// shorter shared render period without capturing, duplicating or re-routing audio.
// Start/Stop and all continuations run on the form's synchronization context.
internal sealed class LowLatencyOutput(Action<Action> post, Action<string> log)
{
    private AudioGraph? activeGraph;
    private bool enabled;
    private bool keepUsbReady;
    private bool deferredUntilOpen;
    private bool retried;
    private int generation;
    private readonly SemaphoreSlim binding = new(1, 1);
    private CancellationTokenSource? idleTimeout;
    private string? boundDeviceId;

    internal bool IsRunning => activeGraph != null;

    public void Prepare()
    {
        if (enabled) return;
        idleTimeout = new CancellationTokenSource();
        Enable(keepUsbOutputReady: true);
        _ = ReleaseIfIdleAsync(idleTimeout);
    }

    private async Task ReleaseIfIdleAsync(CancellationTokenSource timeout)
    {
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(15), timeout.Token);
            if (ReferenceEquals(idleTimeout, timeout))
            {
                idleTimeout = null;
                Stop();
            }
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested) { }
        finally { timeout.Dispose(); }
    }

    private void CancelIdleTimeout()
    {
        var timeout = idleTimeout;
        idleTimeout = null;
        timeout?.Cancel();
    }

    public void Start(bool keepUsbOutputReady)
    {
        CancelIdleTimeout();
        if (enabled && keepUsbReady == keepUsbOutputReady)
        {
            if (deferredUntilOpen) _ = BindAsync();
            return;
        }
        if (enabled) Stop();
        Enable(keepUsbOutputReady);
    }

    private void Enable(bool keepUsbOutputReady)
    {
        keepUsbReady = keepUsbOutputReady;
        enabled = true;
        retried = false;
        try
        {
            MediaDevice.DefaultAudioRenderDeviceChanged += OnOutputChanged;
        }
        catch (Exception ex)
        {
            log("Output change notifications unavailable: " + ex.Message);
        }
        _ = BindAsync();
    }

    public void Stop()
    {
        if (!enabled) return;
        CancelIdleTimeout();
        enabled = false;
        generation++;
        try
        {
            MediaDevice.DefaultAudioRenderDeviceChanged -= OnOutputChanged;
        }
        catch (Exception ex)
        {
            log("Output notification cleanup: " + ex.Message);
        }
        ReleaseGraph();
    }

    private void OnOutputChanged(object sender, DefaultAudioRenderDeviceChangedEventArgs args)
    {
        if (args.Role == AudioDeviceRole.Default)
        {
            string id = args.Id;
            post(() =>
            {
                if (!enabled || string.Equals(id, boundDeviceId, StringComparison.OrdinalIgnoreCase)) return;
                retried = false;
                _ = BindAsync(delayMs: 180);
            });
        }
    }

    private async Task BindAsync(int delayMs = 0)
    {
        int request = ++generation;
        deferredUntilOpen = false;
        ReleaseGraph();
        if (delayMs != 0) await Task.Delay(delayMs);
        if (request != generation) return;

        // WinRT can finish graph creation after Stop or a device switch. Never
        // run competing format negotiations or start an obsolete output.
        await binding.WaitAsync();
        AudioGraph? candidate = null;
        try
        {
            if (request != generation) return;
            var id = MediaDevice.GetDefaultAudioRenderId(AudioDeviceRole.Default);
            if (string.IsNullOrEmpty(id)) throw new InvalidOperationException("No default output");
            var device = await DeviceInformation.CreateFromIdAsync(id);
            if (request != generation) return;
            bool warm = keepUsbReady && PlaybackSettings.IsUsbOutput(device.Name);
            if (!warm && idleTimeout != null)
            {
                deferredUntilOpen = true;
                return;
            }
            double baseline = 0;
            if (!warm)
            {
                using var normal = await CreateGraphAsync(device, QuantumSizeSelectionMode.SystemDefault);
                if (request != generation) return;
                baseline = QuantumMilliseconds(normal);
            }

            var mode = warm && retried ? QuantumSizeSelectionMode.SystemDefault : QuantumSizeSelectionMode.LowestLatency;
            candidate = await CreateGraphAsync(device, mode);
            if (request != generation) return;
            double requested = QuantumMilliseconds(candidate);
            if (!warm && requested >= baseline)
            {
                log($"Output period: default {baseline:F2} ms, minimum {requested:F2} ms. Using system output.");
                return;
            }

            var output = await candidate.CreateDeviceOutputNodeAsync();
            if (request != generation) return;
            if (output.Status != AudioDeviceNodeCreationStatus.Success)
                throw new InvalidOperationException(output.Status.ToString());

            candidate.UnrecoverableErrorOccurred += OnGraphError;
            candidate.Start();
            double period = QuantumMilliseconds(candidate);
            if (!warm && period >= baseline)
            {
                log($"Output period unchanged ({period:F2} ms). Using system output.");
                return;
            }

            var format = candidate.EncodingProperties;
            string purpose = warm ? "USB output ready" : "Low latency output graph";
            activeGraph = candidate;
            boundDeviceId = id;
            candidate = null;
            log($"{purpose}: {device.Name}, {format.ChannelCount} ch, {format.SampleRate} Hz, {period:F2} ms per quantum.");
        }
        catch (Exception ex)
        {
            if (request == generation)
                log("Using system output. Audio graph unavailable: " + ex.Message);
        }
        finally
        {
            if (candidate != null) DisposeGraph(candidate);
            binding.Release();
        }
    }

    private static async Task<AudioGraph> CreateGraphAsync(DeviceInformation device, QuantumSizeSelectionMode mode)
    {
        var result = await AudioGraph.CreateAsync(new AudioGraphSettings(AudioRenderCategory.Media)
        {
            PrimaryRenderDevice = device,
            QuantumSizeSelectionMode = mode
        });
        if (result.Status != AudioGraphCreationStatus.Success)
            throw new InvalidOperationException(result.Status.ToString());
        return result.Graph;
    }

    private static double QuantumMilliseconds(AudioGraph graph)
    {
        uint rate = graph.EncodingProperties.SampleRate;
        int samples = graph.SamplesPerQuantum;
        if (rate == 0 || samples <= 0) throw new InvalidOperationException("Invalid audio format");
        return samples * 1000d / rate;
    }

    private void OnGraphError(AudioGraph graph, AudioGraphUnrecoverableErrorOccurredEventArgs args)
    {
        var error = args.Error;
        post(() =>
        {
            if (!ReferenceEquals(graph, activeGraph)) return;
            ReleaseGraph();
            log("Using system output after graph error: " + error);
            if (enabled && !retried)
            {
                retried = true;
                _ = BindAsync(delayMs: 500);
            }
        });
    }

    private void ReleaseGraph()
    {
        var graph = activeGraph;
        activeGraph = null;
        boundDeviceId = null;
        if (graph != null) DisposeGraph(graph);
    }

    private void DisposeGraph(AudioGraph graph)
    {
        try
        {
            try { graph.UnrecoverableErrorOccurred -= OnGraphError; }
            finally { graph.Dispose(); }
        }
        catch (Exception ex)
        {
            log("Output cleanup: " + ex.Message);
        }
    }
}
