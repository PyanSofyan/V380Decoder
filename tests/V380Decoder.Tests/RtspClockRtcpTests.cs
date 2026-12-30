using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Text;
using V380Decoder.src;
using Xunit;

namespace V380Decoder.Tests;

public class RtspClockRtcpTests
{
    private sealed class ManualTime : TimeProvider
    {
        private long ticks;
        private DateTimeOffset wall = new(2026, 12, 30, 0, 0, 0, TimeSpan.Zero);
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => ticks;
        public override DateTimeOffset GetUtcNow() => wall;
        public void Advance(TimeSpan interval)
        {
            ticks += interval.Ticks;
            wall += interval;
        }
        public void JumpWall(TimeSpan interval) => wall += interval;
    }

    [Fact]
    public void VariableVideoCadenceAndAudioGapsShareReference()
    {
        var time = new ManualTime();
        var clock = new RtspMediaClock(time, 100, 200);
        Assert.Equal(100u, clock.VideoTimestamp(clock.Now));
        time.Advance(TimeSpan.FromMilliseconds(20));
        Assert.Equal(1900u, clock.VideoTimestamp(clock.Now));
        Assert.Equal(200u, clock.AudioTimestamp(160, clock.Now));
        time.Advance(TimeSpan.FromMilliseconds(40));
        Assert.Equal(5500u, clock.VideoTimestamp(clock.Now));
        Assert.Equal(360u, clock.AudioTimestamp(160, clock.Now)); // jitter within tolerance
        time.Advance(TimeSpan.FromMilliseconds(500));
        Assert.Equal(50500u, clock.VideoTimestamp(clock.Now));
        Assert.Equal(4520u, clock.AudioTimestamp(160, clock.Now)); // missing audio not compressed
        Assert.Equal(50501u, clock.VideoTimestamp(clock.Now)); // coalesced frame
        Assert.Equal(50500u, clock.VideoTimestamp(clock.Now, compatibility: true));
        time.Advance(TimeSpan.FromMilliseconds(60));
        clock.AudioDiscontinuity();
        Assert.Equal(5000u, clock.AudioTimestamp(160, clock.Now));
        var reference = clock.GetReference(clock.Now);
        Assert.Equal(55900u, reference.Video);
        Assert.Equal(5160u, reference.Audio);
    }

    [Fact]
    public void LongRunningClockWrapsWithoutRoundingDriftOrWallClockJumps()
    {
        var time = new ManualTime();
        const uint videoOffset = uint.MaxValue - 200, audioOffset = uint.MaxValue - 10;
        var clock = new RtspMediaClock(time, videoOffset, audioOffset);
        var baseline = clock.GetReference(clock.Now);
        time.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(unchecked(videoOffset + 90000u), clock.VideoTimestamp(clock.Now));
        Assert.Equal(unchecked(audioOffset + 7840u), clock.AudioTimestamp(160, clock.Now));
        // Simulate 72 hours with periodic reports and variable frame intervals.
        for (int i = 1; i <= 72 * 3600; i++)
        {
            time.Advance(TimeSpan.FromSeconds(1));
            if (i == 100) time.JumpWall(TimeSpan.FromHours(-2));
            if (i == 200) time.JumpWall(TimeSpan.FromHours(5));
            var reference = clock.GetReference(clock.Now);
            Assert.Equal(unchecked(videoOffset + (uint)((i + 1L) * 90000)), reference.Video);
            Assert.Equal(unchecked(audioOffset + (uint)((i + 1L) * 8000)), reference.Audio);
            Assert.Equal((ulong)(i + 1) << 32, unchecked(reference.Ntp - baseline.Ntp));
        }
    }

    [Theory]
    [InlineData(160u)]
    [InlineData(505u)]
    [InlineData(1024u)]
    public void ContiguousAudioUsesExactSamplesAndSurvivesRtpWrap(uint samples)
    {
        var time = new ManualTime();
        uint offset = uint.MaxValue - 100;
        var clock = new RtspMediaClock(time, 0, offset);
        for (int i = 0; i < 2000; i++)
        {
            time.Advance(TimeSpan.FromTicks(samples * TimeSpan.TicksPerSecond / 8000));
            Assert.Equal(unchecked(offset + (uint)i * samples), clock.AudioTimestamp(samples, clock.Now));
        }
    }

