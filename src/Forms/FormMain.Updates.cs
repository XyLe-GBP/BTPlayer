using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Net.NetworkInformation;
using Localization = BTPlayer.Localizations.Localization;
using MessageBox = System.Windows.Forms.MessageBox;

namespace BTPlayer;

public partial class FormMain
{
    private static readonly string AppDirectory = Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory);
    private static readonly string UpdaterPath = Path.Combine(AppDirectory, "res", "updater.exe");
    private static string StagePath(Guid id) => Path.Combine(AppDirectory, $".btplayer-update-{id:N}");
    private const string VersionUrl = "https://raw.githubusercontent.com/XyLe-GBP/btplayer/master/VERSIONINFO";
    private const string ReleasesUrl = "https://github.com/XyLe-GBP/btplayer/releases";

    private async void ToolStripButton_Update_Click(object sender, EventArgs e)
    {
        await CheckForUpdatesAsync(automatic: false);
    }

    private async Task CheckForUpdatesAsync(bool automatic)
    {
        if (audioDiagnosticsMode || isClosing || !toolStripButton_Update.Enabled) return;
        toolStripButton_Update.Enabled = false;
        try
        {
            if (!File.Exists(UpdaterPath))
            {
                Log("Updater unavailable. Audio playback is still available.");
                if (!automatic) Common.Utils.OpenURI(ReleasesUrl);
                return;
            }
            if (!NetworkInterface.GetIsNetworkAvailable())
            {
                if (!automatic) MessageBox.Show(this, Localization.NetworkNotConnectedCaption, Localization.ErrorCaption);
                return;
            }

            string response = (await appUpdateChecker.GetStringAsync(VersionUrl, lifetime.Token)).Trim();
            if (isClosing || (automatic && (playbackBusy || audioPlaybackConnections.Count != 0))) return;
            const string prefix = "version:";
            if (!response.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ||
                !Version.TryParse(response[prefix.Length..].Trim(), out var latest))
                throw new InvalidDataException("Invalid VERSIONINFO");

            var current = typeof(FormMain).Assembly.GetName().Version;
            string versions = $"{Localization.LatestCaption}{latest}\n{Localization.CurrentCaption}{current}\n";
            if (latest <= current)
            {
                if (!automatic) MessageBox.Show(this, versions + Localization.UptodateCaption, Localization.DoneCaption);
                return;
            }

            if (MessageBox.Show(this, versions + Localization.UpdateConfirmCaption, Localization.MSGBoxConfirmCaption,
                MessageBoxButtons.YesNo, MessageBoxIcon.Information) != DialogResult.Yes)
            {
                if (MessageBox.Show(this, versions + Localization.SiteOpenCaption, Localization.MSGBoxConfirmCaption,
                    MessageBoxButtons.YesNo, MessageBoxIcon.Information) == DialogResult.Yes)
                    Common.Utils.OpenURI(ReleasesUrl);
                return;
            }

            using var type = new FormSelectApplicationType();
            if (type.ShowDialog(this) == DialogResult.Cancel) return;
            Common.GitHubLatestVersion = latest.ToString();
            Common.ProgressType = automatic ? 0 : 7;
            Common.ProgressMax = 100;
            using var progress = new FormProgress();
            progress.ShowDialog(this);
            if (!Common.Result)
            {
                MessageBox.Show(this, Localization.CancelledCaption, Localization.MSGBoxAbortedCaption, MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }
            LaunchUpdater();
            Close();
        }
        catch (Exception ex)
        {
            if (isClosing) return;
            Log("Update check failed: " + ex.Message);
            if (!automatic || Common.Result)
                MessageBox.Show(this, string.Format(Localization.UnExpectedErrorCaption, ex.Message), Localization.ErrorCaption);
        }
        finally
        {
            if (!isClosing) toolStripButton_Update.Enabled = true;
        }
    }

    private static void LaunchUpdater()
    {
        string package = Path.Combine(AppDirectory, "res", "btplayer.zip");
        string kind = Common.ApplicationPortable ? "release-portable" : "release";
        Guid id = Guid.NewGuid();
        string stage = Directory.CreateDirectory(StagePath(id)).FullName;
        string helper = Path.Combine(stage, "updater.exe");
        try
        {
            // Extract before closing the app. The running installation stays usable
            // if the download is incomplete or the archive cannot be unpacked.
            ZipFile.ExtractToDirectory(package, stage);
            foreach (string required in new[] { "BTPlayer.exe", "res/updater.exe" })
            {
                var file = new FileInfo(Path.Combine(stage, kind, required));
                if (!file.Exists || file.Length == 0)
                    throw new InvalidDataException("Missing package file: " + required);
            }

            File.Copy(UpdaterPath, helper);
            File.Move(package, Path.Combine(stage, "btplayer.zip"));
            var start = new ProcessStartInfo(helper) { WorkingDirectory = stage, CreateNoWindow = true };
            start.ArgumentList.Add(id.ToString("N"));
            start.ArgumentList.Add(kind);
            start.ArgumentList.Add(Environment.ProcessId.ToString());
            using var updater = Process.Start(start) ?? throw new InvalidOperationException("Could not start updater.");
        }
        catch
        {
            Directory.Delete(stage, recursive: true);
            throw;
        }
    }

    private void FinishUpdate()
    {
        try
        {
            string marker = Path.Combine(AppDirectory, "updated.dat");
            if (Guid.TryParseExact(File.ReadAllText(marker).Trim(), "N", out Guid id) && Directory.Exists(StagePath(id)))
                Directory.Delete(StagePath(id), recursive: true);
            File.Delete(marker);
        }
        catch (Exception ex)
        {
            Log("Update cleanup failed: " + ex.Message);
        }
        MessageBox.Show(this, Localization.UpdateCompletedCaption, Localization.DoneCaption, MessageBoxButtons.OK, MessageBoxIcon.Information);
    }
}
