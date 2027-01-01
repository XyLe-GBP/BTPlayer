using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Threading;
using Windows.Devices.Enumeration;
using Windows.Devices.Radios;
using Windows.Gaming.Input;
using Windows.Media.Audio;
using Windows.System;
using FontStyle = System.Drawing.FontStyle;
using MessageBox = System.Windows.Forms.MessageBox;
using Localization = BTPlayer.Localizations.Localization;

namespace BTPlayer
{
    public partial class FormMain : Form
    {
        #region NetworkCommon
        private static readonly HttpClientHandler handler = new()
        {
            UseProxy = false,
            UseCookies = false
        };
        private static readonly HttpClient appUpdateChecker = new(handler) { Timeout = TimeSpan.FromSeconds(10) };
        #endregion

        private const string SettingsFileName = "last_device.txt";
        private const string AppSettingsFileName = "settings.txt";
        private const int ClosedStateGracePeriodMs = 15000;
        private const int MaxLogTextLength = 60000;
        private static readonly TimeSpan[] InitialOpenWarmupRefreshDelays =
        [
            TimeSpan.FromMilliseconds(1500),
            TimeSpan.FromSeconds(5),
            TimeSpan.FromSeconds(12)
        ];
        private static readonly TimeSpan[] CompatibilityOpenRefreshDelays =
        [
            TimeSpan.FromMilliseconds(800),
            TimeSpan.FromSeconds(2),
            TimeSpan.FromSeconds(5),
            TimeSpan.FromSeconds(10)
        ];
        private static readonly TimeSpan RecoveryMinimumInterval = TimeSpan.FromSeconds(2);
        private static readonly TimeSpan ControllerRecoveryMinimumInterval = TimeSpan.FromSeconds(5);
        private static readonly TimeSpan CompatibilityReopenDelay = TimeSpan.FromSeconds(2);
        private const int WmAppCommand = 0x0319;
        private static readonly TimeSpan TransientCloseLogInterval = TimeSpan.FromSeconds(5);

        private DeviceWatcher? deviceWatcher;
        private readonly Dictionary<string, DeviceInformation> devices = new();
        private readonly Dictionary<string, AudioPlaybackConnection> audioPlaybackConnections = new();
        private readonly Dictionary<string, CancellationTokenSource> pendingCloseConfirmations = new();
        private readonly Dictionary<string, CancellationTokenSource> pendingOpenWarmupRefreshes = new();
        private readonly Dictionary<string, CancellationTokenSource> pendingCompatibilityReopens = new();
        private readonly Dictionary<string, CancellationTokenSource> pendingTransientOpenRefreshes = new();
        private long? transientClosedAt;
        private long? lastCloseLog;
        private readonly SemaphoreSlim audioConnectionLock = new(1, 1);
        private readonly PlaybackRecovery playbackRecovery;
        private readonly bool audioDiagnosticsMode;

        private readonly LowLatencyOutput lowLatencyOutput;
        private FormLatency? latencyWindow;
        private readonly CancellationTokenSource lifetime = new();
        private PlaybackSettings settings = new();
        private bool playbackBusy;
        private int connectedWirelessGamepadCount;
        private bool gamepadMonitorInitialized;
        private XboxAudioPriority? xboxAudioPriority;
        private bool isClosing;
        private string? currentOpenedDeviceId;
        private string? lastSelectedDeviceId;
        private string? lastPersistedDeviceId;
        private string? pendingRestoreDeviceId;
        private bool suppressSelectionPersistence;
        private bool initialOpenWarmupRefreshScheduled;

        private NotifyIcon? trayIcon;
        private ContextMenuStrip? trayMenu;
        private ToolStripMenuItem? trayShowMenuItem;
        private ToolStripMenuItem? trayConnectMenuItem;
        private ToolStripMenuItem? trayOpenMenuItem;
        private ToolStripMenuItem? trayDisconnectMenuItem;
        private ToolStripMenuItem? trayExitMenuItem;

        private Bitmap? iconDefault;
        private Bitmap? iconReady;
        private Bitmap? iconConnected;
        private Bitmap? iconError;

        private Font? normalListFont;
        private Font? boldListFont;

        public FormMain() : this(audioDiagnosticsMode: false)
        {
        }

        internal FormMain(bool audioDiagnosticsMode)
        {
            this.audioDiagnosticsMode = audioDiagnosticsMode;
            playbackRecovery = new PlaybackRecovery(audioConnectionLock);
            lowLatencyOutput = new LowLatencyOutput(PostDeviceEvent, Log);
            InitializeComponent();
        }

        private async void FormMain_Load(object sender, EventArgs e)
        {
            bool updated = !audioDiagnosticsMode && File.Exists(Path.Combine(AppDirectory, "updated.dat"));

            FileVersionInfo ver = FileVersionInfo.GetVersionInfo(System.Windows.Forms.Application.ExecutablePath);
            if (ver.FileVersion is not null)
            {
                Text = "BlueTooth audio Player - Client " + ver.FileVersion;
                label_Title.Text = "BlueTooth audio Player - Play audio via Bluetooth A2DP Sink(SNK) on Windows. [BTPlayer] ver " + ver.FileVersion;
            }
            else
            {
                Text = "BlueTooth audio Player - Client";
                label_Title.Text = "BlueTooth audio Player - Play audio via Bluetooth A2DP Sink(SNK) on Windows. [BTPlayer]";
            }

            normalListFont = new Font(dataGridView_Device.Font, FontStyle.Regular);
            boldListFont = new Font(dataGridView_Device.Font, FontStyle.Bold);

            iconDefault = CreateStatusIcon(Color.Gray);
            iconReady = CreateStatusIcon(Color.DodgerBlue);
            iconConnected = CreateStatusIcon(Color.SeaGreen);
            iconError = CreateStatusIcon(Color.Crimson);

            InitializeDeviceGrid();
            InitializeTrayIcon();
            InitializePlaybackInputGuard();
            if (!audioDiagnosticsMode)
            {
                InitializeGamepadCoexistenceMonitor();
            }
            LoadLastSelectedDevice();
            LoadAppSettings();
            button_Connect.MouseDown += PrepareOutputOnPress;
            button_Open.MouseDown += PrepareOutputOnPress;
            VisibleChanged += (_, _) =>
            {
                UpdatePeriodDisplay();
                if (!Visible) latencyWindow?.Close();
            };
            Disposed += (_, _) => StopPeriodMonitor();
            UpdatePeriodDisplay();
            if (!audioDiagnosticsMode)
            {
                Log($"Low latency: {settings.LowLatency}, compatibility correction: {settings.CompatibilityReopenOnOpen}");
            }

            SetConnectionState(Localization.ConnectionDisconectCaption);
            Log($"Application started. .NET {Environment.Version}");
            if (audioDiagnosticsMode)
            {
                Text += GetUiText(" [Audio Diagnostics]", " [音声診断]");
                toolStripButton_Settings.Enabled = false;
                toolStripButton_Update.Enabled = false;
                Log("Audio diagnostics enabled: no controller API initialization, automatic refresh/recovery, or runtime tuning.");
                Log("Audio diagnostics: settings are read-only; connect, open, resync and disconnect remain available.");
            }

            toolStripButton_Add.Text = Localization.AddDeviceMenuCaption;
            toolStripButton_Remove.Text = Localization.RemoveDiviceMenuCaption;
            toolStripButton_Refresh.Text = Localization.RefreshDeviceCaption;
            toolStripButton_Settings.Text = GetUiText("Settings", "設定");
            toolStripButton_Latency.Text = GetUiText("Measure latency", "遅延測定");
            toolStripButton_Update.Text = Localization.UpdateMenuCaption;
            toolStripButton_About.Text = Localization.AboutMenuCaption;
            toolStripButton_Exit.Text = Localization.ExitCaption;
            label_DeviceList.Text = Localization.DeviceListCaption;
            label_Log.Text = Localization.LogCaption;

            if (!await EnsureBluetoothAvailableAsync() || isClosing)
            {
                return;
            }

            RefreshConnectionUi();

            StartDeviceWatcher();

            if (updated)
                FinishUpdate();
            else if (!audioDiagnosticsMode)
                await CheckForUpdatesAsync(automatic: true);
        }

        private void FormMain_FormClosing(object sender, FormClosingEventArgs e)
        {
            isClosing = true;
            UpdateXboxPriority();
            latencyWindow?.Close();
            StopPeriodMonitor();
            lifetime.Cancel();
            lowLatencyOutput.Stop();
            SaveLastSelectedDevice();
            DisposeGamepadCoexistenceMonitor();

            if (trayIcon != null)
            {
                trayIcon.Visible = false;
                trayIcon.Dispose();
                trayIcon = null;
            }

            StopDeviceWatcher(false);

            foreach (var pair in audioPlaybackConnections.ToArray())
            {
                ReleaseConnection(pair.Key, GetUiText("Application closing", "アプリ終了"));
            }

            trayMenu?.Dispose();
            iconDefault?.Dispose();
            iconReady?.Dispose();
            iconConnected?.Dispose();
            iconError?.Dispose();
            lifetime.Dispose();
            normalListFont?.Dispose();
            boldListFont?.Dispose();
        }