    [Fact]
    public void CompoundSenderReportEncodesCountsAndCname()
    {
        var report = new RtcpSenderReport();
        Assert.False(report.HasSent);
        report.Record(1200);
        report.Record(13);
        Assert.True(report.HasSent);
        byte[] bytes = report.Build(0x12345678, 0x1122334455667788, 0xAABBCCDD, "test@v380decoder");
        var parsed = ParseReport(bytes);
        Assert.Equal(0x12345678u, parsed.Ssrc);
        Assert.Equal(0x1122334455667788UL, parsed.Ntp);
        Assert.Equal(0xAABBCCDDu, parsed.Rtp);
        Assert.Equal(2u, parsed.Packets);
        Assert.Equal(1213u, parsed.Octets);
        Assert.Equal("test@v380decoder", parsed.Cname);
    }

    [Theory]
    [InlineData(VideoCodec.H264, RtspAudioCodec.Pcma, false)]
    [InlineData(VideoCodec.H265, RtspAudioCodec.Pcmu, false)]
    [InlineData(VideoCodec.Mjpeg, RtspAudioCodec.L16, false)]
    [InlineData(VideoCodec.H264, RtspAudioCodec.Aac, false)]
    [InlineData(VideoCodec.H265, RtspAudioCodec.Aac, true)]
    [InlineData(VideoCodec.Mjpeg, RtspAudioCodec.Pcma, true)]
    public async Task ReportsMatchMediaTracksAndReachNegotiatedTransport(VideoCodec videoCodec, RtspAudioCodec audioCodec, bool udp)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = timeout.Token;
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var receiver = new TcpClient();
        await receiver.ConnectAsync((IPEndPoint)listener.LocalEndpoint, ct);
        using var sender = await listener.AcceptTcpClientAsync(ct);
        using var videoRtp = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        using var videoRtcp = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        using var audioRtp = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        using var audioRtcp = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        var server = new RtspServer(0, false, "", "", audioCodec);
        FrameData video;
        if (videoCodec == VideoCodec.Mjpeg)
        {
            video = new FrameData { Codec = videoCodec, RawType = 0x09, Payload = RtpJpegTests.Fixture(), FrameRate = 12 };
            server.PushVideo(video); // parses JPEG and establishes SDP
        }
        else
        {
            RtspSdpTests.Prime(server, videoCodec);
            byte[] nal = Enumerable.Repeat((byte)0x55, 3500).ToArray();
            nal[0] = videoCodec == VideoCodec.H265 ? (byte)0x26 : (byte)0x65;
            nal[1] = 1;
            video = new FrameData { Codec = videoCodec, Payload = [0, 0, 0, 1, ..nal], FrameRate = 25 };
        }
        FrameData audio = audioCodec == RtspAudioCodec.Aac
            ? new FrameData { RawType = 0x18, AacAccessUnit = true, Payload = new byte[2500] }
            : new FrameData { Payload = new byte[505 * RtspAudio.BytesPerSample(audioCodec)] };

