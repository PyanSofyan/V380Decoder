using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using V380Decoder.src;
using Xunit;

namespace V380Decoder.Tests;

public class RtcpReceiverFeedbackTests
{
    private const uint Local = 0x12345678, Remote = 0x87654321;
    private static void Put(byte[] p, int offset, uint value) => BinaryPrimitives.WriteUInt32BigEndian(p.AsSpan(offset), value);
    private static byte[] Report(uint sender, uint source, uint lsr = 0, uint dlsr = 0, byte type = 201, int lost = -2)
    {
        int start = type == 201 ? 8 : 28;
        byte[] p = new byte[start + 24];
        p[0] = 0x81; p[1] = type; p[3] = (byte)(p.Length / 4 - 1);
        Put(p, 4, sender); Put(p, start, source);
        p[start + 4] = 32; // 12.5%
        p[start + 5] = (byte)(lost >> 16); p[start + 6] = (byte)(lost >> 8); p[start + 7] = (byte)lost;
        Put(p, start + 8, 0x10003); Put(p, start + 12, 900);
        Put(p, start + 16, lsr); Put(p, start + 20, dlsr);
        return p;
    }
    private static byte[] Bye(uint sender)
    {
        byte[] p = [0x81, 203, 0, 1, 0, 0, 0, 0];
        Put(p, 4, sender);
        return p;
    }

    [Theory]
    [InlineData(200)]
    [InlineData(201)]
    public void ReadsReportBlocksAndCalculatesRttOnlyForKnownSenderReport(byte type)
    {
        var f = new RtcpReceiverFeedback();
        f.SenderReportSent(0x123456789abcul, 1000);
        const uint lsr = 0x12345678; // middle 32 bits of 0x0000123456789abc
        Assert.True(f.Receive(Report(Remote, Local, lsr, 32768, type), Local, 1800));
        Assert.NotNull(f.Recent(1800));
        var s = f.Recent(1800).Value;
        Assert.Equal(-2, s.CumulativeLost);
        Assert.Equal(0x10003u, s.HighestSequence);
        Assert.Equal(900u, s.Jitter);
        Assert.Equal(300, s.RttMs);
        var m = RtcpFeedbackMetrics.Empty.Add(s, 90000);
        Assert.Equal(1, m.Tracks);
        Assert.Equal(12.5, m.LossPercent);
        Assert.Equal(10, m.JitterMs);
        Assert.Equal(300, m.RttMs);
        Assert.Null(f.Recent(1800 + RtcpReceiverFeedback.FreshnessMs + 1));
        Assert.True(f.Receive(Report(Remote, Local, lsr + 1, 0, type), Local, 1900));
        Assert.Equal(-1, f.Recent(1900).Value.RttMs);
        Assert.True(f.Receive(Report(Remote, Local, lsr, 65536, type), Local, 1900));
        Assert.Equal(-1, f.Recent(1900).Value.RttMs);
    }

    [Fact]
    public void UnrelatedAndMalformedPacketsDoNotChangeState()
    {
        var f = new RtcpReceiverFeedback();
        Assert.True(f.Receive(Report(Remote, Local + 1), Local, 0));
        Assert.Null(f.Recent(0));
        Assert.True(f.Receive(Bye(Remote), Local, 0));
        Assert.False(f.Ended);
        byte[] report = Report(Remote, Local);
        for (int i = 0; i < report.Length; i++)
            Assert.False(f.Receive(report.AsSpan(0, i), Local, 0));
        Assert.False(f.Receive([..report, 0, 0, 0, 0], Local, 0));
        Assert.Null(f.Recent(0)); // invalid compound packet is atomic
        byte[] bad = (byte[])report.Clone(); bad[0] = 0xa1;
        Assert.False(f.Receive(bad, Local, 0));
        Assert.True(f.Receive(report, Local, 0));
        Assert.True(f.Receive(Bye(Remote + 1), Local, 1));
        Assert.False(f.Ended);
        Assert.True(f.Receive(Bye(Remote), Local, 2));
        Assert.True(f.Ended);
        Assert.Null(f.Recent(2));
        Assert.True(f.Receive(report, Local, 3));
        Assert.Null(f.Recent(3));
        f.Reset();
        Assert.False(f.Ended);
        Assert.True(f.Receive(report, Local, 4));
        Assert.NotNull(f.Recent(4));
    }

