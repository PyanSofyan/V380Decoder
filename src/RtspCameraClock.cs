namespace V380Decoder.src;

// The undocumented 64-bit header field behaves like a millisecond counter
// in observed H.264/H.265 + IMA streams. This is a relative clock, not UTC
// or a verified sensor capture timestamp. All times here are elapsed
// TimeSpan ticks, under the owning RtspMediaClock's lock.
internal sealed class RtspCameraClock
{
    private const long Ms = TimeSpan.TicksPerMillisecond;
    private const long MinObservation = 2000 * Ms;
    private const long MaxObservation = 6000 * Ms;
    private const long MaxTrackGap = 1000 * Ms;
    private const long MaxRateError = 200 * Ms;
    private const long MaxInitialSkew = 150 * Ms;
    private const long MaxBehind = 500 * Ms;
    private const long MaxAhead = 100 * Ms;
    // Bound subtraction and multiplication even for arbitrary wire values.
    private const ulong MaxRelativeMs = 365UL * 24 * 3600 * 1000;

    private struct Track
    {
        internal int Count;
        internal long FirstSource, FirstReceipt, LastSource, LastReceipt, AudioLead;
        internal long Offset => LastReceipt - LastSource;
        internal bool Confirmed => Count >= 10 &&
            LastSource - FirstSource >= MinObservation &&
            LastReceipt - FirstReceipt >= MinObservation &&
            Math.Abs((LastSource - FirstSource) - (LastReceipt - FirstReceipt)) <= MaxRateError;
    }

    private Track video, audio;
    private ulong origin;
    private long offset;
    internal bool Active { get; private set; }
    internal CameraClockDiagnostic LastRejection { get; private set; }

    internal void Reset()
    {
        video = audio = default;
        origin = 0;
        offset = 0;
        Active = false;
        LastRejection = default;
    }

    internal long Map(bool isVideo, ulong? sourceMs, long receipt, uint audioSamples = 0)
    {
        // Missing/unsupported timestamps invalidate both tracks. Never use
        // a clock that is confirmed by only one track for A/V synchronization.
        LastRejection = default;
        if (sourceMs is null or 0)
        {
            Reset();
            LastRejection = new(sourceMs.HasValue ? CameraClockReason.ZeroTimestamp :
                CameraClockReason.MissingTimestamp, isVideo);
            return receipt;
        }

        ulong raw = sourceMs.Value;
        if (origin == 0) origin = raw;
        ulong magnitude = raw >= origin ? raw - origin : origin - raw;
        if (magnitude > MaxRelativeMs)
            return Restart(isVideo, raw, receipt,
                new(CameraClockReason.RelativeRange, isVideo, magnitude, MaxRelativeMs));

        long source = (long)magnitude * Ms;
        if (raw < origin) source = -source;
        ref Track current = ref (isVideo ? ref video : ref audio);
        ref Track other = ref (isVideo ? ref audio : ref video);
        if (current.Count != 0)
        {
            long delta = source - current.LastSource;
            if (delta <= 0)
                return Restart(isVideo, raw, receipt,
                    CameraClockDiagnostic.Relative(CameraClockReason.NonIncreasing, isVideo, delta, 0));
            if (delta > MaxTrackGap)
                return Restart(isVideo, raw, receipt,
                    CameraClockDiagnostic.Relative(CameraClockReason.SourceGap, isVideo, delta, MaxTrackGap));
            long arrival = receipt - current.LastReceipt;
            if (arrival < 0)
                return Restart(isVideo, raw, receipt,
                    CameraClockDiagnostic.Relative(CameraClockReason.ReceiptBackwards, isVideo, arrival, 0));
            if (arrival > MaxTrackGap)
                return Restart(isVideo, raw, receipt,
                    CameraClockDiagnostic.Relative(CameraClockReason.ReceiptGap, isVideo, arrival, MaxTrackGap));
        }
        if (other.Count != 0)
        {
            long stale = receipt - other.LastReceipt;
            if (stale > MaxTrackGap)
                return Restart(isVideo, raw, receipt,
                    CameraClockDiagnostic.Relative(CameraClockReason.OtherTrackStale, isVideo, stale, MaxTrackGap));
            long skew = Math.Abs(receipt - source - other.Offset);
            if (skew > MaxBehind)
                return Restart(isVideo, raw, receipt,
                    CameraClockDiagnostic.Relative(CameraClockReason.CrossTrackSkew, isVideo, skew, MaxBehind));
        }

        // The IMA block length is already validated by the decoder.
        // Reject a clock whose elapsed time cannot account for the decoded
        // samples. Gaps are allowed; do not bank arbitrary gap credit.
        if (!isVideo && current.Count != 0 && audioSamples != 0)
        {
            long duration = (long)audioSamples * TimeSpan.TicksPerSecond / RtspMediaClock.AudioRate;
            current.AudioLead = Math.Max(0, current.AudioLead + duration - (source - current.LastSource));
            if (current.AudioLead > MaxRateError)
                return Restart(isVideo, raw, receipt,
                    CameraClockDiagnostic.Relative(CameraClockReason.AudioCadence, isVideo, current.AudioLead, MaxRateError));
        }

        if (current.Count == 0)
        {
            current.FirstSource = source;
            current.FirstReceipt = receipt;
        }
        // Saturate: counters must not overflow on long-running streams.
        if (current.Count < 10) current.Count++;
        current.LastSource = source;
        current.LastReceipt = receipt;

        if (!Active)
        {
            if (video.Confirmed && audio.Confirmed &&
                Math.Abs(video.Offset - audio.Offset) <= MaxInitialSkew)
            {
                // Pick the earlier of the two server-time anchors. No
                // additional playout delay or synthetic packets are added.
                offset = Math.Min(video.Offset, audio.Offset);
                Active = true;
            }
            else
            {
                // A stream with wrong units or a different A/V epoch cannot
                // accumulate unlimited evidence; start a fresh trial.
                long observation = Math.Max(receipt - current.FirstReceipt, source - current.FirstSource);
                if (observation > MaxObservation)
                    return Restart(isVideo, raw, receipt,
                        CameraClockDiagnostic.Relative(CameraClockReason.ObservationTimeout, isVideo, observation, MaxObservation));
                return receipt;
            }
        }

        long mapped = source + offset;
        if (mapped < 0)
            return Restart(isVideo, raw, receipt,
                CameraClockDiagnostic.Relative(CameraClockReason.MappedNegative, isVideo, mapped, 0));
        if (mapped - receipt > MaxAhead)
            return Restart(isVideo, raw, receipt,
                CameraClockDiagnostic.Relative(CameraClockReason.MappedAhead, isVideo, mapped - receipt, MaxAhead));
        if (receipt - mapped > MaxBehind)
            return Restart(isVideo, raw, receipt,
                CameraClockDiagnostic.Relative(CameraClockReason.MappedBehind, isVideo, receipt - mapped, MaxBehind));
        return mapped;
    }

    private long Restart(bool isVideo, ulong raw, long receipt, CameraClockDiagnostic diagnostic)
    {
        Reset();
        LastRejection = diagnostic;
        origin = raw;
        ref Track current = ref (isVideo ? ref video : ref audio);
        current.Count = 1;
        current.FirstReceipt = current.LastReceipt = receipt;
        return receipt;
    }
}
