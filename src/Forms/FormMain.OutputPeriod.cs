namespace BTPlayer;

public partial class FormMain
{
    private CancellationTokenSource? periodMonitor;

    private void UpdatePeriodDisplay()
    {
        if (isClosing || Disposing || IsDisposed) return;
        bool show = settings.ShowOutputPeriod && Visible;
        label_OutputPeriod.Visible = label_OutputDetails.Visible = show;
        if (!show)
        {
            StopPeriodMonitor();
            return;
        }

        if (periodMonitor != null) return;
        label_OutputPeriod.Text = GetUiText("Output period   —", "出力周期   —");
        label_OutputDetails.Text = GetUiText("Reading Windows audio settings…", "Windows の出力を確認中…");
        periodMonitor = new CancellationTokenSource();
        var token = periodMonitor.Token;
        _ = Task.Run(() => MonitorPeriodAsync(token), token);
    }

    private void StopPeriodMonitor()
    {
        periodMonitor?.Cancel();
        periodMonitor?.Dispose();
        periodMonitor = null;
    }

    private async Task MonitorPeriodAsync(CancellationToken token)
    {
        using var reader = new OutputPeriodReader();
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
        try
        {
            do
            {
                var period = reader.Read();
                var time = DateTime.Now;
                PostDeviceEvent(() =>
                {
                    // A result from before Hide or an off/on switch may still be queued.
                    if (!token.IsCancellationRequested) ShowPeriod(period, time);
                });
            } while (await timer.WaitForNextTickAsync(token));
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
    }

    private void ShowPeriod(OutputPeriod? period, DateTime time)
    {
        if (period is not { } value)
        {
            label_OutputPeriod.Text = GetUiText("Output period   —", "出力周期   —");
            label_OutputDetails.Text = GetUiText("Default output unavailable. Retrying…", "既定の出力を取得できません。再確認中…");
            return;
        }

        var title = GetUiText("Output period", "出力周期");
        var frames = GetUiText("frames", "フレーム");
        var updated = GetUiText($"Updated {time:HH:mm:ss}", $"{time:HH:mm:ss} 更新");
        label_OutputPeriod.Text = $"{title}    {value.Milliseconds:F2} ms";
        label_OutputDetails.Text = $"{value.Frames:N0} {frames}   ·   {value.SampleRate / 1000d:0.###} kHz   ·   {updated}";
    }
}