    [Fact]
    public void CompoundReportAndByeAffectOnlyNegotiatedTrack()
    {
        var video = new RtcpReceiverFeedback();
        var audio = new RtcpReceiverFeedback();
        Assert.True(video.Receive([..Report(Remote, Local), ..Bye(Remote)], Local, 10));
        Assert.True(video.Ended);
        Assert.False(audio.Ended);
        Assert.True(audio.Receive(Report(Remote, Local + 1), Local + 1, 10));
        Assert.Equal(112.5, RtcpFeedbackMetrics.Empty.Add(audio.Recent(10), 8000).JitterMs);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FeedbackIsReadOnNegotiatedTcpAndUdpTransportWhileIdle(bool udp)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = timeout.Token;
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var receiver = new TcpClient();
        await receiver.ConnectAsync((IPEndPoint)listener.LocalEndpoint, ct);
        using var sender = await listener.AcceptTcpClientAsync(ct);
        using var rtp = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        using var rtcp = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        using var unrelated = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        var server = new RtspServer(0, false, "", "");
        RtspSdpTests.Prime(server, VideoCodec.H264);
        var session = new RtspSession(1, sender, server) { InitialRtcpDelayMs = 100, RtcpIntervalMs = 200 };
        session.Start();
        try
        {
            var stream = receiver.GetStream();
            string transport = udp
                ? $"RTP/AVP;unicast;client_port={((IPEndPoint)rtp.Client.LocalEndPoint).Port}-{((IPEndPoint)rtcp.Client.LocalEndPoint).Port}"
                : "RTP/AVP/TCP;unicast;interleaved=10-11";
            await AudioPipelineTests.Request(stream, $"SETUP rtsp://localhost/live/trackID=1 RTSP/1.0\r\nCSeq: 1\r\nTransport: {transport}\r\n\r\n", ct);
            await AudioPipelineTests.Request(stream, "PLAY rtsp://localhost/live RTSP/1.0\r\nCSeq: 2\r\n\r\n", ct);
            session.PushAudio(new FrameData { Payload = new byte[160] });

            uint source;
            IPEndPoint controlEndpoint = null;
            byte[] sr;
            if (udp)
            {
                source = BinaryPrimitives.ReadUInt32BigEndian((await rtp.ReceiveAsync(ct)).Buffer.AsSpan(8));
                var control = await rtcp.ReceiveAsync(ct);
                sr = control.Buffer;
                controlEndpoint = control.RemoteEndPoint;
            }
            else
            {
                var (_, p) = await AudioPipelineTests.ReadRtp(stream, ct);
                source = BinaryPrimitives.ReadUInt32BigEndian(p.AsSpan(8));
                var (channel, packet) = await AudioPipelineTests.ReadInterleaved(stream, ct);
                Assert.Equal(11, channel); sr = packet;
            }
            ulong ntp = BinaryPrimitives.ReadUInt64BigEndian(sr.AsSpan(8));
            uint remote = source ^ 0xffffffffu;
            byte[] rr = Report(remote, source, unchecked((uint)(ntp >> 16)));
            async Task Send(byte[] packet, bool wrong = false)
            {
                if (udp) await (wrong ? unrelated : rtcp).SendAsync(packet, controlEndpoint, ct);
                else await stream.WriteAsync(new byte[] { 0x24, (byte)(wrong ? 9 : 11),
                    (byte)(packet.Length >> 8), (byte)packet.Length }.Concat(packet).ToArray(), ct);
            }
            await Send(rr, wrong: true);
            await Task.Delay(350, ct);
            Assert.Equal(0, session.FeedbackMetrics(Environment.TickCount64).Tracks);
            await Send(rr);
            while (session.FeedbackMetrics(Environment.TickCount64).Tracks == 0) await Task.Delay(20, ct);
            var metrics = session.FeedbackMetrics(Environment.TickCount64);
            Assert.Equal(12.5, metrics.LossPercent);
            Assert.Equal(112.5, metrics.JitterMs);
            Assert.True(metrics.RttMs >= 0);
            await Send(Bye(remote));
            while (session.SubscriberMetrics().Audio) await Task.Delay(20, ct);
            Assert.Equal(0, session.FeedbackMetrics(Environment.TickCount64).Tracks);
            Assert.True(session.SubscriberMetrics().Playing);
            await AudioPipelineTests.Request(stream, "GET_PARAMETER rtsp://localhost/live RTSP/1.0\r\nCSeq: 3\r\n\r\n", ct);
        }
        finally { session.Close(); server.Dispose(); }
    }
}
