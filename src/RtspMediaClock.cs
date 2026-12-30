using System.Buffers.Binary;
using System.Security.Cryptography;

namespace V380Decoder.src;

// One reference clock for the native video, compatibility video and audio
// tracks. The optional camera clock must first pass relative-clock validation.
// Use monotonic elapsed time (not wall-clock adjustments) for both RTP and NTP.
internal sealed class RtspMediaClock
{
    internal const int VideoRate = 90000, AudioRate = 8000;
    internal const int AudioGapSamples = AudioRate / 5; // tolerate 200 ms of arrival jitter
    private readonly TimeProvider time;
    private readonly long origin;
    private readonly DateTimeOffset utcOrigin;
    private readonly object gate = new();
    private long video = -1, converted = -1, audioNext = -1;
    private bool audioDiscontinuity;
    private readonly RtspCameraClock cameraClock;
    private readonly RtspCameraClockDiagnostics cameraClockDiagnostics;
    private bool compatibilityTiming;
    private readonly uint videoOffset, audioOffset;

    internal RtspMediaClock(TimeProvider time = null, uint? videoOffset = null, uint? audioOffset = null, bool useCameraClock = false)
    {
        this.time = time ?? TimeProvider.System;
        if (useCameraClock)
        {
            cameraClock = new();
            cameraClockDiagnostics = new();
        }
        origin = this.time.GetTimestamp();
        utcOrigin = this.time.GetUtcNow();
        this.videoOffset = videoOffset ?? BinaryPrimitives.ReadUInt32BigEndian(RandomNumberGenerator.GetBytes(4));
        this.audioOffset = audioOffset ?? BinaryPrimitives.ReadUInt32BigEndian(RandomNumberGenerator.GetBytes(4));
    }

    internal long Now => time.GetTimestamp();

    private long ElapsedTicks(long timestamp) => Math.Max(0, time.GetElapsedTime(origin, timestamp).Ticks);

    private static long Scale(long ticks, int rate) =>
        ticks / TimeSpan.TicksPerSecond * rate + ticks % TimeSpan.TicksPerSecond * rate / TimeSpan.TicksPerSecond;

    internal uint VideoTimestamp(long receivedAt, bool compatibility = false, ulong? sourceMs = null)
    {
        lock (gate)
        {
            ref long previous = ref (compatibility ? ref converted : ref video);
            long ticks = ElapsedTicks(receivedAt);
            if (!compatibility) ticks = MapSource(true, sourceMs, ticks);
            // At least one tick for coalesced frames; never go backwards,
            // including when changing between source and receipt clocks.
            previous = Math.Max(previous + 1, Scale(ticks, VideoRate));
            return unchecked(videoOffset + (uint)previous);
        }
    }

    internal uint AudioTimestamp(uint samples, long receivedAt, ulong? sourceMs = null)
    {
        lock (gate)
        {
            // Complete audio frames arrive after their samples were captured.
            // This approximates the first sample, including batched AAC units.
            long ticks = MapSource(false, sourceMs, ElapsedTicks(receivedAt), samples);
            long estimated = Math.Max(0, Scale(ticks, AudioRate) - samples);
            if (audioNext < 0 || audioDiscontinuity || estimated - audioNext > AudioGapSamples)
                audioNext = Math.Max(audioNext, estimated);
            audioDiscontinuity = false;
            uint timestamp = unchecked(audioOffset + (uint)audioNext);
            audioNext += samples;
            return timestamp;
        }
    }

    private long MapSource(bool isVideo, ulong? sourceMs, long receipt, uint audioSamples = 0)
    {
        if (cameraClock == null || compatibilityTiming) return receipt;
        bool wasActive = cameraClock.Active;
        long mapped = cameraClock.Map(isVideo, sourceMs, receipt, audioSamples);
        var rejection = cameraClock.LastRejection;
        bool changed = wasActive != cameraClock.Active;
        if (rejection.Reason != CameraClockReason.None || changed)
        {
            long now = ElapsedTicks(Now);
            bool logHistory = rejection.Reason != CameraClockReason.None &&
                cameraClockDiagnostics.Rejected(rejection, now, wasActive);
            if (changed)
            {
                audioDiscontinuity = true;
                if (cameraClock.Active)
                {
                    cameraClockDiagnostics.Activated(now);
                    Console.Error.WriteLine("[RTSP] timing=validated-camera-ms");
                }
                else
                    Console.Error.WriteLine("[RTSP] timing=receipt (camera clock validation lost) " + rejection.Describe());
            }
            if (logHistory && cameraClock.DescribeAudioHistory() is { } history)
                Console.Error.WriteLine("[RTSP] timing=audio-clock-history reason=" + rejection.Reason +
                    (rejection.Video == true ? " track=video " : " track=audio ") + history);
        }
        return mapped;
    }

    internal bool UsingCameraClock
    {
        get { lock (gate) return cameraClock?.Active == true; }
    }

    internal RtspCameraClockMetrics GetCameraClockMetrics()
    {
        lock (gate)
            return cameraClockDiagnostics?.Snapshot(ElapsedTicks(Now), compatibilityTiming)
                ?? RtspCameraClockMetrics.Disabled;
    }

    private void ResetCameraClockLocked(CameraClockReason reason)
    {
        if (cameraClock?.Active == true)
        {
            cameraClockDiagnostics.ExplicitReset(reason, ElapsedTicks(Now));
            Console.Error.WriteLine("[RTSP] timing=receipt (camera clock reset) " +
                new CameraClockDiagnostic(reason).Describe());
        }
        cameraClock?.Reset();
    }

    internal void ResetSourceTiming(CameraClockReason reason = CameraClockReason.SourceReset)
    {
        lock (gate)
        {
            if (cameraClock != null)
            {
                ResetCameraClockLocked(reason);
                audioDiscontinuity = true;
            }
        }
    }

    internal void SetCompatibilityTiming(bool active)
    {
        lock (gate)
        {
            if (compatibilityTiming == active) return;
            compatibilityTiming = active;
            // Keep audio on the original timeline whenever any client
            // needs FFmpeg video, whose source PTS is not propagated.
            if (cameraClock != null)
            {
                ResetCameraClockLocked(CameraClockReason.CompatibilityEncoder);
                audioDiscontinuity = true;
            }
        }
    }

    internal void AudioDiscontinuity(CameraClockReason reason = CameraClockReason.SourceReset)
    {
        lock (gate)
        {
            ResetCameraClockLocked(reason);
            audioDiscontinuity = true;
        }
    }

    internal readonly record struct Reference(ulong Ntp, uint Video, uint Audio);

    internal Reference GetReference(long timestamp)
    {
        long ticks = ElapsedTicks(timestamp);
        var utc = utcOrigin.AddTicks(ticks);
        long ntpTicks = utc.UtcDateTime.Ticks - new DateTime(1900, 1, 1, 0, 0, 0, DateTimeKind.Utc).Ticks;
        ulong seconds = (ulong)(ntpTicks / TimeSpan.TicksPerSecond);
        ulong fraction = ((ulong)(ntpTicks % TimeSpan.TicksPerSecond) << 32) / TimeSpan.TicksPerSecond;
        return new((seconds << 32) | fraction,
            unchecked(videoOffset + (uint)Scale(ticks, VideoRate)),
            unchecked(audioOffset + (uint)Scale(ticks, AudioRate)));
    }
}
