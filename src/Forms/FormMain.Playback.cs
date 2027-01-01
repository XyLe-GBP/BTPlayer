using System.Diagnostics;
using System.Runtime.InteropServices;
using Windows.Media.Audio;
using Localization = BTPlayer.Localizations.Localization;
using MessageBox = System.Windows.Forms.MessageBox;

namespace BTPlayer;

public partial class FormMain
{
    private enum PlaybackCommand { Connect, Open, Resync, Disconnect }

    private sealed class OpenFailedException(AudioPlaybackConnectionOpenResultStatus status)
        : Exception(status.ToString())
    {
        public AudioPlaybackConnectionOpenResultStatus Status { get; } = status;
    }

    private Task OpenOrResyncSelectedDeviceAsync()
    {
        var id = GetSelectedDeviceId();
        return RunCommandAsync(currentOpenedDeviceId == id ? PlaybackCommand.Resync : PlaybackCommand.Open, id);
    }

    private async Task RunCommandAsync(PlaybackCommand command, string? id)
    {
        if (isClosing || playbackBusy) return;
        if (id == null)
        {
            MessageBox.Show(Localization.DeviceSelectionCaption);
            return;
        }

        // Claim the UI before awaiting the gate. A second click must not turn
        // into a disconnect or resync when the first operation completes.
        playbackBusy = true;
        RefreshConnectionUi();
        await audioConnectionLock.WaitAsync();
        try
        {
            if (isClosing || !devices.ContainsKey(id)) return;
            await ExecuteCommandAsync(command, id, automatic: false);
        }
        finally
        {
            audioConnectionLock.Release();
            FinishCommand();
        }
    }

    private void FinishCommand()
    {
        playbackBusy = false;
        RefreshConnectionUi();
        ResumeDeviceWatcherIfIdle();
    }

    // Manual actions and automatic compatibility resync both enter with the gate held.
    private async Task ExecuteCommandAsync(PlaybackCommand command, string id, bool automatic)
    {
        bool connecting = command == PlaybackCommand.Connect;
        bool autoOpening = false;
        string name = GetDeviceDisplayName(id);
        try
        {
            if (command == PlaybackCommand.Disconnect)
            {
                ReleaseConnection(id, "Disconnect");
                SetConnectionState(Localization.ConnectionDisconectCaption);
                SetDeviceRowState(id, Localization.ConnectionDisconectCaption);
                Log("Disconnected: " + name);
                return;
            }

            if (connecting)
            {
                if (audioPlaybackConnections.ContainsKey(id)) return;
                if (audioPlaybackConnections.Count != 0)
                {
                    MessageBox.Show(Localization.DeviceAlreadyConnectCaption);
                    return;
                }
                PauseDeviceWatcherForAudioConnection();
                await StartConnectionAsync(id, lifetime.Token);
                if (!settings.AutoPlayOnDeviceConnected || currentOpenedDeviceId == id) return;
                connecting = false;
                autoOpening = true;
            }

            if (!audioPlaybackConnections.TryGetValue(id, out var connection))
            {
                MessageBox.Show(Localization.FirstConnectCaption);
                return;
            }

            if (command == PlaybackCommand.Resync && currentOpenedDeviceId == id)
            {
                await ResyncAsync(id, automatic, lifetime.Token);
            }
            else if (currentOpenedDeviceId != id)
            {
                await OpenConnectionAsync(id, connection, afterResync: false, lifetime.Token);
            }
        }
        catch (Exception ex)
        {
            if (isClosing) return;
            ReleaseConnection(id, command.ToString());
            bool failedOpen = ex is OpenFailedException;
            SetConnectionState(failedOpen ? $"{Localization.OpenFailedCaption}: {ex.Message}" : Localization.ConnectionDisconectCaption);
            SetDeviceRowState(id, failedOpen ? Localization.OpenFailedCaption : Localization.ErrorCaption);
            Log($"{command} failed: {ex.Message} - {name}");
            if (!automatic && !autoOpening)
                MessageBox.Show(string.Format(connecting ? Localization.StartAsyncError : Localization.OpenAsyncError, ex.Message));
        }
    }

    private async Task<AudioPlaybackConnection> StartConnectionAsync(string id, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var connection = AudioPlaybackConnection.TryCreateFromId(id)
            ?? throw new InvalidOperationException(Localization.AudioPlaybackConnectionError);
        audioPlaybackConnections.Add(id, connection);
        connection.StateChanged += AudioPlaybackConnection_ConnectionStateChanged;
        long started = Stopwatch.GetTimestamp();
        // Start the Bluetooth operation first. USB startup overlaps it and
        // never holds up the call to OpenAsync.
        var starting = connection.StartAsync();
        if (settings.ShouldPrewarm(audioDiagnosticsMode))
            lowLatencyOutput.Prepare();
        await starting;
        token.ThrowIfCancellationRequested();
        Log($"StartAsync: {Stopwatch.GetElapsedTime(started).TotalMilliseconds:F0} ms - {GetDeviceDisplayName(id)}");
        if (connection.State == AudioPlaybackConnectionState.Opened)
        {
            MarkOpened(id);
        }
        else if (currentOpenedDeviceId != id)
        {
            SetConnectionState(Localization.ConnectionReadyCaption);
            SetDeviceRowState(id, Localization.ConnectionReadyCaption);
            ResetInactiveFailureStates();
        }
        return connection;
    }

