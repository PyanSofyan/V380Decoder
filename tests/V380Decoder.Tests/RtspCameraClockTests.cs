using V380Decoder.src;
using Xunit;

namespace V380Decoder.Tests;

public class RtspCameraClockTests
{
    private const long Ms = TimeSpan.TicksPerMillisecond;
    private const ulong Epoch = 1_700_000_000_000;
    private sealed class ManualTime : TimeProvider
    {
        internal long Ticks;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => Ticks;
        public override DateTimeOffset GetUtcNow() => DateTimeOffset.UnixEpoch.AddTicks(Ticks);
        internal void At(long milliseconds) => Ticks = milliseconds * Ms;
    }

    private static void Confirm(RtspCameraClock clock, ulong epoch = Epoch)
    {
        for (long i = 0; i <= 2000; i += 40)
        {
            Assert.Equal(i * Ms, clock.Map(true, epoch + (ulong)i, i * Ms));
            Assert.Equal(i * Ms, clock.Map(false, epoch + (ulong)i, i * Ms));
            if (i < 2000) Assert.False(clock.Active);
        }
        Assert.True(clock.Active);
    }

    [Fact]
    public void RequiresBothTracksAndSpanningObservation()
    {
        var clock = new RtspCameraClock();
        for (long i = 0; i <= 4000; i += 40)
        {
            Assert.Equal(i * Ms, clock.Map(true, Epoch + (ulong)i, i * Ms));
            Assert.False(clock.Active);
        }
        clock.Reset();
        Confirm(clock);
    }

    [Fact]
    public void CoalescedFramesUseSourceCadenceWithoutWaiting()
    {
        var clock = new RtspCameraClock();
        Confirm(clock);
        for (long i = 2040; i <= 2200; i += 40)
        {
            Assert.Equal(i * Ms, clock.Map(true, Epoch + (ulong)i, 2200 * Ms));
            Assert.Equal(i * Ms, clock.Map(false, Epoch + (ulong)i, 2200 * Ms));
        }
        Assert.True(clock.Active);
    }

    [Theory]
    [InlineData(0UL)]
    [InlineData(1UL)]
    [InlineData(2000UL)] // last value when epoch is 1
    [InlineData(ulong.MaxValue)]
    public void InvalidCounterRevertsToReceiptAndNeedsFreshValidation(ulong raw)
    {
        var clock = new RtspCameraClock();
        Confirm(clock, 1);
        Assert.Equal(2040 * Ms, clock.Map(true, raw, 2040 * Ms));
        Assert.False(clock.Active);
        ConfirmAfterReset(clock);
    }

    private static void ConfirmAfterReset(RtspCameraClock clock)
    {
        clock.Reset();
        Confirm(clock, 10_000);
    }

    [Fact]
    public void RepeatedTimestampResetsBothTracks()
    {
        var clock = new RtspCameraClock();
        Confirm(clock);
        Assert.Equal(2040 * Ms, clock.Map(true, Epoch + 2000, 2040 * Ms));
        Assert.False(clock.Active);
    }

    [Theory]
    [InlineData(90UL, 0UL)]
    [InlineData(1000UL, 0UL)]
    [InlineData(1UL, 10_000UL)]
    public void WrongUnitsOrDifferentTrackEpochNeverActivate(ulong scale, ulong audioShift)
    {
        var clock = new RtspCameraClock();
        for (long i = 0; i <= 8000; i += 40)
        {
            Assert.Equal(i * Ms, clock.Map(true, Epoch + (ulong)i * scale, i * Ms));
            Assert.Equal(i * Ms, clock.Map(false, Epoch + (ulong)i * scale + audioShift, i * Ms));
            Assert.False(clock.Active);
        }
    }

    [Fact]
    public void MissingAudioAndExcessiveNetworkDelayReturnToReceipt()
    {
        var clock = new RtspCameraClock();
        Confirm(clock);
        for (long i = 2040; i <= 3040; i += 40)
            clock.Map(true, Epoch + (ulong)i, i * Ms);
        Assert.False(clock.Active);

        ConfirmAfterReset(clock);
        Assert.Equal(2700 * Ms, clock.Map(true, Epoch + 2040, 2700 * Ms));
        Assert.False(clock.Active);
        ConfirmAfterReset(clock);
        Assert.Equal(2040 * Ms, clock.Map(false, null, 2040 * Ms));
        Assert.False(clock.Active);
    }

