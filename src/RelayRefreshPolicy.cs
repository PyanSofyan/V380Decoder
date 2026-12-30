using System.Net;

namespace V380Decoder.src;

internal enum RelayRefreshReason { None, MediaSilence, ShortSessions }

// Owned by the camera receive/connection loop. Policy uses monotonic time;
// neither a clock correction nor a TCP fragment counts as usable media.
internal sealed class RelayRefreshPolicy
{
    private static readonly TimeSpan ShortSession = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan FailureWindow = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan StartupGrace = TimeSpan.FromMinutes(3);
    private const int FailureThreshold = 5;
    private readonly TimeProvider clock;
    private readonly TimeSpan interval;
    private readonly Func<int, int, string, CancellationToken, Task<string>> lookup;
    private readonly long startedAt;
    private long lastMedia;
    private long? lastLookup, sessionStarted;
    private readonly Queue<long> failures = new();

    internal RelayRefreshPolicy(SourceStream source, int minutes, TimeProvider clock = null,
        Func<int, int, string, CancellationToken, Task<string>> lookup = null)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(minutes);
        this.clock = clock ?? TimeProvider.System;
        this.lookup = lookup ?? DispatchRelayServer.GetServerIPAsync;
        interval = source == SourceStream.Cloud ? TimeSpan.FromMinutes(minutes) : TimeSpan.Zero;
        startedAt = lastMedia = this.clock.GetTimestamp();
    }

    private bool Enabled => interval > TimeSpan.Zero;

    internal void MediaReceived()
    {
        if (Enabled) Interlocked.Exchange(ref lastMedia, clock.GetTimestamp());
    }

    internal void SessionStarted()
    {
        if (Enabled) sessionStarted = clock.GetTimestamp();
    }

    internal void SessionEnded(bool cancelled)
    {
        if (!Enabled || !sessionStarted.HasValue) return;
        long started = sessionStarted.Value;
        sessionStarted = null;
        if (cancelled) return;
        long now = clock.GetTimestamp();
        Prune(now);
        if (clock.GetElapsedTime(started, now) >= ShortSession) return;
        failures.Enqueue(now);
        // Only the five most recent short sessions are needed.
        while (failures.Count > FailureThreshold) failures.Dequeue();
    }

    private void Prune(long now)
    {
        while (failures.Count > 0 && clock.GetElapsedTime(failures.Peek(), now) > FailureWindow)
            failures.Dequeue();
    }

    private bool CooldownElapsed(long now) =>
        !lastLookup.HasValue || clock.GetElapsedTime(lastLookup.Value, now) >= interval;

    // Do not interrupt a productive connection merely because previous sessions
    // were short; that condition is checked only before a new authentication.
    internal bool MediaSilenceDue()
    {
        if (!Enabled) return false;
        long now = clock.GetTimestamp();
        return CooldownElapsed(now) && clock.GetElapsedTime(Volatile.Read(ref lastMedia), now) >= interval;
    }

    internal RelayRefreshReason ReasonForReconnect()
    {
        if (!Enabled) return RelayRefreshReason.None;
        long now = clock.GetTimestamp();
        if (!CooldownElapsed(now)) return RelayRefreshReason.None;
        if (clock.GetElapsedTime(Volatile.Read(ref lastMedia), now) >= interval) return RelayRefreshReason.MediaSilence;
        Prune(now);
        return failures.Count >= FailureThreshold && clock.GetElapsedTime(startedAt, now) >= StartupGrace
            ? RelayRefreshReason.ShortSessions : RelayRefreshReason.None;
    }

    internal string RefreshIfDue(string currentRelay, int deviceId, int port, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var reason = ReasonForReconnect();
        if (reason == RelayRefreshReason.None) return currentRelay;
        // Throttle even empty responses, errors, or requests returning the same relay.
        lastLookup = clock.GetTimestamp();
        try
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            deadline.CancelAfter(TimeSpan.FromSeconds(10));
            string candidate = lookup(deviceId, port, currentRelay, deadline.Token).GetAwaiter().GetResult();
            cancellationToken.ThrowIfCancellationRequested();
            if (deadline.IsCancellationRequested || !IPAddress.TryParse(candidate, out var address))
            {
                Console.Error.WriteLine("[V380] No alternate relay found; retaining current relay");
                return currentRelay;
            }
            if (IPAddress.TryParse(currentRelay, out var current) && address.Equals(current))
            {
                Console.Error.WriteLine("[V380] Dispatcher returned the same relay; retaining it");
                return currentRelay;
            }
            failures.Clear(); // failures belonged to the old relay
            Console.Error.WriteLine($"[V380] Relay rediscovered ({reason}): {address}");
            return address.ToString();
        }
        catch (Exception) when (cancellationToken.IsCancellationRequested)
        {
            cancellationToken.ThrowIfCancellationRequested();
            throw;
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            Console.Error.WriteLine($"[V380] Relay lookup failed; retaining current relay ({ex.GetType().Name})");
            return currentRelay;
        }
    }
}
