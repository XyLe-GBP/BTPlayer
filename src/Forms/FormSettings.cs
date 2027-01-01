using System.Threading;
using Windows.System;

namespace BTPlayer
{
    internal sealed class FormSettings : Form
    {
        private readonly CheckBox checkBoxLowLatency;
        private readonly CheckBox checkBoxKeepUsbReady;
        private readonly CheckBox checkBoxShowOutputPeriod;
        private readonly CheckBox checkBoxXbox;
        private readonly CheckBox checkBoxAutoPlay;
        private readonly CheckBox checkBoxCompatibilityReopen;

        public PlaybackSettings GetSettings() => new(
            checkBoxAutoPlay.Checked, checkBoxCompatibilityReopen.Checked,
            checkBoxLowLatency.Checked, checkBoxKeepUsbReady.Checked, checkBoxShowOutputPeriod.Checked, checkBoxXbox.Checked);

        public FormSettings(PlaybackSettings settings)
        {
            Text = GetUiText("Settings", "設定");
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false;
            MinimizeBox = false;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.CenterParent;
            AutoScaleMode = AutoScaleMode.Dpi;
            AutoScaleDimensions = new SizeF(96, 96);
            ClientSize = new Size(520, 496);
            BackColor = Color.FromArgb(245, 247, 250);

            checkBoxLowLatency = CreateOption(16, settings.LowLatency, GetUiText(
                "Low latency (use the shortest supported output period)",
                "低遅延モード（出力機器が対応する最短周期を使用）"));

            checkBoxKeepUsbReady = CreateOption(54, settings.KeepUsbOutputReady, GetUiText(
                "Keep USB output ready during playback",
                "USB出力を接続時に準備し、再生中も維持する"));
            checkBoxKeepUsbReady.Enabled = settings.LowLatency;
            checkBoxLowLatency.CheckedChanged += (_, _) => checkBoxKeepUsbReady.Enabled = checkBoxLowLatency.Checked;

            var hint = new Label
            {
                Location = new Point(38, 88),
                Size = new Size(456, 48),
                ForeColor = Color.FromArgb(64, 76, 92),
                Text = GetUiText(
                    "Keeps a silent stream open to reduce startup delays after pauses. This may increase power use.",
                    "無音の出力を維持し、再生開始時や無音後の音切れを抑えます。消費電力が増える場合があります。")
            };

            checkBoxCompatibilityReopen = CreateOption(142, settings.CompatibilityReopenOnOpen, GetUiText(
                "Reopen for compatibility if playback is silent after connecting",
                "接続直後に音が出ない機器で互換補正を行う（再オープン）"));
            checkBoxAutoPlay = CreateOption(180, settings.AutoPlayOnDeviceConnected, GetUiText(
                "Automatically open audio when a device is connected",
                "デバイス接続時に自動でOpenする"));
            checkBoxShowOutputPeriod = CreateOption(218, settings.ShowOutputPeriod, GetUiText(
                "Show the Windows output period (updates every second)",
                "出力周期をリアルタイムで表示する（1秒ごとに更新）"));

            checkBoxXbox = CreateOption(256, settings.PrioritizeAudioWithXbox, GetUiText(
                "Prioritize audio with Xbox Bluetooth LE controllers",
                "Xbox コントローラー使用時に音声を優先する（Bluetooth LE）"));
            checkBoxXbox.Enabled = OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000);
            var xboxHint = new Label
            {
                Location = new Point(38, 292),
                Size = new Size(458, 56),
                ForeColor = hint.ForeColor,
                Text = GetUiText(
                    "During playback, request lower radio usage from Windows 11. Controller input may be delayed. Windows may decline the request.",
                    "再生中だけ Windows 11 に通信頻度の調整を依頼します。入力が遅れる場合があります。適用状況はログで確認できます。")
            };
            var soundTip = new Label
            {
                Location = new Point(18, 356),
                Size = new Size(486, 68),
                ForeColor = Color.FromArgb(64, 76, 92),
                Text = GetUiText(
                    "If audio still cuts out, try stereo at 44.1 or 48 kHz in Windows. If you use a wireless controller, compare playback with it connected via USB.",
                    "音切れが続くときは、Windowsの出力をステレオの44.1 kHzまたは48 kHzにして比較してください。無線コントローラーをお使いの場合は、USB接続でも比較できます。")
            };
            var soundSettings = new Button
            {
                Location = new Point(18, 442),
                Size = new Size(218, 34),
                Text = GetUiText("Windows sound settings", "Windowsのサウンド設定"),
                UseVisualStyleBackColor = true
            };
            soundSettings.Click += async (_, _) =>
            {
                try
                {
                    if (await Launcher.LaunchUriAsync(new Uri("ms-settings:sound"))) return;
                }
                catch (Exception) { }
                if (!IsDisposed) MessageBox.Show(this, GetUiText("Could not open sound settings.", "サウンド設定を開けませんでした。"));
            };

            var buttonOk = new Button
            {
                DialogResult = DialogResult.OK,
                Location = new Point(318, 442),
                Size = new Size(90, 32),
                Text = "OK",
                UseVisualStyleBackColor = true
            };

            var buttonCancel = new Button
            {
                DialogResult = DialogResult.Cancel,
                Location = new Point(412, 442),
                Size = new Size(90, 32),
                Text = GetUiText("Cancel", "キャンセル"),
                UseVisualStyleBackColor = true
            };

            Controls.Add(checkBoxLowLatency);
            Controls.Add(checkBoxKeepUsbReady);
            Controls.Add(hint);
            Controls.Add(checkBoxCompatibilityReopen);
            Controls.Add(checkBoxAutoPlay);
            Controls.Add(checkBoxShowOutputPeriod);
            Controls.Add(checkBoxXbox);
            Controls.Add(xboxHint);
            Controls.Add(soundTip);
            Controls.Add(soundSettings);
            Controls.Add(buttonOk);
            Controls.Add(buttonCancel);

            AcceptButton = buttonOk;
            CancelButton = buttonCancel;
        }

        private static CheckBox CreateOption(int top, bool value, string text) => new()
        {
            Checked = value,
            Location = new Point(18, top),
            Size = new Size(486, 32),
            Text = text,
            UseVisualStyleBackColor = true
        };

        private static string GetUiText(string english, string japanese)
        {
            return Thread.CurrentThread.CurrentUICulture.TwoLetterISOLanguageName.Equals("ja", StringComparison.OrdinalIgnoreCase)
                ? japanese
                : english;
        }
    }
}
