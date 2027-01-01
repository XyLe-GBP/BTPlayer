using System.Diagnostics;
using System.Buffers.Binary;
using System.Net.WebSockets;
using System.Text;

namespace BTPlayer.Latency;

internal static class ProbeRunner
{
    internal static double Now => Stopwatch.GetTimestamp() * (1000d / Stopwatch.Frequency);

    // Keep the acknowledgement interval separate from the audio arrival.
    // WebSocket data contains sequence numbers only, never captured samples.
    internal static (double Sent, double Ack)? Trigger(WebSocket socket, int sequence, CancellationToken token)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(2));
        var message = Encoding.ASCII.GetBytes(sequence.ToString(System.Globalization.CultureInfo.InvariantCulture));
        var reply = new byte[32];
        double sent = Now;
        socket.SendAsync(message.AsMemory(), WebSocketMessageType.Text, true, timeout.Token)
            .AsTask().GetAwaiter().GetResult();
        var result = socket.ReceiveAsync(reply.AsMemory(), timeout.Token).AsTask().GetAwaiter().GetResult();
        double ack = Now;
        if (result.MessageType != WebSocketMessageType.Text || !result.EndOfMessage ||
            !reply.AsSpan(0, result.Count).SequenceEqual(message)) return null;
        return (sent, ack);
    }

    internal static (double Sent, double Ack, int Bytes)? Snapshot(WebSocket socket, int sequence,
        byte[] reply, CancellationToken token)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(3));
        BinaryPrimitives.WriteInt32LittleEndian(reply, sequence);
        double sent = Now;
        socket.SendAsync(reply.AsMemory(0, 4), WebSocketMessageType.Binary, true, timeout.Token)
            .AsTask().GetAwaiter().GetResult();
        int size = 0;
        while (true)
        {
            var part = socket.ReceiveAsync(reply.AsMemory(size), timeout.Token).AsTask().GetAwaiter().GetResult();
            if (part.MessageType != WebSocketMessageType.Binary) return null;
            size += part.Count;
            if (part.EndOfMessage) break;
            if (size == reply.Length) return null;
        }
        double ack = Now;
        if (size < 4 || BinaryPrimitives.ReadInt32LittleEndian(reply) != sequence ||
            (size - 4) % MediaSignal.Bands != 0) return null;
        return (sent, ack, size - 4);
    }

    public static void Run(WebSocket socket, bool acoustic, Action<ProbeResult> report, CancellationToken token,
        bool media = false)
    {
        using var render = new ProbeCapture(microphone: false, useMedia: media);
        using var mic = acoustic ? new ProbeCapture(microphone: true, useMedia: media) : null;
        var reply = new byte[4 + MediaSignal.Bands * MediaSignal.MaxBins];
        WaitHandle[] events = mic == null ? [token.WaitHandle, render.Ready] : [token.WaitHandle, render.Ready, mic.Ready];
        void CaptureUntil(double deadline)
        {
            while (Now < deadline)
            {
                render.Drain();
                mic?.Drain();
                if (WaitHandle.WaitAny(events, 30) == 0) token.ThrowIfCancellationRequested();
            }
        }
        for (int sequence = 0; !token.IsCancellationRequested; sequence++)
        {
            render.BeginProbe();
            mic?.BeginProbe();
            double cycle = Now;
            double sent, ack;
            int bytes = 0;
            if (media)
            {
                // The analyser describes the preceding half second. Capture that
                // history here too, otherwise short Bluetooth delays can't match.
                CaptureUntil(cycle + 550);
                if (Snapshot(socket, sequence, reply, token) is not { } frame) return;
                (sent, ack, bytes) = frame;
            }
            else
            {
                if (Trigger(socket, sequence, token) is not { } stamp) return;
                (sent, ack) = stamp;
            }
            bool reverse = (sequence & 1) != 0;
            double? output = null;
            double? speaker = null;
            if (ack - sent <= 60 && (!media || bytes > 0))
            {
                CaptureUntil(sent + (media ? 1500 : 1600));
                if (media)
                {
                    var levels = reply.AsSpan(4, bytes);
                    output = render.Match(levels, ack, sent + 1450);
                    if (output is double hit && mic != null)
                        speaker = mic.Match(levels, hit - 20, hit + 250);
                }
                else
                {
                    output = render.Detect(reverse, sent);
                    speaker = mic?.Detect(reverse, sent);
                }
            }

            report(ProbeResult.Measure(sent, ack, output, speaker) with
            {
                Corrected = render.Corrected || mic?.Corrected == true,
                WaitingForMedia = media && bytes == 0
            });
            int remaining = (int)Math.Max(0, 2000 - (Now - cycle));
            if (token.WaitHandle.WaitOne(remaining)) return;
        }
    }
}