        private async Task<bool> EnsureBluetoothAvailableAsync()
        {
            try
            {
                var radios = await Radio.GetRadiosAsync();
                if (isClosing) return false;
                var bluetoothRadio = radios.FirstOrDefault(r => r.Kind == RadioKind.Bluetooth);

                if (bluetoothRadio == null)
                {
                    MessageBox.Show(
                        Localization.NotBluetooth,
                        "BlueTooth audio Player",
                        MessageBoxButtons.OK,
                        MessageBoxIcon.Error);

                    Log("Bluetooth radio not found.");
                    Close();
                    return false;
                }

                return true;
            }
            catch (Exception ex)
            {
                if (isClosing) return false;
                MessageBox.Show(
                    string.Format(Localization.BluetoothException, ex.Message),
                    "BlueTooth audio Player",
                    MessageBoxButtons.OK,
                    MessageBoxIcon.Error);

                Log("Bluetooth availability check failed: " + ex.Message);
                Close();
                return false;
            }
        }

        private void EnsureDeviceSelection()
        {
            if (InvokeRequired)
            {
                BeginInvoke(new Action(EnsureDeviceSelection));
                return;
            }

            if (dataGridView_Device.Rows.Count == 0)
            {
                UpdateUiFromSelection();
                return;
            }

            suppressSelectionPersistence = true;

            try
            {
                dataGridView_Device.ClearSelection();

                DataGridViewRow? FindRow(string? id) => id == null ? null :
                    dataGridView_Device.Rows.Cast<DataGridViewRow>()
                        .FirstOrDefault(row => row.Tag is DeviceInformation device && device.Id == id);

                var targetRow = FindRow(currentOpenedDeviceId)
                    ?? FindRow(audioPlaybackConnections.Keys.FirstOrDefault())
                    ?? FindRow(pendingRestoreDeviceId)
                    ?? FindRow(lastSelectedDeviceId)
                    ?? dataGridView_Device.Rows[0];

                targetRow.Selected = true;
                dataGridView_Device.CurrentCell = targetRow.Cells["colName"];
                if (targetRow.Tag is DeviceInformation selectedInfo)
                {
                    if (pendingRestoreDeviceId == selectedInfo.Id) pendingRestoreDeviceId = null;
                    lastSelectedDeviceId = selectedInfo.Id;
                }
            }
            finally
            {
                suppressSelectionPersistence = false;
            }

            UpdateUiFromSelection();
        }

        private async Task AddBluetoothDeviceAsync()
        {
            try
            {
                Log("Opening Windows Bluetooth settings...");
                await Launcher.LaunchUriAsync(new Uri("ms-settings:bluetooth"));
            }
            catch (Exception ex)
            {
                Log("Failed to open Bluetooth settings: " + ex.Message);
                MessageBox.Show(
                    string.Format(Localization.NotOpenBluetoothSettings, ex.Message),
                    "BlueTooth audio Player",
                    MessageBoxButtons.OK,
                    MessageBoxIcon.Error);
            }
        }

        private async Task RemoveSelectedBluetoothDeviceAsync()
        {
            var selectedDevice = GetSelectedDeviceInformation();
            if (selectedDevice == null)
            {
                MessageBox.Show(Localization.BluetoothDeleteDevice);
                return;
            }

            if (playbackBusy || audioPlaybackConnections.ContainsKey(selectedDevice.Id) ||
                currentOpenedDeviceId == selectedDevice.Id)
            {
                MessageBox.Show(Localization.BluetoothAlreadyDeviceDelete);
                return;
            }

            string displayName = string.IsNullOrWhiteSpace(selectedDevice.Name)
                ? Localization.NoNameCaption
                : selectedDevice.Name;

            var confirm = MessageBox.Show(
                string.Format(Localization.BluetoothDeviceDeleteConfirm, $"\"{displayName}\""),
                "BlueTooth audio Player",
                MessageBoxButtons.YesNo,
                MessageBoxIcon.Question);

            if (confirm != DialogResult.Yes)
            {
                return;
            }

            if (playbackBusy || isClosing || audioPlaybackConnections.ContainsKey(selectedDevice.Id)) return;
            playbackBusy = true;
            RefreshConnectionUi();
            try
            {
                Log("Removing device: " + displayName);

                var result = await selectedDevice.Pairing.UnpairAsync();
                if (isClosing) return;

                Log($"Unpair result: {result.Status}");

                if (result.Status == DeviceUnpairingResultStatus.Unpaired ||
                    result.Status == DeviceUnpairingResultStatus.AlreadyUnpaired)
                {
                    if (audioPlaybackConnections.Count == 0)
                    {
                        SetConnectionState(Localization.ConnectionDisconectCaption);
                        StopDeviceWatcher(clearList: true);
                    }
                }
                else
                {
                    MessageBox.Show(
                        string.Format(Localization.BluetoothDeviceDeleteFailedS, result.Status),
                        "BlueTooth audio Player",
                        MessageBoxButtons.OK,
                        MessageBoxIcon.Warning);
                }
            }
            catch (Exception ex)
            {
                if (isClosing) return;
                Log("Remove failed: " + ex.Message);
                MessageBox.Show(
                    string.Format(Localization.BluetoothDeviceDeleteFailed, ex.Message),
                    "BlueTooth audio Player",
                    MessageBoxButtons.OK,
                    MessageBoxIcon.Error);
            }
            finally
            {
                FinishCommand();
            }
        }

        protected override void OnResize(EventArgs e)
        {
            base.OnResize(e);

            AdjustDeviceGridColumnWidths();

            if (WindowState == FormWindowState.Minimized)
            {
                Hide();

                if (trayIcon != null)
                {
                    string connectedName = GetCurrentConnectedDeviceName();

                    trayIcon.BalloonTipIcon = ToolTipIcon.Info;
                    trayIcon.BalloonTipTitle = "BlueTooth audio Player";
                    trayIcon.BalloonTipText = string.IsNullOrWhiteSpace(connectedName)
                        ? Localization.TasktrayMinimized
                        : string.Format(Localization.TasktrayMinimizedwConnected, connectedName);
                    trayIcon.ShowBalloonTip(1000);
                }

                Log("Window minimized to tray.");
            }
        }

        protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
        {
            if (ShouldSuppressPlaybackNavigationInput(keyData))
            {
                return true;
            }

            return base.ProcessCmdKey(ref msg, keyData);
        }

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == WmAppCommand && !string.IsNullOrWhiteSpace(currentOpenedDeviceId))
            {
                return;
            }