        var session = new RtspSession(1, sender, server) { InitialRtcpDelayMs = 100, RtcpIntervalMs = 200 };
        session.Start();
        try
        {
            var stream = receiver.GetStream();
            string Transport(int channel, UdpClient rtp, UdpClient rtcp) => udp
                ? $"RTP/AVP;unicast;client_port={((IPEndPoint)rtp.Client.LocalEndPoint).Port}-{((IPEndPoint)rtcp.Client.LocalEndPoint).Port}"
                : $"RTP/AVP/TCP;unicast;interleaved={channel}-{channel + 1}";
            await AudioPipelineTests.Request(stream, $"SETUP rtsp://localhost/live/trackID=0 RTSP/1.0\r\nCSeq: 1\r\nTransport: {Transport(6, videoRtp, videoRtcp)}\r\n\r\n", ct);
            await AudioPipelineTests.Request(stream, $"SETUP rtsp://localhost/live/trackID=1 RTSP/1.0\r\nCSeq: 2\r\nTransport: {Transport(10, audioRtp, audioRtcp)}\r\n\r\n", ct);
            await AudioPipelineTests.Request(stream, "PLAY rtsp://localhost/live RTSP/1.0\r\nCSeq: 3\r\n\r\n", ct);

            session.PushVideo(video);
            session.PushAudio(audio);
            var v = new List<byte[]>();
            var a = new List<byte[]>();
            int audioPackets = audioCodec == RtspAudioCodec.Aac ? 3 : 4;
            Report? vr = null, ar = null;

            if (udp)
            {
                do { v.Add((await videoRtp.ReceiveAsync(ct)).Buffer); } while ((v[^1][1] & 128) == 0);
                for (int i = 0; i < audioPackets; i++) a.Add((await audioRtp.ReceiveAsync(ct)).Buffer);
                do { vr = ParseReport((await videoRtcp.ReceiveAsync(ct)).Buffer); } while (vr.Value.Packets != v.Count);
                do { ar = ParseReport((await audioRtcp.ReceiveAsync(ct)).Buffer); } while (ar.Value.Packets != a.Count);
            }
            else
            {
                while (vr == null || ar == null || vr.Value.Packets != v.Count || ar.Value.Packets != a.Count ||
                    v.Count == 0 || (v[^1][1] & 128) == 0 || a.Count != audioPackets)
                {
                    var (channel, packet) = await AudioPipelineTests.ReadInterleaved(stream, ct);
                    switch (channel)
                    {
                        case 6: v.Add(packet); break;
                        case 10: a.Add(packet); break;
                        case 7: vr = ParseReport(packet); break;
                        case 11: ar = ParseReport(packet); break;
                        default: Assert.Fail($"Unexpected channel {channel}"); break;
                    }
                }
            }

            Assert.Equal(vr.Value.Cname, ar.Value.Cname);
            Assert.Equal(BinaryPrimitives.ReadUInt32BigEndian(v[0].AsSpan(8)), vr.Value.Ssrc);
            Assert.Equal(BinaryPrimitives.ReadUInt32BigEndian(a[0].AsSpan(8)), ar.Value.Ssrc);
            Assert.Equal((uint)v.Sum(p => p.Length - 12), vr.Value.Octets);
            Assert.Equal((uint)a.Sum(p => p.Length - 12), ar.Value.Octets);
            // During a media gap RTCP must continue without synthetic RTP.
            if (udp)
            {
                var next = ParseReport((await videoRtcp.ReceiveAsync(ct)).Buffer);
                Assert.Equal(vr.Value.Packets, next.Packets);
                Assert.Equal(vr.Value.Octets, next.Octets);
                Assert.True(next.Ntp > vr.Value.Ntp);
            }
            else
            {
                var (channel, next) = await AudioPipelineTests.ReadInterleaved(stream, ct);
                Assert.Contains(channel, new[] { 7, 11 });
                var parsed = ParseReport(next);
                Assert.Equal(channel == 7 ? vr.Value.Packets : ar.Value.Packets, parsed.Packets);
            }
        }
        finally { session.Close(); server.Dispose(); }
    }

    private readonly record struct Report(uint Ssrc, ulong Ntp, uint Rtp, uint Packets, uint Octets, string Cname);

    private static Report ParseReport(byte[] packet)
    {
        Assert.True(packet.Length >= 40 && packet.Length % 4 == 0);
        Assert.Equal(0x80, packet[0]);
        Assert.Equal(200, packet[1]);
        Assert.Equal(6, BinaryPrimitives.ReadUInt16BigEndian(packet.AsSpan(2)));
        Assert.Equal(0x81, packet[28]);
        Assert.Equal(202, packet[29]);
        Assert.Equal(packet.Length - 28, (BinaryPrimitives.ReadUInt16BigEndian(packet.AsSpan(30)) + 1) * 4);
        uint ssrc = BinaryPrimitives.ReadUInt32BigEndian(packet.AsSpan(4));
        Assert.Equal(ssrc, BinaryPrimitives.ReadUInt32BigEndian(packet.AsSpan(32)));
        Assert.Equal(1, packet[36]);
        int size = packet[37];
        Assert.InRange(size, 1, packet.Length - 39);
        Assert.All(packet[(38 + size)..], b => Assert.Equal(0, b));
        return new(ssrc, BinaryPrimitives.ReadUInt64BigEndian(packet.AsSpan(8)),
            BinaryPrimitives.ReadUInt32BigEndian(packet.AsSpan(16)),
            BinaryPrimitives.ReadUInt32BigEndian(packet.AsSpan(20)),
            BinaryPrimitives.ReadUInt32BigEndian(packet.AsSpan(24)), Encoding.UTF8.GetString(packet, 38, size));
    }
}