    [Fact]
    public void SourceRateMustAccountForDecodedAudioSamples()
    {
        var clock = new RtspCameraClock();
        for (long i = 0; i <= 8000; i += 40)
        {
            clock.Map(true, Epoch + (ulong)i, i * Ms);
            clock.Map(false, Epoch + (ulong)i, i * Ms, audioSamples: 505);
            Assert.False(clock.Active);
        }
    }

    [Fact]
    public void ActiveClockPreservesMissingAudioTimeWithoutSilenceInsertion()
    {
        var time = new ManualTime();
        var clock = new RtspMediaClock(time, 0, 0, useCameraClock: true);
        uint audio = 0;
        for (int i = 0; i <= 2000; i += 40)
        {
            time.At(i);
            clock.VideoTimestamp(clock.Now, sourceMs: Epoch + (ulong)i);
            audio = clock.AudioTimestamp(320, clock.Now, Epoch + (ulong)i);
        }
        Assert.True(clock.UsingCameraClock);
        time.At(2400);
        Assert.Equal(216000u, clock.VideoTimestamp(clock.Now, sourceMs: Epoch + 2400));
        Assert.Equal(2880u, unchecked(clock.AudioTimestamp(320, clock.Now, Epoch + 2400) - audio));
        Assert.True(clock.UsingCameraClock);
    }

    [Fact]
    public void DefaultClockIgnoresSourceEvenAfterLongObservation()
    {
        var time = new ManualTime();
        var clock = new RtspMediaClock(time, 0, 0);
        for (int i = 0; i <= 2000; i += 40)
        {
            time.At(i);
            clock.VideoTimestamp(clock.Now, sourceMs: Epoch + (ulong)i);
            clock.AudioTimestamp(320, clock.Now, Epoch + (ulong)i);
        }
        Assert.False(clock.UsingCameraClock);
        time.At(2200);
        Assert.Equal(198000u, clock.VideoTimestamp(clock.Now, sourceMs: Epoch + 2040));
    }

    [Fact]
    public void SharedRtpClockPreservesSamplesGapsAndWrapOnFallback()
    {
        var time = new ManualTime();
        const uint vOffset = uint.MaxValue - 180000, aOffset = uint.MaxValue - 16000;
        var clock = new RtspMediaClock(time, vOffset, aOffset, useCameraClock: true);
        uint v = 0, a = 0;
        for (int i = 0; i <= 2000; i += 40)
        {
            time.At(i);
            v = clock.VideoTimestamp(clock.Now, sourceMs: Epoch + (ulong)i);
            a = clock.AudioTimestamp(320, clock.Now, Epoch + (ulong)i);
        }
        Assert.True(clock.UsingCameraClock);
        time.At(2200);
        uint lastVideo = clock.VideoTimestamp(clock.Now, sourceMs: Epoch + 2040);
        uint lastAudio = clock.AudioTimestamp(320, clock.Now, Epoch + 2040);
        Assert.Equal(3600u, unchecked(lastVideo - v));
        Assert.Equal(320u, unchecked(lastAudio - a));
        time.At(2240);
        uint fallbackVideo = clock.VideoTimestamp(clock.Now, sourceMs: 1);
        Assert.False(clock.UsingCameraClock);
        Assert.True(unchecked((int)(fallbackVideo - lastVideo)) > 0);
        uint fallbackAudio = clock.AudioTimestamp(320, clock.Now, Epoch + 2240);
        Assert.True(unchecked((int)(fallbackAudio - lastAudio)) >= 320);
        var reference = clock.GetReference(clock.Now);
        Assert.Equal(unchecked(vOffset + 201600u), reference.Video);
        Assert.Equal(unchecked(aOffset + 17920u), reference.Audio);
    }

