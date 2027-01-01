using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace BTPlayer.Latency;

// A single most recent observation. No audio, playback positions, file names,
// Bluetooth addresses or device names are stored. A read cannot renew its age.
internal sealed class RouteHistory
{
    private sealed record Entry(string Key, DateTimeOffset At, double ReceiveMs, double? LinkMs);
    private static readonly object gate = new();
    private static Entry? memory;
    private Entry? last;
    private bool dirty;
    private PlaybackBaseline? recorded;

    private static string FilePath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "BTPlayer", "latency-route.json");

    public static string Route(string source, string input, string output) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{source}\n{input}\n{output}")));

    // Called once on a worker, never from the WASAPI thread.
    public static RouteHistory Load(string? file = null)
    {
        var history = new RouteHistory();
        lock (gate)
        {
            if (file == null) history.last = memory;
            try
            {
                var info = new FileInfo(file ?? FilePath);
                if (info.Exists && info.Length <= 1024)
                {
                    var data = JsonSerializer.Deserialize<Entry>(File.ReadAllBytes(info.FullName));
                    if (data != null && (history.last == null || history.last.At < data.At))
                        history.last = data;
                }
            }
            catch (Exception) { /* Optional cache. */ }
        }
        return history;
    }

    public void Save(string? file = null)
    {
        if (!dirty || last == null) return;
        lock (gate)
        {
            if (file == null) memory = last;
            try
            {
                string path = file ?? FilePath;
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                File.WriteAllBytes(path + ".tmp", JsonSerializer.SerializeToUtf8Bytes(last));
                File.Move(path + ".tmp", path, overwrite: true);
                dirty = false;
            }
            catch (Exception) { /* Keep the in-memory observation if the folder is read-only. */ }
        }
    }

    public void Learn(string key, PlaybackBaseline value, DateTimeOffset now)
    {
        if (value.Source is not (CalibrationSource.TrackStart or CalibrationSource.Resume or CalibrationSource.LocalReference)
            || value.ReceiveMs is not (>= 0 and <= 900) || value.AgeSeconds < 0) return;
        var at = now.AddSeconds(-value.AgeSeconds);
        // Reprocessing the same observation must not move it forward in time.
        if (last != null && last.Key == key && last.At <= now)
        {
            if ((at - last.At).TotalSeconds < -1) return;
            if (Math.Abs((at - last.At).TotalSeconds) < 1) at = last.At;
        }
        last = new(key, at, value.ReceiveMs.Value, value.LinkAtStartMs);
        dirty = true;
    }

    public PlaybackBaseline Resolve(string key, PlaybackBaseline onset, PlaybackBaseline? reference,
        bool receiving, OneWayEstimate relay, DateTimeOffset now)
    {
        var current = reference ?? onset;
        if (!receiving || relay.RelayMs == null) return current;
        if (current.ReceiveMs != null && relay.Basis is EstimateBasis.AudioMatch or EstimateBasis.PeakMatch)
        {
            if (recorded != current || last?.Key != key)
            {
                Learn(key, current, now);
                recorded = current;
            }
        }
        if (reference.HasValue) return current;
        var recent = Recall(key, now, onset.HasPosition);
        if (recent.HasValue && (onset.ReceiveMs == null || recent.Value.AgeSeconds + 1 < onset.AgeSeconds))
            return recent.Value;
        return onset;
    }

    public PlaybackBaseline? Recall(string key, DateTimeOffset now, bool hasPosition)
    {
        if (last == null || last.Key != key || last.ReceiveMs is not (>= 0 and <= 900) ||
            last.LinkMs is not (null or >= .5 and <= 125)) return null;
        double seconds = (now - last.At).TotalSeconds;
        return seconds is >= 0 and < 86400
            ? new(CalibrationSource.History, last.ReceiveMs, last.LinkMs, (int)seconds, hasPosition)
            : null;
    }
}
