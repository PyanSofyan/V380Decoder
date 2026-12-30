using System.Buffers.Binary;
using System.Security.Cryptography;

namespace V380Decoder.src;

// One reference clock for the native video, compatibility video and audio
// tracks. No assumptions about the undocumented camera timestamp units.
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
    private readonly uint videoOffset, audioOffset;

    internal RtspMediaClock(TimeProvider time = null, uint? videoOffset = null, uint? audioOffset = null)
    {
        this.time = time ?? TimeProvider.System;
        origin = this.time.GetTimestamp();
        utcOrigin = this.time.GetUtcNow();
        this.videoOffset = videoOffset ?? BinaryPrimitives.ReadUInt32BigEndian(RandomNumberGenerator.GetBytes(4));
        this.audioOffset = audioOffset ?? BinaryPrimitives.ReadUInt32BigEndian(RandomNumberGenerator.GetBytes(4));
    }

    internal long Now => time.GetTimestamp();

    private long ElapsedTicks(long timestamp) => Math.Max(0, time.GetElapsedTime(origin, timestamp).Ticks);

    private static long Scale(long ticks, int rate) =>
        ticks / TimeSpan.TicksPerSecond * rate + ticks % TimeSpan.TicksPerSecond * rate / TimeSpan.TicksPerSecond;

    internal uint VideoTimestamp(long receivedAt, bool compatibility = false)
    {
        lock (gate)
        {
            ref long previous = ref (compatibility ? ref converted : ref video);
            // Use receipt time, not accumulated rounded nominal frame durations.
            // At least one tick for coalesced frames; never go backwards.
            previous = Math.Max(previous + 1, Scale(ElapsedTicks(receivedAt), VideoRate));
            return unchecked(videoOffset + (uint)previous);
        }
    }

    internal uint AudioTimestamp(uint samples, long receivedAt)
    {
        lock (gate)
        {
            // Complete audio frames arrive after their samples were captured.
            // This approximates the first sample, including batched AAC units.
            long estimated = Math.Max(0, Scale(ElapsedTicks(receivedAt), AudioRate) - samples);
            if (audioNext < 0 || audioDiscontinuity || estimated - audioNext > AudioGapSamples)
                audioNext = Math.Max(audioNext, estimated);
            audioDiscontinuity = false;
            uint timestamp = unchecked(audioOffset + (uint)audioNext);
            audioNext += samples;
            return timestamp;
        }
    }

    internal void AudioDiscontinuity()
    {
        lock (gate) audioDiscontinuity = true;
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
