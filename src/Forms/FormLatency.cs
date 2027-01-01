using System.IO;
using BTPlayer.Latency;
using QRCoder;

namespace BTPlayer;

internal sealed class FormLatency : Form
{
    private readonly Action<string?> showOnMain;
    private readonly Label output;
    private readonly Label speaker;
    private readonly Label outputTitle;
    private readonly Label speakerTitle;
    private readonly Label wireless;
    private readonly Label wirelessTitle;
    private readonly CheckBox observeLink;
    private readonly CheckBox rememberRoute;
    private readonly Button selectFiles;
    private readonly Button clearFiles;
    private string[] referenceFiles = [];
    private readonly Label networkTitle;
    private readonly Label instructions;
    private readonly Label notice;
    private readonly Label directGuide;
    private readonly Label directStatus;
    private readonly Label directDetail;
    private readonly Label calibration;
    private DirectReading? lastReading;
    private readonly Button play;
    private DirectMonitor? monitor;
    private readonly Label timing;
    private readonly Label status;
    private readonly Label placeholder;
    private readonly PictureBox qr;
    private readonly TextBox address;
    private readonly ComboBox networks;
    private readonly ComboBox mode;
    private readonly CheckBox microphone;
    private readonly Button toggle;
    private CancellationTokenSource? active;
    private bool connected;
    [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    internal Func<string?>? OpenSource { get; init; }
    private bool Direct => mode.SelectedIndex == 0;

    private static string T(string en, string ja) =>
        System.Globalization.CultureInfo.CurrentUICulture.TwoLetterISOLanguageName == "ja" ? ja : en;

    public FormLatency(Action<string?> showOnMain)
    {
        this.showOnMain = showOnMain;
        Text = T("Bluetooth audio latency", "Bluetooth 音声遅延の測定");
        FormBorderStyle = FormBorderStyle.FixedDialog;
        StartPosition = FormStartPosition.CenterParent;
        MaximizeBox = MinimizeBox = ShowInTaskbar = false;
        AutoScaleMode = AutoScaleMode.Dpi;
        AutoScaleDimensions = new SizeF(96, 96);
        ClientSize = new Size(664, 546);
        BackColor = Color.FromArgb(245, 247, 250);
        ForeColor = Color.FromArgb(38, 55, 73);

        output = Metric(20, out outputTitle);
        speaker = Metric(338, out speakerTitle);
        wireless = Metric(232, out wirelessTitle);
        wirelessTitle.Text = T("BT link · one-way proxy", "BT 通信（片道の目安）");
        timing = Caption(20, 110, 624, 32, "");
        timing.TextAlign = ContentAlignment.MiddleCenter;

        mode = new ComboBox { Bounds = new(22, 151, 376, 30), DropDownStyle = ComboBoxStyle.DropDownList };
        mode.Items.AddRange([T("iPhone apps · No QR code", "iPhone の通常再生（QR 不要）"),
            T("Music or video on phone (no test tone)", "スマホの音楽・動画で測定（テスト音なし）"),
            T("Use a test tone", "テスト音で測定")]);
        mode.SelectedIndex = 0;
        networkTitle = Caption(22, 184, 392, 29, T("Select a trusted LAN shared with your phone.",
            "スマホと同じ信頼できる LAN を選んでください。"));
        networks = new ComboBox { Bounds = new(22, 213, 376, 30), DropDownStyle = ComboBoxStyle.DropDownList };
        microphone = new CheckBox
        {
            Bounds = new(22, 244, 392, 32),
            Text = T("Also use the default PC microphone", "PC の既定マイクでスピーカーの音も測定する")
        };
        toggle = new Button
        {
            Bounds = new(22, 284, 376, 42), ForeColor = Color.White,
            BackColor = Color.FromArgb(0, 100, 177), FlatStyle = FlatStyle.Flat,
            Font = new Font("Yu Gothic UI", 10.5f, FontStyle.Bold)
        };
        toggle.FlatAppearance.BorderSize = 0;
        toggle.Click += Toggle_Click;
        instructions = Caption(22, 338, 394, 58, T(
            "Scan the code on the Bluetooth phone. Select this PC for audio and start playback on that page.",
            "接続中のスマホで QR を開き、Bluetooth 出力先をこの PC にして、ページ内で再生を開始します。"));
        qr = new PictureBox { Bounds = new(424, 158, 220, 220), BackColor = Color.White, SizeMode = PictureBoxSizeMode.Zoom };
        placeholder = Caption(424, 158, 220, 220, T("QR code appears here\nwhen you start", "測定を準備すると\nここに QR コードが出ます"));
        placeholder.BackColor = Color.White;
        placeholder.TextAlign = ContentAlignment.MiddleCenter;
        address = new TextBox { Bounds = new(22, 400, 620, 26), ReadOnly = true, TextAlign = HorizontalAlignment.Center };
        status = Caption(22, 434, 620, 44, "");
        status.ForeColor = Color.FromArgb(0, 86, 148);
        notice = Caption(22, 480, 620, 60, T(
            "Local network only. Media mode sends band levels, never files. Audio is analysed in memory. Separate apps and protected media cannot be measured.",
            "音楽・動画はページで選んだファイルが対象です。音の強弱の数値だけを LAN で送ります。他のアプリや保護された作品には非対応です。音声は保存しません。"));
        play = new Button
        {
            Bounds = new(416, 148, 226, 36), Enabled = false,
            Text = T("Play on iPhone · Round trip", "PC から再生して往復を測定")
        };
        play.Click += Play_Click;
        Controls.Add(play);
        rememberRoute = new CheckBox
        {
            Bounds = new(22, 185, 620, 26), Checked = true,
            Font = new Font("Yu Gothic UI", 10),
            Text = T("Save and reuse the latest estimate for this device and output (24 h)",
                "同じ端末・出力先で得た受信までの推定値を保存し、24 時間以内なら使う")
        };
        selectFiles = new Button { Bounds = new(22, 395, 198, 34), Text = T("Match local audio…", "同じ音源を選ぶ（任意）") };
        selectFiles.Click += SelectFiles_Click;
        clearFiles = new Button { Bounds = new(226, 395, 74, 34), Text = T("Clear", "解除"), Enabled = false };
        clearFiles.Click += (_, _) => SetReferences([]);
        Controls.AddRange([rememberRoute, selectFiles, clearFiles]);
        directGuide = Caption(310, 395, 332, 34, "");
        directGuide.TextAlign = ContentAlignment.MiddleLeft;
        observeLink = new CheckBox
        {
            Bounds = new(22, 210, 620, 27), Checked = true,
            Font = new Font("Yu Gothic UI", 10),
            Text = T("Check Bluetooth Classic response during playback (SDP, every 1.2 s)",
                "再生中の iPhone に Bluetooth Classic で応答を確認する（約 1.2 秒ごと）")
        };
        observeLink.CheckedChanged += (_, _) =>
        {
            if (monitor != null) monitor.ObserveLink = observeLink.Checked;
            if (lastReading is { } reading && Direct) PresentDirect(reading with { Link = default });
        };
        Controls.Add(observeLink);
        calibration = Caption(22, 242, 620, 32, "");
        calibration.ForeColor = Color.FromArgb(0, 86, 148);
        calibration.BackColor = Color.White;
        calibration.TextAlign = ContentAlignment.MiddleCenter;
        directStatus = Caption(22, 338, 620, 52, "");
        directStatus.ForeColor = Color.FromArgb(0, 86, 148);
        directDetail = Caption(22, 435, 620, 46, T(
            "For a fresh mid-track estimate, choose the same recording on this PC at 1× speed. Player sync, notification timing and editing differences can skew the result.",
            "曲の途中から新しく推定するには、PC で同じ音源を選び、iPhone で等速再生してください。通知の遅れや音源の先頭のずれ、アプリの同期補正で誤差が生じます。"));
        Controls.AddRange([mode, networks, microphone, toggle, qr, address]);
        mode.SelectedIndexChanged += (_, _) => ResetDisplay();
        FormClosing += (_, _) => active?.Cancel();
        Disposed += (_, _) =>
        {
            active?.Cancel();
            qr.Image?.Dispose();
        };
        ResetDisplay();
    }

    private void SelectFiles_Click(object? sender, EventArgs e)
    {
        using var dialog = new OpenFileDialog
        {
            Multiselect = true, RestoreDirectory = true, AddToRecent = false,
            Title = T("Choose the same local recordings (up to 6)", "同じ音源を PC から選択（最大 6 ファイル）"),
            Filter = "WAV, MP3, FLAC, M4A, MP4|*.wav;*.mp3;*.flac;*.m4a;*.mp4"
        };
        if (dialog.ShowDialog(this) != DialogResult.OK || IsDisposed) return;
        var chosen = dialog.FileNames;
        if (chosen.Length > ReferenceAudio.MaxFiles || chosen.Any(path => !ReferenceAudio.IsLocal(path)))
        {
            MessageBox.Show(this, T("Select up to six local files.", "PC 内のファイルを 6 個まで選んでください。"),
                Text, MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }
        SetReferences(chosen);
    }

    private void SetReferences(string[] paths)
    {
        referenceFiles = paths;
        if (monitor != null) monitor.ReferenceFiles = paths;
        clearFiles.Enabled = paths.Length != 0;
        ShowReference(ReferenceState.Off);
    }

    private void ShowReference(ReferenceState state)
    {
        int count = referenceFiles.Length;
        directGuide.Text = count == 0 ? T("No reference · automatic timing", "音源未選択・自動推定") :
            T($"{count} selected  ·  ", $"{count} 件  ·  ") + (state switch
            {
                ReferenceState.Matched => T("Matched", "音源と一致"),
                ReferenceState.Confirming => T("Confirming second match", "次の区間で再確認中"),
                ReferenceState.NoMatch => T("No unique match yet", "一致する箇所を探索中"),
                ReferenceState.Unreadable => T("Cannot decode file", "音源を読み込めません"),
                ReferenceState.UnsupportedSpeed => T("Requires 1× speed", "等速再生のみ対応"),
                ReferenceState.Listening => T("Waiting for audio and position", "音声と再生位置を確認中"),
                _ => T("Ready", "照合の準備完了")
            });
    }

    private Label Caption(int x, int y, int w, int h, string text)
    {
        var caption = new Label { Bounds = new(x, y, w, h), Text = text, Font = new Font("Yu Gothic UI", 10) };
        Controls.Add(caption);
        return caption;
    }

    private Label Metric(int x, out Label label)
    {
        label = Caption(x, 16, 306, 34, "");
        label.BackColor = Color.White;
        label.TextAlign = ContentAlignment.BottomCenter;
        var value = Caption(x, 50, 306, 56, "—");
        value.BackColor = Color.White;
        value.TextAlign = ContentAlignment.MiddleCenter;
        value.Font = new Font("Yu Gothic UI", 21, FontStyle.Bold);
        value.ForeColor = Color.FromArgb(0, 86, 148);
        return value;
    }

    public void SetConnected(bool opened)
    {
        connected = opened;
        if (!opened)
        {
            active?.Cancel();
            lastReading = null;
        }
        if (active == null) ResetDisplay();
    }

    private void ResetDisplay()
    {
        mode.Enabled = networks.Enabled = microphone.Enabled = true;
        bool direct = Direct;
        if (!direct && networks.Items.Count == 0)
        {
            try
            {
                foreach (var network in LocalNetwork.Available()) networks.Items.Add(network);
                if (networks.Items.Count != 0) networks.SelectedIndex = 0;
            }
            catch (System.Net.NetworkInformation.NetworkInformationException) { }
        }
        toggle.Enabled = connected && (direct || networks.SelectedItem != null);
        toggle.Text = direct ? T("Start monitoring", "測定を開始") : T("Prepare measurement", "測定を準備");
        int ScaleUnit(int units) => (int)Math.Round(units * timing.Width / 624d);
        toggle.Width = ScaleUnit(direct ? 620 : 376);
        play.Visible = direct;
        play.Enabled = false;
        networkTitle.Visible = networks.Visible = microphone.Visible = instructions.Visible =
            address.Visible = placeholder.Visible = !direct;
        directGuide.Visible = directStatus.Visible = directDetail.Visible = direct;
        rememberRoute.Visible = selectFiles.Visible = clearFiles.Visible = direct;
        rememberRoute.Enabled = true;
        wireless.Visible = wirelessTitle.Visible = observeLink.Visible = direct;
        void PlaceMetric(Label label, Label value, int x, int width)
        {
            label.Left = value.Left = ScaleUnit(x);
            label.Width = value.Width = ScaleUnit(width);
        }
        PlaceMetric(outputTitle, output, 20, direct ? 200 : 306);
        PlaceMetric(wirelessTitle, wireless, 232, 200);
        PlaceMetric(speakerTitle, speaker, direct ? 444 : 338, direct ? 200 : 306);
        calibration.Visible = direct;
        lastReading = null;
        status.Top = ScaleUnit(direct ? 483 : 434);
        notice.Visible = !direct;
        outputTitle.Text = direct ? T("One-way total · estimate", "片道の総遅延（推定）")
            : T("Phone → Windows output", "スマホ → Windows 出力");
        speakerTitle.Text = direct ? T("PC input → output", "PC 内（受信後 → 出力）")
            : T("Phone → Speaker → PC mic", "スマホ → スピーカー → PC マイク");
        qr.Visible = false;
        qr.Image?.Dispose();
        qr.Image = null;
        address.Clear();
        output.Text = speaker.Text = wireless.Text = "—";
        showOnMain(null);
        if (direct)
        {
            ShowReference(ReferenceState.Off);
            calibration.Text = T("Keep playing YouTube or Spotify. No pause needed.",
                "YouTube や Spotify を再生したまま測定できます。一時停止は不要です。");
            timing.Text = T("PC delay updates about every 1.2 s during playback", "再生中の音を約 1.2 秒ごとに照合します");
            directStatus.Text = connected ? T("Ready to monitor the open device.", "接続済みです。「測定を開始」を押してください。")
                : T("Connect the iPhone and click Open first.", "iPhone を選んで「接続」し、「開く」を押してください。");
            status.Text = T("No microphone or web page. Audio and file paths are not saved. The BT estimate uses half the median of 3 service round trips.",
                "マイクや再生ページは不要です。音声や音源のパスは保存しません。BT 通信は照会 3 回の往復時間の中央値を半分にした目安です。");
            return;
        }
        timing.Text = mode.SelectedIndex == 1
            ? T("Compare playing audio every 2 s · Up to 60 min", "再生中の音を約 2 秒ごとに照合・最長 60 分")
            : T("From playback request on phone · Every 2 s", "スマホの再生指示からの時間を約 2 秒ごとに測定・最長 10 分");
        status.Text = networks.SelectedItem == null
            ? T("No private IPv4 LAN found. Reopen after connecting.", "利用できる IPv4 の LAN がありません。接続後に再度開いてください。")
            : connected ? T("Ready to prepare.", "接続済みです。「測定を準備」を押してください。")
                : T("Connect the phone and click Open first.", "スマホを選んで「接続」し、「開く」を押してください。");
    }

    private async void Toggle_Click(object? sender, EventArgs e)
    {
        if (active != null)
        {
            toggle.Enabled = false;
            active.Cancel();
            return;
        }
        if (!connected) return;
        bool direct = Direct, media = mode.SelectedIndex == 1;
        using var run = new CancellationTokenSource();
        if (!direct) run.CancelAfter(TimeSpan.FromMinutes(media ? 60 : 10));
        active = run;
        var token = run.Token;
        mode.Enabled = networks.Enabled = microphone.Enabled = false;
        bool acoustic = microphone.Checked;
        toggle.Text = T("Stop", "停止");
        (direct ? directStatus : status).Text = T("Preparing…", "準備中…");
        string message = T("Measurement ended.", "測定を終了しました。");
        var ui = SynchronizationContext.Current!;
        void Post(Action update) => ui.Post(_ =>
        {
            if (!IsDisposed && active == run && !token.IsCancellationRequested) update();
        }, null);
        try
        {
            if (direct)
            {
                if (OpenSource?.Invoke() is not string sourceId)
                {
                    message = T("Open an iPhone first.", "iPhone との接続を開いてください。");
                    return;
                }
                rememberRoute.Enabled = false;
                monitor = new DirectMonitor { ObserveLink = observeLink.Checked,
                    RememberRoute = rememberRoute.Checked, ReferenceFiles = referenceFiles };
                await monitor.RunAsync(sourceId, value => Post(() => PresentDirect(value)), token);
                return;
            }
            if (networks.SelectedItem is not LocalNetwork selected) return;
            await Task.Run(() => LatencyHost.RunAsync(selected, url =>
            {
                var png = PngByteQRCodeHelper.GetQRCode(url, QRCodeGenerator.ECCLevel.M, 6);
                Post(() =>
                {
                    using var stream = new MemoryStream(png);
                    using var image = Image.FromStream(stream);
                    qr.Image = new Bitmap(image);
                    placeholder.Visible = false;
                    qr.Visible = true;
                    address.Text = url;
                    status.Text = T("Scan the code or open this URL on the phone. Waiting for the test…",
                        "スマホで QR または上の URL を開いてください。テスト開始を待っています。");
                });
            }, (socket, ct) =>
            {
                Post(() => status.Text = acoustic ? T("Checking output and microphone…", "出力とマイクを確認中…")
                    : T("Checking output…", "出力を確認中…"));
                ProbeRunner.Run(socket, acoustic, result => Post(() => Present(result, acoustic)), ct, media);
            }, token, media));
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex)
        {
            message = (direct ? T("Check the default output and restart measurement.",
                "既定の出力先を確認して測定を再開してください。")
                : T("Measurement failed. Check the LAN, output and microphone permissions.",
                "測定できません。LAN、既定の出力、マイクの利用許可を確認してください。")) + $" (0x{ex.HResult:X8})";
        }
        finally
        {
            monitor = null;
            active = null;
            if (!IsDisposed)
            {
                ResetDisplay();
                if (connected) (direct ? directStatus : status).Text = message;
            }
        }
    }

    private async void Play_Click(object? sender, EventArgs e)
    {
        if (active is not { } run || monitor == null || !play.Enabled) return;
        play.Enabled = false;
        if (!await monitor.PlayAsync(run.Token) && active == run && !IsDisposed)
            status.Text = T("Play command failed. Resume on iPhone to check notification timing.",
                "再生指示を送れませんでした。iPhone で再生して再開応答を確認してください。");
    }

    private void PresentDirect(DirectReading result)
    {
        lastReading = result;
        string ResumeValue(double? ms) => ms is double value
            ? (result.HasSink ? "" : "≈ ") + $"{value:F0} ms" : "—";
        var estimate = result.Estimate;
        var baseline = result.Baseline;
        var link = observeLink.Checked ? result.Link : new LinkReading(LinkStatus.Off);
        int? total = result.Render?.TotalMs ?? estimate.TotalMs(baseline, link);
        double? adjusted = baseline.AdjustedMs(link);
        wireless.Text = link.OneWayMs is double proxy ? $"≈ {proxy:F1} ms" : "—";
        output.Text = total is int ms ? T($"≈ {ms} ms", $"約 {ms} ms") : "—";
        ShowReference(result.Reference);
        bool history = result.Render == null && baseline.Source == CalibrationSource.History;
        outputTitle.Text = history ? T("One-way · history", "片道の総遅延（履歴推定）")
            : T("One-way total · estimate", "片道の総遅延（推定）");
        var origin = baseline.Source switch
        {
            CalibrationSource.LocalReference => T("Local audio match", "音源照合"),
            CalibrationSource.History => T("Same route · history", "同じ端末・出力先の履歴"),
            CalibrationSource.Resume => T("Resume", "再開時"),
            _ => T("Track start", "曲の開始時")
        };
        int seconds = baseline.AgeSeconds;
        var ageText = seconds < 60 ? T($"{seconds} s ago", $"{seconds} 秒前") : T($"{seconds / 60} min ago", $"{seconds / 60} 分前");
        calibration.Text = result.Render is { } render
            ? T($"Reference → Windows output   ·   {render.AgeSeconds} s ago",
                $"音源と Windows 出力を直接照合   ·   {render.AgeSeconds} 秒前")
            : baseline.ReceiveMs is double measured
            ? T($"To input ≈ {measured:F0} ms   ·   {origin}   ·   {ageText}",
                $"受信までの推定 {measured:F0} ms   ·   {origin}   ·   {ageText}")
            : result.State == PlayerState.Unavailable ? T("No iPhone playback position available", "iPhone の再生位置を取得できません")
            : result.State == PlayerState.Paused ? T("Paused", "一時停止中です")
            : baseline.Source != CalibrationSource.Waiting ? T("Checking the start of the received audio…", "音の立ち上がりと出力の一致を確認中です")
            : baseline.HasPosition && referenceFiles.Length != 0 ? T("Checking audio against the iPhone timeline", "iPhone の再生位置と選択した音源を確認中です")
            : baseline.HasPosition ? T("Position available. Choose the same audio to match mid-track.", "再生位置を取得済みです。途中から照合するには同じ音源を選んでください")
            : T("Waiting for iPhone playback position…", "iPhone の再生位置を待っています");
        speaker.Text = estimate.RelayMs is double relay
            ? (estimate.Basis == EstimateBasis.AudioMatch ? "" : "≈ ") + $"{relay:F0} ms" : "—";
        play.Enabled = result.CanRequest && monitor?.CanPlay == true && active?.IsCancellationRequested == false;

        string basis = result.Render != null ? T("Output matched", "出力音と一致") : estimate.Basis switch
        {
            EstimateBasis.AudioMatch => T("Audio matched", "音声を照合"),
            EstimateBasis.PeakMatch => T("Level match · coarse", "音量変化を照合・概算"),
            EstimateBasis.RecentMatch => T($"Last match {estimate.AgeSeconds} s ago", $"{estimate.AgeSeconds} 秒前の照合値を使用"),
            EstimateBasis.Matching => T("Matching audio", "音声を照合中"),
            _ => T("Waiting for audio", "音声を待機中")
        };
        timing.Text = basis + (result.Corrected && total != null ? T("   ·   Clock corrected", "   ·   時刻補正あり") : "")
            + $"   ·   {DateTime.Now:HH:mm:ss}";
        string linkText = link.Status switch
        {
            LinkStatus.Live when baseline.LinkAtStartMs != null && result.Render == null => T($"BT round trip {link.RoundTripMs:F1} ms   ·   Change {adjusted-baseline.ReceiveMs:+0.0;-0.0;0.0} ms",
                $"BT 直近の往復 {link.RoundTripMs:F1} ms   ·   通信の変化による補正 {adjusted-baseline.ReceiveMs:+0.0;-0.0;0.0} ms"),
            LinkStatus.Live => T($"BT round trip {link.RoundTripMs:F1} ms   ·   No correction",
                $"BT 直近の往復 {link.RoundTripMs:F1} ms   ·   通信補正なし"),
            LinkStatus.Sampling => T($"Measuring link ({link.Samples}/3).", $"BT の応答を確認中（{link.Samples}/3 回）"),
            LinkStatus.Unavailable => T("No valid BT response.", "BT 応答を確認できません。"),
            LinkStatus.Off => T("Link checks off.", "通信確認はオフです。"),
            _ => T("Waiting for playback to check the link.", "再生音を検出すると通信確認を開始します。")
        };
        string totalText = result.Render != null
            ? T("Includes the PC relay. Other PC sounds may affect this match.",
                "PC 内の遅延も含みます。PC で同じ音源を同時に再生すると誤差が生じます。")
            : total != null
            ? T($"Estimated to input {adjusted:F1} ms + PC relay {speaker.Text}. Total rounded to 5 ms.",
                $"受信までの推定 {adjusted:F1} ms ＋ PC 内 {speaker.Text} の合計を 5 ms 単位で表示します。")
            : baseline.ReceiveMs == null ? T("No reliable baseline yet. PC and BT results are independent.",
                "基準を取得するまで総遅延は「—」です。PC 内と BT 通信は個別に更新します。")
            : result.State == PlayerState.Paused ? T("Paused.", "一時停止中です。")
            : T("Waiting for matching audio on the iPhone input and Windows output.",
                "iPhone の受信音と Windows 出力の音を待っています。");
        directStatus.Text = linkText + "\n" + totalText;

        string note = result.State switch
        {
            PlayerState.Unavailable => T("No playback notifications. Audio comparison works independently.",
                "再生通知は利用できません。PC 内の音声照合は継続します。"),
            _ when result.Checking => T("Checking resume response…", "再開応答を確認中です。"),
            _ when result.AgeSeconds != null && !result.HasSink => T("≈ includes other PC audio.", "再開応答・往復の ≈ は他の PC 音声も含む参考値です。"),
            _ when result.AgeSeconds is int age => T($"Resumed {age} s ago.", $"再開から {age} 秒経過しました。"),
            _ => T("These optional measurements are separate from the timeline estimate.", "再開応答と往復は再生位置を使う推定とは別の測定です。")
        };
        status.Text = T("Resume ", "再開応答 ") + ResumeValue(result.ResponseMs) +
            T("   ·   PC play → output ", "   ·   PC 再生指示 → 出力（往復） ") + ResumeValue(result.RoundTripMs) + "\n" + note;
        showOnMain(total != null ? (history ? T("History ", "片道・履歴 ") : T("Est. ", "片道推定 ")) + output.Text : null);
    }

    private void Present(ProbeResult result, bool acoustic)
    {
        static string Value(double? ms) => ms is double value ? $"{value:F0} ms" : "—";
        output.Text = Value(result.OutputMs);
        speaker.Text = Value(result.MicrophoneMs);
        string correction = result.Corrected ? T("   ·   Packet timing", "   ·   受信時刻で補正") : "";
        bool media = mode.SelectedIndex == 1;
        string origin = media ? T("Graph time", "音声取得時刻") : T("Start time", "再生指示時刻");
        timing.Text = $"{origin} ±{Math.Ceiling(result.UncertaintyMs)} ms" + correction + $"   ·   {DateTime.Now:HH:mm:ss}";
        status.Text = result.WaitingForMedia ? T("Waiting for playback.", "再生を待っています。スマホのページで再生してください。")
            : result.UncertaintyMs > 30 ? T("Network response too slow. Retrying…", "LAN の応答が遅いため、今回の値を除外しました。")
            : media && result.OutputMs == null ? T("No unique match. Check Bluetooth routing or wait for clearer audio.",
                "一致を確認できません。無音や反復音では数値を出しません。音声出力先も確認してください。")
            : result.OutputMs == null ? T("No probe at PC output. Check Bluetooth routing and volume.", "出力にテスト音が届きません。スマホの Bluetooth 出力先と音量を確認してください。")
            : acoustic && result.MicrophoneMs == null ? T("No matching mic signal. Move the microphone closer.", "マイクで同じ音を確認できません。スピーカーの近くにマイクを置いてください。")
            : acoustic ? T("Includes speaker, air and microphone delay.", "測定中。マイクの値にはスピーカー、空気中の伝搬、マイクの遅れも含みます。")
            : T("Measuring through Windows output, before the speaker.", "測定中。Windows 出力までの時間です。スピーカーの発音は含みません。");
        showOnMain(result.MicrophoneMs != null ? T("Speaker ", "スピーカー ") + speaker.Text
            : T("PC output ", "PC 出力 ") + output.Text);
    }
}