    [Fact]
    public void CompatibilityAndSourceResetRequireRevalidation()
    {
        var time = new ManualTime();
        var clock = new RtspMediaClock(time, 0, 0, useCameraClock: true);
        void Feed(int start, int end)
        {
            for (int i = start; i <= end; i += 40)
            {
                time.At(i);
                clock.VideoTimestamp(clock.Now, sourceMs: Epoch + (ulong)i);
                clock.AudioTimestamp(320, clock.Now, Epoch + (ulong)i);
            }
        }
        Feed(0, 2000);
        Assert.True(clock.UsingCameraClock);
        clock.SetCompatibilityTiming(true);
        Assert.False(clock.UsingCameraClock);
        Feed(2040, 4040);
        Assert.False(clock.UsingCameraClock);
        clock.SetCompatibilityTiming(false);
        Feed(4080, 6040);
        Assert.False(clock.UsingCameraClock);
        Feed(6080, 6080);
        Assert.True(clock.UsingCameraClock);
        clock.ResetSourceTiming();
        Assert.False(clock.UsingCameraClock);
        Feed(6120, 8120);
        Assert.True(clock.UsingCameraClock);
        clock.AudioDiscontinuity();
        Assert.False(clock.UsingCameraClock);
    }

    [Theory]
    [InlineData(VideoCodec.H264, 0x00)]
    [InlineData(VideoCodec.H265, 0x28)]
    public void ServerUsesNativeHeadersAndResetsForQualityAndCodecChanges(VideoCodec codec, int rawType)
    {
        var time = new ManualTime();
        var clock = new RtspMediaClock(time, 0, 0, useCameraClock: true);
        var server = new RtspServer(0, false, "", "") { MediaClock = clock };
        try
        {
            byte[] payload = codec == VideoCodec.H265
                ? VideoPayloadDecoderTests.BuildHevcAccessUnit()
                : RtspSdpTests.Annex(RtspSdpTests.Sps, RtspSdpTests.Pps, [0x65, 0x11]);
            void Feed(int start, int end)
            {
                for (int i = start; i <= end; i += 40)
                {
                    time.At(i);
                    server.PushVideo(new FrameData
                    {
                        Codec = codec, RawType = (byte)rawType, Timestamp = Epoch + (ulong)i,
                        FrameRate = 25, Payload = payload
                    }, clock.Now);
                    server.PushAudio(new FrameData
                    {
                        RawType = 0x16, Timestamp = Epoch + (ulong)i, Payload = new byte[320]
                    }, clock.Now);
                }
            }

            Feed(0, 2000);
            Assert.True(clock.UsingCameraClock);
            server.ResetForQualityChange();
            Assert.False(clock.UsingCameraClock);
            Feed(2040, 4040);
            Assert.True(clock.UsingCameraClock);
            time.At(4080);
            server.PushAudio(new FrameData
            {
                RawType = 0x1A, Timestamp = Epoch + 4080, Payload = new byte[320]
            }, clock.Now);
            Assert.False(clock.UsingCameraClock);
            Feed(4120, 6120);
            Assert.True(clock.UsingCameraClock);
            server.ResetForStreamDisconnect();
            Assert.False(clock.UsingCameraClock);
        }
        finally { server.Dispose(); }
    }

    [Fact]
    public void LongStableImaClockRetainsExact505SampleCadence()
    {
        var time = new ManualTime();
        var clock = new RtspMediaClock(time, 0, 0, useCameraClock: true);
        uint? previousAudio = null;
        // IMA mono blocks have 505 samples at 8 kHz, i.e. 63.125 ms.
        // Test a rounded millisecond source counter for 30 minutes.
        for (int i = 1; i <= 28514; i++)
        {
            time.Ticks = i * 505L * TimeSpan.TicksPerSecond / 8000;
            ulong raw = Epoch + (ulong)(time.Ticks / Ms);
            clock.VideoTimestamp(clock.Now, sourceMs: raw);
            uint audio = clock.AudioTimestamp(505, clock.Now, raw);
            if (previousAudio.HasValue) Assert.Equal(505u, unchecked(audio - previousAudio.Value));
            previousAudio = audio;
        }
        Assert.True(clock.UsingCameraClock);
    }
}