    private async Task OpenConnectionAsync(string id, AudioPlaybackConnection connection, bool afterResync, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (connection.State != AudioPlaybackConnectionState.Opened)
        {
            if (settings.LowLatency && !audioDiagnosticsMode) lowLatencyOutput.Start(settings.KeepUsbOutputReady);
            long started = Stopwatch.GetTimestamp();
            var result = await connection.OpenAsync();
            token.ThrowIfCancellationRequested();
            Log($"OpenAsync: {result.Status} in {Stopwatch.GetElapsedTime(started).TotalMilliseconds:F0} ms - {GetDeviceDisplayName(id)}");
            if (result.Status != AudioPlaybackConnectionOpenResultStatus.Success &&
                connection.State != AudioPlaybackConnectionState.Opened)
                throw new OpenFailedException(result.Status);
        }

        MarkOpened(id);
        if (connection.State == AudioPlaybackConnectionState.Closed)
        {
            // A close notification can race the OpenAsync completion.
            AudioPlaybackConnection_ConnectionStateChanged(connection, EventArgs.Empty);
            return;
        }
        ScheduleCorrection(id, connection, afterResync);
    }

    private void MarkOpened(string id)
    {
        if (currentOpenedDeviceId != null && currentOpenedDeviceId != id) latencyWindow?.SetConnected(false);
        latencyWindow?.SetConnected(true);
        if (transientClosedAt is long closedAt)
        {
            transientClosedAt = null;
            Log($"Connection state restored after {Stopwatch.GetElapsedTime(closedAt).TotalMilliseconds:F0} ms.");
        }
        CancelPendingCloseConfirmation(id);
        CancelTransientOpenRefreshes(id);
        if (currentOpenedDeviceId == id) return;
        currentOpenedDeviceId = id;
        UpdateXboxPriority();
        UpdateOutputMode();
        ClearOtherConnectedStates(id);
        SetConnectionState(Localization.ConnectionConnectCaption);
        SetDeviceRowState(id, Localization.ConnectionConnectCaption);
        ResetInactiveFailureStates();
        RemovePlaybackControlFocus();
        Log("Connected: " + GetDeviceDisplayName(id));
    }

    private void UpdateOutputMode()
    {
        if (currentOpenedDeviceId != null && settings.LowLatency && !audioDiagnosticsMode)
            lowLatencyOutput.Start(settings.KeepUsbOutputReady);
        else
            lowLatencyOutput.Stop();
    }

    private async Task ResyncAsync(string id, bool automatic, CancellationToken token)
    {
        bool fast = !automatic && settings.PreferFastResync(audioDiagnosticsMode);
        long started = Stopwatch.GetTimestamp();
        Log($"{(automatic ? "Compatibility" : "Manual")} resync: {GetDeviceDisplayName(id)}");
        ReleaseConnection(id, "Resync", keepOutput: true);
        SetConnectionState(GetResyncingCaption());
        SetDeviceRowState(id, Localization.ConnectionReadyCaption);
        RefreshConnectionUi();

        await PlaybackRecovery.ResyncAsync(fast, async settle =>
        {
            try
            {
                var replacement = await StartConnectionAsync(id, token);
                if (settle > TimeSpan.Zero && currentOpenedDeviceId != id)
                    await Task.Delay(settle, token);
                await OpenConnectionAsync(id, replacement, afterResync: true, token);
                return true;
            }
            catch (Exception ex) when (settle == TimeSpan.Zero && !isClosing &&
                ex is COMException or InvalidOperationException or
                    OpenFailedException { Status: AudioPlaybackConnectionOpenResultStatus.UnknownFailure })
            {
                ReleaseConnection(id, "Fast resync", keepOutput: true);
                Log("Fast resync unavailable, retrying with compatibility timing: " + ex.Message);
                return false;
            }
        }, token);
        Log($"Resync completed in {Stopwatch.GetElapsedTime(started).TotalMilliseconds:F0} ms.");
    }

    private void ReleaseConnection(string id, string reason, bool keepOutput = false)
    {
        latencyWindow?.SetConnected(false);
        CancelPendingCloseConfirmation(id);
        CancelOpenWarmupRefreshes(id);
        CancelCompatibilityReopen(id);
        CancelTransientOpenRefreshes(id);
        transientClosedAt = lastCloseLog = null;
        if (currentOpenedDeviceId == id) currentOpenedDeviceId = null;
        if (!keepOutput)
        {
            UpdateXboxPriority();
            lowLatencyOutput.Stop();
            playbackRecovery.Reset();
        }
        if (!audioPlaybackConnections.Remove(id, out var connection)) return;

        try
        {
            try { connection.StateChanged -= AudioPlaybackConnection_ConnectionStateChanged; }
            finally { connection.Dispose(); }
        }
        catch (Exception ex)
        {
            Log(reason + " cleanup: " + ex.Message);
        }
    }
}