            base.WndProc(ref m);
        }

        private bool ShouldSuppressPlaybackNavigationInput(Keys keyData)
        {
            if (string.IsNullOrWhiteSpace(currentOpenedDeviceId))
            {
                return false;
            }

            if ((keyData & (Keys.Control | Keys.Alt)) != Keys.None)
            {
                return false;
            }

            Keys keyCode = keyData & Keys.KeyCode;
            return keyCode is Keys.Enter
                or Keys.Return
                or Keys.Space
                or Keys.Escape
                or Keys.Up
                or Keys.Down
                or Keys.Left
                or Keys.Right
                or Keys.Tab
                or Keys.PageUp
                or Keys.PageDown
                or Keys.Home
                or Keys.End
                or Keys.Select
                or Keys.MediaPlayPause
                or Keys.MediaNextTrack
                or Keys.MediaPreviousTrack
                or Keys.MediaStop;
        }

        private static Bitmap CreateStatusIcon(Color color)
        {
            const int size = 48;
            const int circleSize = 20;
            const int offset = (size - circleSize) / 2;

            Bitmap bmp = new(size, size);

            using (Graphics g = Graphics.FromImage(bmp))
            {
                g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
                g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBicubic;
                g.PixelOffsetMode = System.Drawing.Drawing2D.PixelOffsetMode.HighQuality;
                g.CompositingQuality = System.Drawing.Drawing2D.CompositingQuality.HighQuality;
                g.Clear(Color.Transparent);

                using (SolidBrush brush = new(color))
                {
                    g.FillEllipse(brush, offset, offset, circleSize, circleSize);
                }

                using (Pen pen = new(Color.FromArgb(90, 30, 30, 30), 1.2f))
                {
                    g.DrawEllipse(pen, offset, offset, circleSize, circleSize);
                }
            }

            return bmp;
        }

        private void InitializeDeviceGrid()
        {
            dataGridView_Device.AutoGenerateColumns = false;
            dataGridView_Device.Columns.Clear();
            dataGridView_Device.TabStop = false;

            dataGridView_Device.MultiSelect = false;
            dataGridView_Device.SelectionMode = DataGridViewSelectionMode.FullRowSelect;

            dataGridView_Device.EnableHeadersVisualStyles = false;
            dataGridView_Device.ColumnHeadersDefaultCellStyle.BackColor = Color.FromArgb(245, 247, 250);
            dataGridView_Device.ColumnHeadersDefaultCellStyle.ForeColor = Color.FromArgb(60, 60, 60);
            dataGridView_Device.ColumnHeadersDefaultCellStyle.SelectionBackColor = Color.FromArgb(245, 247, 250);
            dataGridView_Device.ColumnHeadersDefaultCellStyle.SelectionForeColor = Color.FromArgb(60, 60, 60);
            dataGridView_Device.ColumnHeadersDefaultCellStyle.Font = new Font("Yu Gothic UI", 9.5F, FontStyle.Bold);
            dataGridView_Device.ColumnHeadersHeight = 38;
            dataGridView_Device.RowHeadersVisible = false;
            dataGridView_Device.ColumnHeadersHeightSizeMode = DataGridViewColumnHeadersHeightSizeMode.DisableResizing;
            dataGridView_Device.RowHeadersWidthSizeMode = DataGridViewRowHeadersWidthSizeMode.DisableResizing;

            dataGridView_Device.DefaultCellStyle.SelectionBackColor = Color.FromArgb(232, 241, 252);
            dataGridView_Device.DefaultCellStyle.SelectionForeColor = Color.Black;
            dataGridView_Device.DefaultCellStyle.BackColor = Color.White;
            dataGridView_Device.DefaultCellStyle.ForeColor = Color.Black;
            dataGridView_Device.DefaultCellStyle.Font = new Font("Yu Gothic UI", 9.5F, FontStyle.Regular);

            dataGridView_Device.GridColor = Color.FromArgb(235, 238, 242);
            dataGridView_Device.RowTemplate.Height = 34;
            dataGridView_Device.ScrollBars = ScrollBars.Both;

            var colIcon = new DataGridViewImageColumn
            {
                Name = "colIcon",
                HeaderText = "",
                Width = 34,
                MinimumWidth = 34,
                ImageLayout = DataGridViewImageCellLayout.Zoom,
                SortMode = DataGridViewColumnSortMode.NotSortable
            };

            var colName = new DataGridViewTextBoxColumn
            {
                Name = "colName",
                HeaderText = Localization.DeviceName,
                Width = 220,
                MinimumWidth = 180,
                SortMode = DataGridViewColumnSortMode.NotSortable
            };

            var colState = new DataGridViewTextBoxColumn
            {
                Name = "colState",
                HeaderText = Localization.StateCaption,
                Width = 120,
                MinimumWidth = 100,
                SortMode = DataGridViewColumnSortMode.NotSortable
            };

            var colId = new DataGridViewTextBoxColumn
            {
                Name = "colId",
                HeaderText = "ID",
                Width = 500,
                MinimumWidth = 300,
                SortMode = DataGridViewColumnSortMode.NotSortable
            };

            dataGridView_Device.Columns.AddRange(colIcon, colName, colState, colId);
            AdjustDeviceGridColumnWidths();
        }

        private void InitializePlaybackInputGuard()
        {
            KeyPreview = true;
            button_Connect.TabStop = false;
            button_Open.TabStop = false;
            textBox_Log.TabStop = false;
            toolStrip_Main.TabStop = false;
        }

        private void InitializeGamepadCoexistenceMonitor()
        {
            try
            {
                gamepadMonitorInitialized = true;
                Gamepad.GamepadAdded += Gamepad_GamepadAdded;
                Gamepad.GamepadRemoved += Gamepad_GamepadRemoved;
                connectedWirelessGamepadCount = Gamepad.Gamepads.Count(gamepad => gamepad.IsWireless);
                Log("Wireless game controllers at startup: " + connectedWirelessGamepadCount);
            }
            catch (Exception ex)
            {
                DisposeGamepadCoexistenceMonitor();
                Log("Game controller monitor unavailable: " + ex.Message);
            }
        }

        private void DisposeGamepadCoexistenceMonitor()
        {
            if (!gamepadMonitorInitialized)
            {
                return;
            }

            try
            {
                Gamepad.GamepadAdded -= Gamepad_GamepadAdded;
                Gamepad.GamepadRemoved -= Gamepad_GamepadRemoved;
            }
            catch (Exception ex)
            {
                Log("Game controller monitor dispose warning: " + ex.Message);
            }

            gamepadMonitorInitialized = false;
            connectedWirelessGamepadCount = 0;
        }

        private void Gamepad_GamepadAdded(object? sender, Gamepad gamepad)
        {
            PostDeviceEvent(HandleGamepadConnectionChanged);
        }

        private void Gamepad_GamepadRemoved(object? sender, Gamepad gamepad)
        {
            PostDeviceEvent(HandleGamepadConnectionChanged);
        }

        private void HandleGamepadConnectionChanged()
        {
            if (!gamepadMonitorInitialized)
            {
                return;
            }

            UpdateXboxPriority();
            int previousCount = connectedWirelessGamepadCount;
            try
            {
                connectedWirelessGamepadCount = Gamepad.Gamepads.Count(gamepad => gamepad.IsWireless);
            }
            catch
            {
                return;
            }

            if (connectedWirelessGamepadCount == previousCount)
            {
                return;
            }

            Log("Wireless game controllers: " + connectedWirelessGamepadCount);
            if (IsGamepadCoexistenceActive()) CancelControllerCorrections();
        }

        private void CancelControllerCorrections()
        {
            if (!string.IsNullOrWhiteSpace(currentOpenedDeviceId))
            {
                CancelOpenWarmupRefreshes(currentOpenedDeviceId);
                CancelCompatibilityReopen(currentOpenedDeviceId);
                Log("Automatic compatibility refresh paused during wireless controller use.");
            }
        }

        private bool IsGamepadCoexistenceActive()
        {
            return connectedWirelessGamepadCount > 0 ||
                (OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000) && xboxAudioPriority?.HasController == true);
        }

        private void UpdateXboxPriority()
        {
            if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000)) return;
            bool enabled = settings.ShouldAdjustXbox(currentOpenedDeviceId != null && !isClosing, audioDiagnosticsMode);
            if (enabled)
                xboxAudioPriority ??= new XboxAudioPriority(PostDeviceEvent, Log, CancelControllerCorrections);
            xboxAudioPriority?.Refresh(enabled);
        }

        private void PostDeviceEvent(Action callback)
        {
            if (isClosing || IsDisposed || Disposing || !IsHandleCreated)
            {
                return;
            }

            try
            {
                BeginInvoke(new Action(() =>
                {
                    if (!isClosing && !IsDisposed && !Disposing)
                    {
                        callback();
                    }
                }));
            }
            catch (InvalidOperationException)
            {
                // The form handle may be destroyed between the check and post.
            }
        }

        private void RemovePlaybackControlFocus()
        {
            if (InvokeRequired)
            {
                BeginInvoke(new Action(RemovePlaybackControlFocus));
                return;
            }

            if (string.IsNullOrWhiteSpace(currentOpenedDeviceId))
            {
                return;
            }

            ActiveControl = null;
            button_Connect.NotifyDefault(false);
            button_Open.NotifyDefault(false);
        }

        /// <summary>
        /// タスクトレイメニュー
        /// </summary>
        private void InitializeTrayIcon()
        {
            trayMenu = new ContextMenuStrip();

            trayShowMenuItem = new ToolStripMenuItem(Localization.ShowCaption, null, (_, __) => RestoreFromTray());
            trayConnectMenuItem = new ToolStripMenuItem(Localization.ConnectCaption, null, async (_, __) => await RunCommandAsync(PlaybackCommand.Connect, GetSelectedDeviceId()))
            {
                ForeColor = Color.SeaGreen,
            };
            trayOpenMenuItem = new ToolStripMenuItem(Localization.OpenCaption, null, async (_, __) => await OpenOrResyncSelectedDeviceAsync())
            {
                ForeColor = Color.DodgerBlue,
            };
            trayDisconnectMenuItem = new ToolStripMenuItem(Localization.DisconnectCaption, null, async (_, __) => await RunCommandAsync(PlaybackCommand.Disconnect, audioPlaybackConnections.Keys.FirstOrDefault()))
            {
                ForeColor = Color.Crimson,
            };
            trayExitMenuItem = new ToolStripMenuItem(Localization.ExitCaption, null, (_, __) => Close())
            {
                ForeColor = Color.Red,
            };

            trayMenu.Items.Add(trayShowMenuItem);
            trayMenu.Items.Add(new ToolStripSeparator());
            trayMenu.Items.Add(trayConnectMenuItem);
            trayMenu.Items.Add(trayOpenMenuItem);
            trayMenu.Items.Add(trayDisconnectMenuItem);
            trayMenu.Items.Add(new ToolStripSeparator());
            trayMenu.Items.Add(trayExitMenuItem);

            trayIcon = new NotifyIcon
            {
                Text = "BlueTooth audio Player",
                Icon = Icon,
                Visible = true,
                ContextMenuStrip = trayMenu
            };

            trayIcon.DoubleClick += (_, __) => RestoreFromTray();

            UpdateTrayMenuState();
            UpdateTrayTooltip();
        }

        private void RestoreFromTray()
        {
            Show();
            WindowState = FormWindowState.Normal;
            Activate();
        }

        private void SetConnectionState(string text)
        {
            if (InvokeRequired)
            {
                BeginInvoke(new Action(() => SetConnectionState(text)));
                return;
            }

            label_Status.Text = string.Format(Localization.StatusCaption, text);

            if (text.Contains(Localization.ConnectionDisconectCaption, StringComparison.OrdinalIgnoreCase))
            {
                label_Status.ForeColor = Color.Crimson;
            }
            else if (text.Contains(Localization.ConnectionConnectCaption, StringComparison.OrdinalIgnoreCase))
            {
                label_Status.ForeColor = Color.SeaGreen;
            }
            else if (text.Contains(Localization.ConnectionReadyCaption, StringComparison.OrdinalIgnoreCase))
            {
                label_Status.ForeColor = Color.DodgerBlue;
            }
            else if (text.Contains(Localization.ConnectionFailedCaption, StringComparison.OrdinalIgnoreCase) || text.Contains(Localization.ErrorCaption, StringComparison.OrdinalIgnoreCase))
            {
                label_Status.ForeColor = Color.Crimson;
            }
            else
            {
                label_Status.ForeColor = Color.FromArgb(25, 25, 25);
            }
        }

        private void Log(string message)
        {
            if (isClosing || IsDisposed || Disposing)
            {
                return;
            }

            if (InvokeRequired)
            {
                PostDeviceEvent(() => Log(message));
                return;
            }

            string line = $"[{DateTime.Now:HH:mm:ss.fff}] {message}{Environment.NewLine}";
            textBox_Log.AppendText(line);
            TrimLogIfNeeded();
        }

        private void TrimLogIfNeeded()
        {
            if (textBox_Log.TextLength <= MaxLogTextLength)
            {
                return;
            }

            string text = textBox_Log.Text;
            // Leave headroom so long sessions do not rewrite all 60k characters
            // on every subsequent log event.
            int trimLength = text.Length - MaxLogTextLength * 3 / 4;
            int lineBreakIndex = text.IndexOf(Environment.NewLine, trimLength, StringComparison.Ordinal);

            if (lineBreakIndex >= 0)
            {
                trimLength = lineBreakIndex + Environment.NewLine.Length;
            }

            textBox_Log.Text = text[trimLength..];
            textBox_Log.SelectionStart = textBox_Log.TextLength;
            textBox_Log.ScrollToCaret();
        }

        /// <summary>
        /// 行の見た目更新
        /// </summary>
        private void RefreshDeviceRowAppearance()
        {
            if (InvokeRequired)
            {
                BeginInvoke(new Action(RefreshDeviceRowAppearance));
                return;
            }

            bool anyDeviceConnected = audioPlaybackConnections.Count > 0;

            foreach (DataGridViewRow row in dataGridView_Device.Rows)
            {
                if (row.Tag is not DeviceInformation info)
                {
                    continue;
                }

                string state = Convert.ToString(row.Cells["colState"].Value) ?? string.Empty;
                bool isOpened = currentOpenedDeviceId == info.Id;
                bool isReady = audioPlaybackConnections.ContainsKey(info.Id);

                row.DefaultCellStyle.Font = normalListFont ?? dataGridView_Device.Font;
                row.DefaultCellStyle.BackColor = Color.White;
                row.DefaultCellStyle.ForeColor = Color.Black;

                if (isOpened || state == Localization.ConnectionConnectCaption)
                {
                    row.DefaultCellStyle.BackColor = Color.Honeydew;
                    row.DefaultCellStyle.ForeColor = Color.Black;
                    row.DefaultCellStyle.Font = boldListFont ?? dataGridView_Device.Font;
                    row.Cells["colIcon"].Value = iconConnected;
                }
                else if (isReady || state == Localization.ConnectionReadyCaption)
                {
                    row.DefaultCellStyle.BackColor = Color.AliceBlue;
                    row.DefaultCellStyle.ForeColor = Color.Black;
                    row.Cells["colIcon"].Value = iconReady;
                }
                else if (state == Localization.ErrorCaption || state.Contains(Localization.ConnectionFailedCaption, StringComparison.OrdinalIgnoreCase))
                {
                    row.DefaultCellStyle.BackColor = Color.MistyRose;
                    row.DefaultCellStyle.ForeColor = Color.Black;
                    row.Cells["colIcon"].Value = iconError;
                }
                else
                {
                    row.DefaultCellStyle.BackColor = Color.White;
                    row.DefaultCellStyle.ForeColor = anyDeviceConnected
                        ? Color.FromArgb(140, 140, 140)
                        : Color.Black;
                    row.Cells["colIcon"].Value = iconDefault;
                }
            }
        }

        /// <summary>
        /// 失敗表示リセット
        /// </summary>
        private void ResetInactiveFailureStates()
        {
            if (InvokeRequired)
            {
                BeginInvoke(new Action(ResetInactiveFailureStates));
                return;
            }

            foreach (DataGridViewRow row in dataGridView_Device.Rows)
            {
                if (row.Tag is not DeviceInformation info)
                {
                    continue;
                }

                string state = Convert.ToString(row.Cells["colState"].Value) ?? string.Empty;

                bool isFailureState =
                    state.Equals(Localization.OpenFailedCaption, StringComparison.OrdinalIgnoreCase) ||
                    state.StartsWith(Localization.OpenFailedCaption + ":", StringComparison.OrdinalIgnoreCase) ||
                    state.Equals(Localization.ErrorCaption, StringComparison.OrdinalIgnoreCase);

                if (!isFailureState)
                {
                    continue;
                }

                if (audioPlaybackConnections.ContainsKey(info.Id))
                {
                    continue;
                }

                row.Cells["colState"].Value = Localization.DetectedCaption;
            }
        }

        /// <summary>
        /// 状態更新 helper
        /// </summary>
        /// <param name="deviceId"></param>
        /// <param name="state"></param>
        private void SetDeviceRowState(string deviceId, string state)
        {
            if (InvokeRequired)
            {
                BeginInvoke(new Action(() => SetDeviceRowState(deviceId, state)));
                return;
            }

            foreach (DataGridViewRow row in dataGridView_Device.Rows)
            {
                if (row.Tag is DeviceInformation info && info.Id == deviceId)
                {
                    row.Cells["colState"].Value = state;
                    break;
                }
            }
        }

        // Update系ヘルパー

        private void UpdateActionButtons()
        {
            string? id = GetSelectedDeviceId();
            bool prepared = id != null && audioPlaybackConnections.ContainsKey(id);
            button_Open.Enabled = !playbackBusy && prepared;
            button_Open.Text = prepared && currentOpenedDeviceId == id ? GetResyncCaption() : Localization.OpenCaption;
            button_Connect.Enabled = !playbackBusy && id != null && (prepared || audioPlaybackConnections.Count == 0);
            button_Connect.Text = prepared ? Localization.DisconnectCaption : Localization.ConnectCaption;
            toolStripButton_Settings.Enabled = !playbackBusy && !audioDiagnosticsMode;
            toolStripButton_Refresh.Enabled = !playbackBusy;
            toolStripButton_Remove.Enabled = !playbackBusy;
            UpdateActionButtonStyle();
        }

        private void UpdateTrayMenuState()
        {
            if (InvokeRequired)
            {
                BeginInvoke(new Action(UpdateTrayMenuState));
                return;
            }

            var selectedDeviceId = GetSelectedDeviceId();
            bool hasSelection = selectedDeviceId != null;
            bool hasConnection = selectedDeviceId != null && audioPlaybackConnections.ContainsKey(selectedDeviceId);
            bool isOpened = hasSelection && currentOpenedDeviceId == selectedDeviceId;
            bool anyDeviceConnected = audioPlaybackConnections.Count > 0;

            string selectedDeviceName = TrimMenuDeviceName(GetSelectedDeviceDisplayName());
            string connectedDeviceName = TrimMenuDeviceName(GetCurrentConnectedDeviceName());

            string connectSuffix = string.IsNullOrWhiteSpace(selectedDeviceName)
                ? string.Empty
                : $"    [{selectedDeviceName}]";

            string disconnectSuffix = string.IsNullOrWhiteSpace(connectedDeviceName)
                ? string.Empty
                : $"    [{connectedDeviceName}]";

            if (trayConnectMenuItem != null)
            {
                trayConnectMenuItem.Text = Localization.ConnectCaption + connectSuffix;
                trayConnectMenuItem.Enabled = !playbackBusy && hasSelection && !anyDeviceConnected;
                trayConnectMenuItem.ForeColor = Color.SeaGreen;
            }

            if (trayOpenMenuItem != null)
            {
                trayOpenMenuItem.Text = (isOpened ? GetResyncCaption() : Localization.OpenCaption) + connectSuffix;
                trayOpenMenuItem.Enabled = !playbackBusy && hasConnection;
            }

            if (trayDisconnectMenuItem != null)
            {
                trayDisconnectMenuItem.Text = Localization.DisconnectCaption + disconnectSuffix;
                trayDisconnectMenuItem.Enabled = !playbackBusy && anyDeviceConnected;
            }
        }

        private void UpdateTrayTooltip()
        {
            if (InvokeRequired)
            {
                BeginInvoke(new Action(UpdateTrayTooltip));
                return;
            }

            if (trayIcon == null)
            {
                return;
            }

            string tooltip = "BlueTooth audio Player";
            string connectedName = GetCurrentConnectedDeviceName();

            if (!string.IsNullOrWhiteSpace(connectedName))
            {
                tooltip = $"BlueTooth audio Player - " + string.Format(Localization.ConnectedNameCaption, connectedName);
            }
            else if (!string.IsNullOrWhiteSpace(lastSelectedDeviceId) &&
                     devices.TryGetValue(lastSelectedDeviceId, out var selectedDevice))
            {
                string deviceName = string.IsNullOrWhiteSpace(selectedDevice.Name)
                    ? Localization.NoNameCaption
                    : selectedDevice.Name;

                tooltip = $"BlueTooth audio Player - " + string.Format(Localization.SelectedNameCaption, deviceName);
            }

            if (tooltip.Length > 63)
            {
                tooltip = tooltip.Substring(0, 63);
            }

            trayIcon.Text = tooltip;
        }

        private void UpdateActionButtonStyle()
        {
            if (InvokeRequired)
            {
                BeginInvoke(new Action(UpdateActionButtonStyle));
                return;
            }

            var selectedDeviceId = GetSelectedDeviceId();

            bool selectedIsPrepared =
                selectedDeviceId != null &&
                audioPlaybackConnections.ContainsKey(selectedDeviceId);

            // 基本色
            Color activeBlue = Color.FromArgb(0, 120, 215);
            Color darkBlack = Color.FromArgb(32, 32, 32);
            Color disabledGray = Color.FromArgb(160, 160, 160);
            Color disabledText = Color.White;

            // まず初期化
            button_Connect.ForeColor = Color.White;
            button_Open.ForeColor = Color.White;

            // 選択中デバイスが Connect 済みなら Open 側を主操作に
            if (selectedIsPrepared)
            {
                button_Connect.BackColor = darkBlack;
                button_Open.BackColor = activeBlue;
            }
            else
            {
                button_Connect.BackColor = activeBlue;
                button_Open.BackColor = darkBlack;
            }

            // 無効ボタンは色を落とす
            if (!button_Connect.Enabled)
            {
                button_Connect.BackColor = disabledGray;
                button_Connect.ForeColor = disabledText;
            }

            if (!button_Open.Enabled)
            {
                button_Open.BackColor = disabledGray;
                button_Open.ForeColor = disabledText;
            }
        }

        private void RefreshConnectionUi()
        {
            if (isClosing || IsDisposed) return;
            UpdateActionButtons();
            UpdateTrayMenuState();
            RefreshDeviceRowAppearance();
            UpdateTrayTooltip();
        }

        private void UpdateUiFromSelection()
        {
            if (InvokeRequired)
            {
                BeginInvoke(new Action(UpdateUiFromSelection));
                return;
            }

            string? selectedId = GetSelectedDeviceId();

            if (selectedId != null && !isClosing && !playbackBusy && !suppressSelectionPersistence &&
                audioPlaybackConnections.Count == 0 && pendingRestoreDeviceId == null && lastPersistedDeviceId != selectedId)
            {
                lastSelectedDeviceId = selectedId;
                SaveLastSelectedDevice();
            }

            RefreshConnectionUi();
        }

        // Get系ヘルパー

        private string? GetSelectedDeviceId() => GetSelectedDeviceInformation()?.Id;

        private DeviceInformation? GetSelectedDeviceInformation() =>
            dataGridView_Device.SelectedRows.Count > 0
                ? dataGridView_Device.SelectedRows[0].Tag as DeviceInformation
                : null;

        private static string SettingsPath(string fileName, bool forWrite = false)
        {
            string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "BTPlayer");
            if (forWrite) Directory.CreateDirectory(dir);
            return Path.Combine(dir, fileName);
        }

        private static string GetUiText(string english, string japanese)
        {
            return Thread.CurrentThread.CurrentUICulture.TwoLetterISOLanguageName.Equals("ja", StringComparison.OrdinalIgnoreCase)
                ? japanese
                : english;
        }

        private static string GetResyncCaption()
        {
            return GetUiText("Resync", "再同期");
        }

        private static string GetResyncingCaption()
        {
            return GetUiText("Resyncing", "再同期中");
        }

        private string GetCurrentConnectedDeviceName()
        {
            string? deviceId = currentOpenedDeviceId ?? audioPlaybackConnections.Keys.FirstOrDefault();
            if (deviceId != null && devices.TryGetValue(deviceId, out var openedDevice))
            {
                return string.IsNullOrWhiteSpace(openedDevice.Name)
                    ? Localization.NoNameCaption
                    : openedDevice.Name;
            }

            return string.Empty;
        }

        private string GetSelectedDeviceDisplayName()
        {
            string? selectedDeviceId = GetSelectedDeviceId();
            if (string.IsNullOrWhiteSpace(selectedDeviceId))
            {
                return string.Empty;
            }

            return GetDeviceDisplayName(selectedDeviceId);
        }

        private void SaveLastSelectedDevice()
        {
            if (audioDiagnosticsMode)
            {
                return;
            }

            try
            {
                string? selectedDeviceId = GetSelectedDeviceId();
                if (!string.IsNullOrWhiteSpace(selectedDeviceId))
                {
                    lastSelectedDeviceId = selectedDeviceId;
                }

                if (lastSelectedDeviceId != null && lastPersistedDeviceId != lastSelectedDeviceId)
                {
                    File.WriteAllText(SettingsPath(SettingsFileName, forWrite: true), lastSelectedDeviceId);
                    lastPersistedDeviceId = lastSelectedDeviceId;
                }
            }
            catch (Exception ex)
            {
                Log("Failed to save last selected device: " + ex.Message);
            }
        }

        private void LoadLastSelectedDevice()
        {
            try
            {
                string path = SettingsPath(SettingsFileName);
                if (File.Exists(path))
                {
                    string value = File.ReadAllText(path).Trim();
                    if (!string.IsNullOrWhiteSpace(value))
                    {
                        lastSelectedDeviceId = lastPersistedDeviceId = value;
                        pendingRestoreDeviceId = value;
                        Log("Loaded last selected device.");
                    }
                }
            }
            catch (Exception ex)
            {
                Log("Failed to load last selected device: " + ex.Message);
            }
        }

        private void LoadAppSettings()
        {
            try
            {
                string path = SettingsPath(AppSettingsFileName);
                if (File.Exists(path)) settings = PlaybackSettings.Parse(File.ReadLines(path));
            }
            catch (Exception ex)
            {
                Log("Failed to load app settings: " + ex.Message);
            }
        }

        private void ToolStripButton_Latency_Click(object? sender, EventArgs e)
        {
            if (latencyWindow != null)
            {
                latencyWindow.Activate();
                return;
            }

            string title = GetUiText("Measure latency", "遅延測定");
            latencyWindow = new FormLatency(value => toolStripButton_Latency.Text = value ?? title)
            {
                OpenSource = () => currentOpenedDeviceId
            };
            latencyWindow.FormClosed += (_, _) =>
            {
                latencyWindow = null;
                toolStripButton_Latency.Text = title;
            };
            latencyWindow.SetConnected(currentOpenedDeviceId != null && transientClosedAt == null);
            latencyWindow.Show(this);
        }

        private void ToolStripButton_Settings_Click(object sender, EventArgs e)
        {
            if (audioDiagnosticsMode) return;
            using var dialog = new FormSettings(settings);
            if (dialog.ShowDialog(this) != DialogResult.OK || isClosing) return;

            var previous = settings;
            settings = dialog.GetSettings();
            if (previous.PrioritizeAudioWithXbox != settings.PrioritizeAudioWithXbox) UpdateXboxPriority();
            UpdatePeriodDisplay();
            if (currentOpenedDeviceId is string id &&
                (previous.LowLatency != settings.LowLatency ||
                 previous.CompatibilityReopenOnOpen != settings.CompatibilityReopenOnOpen))
            {
                CancelOpenWarmupRefreshes(id);
                CancelCompatibilityReopen(id);
            }
            if (previous.LowLatency != settings.LowLatency || previous.KeepUsbOutputReady != settings.KeepUsbOutputReady)
                UpdateOutputMode();

            try
            {
                File.WriteAllLines(SettingsPath(AppSettingsFileName, forWrite: true), settings.ToLines());
                Log($"Settings saved. Auto open: {settings.AutoPlayOnDeviceConnected}, compatibility: {settings.CompatibilityReopenOnOpen}, low latency: {settings.LowLatency}, keep USB ready: {settings.KeepUsbOutputReady}");
            }
            catch (Exception ex)
            {
                Log("Failed to save app settings: " + ex.Message);
            }
        }

        private void ClearOtherConnectedStates(string keepDeviceId)
        {
            if (InvokeRequired)
            {
                BeginInvoke(new Action(() => ClearOtherConnectedStates(keepDeviceId)));
                return;
            }

            foreach (DataGridViewRow row in dataGridView_Device.Rows)
            {
                if (row.Tag is not DeviceInformation info)
                {
                    continue;
                }

                if (info.Id == keepDeviceId)
                {
                    continue;
                }

                string state = Convert.ToString(row.Cells["colState"].Value) ?? string.Empty;
                if (state == Localization.ConnectionConnectCaption)
                {
                    row.Cells["colState"].Value = audioPlaybackConnections.ContainsKey(info.Id)
                        ? Localization.ConnectionReadyCaption
                        : Localization.ConnectionDisconectCaption;
                }
            }
        }

        private void DeviceWatcher_Added(DeviceWatcher sender, DeviceInformation deviceInfo)
        {
            if (InvokeRequired)
            {
                PostDeviceEvent(() => DeviceWatcher_Added(sender, deviceInfo));
                return;
            }

            if (isClosing || IsDisposed || !ReferenceEquals(sender, deviceWatcher))
            {
                return;
            }

            if (devices.ContainsKey(deviceInfo.Id))
            {
                return;
            }

            devices[deviceInfo.Id] = deviceInfo;

            string name = string.IsNullOrWhiteSpace(deviceInfo.Name)
                ? Localization.NoNameCaption
                : deviceInfo.Name;

            string initialState;
            Bitmap? initialIcon;

            if (currentOpenedDeviceId == deviceInfo.Id)
            {
                initialState = Localization.ConnectionConnectCaption;
                initialIcon = iconConnected;
            }
            else if (audioPlaybackConnections.ContainsKey(deviceInfo.Id))
            {
                initialState = Localization.ConnectionReadyCaption;
                initialIcon = iconReady;
            }
            else
            {
                initialState = Localization.DetectedCaption;
                initialIcon = iconDefault;
            }

            int rowIndex = dataGridView_Device.Rows.Add(
                initialIcon!,
                name,
                initialState,
                deviceInfo.Id);

            dataGridView_Device.Rows[rowIndex].Tag = deviceInfo;

            Log("Device detected: " + name);
            EnsureDeviceSelection();
            AdjustDeviceGridColumnWidths();
        }

        private void DeviceWatcher_Updated(DeviceWatcher sender, DeviceInformationUpdate update)
        {
            if (InvokeRequired)
            {
                PostDeviceEvent(() => DeviceWatcher_Updated(sender, update));
                return;
            }

            if (isClosing || IsDisposed || !ReferenceEquals(sender, deviceWatcher))
            {
                return;
            }

            if (!devices.TryGetValue(update.Id, out var existingDevice))
            {
                return;
            }

            existingDevice.Update(update);

            foreach (DataGridViewRow row in dataGridView_Device.Rows)
            {
                if (row.Tag is DeviceInformation info && info.Id == update.Id)
                {
                    row.Cells["colName"].Value = string.IsNullOrWhiteSpace(existingDevice.Name)
                        ? Localization.NoNameCaption
                        : existingDevice.Name;

                    row.Cells["colId"].Value = existingDevice.Id;
                    break;
                }
            }

            UpdateTrayTooltip();
            AdjustDeviceGridColumnWidths();
        }

        private void DeviceWatcher_Removed(DeviceWatcher sender, DeviceInformationUpdate update)
        {
            if (InvokeRequired)
            {
                PostDeviceEvent(() => DeviceWatcher_Removed(sender, update));
                return;
            }

            if (isClosing || IsDisposed || !ReferenceEquals(sender, deviceWatcher))
            {
                return;
            }

            if (audioPlaybackConnections.ContainsKey(update.Id) ||
                currentOpenedDeviceId == update.Id)
            {
                Log("Active audio device removal reported by watcher; keeping playback connection.");
                return;
            }

            devices.Remove(update.Id);

            DataGridViewRow? removeRow = null;
            foreach (DataGridViewRow row in dataGridView_Device.Rows)
            {
                if (row.Tag is DeviceInformation info && info.Id == update.Id)
                {
                    removeRow = row;
                    break;
                }
            }

            if (removeRow != null)
            {
                string removedName = Convert.ToString(removeRow.Cells["colName"].Value) ?? Localization.NoNameCaption;
                dataGridView_Device.Rows.Remove(removeRow);
                Log("Device removed: " + removedName);
            }

            RefreshConnectionUi();
            AdjustDeviceGridColumnWidths();
        }

        /// <summary>
        /// A2DP SNKで音声を流す
        /// </summary>
        /// <param name="sender"></param>
        /// <param name="args"></param>
        private void AudioPlaybackConnection_ConnectionStateChanged(AudioPlaybackConnection sender, object args)
        {
            if (InvokeRequired)
            {
                PostDeviceEvent(() => AudioPlaybackConnection_ConnectionStateChanged(sender, args));
                return;
            }

            if (isClosing || IsDisposed)
            {
                return;
            }

            string? matchedDeviceId = null;

            foreach (var pair in audioPlaybackConnections)
            {
                if (ReferenceEquals(pair.Value, sender))
                {
                    matchedDeviceId = pair.Key;
                    break;
                }
            }

            // An old connection can still have a notification queued after resync.
            if (matchedDeviceId == null)
            {
                return;
            }

            AudioPlaybackConnectionState state = sender.State;
            if (state == AudioPlaybackConnectionState.Opened)
            {
                bool alreadyOpen = currentOpenedDeviceId == matchedDeviceId;
                MarkOpened(matchedDeviceId);
                if (alreadyOpen) return;
            }
            else if (state == AudioPlaybackConnectionState.Closed)
            {
                latencyWindow?.SetConnected(false);
                if (audioDiagnosticsMode)
                {
                    Log("Audio diagnostics: Closed state observed; connection retained until manual action.");
                    return;
                }

                if (currentOpenedDeviceId == matchedDeviceId)
                {
                    CancelOpenWarmupRefreshes(matchedDeviceId);
                    CancelCompatibilityReopen(matchedDeviceId);
                    LogTransientCloseDetected(matchedDeviceId);
                    ScheduleTransientOpenRefreshes(sender, matchedDeviceId);
                    ScheduleCloseConfirmation(sender, matchedDeviceId);
                }
                return;
            }
            else
            {
                if (currentOpenedDeviceId == matchedDeviceId)
                {
                    return;
                }

                SetDeviceRowState(matchedDeviceId, Localization.ConnectionUnknownCaption);
                Log("State changed: Unknown - " + GetDeviceDisplayName(matchedDeviceId));
                SetConnectionState(Localization.ConnectionUnknownCaption);
            }

            RefreshConnectionUi();
            ResumeDeviceWatcherIfIdle();
        }

        private void ScheduleCloseConfirmation(AudioPlaybackConnection connection, string deviceId)
        {
            if (pendingCloseConfirmations.ContainsKey(deviceId))
            {
                return;
            }

            var cancellation = new CancellationTokenSource();
            pendingCloseConfirmations[deviceId] = cancellation;
            _ = ConfirmClosedStateAfterDelayAsync(connection, deviceId, cancellation);
        }

        private void LogTransientCloseDetected(string deviceId)
        {
            transientClosedAt ??= Stopwatch.GetTimestamp();
            if (lastCloseLog is long timestamp && Stopwatch.GetElapsedTime(timestamp) < TransientCloseLogInterval)
                return;

            lastCloseLog = Stopwatch.GetTimestamp();
            Log("Transient closed state detected: " + GetDeviceDisplayName(deviceId) +
                "; wireless controllers=" + connectedWirelessGamepadCount);
        }

        private async Task ConfirmClosedStateAfterDelayAsync(
            AudioPlaybackConnection connection,
            string deviceId,
            CancellationTokenSource cancellation)
        {
            CancellationToken token = cancellation.Token;
            try
            {
                await playbackRecovery.RunAfterDelayAsync(
                    TimeSpan.FromMilliseconds(ClosedStateGracePeriodMs),
                    () => !isClosing && !IsDisposed &&
                        pendingCloseConfirmations.TryGetValue(deviceId, out var pending) &&
                        ReferenceEquals(pending, cancellation) &&
                        audioPlaybackConnections.TryGetValue(deviceId, out var currentConnection) &&
                        ReferenceEquals(currentConnection, connection) &&
                        connection.State == AudioPlaybackConnectionState.Closed,
                    () =>
                    {
                        ConfirmClosedState(deviceId);
                        return Task.CompletedTask;
                    },
                    token);
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                Log("Close confirmation failed: " + ex.Message);
            }
            finally
            {
                if (pendingCloseConfirmations.TryGetValue(deviceId, out var pending) &&
                    ReferenceEquals(pending, cancellation))
                {
                    pendingCloseConfirmations.Remove(deviceId);
                }

                cancellation.Dispose();
            }
        }

        private void ConfirmClosedState(string deviceId)
        {
            ReleaseConnection(deviceId, "Confirmed close");
            SetDeviceRowState(deviceId, Localization.ConnectionDisconectCaption);
            SetConnectionState(Localization.ConnectionDisconectCaption);
            Log("State changed: Disconnected - " + GetDeviceDisplayName(deviceId));

            RefreshConnectionUi();
            ResumeDeviceWatcherIfIdle();
        }

        private void CancelPendingCloseConfirmation(string deviceId)
        {
            if (pendingCloseConfirmations.Remove(deviceId, out var cancellation))
                cancellation.Cancel();
        }

        private void ScheduleTransientOpenRefreshes(
            AudioPlaybackConnection connection,
            string deviceId)
        {
            if (audioDiagnosticsMode || pendingTransientOpenRefreshes.ContainsKey(deviceId))
            {
                return;
            }

            var cancellation = new CancellationTokenSource();
            pendingTransientOpenRefreshes[deviceId] = cancellation;
            _ = RefreshOpenAfterTransientCloseAsync(connection, deviceId, cancellation);
        }

        private async Task RefreshOpenAfterTransientCloseAsync(
            AudioPlaybackConnection connection,
            string deviceId,
            CancellationTokenSource cancellation)
        {
            CancellationToken token = cancellation.Token;

            try
            {
                await playbackRecovery.RecoverAsync(
                    playbackRecovery.BeginClose(settings.LowLatency, IsGamepadCoexistenceActive()),
                    () => IsGamepadCoexistenceActive()
                        ? ControllerRecoveryMinimumInterval
                        : RecoveryMinimumInterval,
                    () => !isClosing && !IsDisposed &&
                        currentOpenedDeviceId == deviceId &&
                        audioPlaybackConnections.TryGetValue(deviceId, out var currentConnection) &&
                        ReferenceEquals(currentConnection, connection) &&
                        connection.State == AudioPlaybackConnectionState.Closed,
                    async () =>
                    {
                        Log("Transient audio recovery attempt: " + GetDeviceDisplayName(deviceId));
                        try
                        {
                            var result = await connection.OpenAsync();
                            if (isClosing || token.IsCancellationRequested) return true;
                            Log("Transient audio recovery result: " + result.Status + " - " + GetDeviceDisplayName(deviceId));
                            if (connection.State == AudioPlaybackConnectionState.Opened)
                            {
                                MarkOpened(deviceId);
                                return true;
                            }
                            // A system denial is terminal. Normal close confirmation still runs.
                            return result.Status == AudioPlaybackConnectionOpenResultStatus.DeniedBySystem;
                        }
                        catch (System.Runtime.InteropServices.COMException ex) when (!isClosing && !token.IsCancellationRequested)
                        {
                            Log($"Transient Open failed (0x{ex.HResult:X8}).");
                            return false;
                        }
                    },
                    token,
                    () => IsGamepadCoexistenceActive() ? PlaybackRecovery.ControllerGrace : TimeSpan.Zero);
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                Log("Transient audio recovery failed: " + ex.Message);
            }
            finally
            {
                if (pendingTransientOpenRefreshes.TryGetValue(deviceId, out var currentCancellation) &&
                    ReferenceEquals(currentCancellation, cancellation))
                {
                    pendingTransientOpenRefreshes.Remove(deviceId);
                }

                cancellation.Dispose();
            }
        }

        private void CancelTransientOpenRefreshes(string deviceId)
        {
            if (!pendingTransientOpenRefreshes.Remove(deviceId, out var cancellation))
            {
                return;
            }

            cancellation.Cancel();
        }

        private void PrepareOutputOnPress(object? sender, MouseEventArgs e)
        {
            if (e.Button != MouseButtons.Left || playbackBusy || isClosing ||
                !settings.ShouldPrewarm(audioDiagnosticsMode) || currentOpenedDeviceId != null) return;
            if (sender == button_Connect && audioPlaybackConnections.Count != 0) return;
            lowLatencyOutput.Prepare();
        }

        private void ScheduleCorrection(string deviceId, AudioPlaybackConnection connection, bool afterResync)
        {
            var correction = settings.GetCorrection(
                GetDeviceDisplayName(deviceId), audioDiagnosticsMode, IsGamepadCoexistenceActive(), afterResync);
            if (correction == OpenCorrection.None) return;
            if (correction == OpenCorrection.InitialWarmup)
            {
                if (initialOpenWarmupRefreshScheduled) return;
                initialOpenWarmupRefreshScheduled = true;
            }

            CancelOpenWarmupRefreshes(deviceId);
            if (!settings.LowLatency || correction != OpenCorrection.Reconnect)
            {
                var cancellation = new CancellationTokenSource();
                pendingOpenWarmupRefreshes[deviceId] = cancellation;
                var delays = correction == OpenCorrection.InitialWarmup
                    ? InitialOpenWarmupRefreshDelays
                    : CompatibilityOpenRefreshDelays;
                _ = RefreshOpenAfterWarmupDelaysAsync(deviceId, connection, delays, cancellation);
            }

            if (correction == OpenCorrection.Reconnect)
            {
                CancelCompatibilityReopen(deviceId);
                var reopen = new CancellationTokenSource();
                pendingCompatibilityReopens[deviceId] = reopen;
                _ = ReopenForCompatibilityAfterDelayAsync(deviceId, connection, reopen);
            }
        }

        private async Task RefreshOpenAfterWarmupDelaysAsync(
            string deviceId,
            AudioPlaybackConnection connection,
            TimeSpan[] refreshDelays,
            CancellationTokenSource cancellation)
        {
            CancellationToken token = cancellation.Token;
            try
            {
                if (settings.LowLatency)
                {
                    // The compatibility preference describes silence, not an
                    // instruction to reopen a healthy connection four times.
                    if (!await WaitForQuietOutputAsync(refreshDelays[0], token)) return;
                    refreshDelays = [TimeSpan.Zero];
                }
                TimeSpan previousDelay = TimeSpan.Zero;
                foreach (TimeSpan delay in refreshDelays)
                {
                    // Keep gaps between calls even when a previous Open is slow.
                    await playbackRecovery.RunAfterDelayAsync(
                        delay - previousDelay,
                        () => !isClosing && !IsDisposed && !playbackBusy && !IsGamepadCoexistenceActive() &&
                            currentOpenedDeviceId == deviceId &&
                            audioPlaybackConnections.TryGetValue(deviceId, out var currentConnection) &&
                            ReferenceEquals(currentConnection, connection) &&
                            connection.State == AudioPlaybackConnectionState.Opened,
                        async () =>
                        {
                            var result = await connection.OpenAsync();
                            Log("Initial open warm-up refresh: " + result.Status + " - " + GetDeviceDisplayName(deviceId));
                        },
                        token);
                    previousDelay = delay;
                }
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                Log("Initial open warm-up refresh failed: " + ex.Message);
            }
            finally
            {
                if (pendingOpenWarmupRefreshes.TryGetValue(deviceId, out var pending) &&
                    ReferenceEquals(pending, cancellation))
                {
                    pendingOpenWarmupRefreshes.Remove(deviceId);
                }

                cancellation.Dispose();
            }
        }

        private void CancelOpenWarmupRefreshes(string deviceId)
        {
            if (!pendingOpenWarmupRefreshes.Remove(deviceId, out var cancellation))
            {
                return;
            }

            cancellation.Cancel();
        }

        private async Task<bool> WaitForQuietOutputAsync(TimeSpan delay, CancellationToken token)
        {
            bool quiet = await Task.Run(() => WindowsAudio.RemainedQuiet(delay, token), token);
            token.ThrowIfCancellationRequested();
            if (!quiet) Log("Audio output active. Skipped compatibility reopen.");
            return quiet;
        }

        private async Task ReopenForCompatibilityAfterDelayAsync(
            string deviceId,
            AudioPlaybackConnection originalConnection,
            CancellationTokenSource cancellation)
        {
            CancellationToken token = cancellation.Token;
            try
            {
                var delay = CompatibilityReopenDelay;
                if (settings.LowLatency)
                {
                    if (!await WaitForQuietOutputAsync(delay, token)) return;
                    delay = TimeSpan.Zero;
                }
                await playbackRecovery.RunAfterDelayAsync(
                    delay,
                    () => !isClosing && !IsDisposed && !playbackBusy && !IsGamepadCoexistenceActive() &&
                        currentOpenedDeviceId == deviceId &&
                        audioPlaybackConnections.TryGetValue(deviceId, out var currentConnection) &&
                        ReferenceEquals(currentConnection, originalConnection) &&
                        originalConnection.State == AudioPlaybackConnectionState.Opened,
                    async () =>
                    {
                        // Once teardown starts, only shutdown may abort the replacement.
                        pendingCompatibilityReopens.Remove(deviceId);
                        playbackBusy = true;
                        try
                        {
                            await ExecuteCommandAsync(PlaybackCommand.Resync, deviceId, automatic: true);
                        }
                        finally
                        {
                            FinishCommand();
                        }
                    },
                    token);
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                Log("Compatibility resync failed: " + ex.Message);
            }
            finally
            {
                if (pendingCompatibilityReopens.TryGetValue(deviceId, out var currentCancellation) &&
                    ReferenceEquals(currentCancellation, cancellation))
                {
                    pendingCompatibilityReopens.Remove(deviceId);
                }

                cancellation.Dispose();
            }
        }

        private void CancelCompatibilityReopen(string deviceId)
        {
            if (!pendingCompatibilityReopens.Remove(deviceId, out var cancellation))
            {
                return;
            }

            cancellation.Cancel();
        }

        /// <summary>
        /// デバイス名を取得
        /// </summary>
        /// <param name="deviceId"></param>
        /// <returns></returns>
        private string GetDeviceDisplayName(string deviceId)
        {
            if (devices.TryGetValue(deviceId, out var device))
            {
                return string.IsNullOrWhiteSpace(device.Name) ? Localization.NoNameCaption : device.Name;
            }

            return deviceId;
        }

        /// <summary>
        /// デバイス探索の開始
        /// </summary>
        private void StartDeviceWatcher()
        {
            if (isClosing || IsDisposed || playbackBusy || audioPlaybackConnections.Count > 0)
            {
                Log("Device watcher start skipped during audio connection.");
                return;
            }

            pendingRestoreDeviceId ??= lastSelectedDeviceId;
            StopDeviceWatcher(clearList: true);
            try
            {
                deviceWatcher = DeviceInformation.CreateWatcher(AudioPlaybackConnection.GetDeviceSelector());
                deviceWatcher.Added += DeviceWatcher_Added;
                deviceWatcher.Updated += DeviceWatcher_Updated;
                deviceWatcher.Removed += DeviceWatcher_Removed;
                deviceWatcher.Start();
                Log("Device watcher started.");
            }
            catch (Exception ex)
            {
                StopDeviceWatcher(clearList: false);
                Log("Device watcher unavailable: " + ex.Message);
                SetConnectionState(Localization.ErrorCaption);
            }
        }

        /// <summary>
        /// デバイス探索の停止
        /// </summary>
        /// <param name="clearList"></param>
        private void StopDeviceWatcher(bool clearList)
        {
            var watcher = deviceWatcher;
            deviceWatcher = null;
            if (watcher != null)
            {
                try
                {
                    watcher.Added -= DeviceWatcher_Added;
                    watcher.Updated -= DeviceWatcher_Updated;
                    watcher.Removed -= DeviceWatcher_Removed;
                    if (watcher.Status is DeviceWatcherStatus.Started or DeviceWatcherStatus.EnumerationCompleted)
                        watcher.Stop();
                }
                catch (Exception ex)
                {
                    Log("Device watcher cleanup: " + ex.Message);
                }
            }

            if (clearList)
            {
                devices.Clear();
                dataGridView_Device.Rows.Clear();
            }
        }

        private void PauseDeviceWatcherForAudioConnection()
        {
            if (deviceWatcher == null)
            {
                return;
            }

            StopDeviceWatcher(clearList: false);
            Log("Device watcher paused during audio connection.");
        }

        private void ResumeDeviceWatcherIfIdle()
        {
            if (isClosing || playbackBusy || audioPlaybackConnections.Count > 0 || deviceWatcher != null || IsDisposed)
            {
                return;
            }

            StartDeviceWatcher();
        }

        /// <summary>
        /// デバイスリストの更新
        /// </summary>
        private void RefreshDeviceList()
        {
            if (InvokeRequired)
            {
                BeginInvoke(new Action(RefreshDeviceList));
                return;
            }

            if (playbackBusy || audioPlaybackConnections.Count > 0)
            {
                Log("Refresh skipped during audio connection.");
                EnsureDeviceSelection();
                return;
            }

            lastSelectedDeviceId = GetSelectedDeviceId() ?? lastSelectedDeviceId;

            SaveLastSelectedDevice();

            Log("Refreshing device list...");
            StartDeviceWatcher();
            EnsureDeviceSelection();
            AdjustDeviceGridColumnWidths();
        }

        /// <summary>
        /// 最長の ID テキストに合わせて列幅を決める
        /// </summary>
        private void AdjustDeviceGridColumnWidths()
        {
            if (InvokeRequired)
            {
                BeginInvoke(new Action(AdjustDeviceGridColumnWidths));
                return;
            }

            if (dataGridView_Device.Columns.Count < 4)
            {
                return;
            }

            const int iconWidth = 34;
            const int nameWidth = 220;
            const int stateWidth = 120;
            const int extraPadding = 80;
            const int minIdWidth = 300;

            dataGridView_Device.Columns["colIcon"]!.Width = iconWidth;
            dataGridView_Device.Columns["colName"]!.Width = nameWidth;
            dataGridView_Device.Columns["colState"]!.Width = stateWidth;

            int maxIdTextWidth = TextRenderer.MeasureText("ID", dataGridView_Device.Font).Width;

            foreach (DataGridViewRow row in dataGridView_Device.Rows)
            {
                if (row.Cells["colId"].Value is string idText)
                {
                    int width = TextRenderer.MeasureText(idText, dataGridView_Device.Font).Width;
                    if (width > maxIdTextWidth)
                    {
                        maxIdTextWidth = width;
                    }
                }
            }

            int contentBasedWidth = Math.Max(minIdWidth, maxIdTextWidth + extraPadding);

            int remainingWidth =
                dataGridView_Device.ClientSize.Width
                - iconWidth
                - nameWidth
                - stateWidth
                - 6;

            int finalIdWidth = Math.Max(contentBasedWidth, remainingWidth);

            dataGridView_Device.Columns["colId"]!.Width = finalIdWidth;
        }

        /// <summary>
        /// デバイス名表示の際にトレイメニュー表示を少し切る
        /// </summary>
        /// <param name="name"></param>
        /// <param name="maxLength"></param>
        /// <returns></returns>
        private static string TrimMenuDeviceName(string name, int maxLength = 24)
        {
            if (string.IsNullOrWhiteSpace(name))
            {
                return string.Empty;
            }

            return name.Length <= maxLength
                ? name
                : name.Substring(0, maxLength - 1) + "…";
        }

        private async void Button_Connect_Click(object sender, EventArgs e)
        {
            var id = GetSelectedDeviceId();
            bool connected = id != null && audioPlaybackConnections.ContainsKey(id);
            await RunCommandAsync(connected ? PlaybackCommand.Disconnect : PlaybackCommand.Connect, id);
        }

        private async void Button_Open_Click(object sender, EventArgs e)
        {
            await OpenOrResyncSelectedDeviceAsync();
        }

        private void DataGridView_Device_SelectionChanged(object sender, EventArgs e)
        {
            if (isClosing || suppressSelectionPersistence) return;
            if (GetSelectedDeviceId() != null && dataGridView_Device.Focused) pendingRestoreDeviceId = null;
            UpdateUiFromSelection();
        }

        private async void DataGridView_Device_DoubleClick(object sender, EventArgs e)
        {
            var id = GetSelectedDeviceId();
            if (id == null || currentOpenedDeviceId == id) return;
            await RunCommandAsync(audioPlaybackConnections.ContainsKey(id) ? PlaybackCommand.Open : PlaybackCommand.Connect, id);
        }

        private void ExitXToolStripMenuItem_Click(object sender, EventArgs e)
        {
            Close();
        }

        private async void AddToolStripMenuItem_Click(object sender, EventArgs e)
        {
            await AddBluetoothDeviceAsync();
        }

        private async void RemoveToolStripMenuItem_Click(object sender, EventArgs e)
        {
            await RemoveSelectedBluetoothDeviceAsync();
        }

        private void RefleshToolStripMenuItem_Click(object sender, EventArgs e)
        {
            RefreshDeviceList();
        }

        private void ToolStripButton_About_Click(object sender, EventArgs e)
        {
            WindowAbout about = new();
            about.ShowDialog();
        }

    }
}
