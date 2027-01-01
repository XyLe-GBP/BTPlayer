using System.Buffers;
using System.IO;
using System.Runtime.InteropServices;
using NAudio.MediaFoundation;
using NAudio.Wave;

namespace BTPlayer.Latency;

internal enum ReferenceState { Off, Listening, Confirming, Matched, NoMatch, Unreadable, UnsupportedSpeed }

internal readonly record struct ReferenceHit(ReferenceState State, int File = -1, double DelayMs = 0);

// Read only the neighborhood of the AMS position. Media Foundation may seek
// to an earlier sample, so the decoded timestamps, not Position, are the clock.
internal sealed class ReferenceAudio : MediaFoundationReader
{
    public const int MaxFiles = 6;
    private IMFSourceReader? source;

    private ReferenceAudio(string path) : base(path, new MediaFoundationReaderSettings
        { SingleReaderObject = true, RequestFloatOutput = true, RepositionInRead = true }) { }

    protected override IMFSourceReader CreateReader(MediaFoundationReaderSettings settings) =>
        source = base.CreateReader(settings);

    public static bool IsLocal(string path)
    {
        if (!Path.IsPathFullyQualified(path) || path[1] != ':' ||
            Path.GetExtension(path).ToLowerInvariant() is not (".wav" or ".mp3" or ".flac" or ".m4a" or ".mp4"))
            return false;
        try { return new DriveInfo(path).DriveType is DriveType.Fixed or DriveType.Removable; }
        catch (Exception) { return false; }
    }

    // Only one job uses this scratch space at a time. No COM reader is
    // retained across jobs or passed between threads.
    internal sealed class Scratch
    {
        private MediaSignal? signal;
        public MediaSignal Prepare(int rate)
        {
            if (signal == null || signal.SampleRate != rate) signal = new(rate);
            else signal.Clear();
            return signal;
        }
    }

    internal static ReferenceHit Find(string[] paths, byte[] levels, double position, CancellationToken token,
        bool outputOnly = false, Scratch? scratch = null)
    {
        bool readable = false;
        ReferenceHit? hit = null;
        scratch ??= new();
        for (int i = 0; i < Math.Min(MaxFiles, paths.Length); i++)
        {
            if (token.IsCancellationRequested) break;
            try
            {
                if (!IsLocal(paths[i]) || !File.Exists(paths[i])) continue;
                using var reader = new ReferenceAudio(paths[i]);
                double? end = reader.FindEnd(levels, position, outputOnly ? 1250 : 900, token, scratch);
                readable = true;
                if (end == null) continue;
                // Also reject two different editions matching at different offsets.
                if (hit != null) return new(ReferenceState.NoMatch);
                hit = new(ReferenceState.Matched, i, position - end.Value);
            }
            catch (Exception) { /* An unavailable or unsupported file must not abort monitoring. */ }
        }
        return hit is { DelayMs: >= 0 } match ? match : new(readable ? ReferenceState.NoMatch : ReferenceState.Unreadable);
    }

    private double? FindEnd(byte[] levels, double position, int searchMs, CancellationToken token, Scratch scratch)
    {
        int rate = WaveFormat.SampleRate, channels = WaveFormat.Channels;
        if (rate is < 8000 or > 192000 || channels is < 1 or > 8 || WaveFormat.BitsPerSample != 32 ||
            WaveFormat.BlockAlign != channels * sizeof(float) || WaveFormat.Encoding != WaveFormatEncoding.IeeeFloat)
            throw new NotSupportedException();
        if (position < 512 || position > TotalTime.TotalMilliseconds + searchMs + 100) return null;
        double from = Math.Max(0, position - searchMs - 750);
        if (from > 0)
        {
            // In NAudio 2.2.1 only deferred seeking sets the seek target.
            // Commit it without consuming the first timestamped sample.
            Position = (long)(from * rate / 1000) * WaveFormat.BlockAlign;
            if (Read([], 0, 0) != 0) throw new InvalidDataException();
        }
        var signal = scratch.Prepare(rate);
        for (int count = 0; count < 512 && !token.IsCancellationRequested; count++)
        {
            source!.ReadSample(MediaFoundationInterop.MF_SOURCE_READER_FIRST_AUDIO_STREAM, 0,
                out _, out var flags, out ulong ticks, out var sample);
            try
            {
                // Error or output type change. Never reinterpret a changed format as floats.
                if ((flags & (MF_SOURCE_READER_FLAG.MF_SOURCE_READERF_ERROR |
                    MF_SOURCE_READER_FLAG.MF_SOURCE_READERF_CURRENTMEDIATYPECHANGED)) != 0)
                    throw new InvalidDataException();
                if (sample != null)
                {
                    double start = unchecked((long)ticks) / 10000d;
                    if (start > position + 100) break;
                    AddSample(signal, sample, start, from, position + 100);
                }
                if ((flags & MF_SOURCE_READER_FLAG.MF_SOURCE_READERF_ENDOFSTREAM) != 0) break;
            }
            finally { if (sample != null) Marshal.ReleaseComObject(sample); }
        }
        return signal.Match(levels, position - searchMs, position + 100);
    }

    private void AddSample(MediaSignal signal, IMFSample sample, double start, double from, double to)
    {
        int rate = signal.SampleRate, stride = WaveFormat.BlockAlign;
        sample.ConvertToContiguousBuffer(out var buffer);
        try
        {
            buffer.Lock(out var data, out _, out int length);
            try
            {
                int frames = length / stride;
                int skip = (int)Math.Clamp(Math.Ceiling((from - start) * rate / 1000), 0, frames);
                int end = (int)Math.Clamp(Math.Ceiling((to - start) * rate / 1000), 0, frames);
                if (end <= skip) return;
                int size = checked((end - skip) * WaveFormat.Channels);
                float[] pcm = ArrayPool<float>.Shared.Rent(size);
                try
                {
                    Marshal.Copy(data + skip * stride, pcm, 0, size);
                    signal.Add(pcm.AsSpan(0, size), WaveFormat.Channels, start + skip * 1000d / rate);
                }
                finally { ArrayPool<float>.Shared.Return(pcm, clearArray: true); }
            }
            finally { buffer.Unlock(); }
        }
        finally { Marshal.ReleaseComObject(buffer); }
    }
}
