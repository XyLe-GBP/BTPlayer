using System.Diagnostics;

namespace BTPlayer
{
    // Uses the same gate as manual Open/resync/disconnect. A brief recovery does
    // not reset the retry cooldown when the connection starts flapping again.
    internal sealed class PlaybackRecovery(SemaphoreSlim connectionLock)
    {
        private long? lastOpenAttempt;
        private long? lastClose;
        public static readonly TimeSpan ControllerGrace = TimeSpan.FromSeconds(2);

        // Speed up isolated disconnects. A burst of close notifications should
        // leave the OS time to reconnect, especially during controller use.
        public TimeSpan[] BeginClose(bool lowLatency, bool controller)
        {
            bool repeated = lastClose is long timestamp &&
                Stopwatch.GetElapsedTime(timestamp) < TimeSpan.FromSeconds(15);
            lastClose = Stopwatch.GetTimestamp();
            if (controller)
                return [ControllerGrace, TimeSpan.FromSeconds(4), TimeSpan.FromSeconds(7)];

            var grace = TimeSpan.FromMilliseconds(lowLatency && !repeated ? 250 : 750);
            return [grace, TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(5)];
        }

        public void Reset()
        {
            lastClose = lastOpenAttempt = null;
        }

        // The caller owns the connection gate throughout the handover. Only retry
        // a failed fast handover once, using the original compatibility timings.
        public static async Task ResyncAsync(
            bool fast,
            Func<TimeSpan, Task<bool>> tryReplace,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (fast && await tryReplace(TimeSpan.Zero))
            {
                return;
            }

            await Task.Delay(TimeSpan.FromMilliseconds(900), cancellationToken);
            if (!await tryReplace(TimeSpan.FromMilliseconds(350)))
            {
                throw new InvalidOperationException("Compatibility resync failed.");
            }
        }

        public async Task RunAfterDelayAsync(
            TimeSpan delay,
            Func<bool> isCurrent,
            Func<Task> operation,
            CancellationToken cancellationToken)
        {
            await Task.Delay(delay, cancellationToken);
            await connectionLock.WaitAsync(cancellationToken);
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (isCurrent())
                {
                    await operation();
                }
            }
            finally
            {
                connectionLock.Release();
            }
        }

        public async Task RecoverAsync(
            IEnumerable<TimeSpan> retryGaps,
            Func<TimeSpan> minimumInterval,
            Func<bool> shouldRecover,
            Func<Task<bool>> tryOpen,
            CancellationToken cancellationToken,
            Func<TimeSpan>? minimumGrace = null)
        {
            long closedAt = Stopwatch.GetTimestamp();
            foreach (TimeSpan gap in retryGaps)
            {
                await Task.Delay(gap, cancellationToken);
                while (true)
                {
                    TimeSpan remaining;
                    await connectionLock.WaitAsync(cancellationToken);
                    try
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        if (!shouldRecover())
                        {
                            return;
                        }

                        remaining = lastOpenAttempt is long timestamp
                            ? minimumInterval() - Stopwatch.GetElapsedTime(timestamp)
                            : TimeSpan.Zero;
                        if (minimumGrace != null)
                        {
                            // A controller can join during the initial delay or while
                            // waiting for another operation to release the gate.
                            var graceLeft = minimumGrace() - Stopwatch.GetElapsedTime(closedAt);
                            if (graceLeft > remaining) remaining = graceLeft;
                        }
                        if (remaining <= TimeSpan.Zero)
                        {
                            lastOpenAttempt = Stopwatch.GetTimestamp();
                            if (await tryOpen())
                            {
                                return;
                            }
                        }
                    }
                    finally
                    {
                        connectionLock.Release();
                    }

                    if (remaining <= TimeSpan.Zero)
                    {
                        break;
                    }

                    // Never hold the connection gate while waiting to retry.
                    // Task.Delay truncates sub-millisecond waits to zero.
                    await Task.Delay(TimeSpan.FromMilliseconds(Math.Ceiling(remaining.TotalMilliseconds)), cancellationToken);
                }
            }
        }
    }
}
