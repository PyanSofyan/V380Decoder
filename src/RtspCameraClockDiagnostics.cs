using System.Globalization;

namespace V380Decoder.src;

// Fixed categories; no raw timestamps, identities, or arbitrary wire data are
// exported. Measurements describe relative differences only.
internal enum CameraClockReason
{
    None, MissingTimestamp, ZeroTimestamp, RelativeRange, NonIncreasing,
    SourceGap, ReceiptBackwards, ReceiptGap, OtherTrackStale, CrossTrackSkew,
    AudioCadence, ObservationTimeout, MappedNegative, MappedAhead, MappedBehind,
    SourceReset, StreamDisconnect, QualityChange, VideoFormatChange, CompatibilityEncoder
}

// Additional context for audio timing failures, in relative time only.
internal readonly record struct CameraClockAudioDiagnostic(uint Samples, long DurationTicks,
    long SourceDeltaTicks, long ReceiptDeltaTicks, long LeadBeforeTicks,
    long? WindowBalanceTicks = null, long? SustainedBeforeTicks = null);

internal readonly record struct CameraClockDiagnostic(CameraClockReason Reason, bool? Video = null,
    double? ObservedMs = null, double? LimitMs = null, CameraClockAudioDiagnostic? Audio = null)
{
    internal static CameraClockDiagnostic Relative(CameraClockReason reason, bool video, long ticks, long limit,
        CameraClockAudioDiagnostic? audio = null) =>
        new(reason, video, (double)ticks / TimeSpan.TicksPerMillisecond,
            (double)limit / TimeSpan.TicksPerMillisecond, audio);

    private static string FormatMs(long ticks) =>
        ((double)ticks / TimeSpan.TicksPerMillisecond).ToString("0.###", CultureInfo.InvariantCulture);

    internal string Describe()
    {
        if (Reason == CameraClockReason.None) return "none";
        string text = "reason=" + Reason;
        if (Video.HasValue) text += Video.Value ? " track=video" : " track=audio";
        if (ObservedMs.HasValue)
            text += " observed_ms=" + ObservedMs.Value.ToString("0.###", CultureInfo.InvariantCulture);
        if (LimitMs.HasValue)
            text += " limit_ms=" + LimitMs.Value.ToString("0.###", CultureInfo.InvariantCulture);
        if (Audio is { } audio)
        {
            text += " audio_samples=" + audio.Samples.ToString(CultureInfo.InvariantCulture)
                + " audio_duration_ms=" + FormatMs(audio.DurationTicks)
                + " source_delta_ms=" + FormatMs(audio.SourceDeltaTicks)
                + " receipt_delta_ms=" + FormatMs(audio.ReceiptDeltaTicks)
                + " audio_lead_before_ms=" + FormatMs(audio.LeadBeforeTicks);
            if (audio.WindowBalanceTicks is { } window && audio.SustainedBeforeTicks is { } sustained)
                text += " cadence_scope=drift window_balance_ms=" + FormatMs(window)
                    + " drift_before_ms=" + FormatMs(sustained);
        }
        return text;
    }
}

internal readonly record struct RtspCameraClockMetrics(string Mode, long Activations, long Fallbacks,
    long ValidationLosses, long TrialRejections, double ActiveSeconds, double ElapsedSeconds,
    double ActivePercent, string LastLoss, string LastRejection, long[] Reasons, long[] LossReasons)
{
    internal static RtspCameraClockMetrics Disabled => new("disabled", 0, 0, 0, 0, 0, 0, -1,
        "none", "none", null, null);

    internal long Count(CameraClockReason reason) => Reasons?[(int)reason] ?? 0;
    internal long LossCount(CameraClockReason reason) => LossReasons?[(int)reason] ?? 0;
}

// Owned by RtspMediaClock and always called under its existing clock lock.
// No per-frame allocations, queues, waits or additional threads. Time is
// the server's monotonic clock, not the camera time or adjustable UTC.
internal sealed class RtspCameraClockDiagnostics
{
    private readonly long[] reasons = new long[Enum.GetValues<CameraClockReason>().Length];
    private readonly long[] lossReasons = new long[Enum.GetValues<CameraClockReason>().Length];
    private long activations, fallbacks, validationLosses, trialRejections;
    private long activeTicks, activeSince;
    private bool active;
    private CameraClockDiagnostic lastLoss, lastRejection;
    private long? lastTrialLog;
    private const long TrialLogInterval = 15 * TimeSpan.TicksPerSecond;

    internal void Activated(long now)
    {
        active = true;
        activeSince = now;
        activations++;
    }

    // Returns whether the caller should emit the matching audio history.
    internal bool Rejected(CameraClockDiagnostic diagnostic, long now, bool wasActive)
    {
        reasons[(int)diagnostic.Reason]++;
        lastRejection = diagnostic;
        if (wasActive)
        {
            validationLosses++;
            lossReasons[(int)diagnostic.Reason]++;
            Fallback(diagnostic, now);
            return true;
        }

        trialRejections++;
        // A misbehaving stream can reject every frame. Keep exact counts,
        // but bound console output while trying to establish confidence.
        if (!lastTrialLog.HasValue || now - lastTrialLog.Value >= TrialLogInterval)
        {
            lastTrialLog = now;
            Console.Error.WriteLine("[RTSP] timing=receipt (camera clock trial rejected) " + diagnostic.Describe());
            return true;
        }
        return false;
    }

    internal void ExplicitReset(CameraClockReason reason, long now)
    {
        if (!active) return;
        reasons[(int)reason]++;
        Fallback(new(reason), now);
    }

    private void Fallback(CameraClockDiagnostic diagnostic, long now)
    {
        if (!active) return;
        activeTicks += Math.Max(0, now - activeSince);
        active = false;
        fallbacks++;
        lastLoss = diagnostic;
    }

    internal RtspCameraClockMetrics Snapshot(long now, bool compatibility)
    {
        long ticks = activeTicks + (active ? Math.Max(0, now - activeSince) : 0);
        // The denominator is elapsed lifetime of the opt-in RTSP clock,
        // including startup, reconnects and compatibility mode. Clamp to
        // tolerate an injected/non-monotone test provider.
        ticks = Math.Clamp(ticks, 0, now);
        return new(compatibility ? "compatibility" : active ? "camera" : "receipt",
            activations, fallbacks, validationLosses, trialRejections,
            (double)ticks / TimeSpan.TicksPerSecond, (double)now / TimeSpan.TicksPerSecond,
            now == 0 ? 0 : 100.0 * ticks / now, lastLoss.Describe(), lastRejection.Describe(),
            (long[])reasons.Clone(), (long[])lossReasons.Clone());
    }
}
