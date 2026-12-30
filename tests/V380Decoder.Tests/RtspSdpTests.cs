using System.Net;
using System.Net.Sockets;
using System.Text;
using V380Decoder.src;
using Xunit;

namespace V380Decoder.Tests;

public class RtspSdpTests
{
    // Real libx264-produced baseline 64x64 and high 128x72 access units.
    internal static readonly byte[] Sps = Convert.FromHexString("6742c00ad90426c044000003000400000300603c489920");
    internal static readonly byte[] Pps = Convert.FromHexString("68cb83cb20");
    internal static readonly byte[] HighSps = Convert.FromHexString("6764000aacd9420bf97011000003000100000300180f122596");
    private static readonly byte[] HighPps = Convert.FromHexString("68ebe3cb22c0");
    internal static byte[] Annex(params byte[][] nals) =>
        nals.SelectMany(n => new byte[] { 0, 0, 0, 1 }.Concat(n)).ToArray();

    internal static FrameData Frame(VideoCodec codec, byte[] payload) => new()
    {
        Codec = codec, Payload = payload, RawType = codec == VideoCodec.Mjpeg ? (byte)9 : (byte)0,
        Width = 64, Height = codec == VideoCodec.Mjpeg ? 48 : 64, FrameRate = 12
    };

    internal static void Prime(RtspServer server, VideoCodec codec = VideoCodec.H264, bool high = false) =>
        server.PushVideo(Frame(codec, codec switch
        {
            VideoCodec.H265 => VideoPayloadDecoderTests.BuildHevcAccessUnit(),
            VideoCodec.Mjpeg => RtpJpegTests.Fixture(),
            _ => high
                ? Annex(HighSps, HighPps, Convert.FromHexString("6588840033fffef6ecbe053614c85097112cc5da4a703e2cbba739a92423accaa0b0833680004841bd"))
                : Annex(Sps, Pps, Convert.FromHexString("6588840cf2628000b0bc9c9c9d75d75d75d75d75d75e"))
        }));

    [Theory]
    [InlineData(VideoCodec.H264, "96", "H264")]
    [InlineData(VideoCodec.H265, "97", "H265")]
    [InlineData(VideoCodec.Mjpeg, "26", "JPEG")]
    public async Task InitialDescribeWaitsForSingleActualFormat(VideoCodec codec, string pt, string encoding)
    {
        var server = new RtspServer(0, false, "", "");
        server.Start();
        try
        {
            using var first = await Connect(server);
            using var second = await Connect(server);
            var read1 = Request(first, Describe(1));
            var read2 = Request(second, Describe(1));
            await Task.Delay(100);
            Assert.False(read1.IsCompleted);
            Assert.False(read2.IsCompleted);
            await Task.Run(() => Prime(server, codec)).WaitAsync(TimeSpan.FromSeconds(2));
            foreach (var response in await Task.WhenAll(read1, read2))
            {
                Assert.StartsWith("RTSP/1.0 200", response);
                Assert.Contains($"m=video 0 RTP/AVP {pt}\r\n", response);
                Assert.Contains($"a=rtpmap:{pt} {encoding}/90000", response);
                Assert.DoesNotContain("96 97", response);
            }
        }
        finally { server.Dispose(); }
    }

    [Fact]
    public async Task IncompleteAndMismatchedParametersDoNotSatisfyDescribe()
    {
        var server = new RtspServer(0, false, "", "");
        server.Start();
        try
        {
            using var client = await Connect(server);
            var response = Request(client, Describe(1));
            server.PushVideo(Frame(VideoCodec.H264, Annex([0x67, 0x42, 0, 0x0a], Pps)));
            Assert.Throws<IOException>(() => server.BuildSdp());
            // PPS ID 0, referenced SPS ID 1 (instead of 0), followed by flags.
            server.PushVideo(Frame(VideoCodec.H264, Annex(Sps, [0x68, 0xA8, 0x80])));
            Assert.Throws<IOException>(() => server.BuildSdp());
            await Task.Delay(100);
            Assert.False(response.IsCompleted);
            server.PushVideo(Frame(VideoCodec.H264, Annex(Pps)));
            Assert.Contains($"sprop-parameter-sets={Convert.ToBase64String(Sps)},{Convert.ToBase64String(Pps)}", await response);
        }
        finally { server.Dispose(); }
    }

    [Fact]
    public async Task HevcNeedsAllThreeParameterSets()
    {
        var server = new RtspServer(0, false, "", "");
        server.Start();
        try
        {
            var nals = new Dictionary<int, byte[]>();
            RtspServer.ParseNals(VideoPayloadDecoderTests.BuildHevcAccessUnit(), VideoCodec.H265, (t, n) => nals[t] = n);
            using var client = await Connect(server);
            var response = Request(client, Describe(1));
            server.PushVideo(Frame(VideoCodec.H265, Annex(nals[33], nals[34])));
            Assert.Throws<IOException>(() => server.BuildSdp());
            await Task.Delay(100);
            Assert.False(response.IsCompleted);
            server.PushVideo(Frame(VideoCodec.H265, Annex(nals[32])));
            Assert.Contains("sprop-vps=", await response);
        }
        finally { server.Dispose(); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TimeoutCanBeRetriedOnSameConnection(bool playWithoutDescribe)
    {
        var server = new RtspServer(0, false, "", "") { SdpWaitTimeout = TimeSpan.FromMilliseconds(120) };
        server.Start();
        try
        {
            using var client = await Connect(server);
            if (playWithoutDescribe)
                Assert.StartsWith("RTSP/1.0 200", await Request(client, Setup(1, 0)));
            string command = playWithoutDescribe ? "PLAY" : "DESCRIBE";
            string first = await Request(client, $"{command} rtsp://localhost/live RTSP/1.0\r\nCSeq: 2\r\n\r\n");
            Assert.StartsWith("RTSP/1.0 503", first);
            Assert.Contains("Retry-After: 3", first);
            Assert.DoesNotContain("application/sdp", first);
            Prime(server);
            Assert.StartsWith("RTSP/1.0 200", await Request(client, $"{command} rtsp://localhost/live RTSP/1.0\r\nCSeq: 3\r\n\r\n"));
        }
        finally { server.Dispose(); }
    }

    [Fact]
    public async Task AudioOnlyPlayDoesNotWaitForVideo()
    {
        var server = new RtspServer(0, false, "", "") { SdpWaitTimeout = TimeSpan.FromMilliseconds(120) };
        server.Start();
        try
        {
            using var client = await Connect(server);
            Assert.StartsWith("RTSP/1.0 200", await Request(client, Setup(1, 1)));
            Assert.StartsWith("RTSP/1.0 200", await Request(client, "PLAY rtsp://localhost/live RTSP/1.0\r\nCSeq: 2\r\n\r\n"));
        }
        finally { server.Dispose(); }
    }

    [Fact]
    public async Task DisconnectInvalidatesNegotiatedVideoButNotPendingClients()
    {
        var server = new RtspServer(0, false, "", "");
        Prime(server);
        server.Start();
        try
        {
            using var established = await Connect(server);
            Assert.Contains("H264/90000", await Request(established, Describe(1)));
            using var idle = await Connect(server);
            server.ResetForStreamDisconnect();
            Assert.Throws<IOException>(() => server.BuildSdp());
            byte[] one = new byte[1];
            Assert.Equal(0, await established.GetStream().ReadAsync(one.AsMemory()).AsTask().WaitAsync(TimeSpan.FromSeconds(3)));
            var fresh = Request(idle, Describe(2));
            await Task.Delay(100);
            Assert.False(fresh.IsCompleted);
            Prime(server, VideoCodec.H265);
            Assert.Contains("H265/90000", await fresh);
        }
        finally { server.Dispose(); }
    }

    [Fact]
    public async Task SameCodecParameterChangeRequiresFreshNegotiation()
    {
        var server = new RtspServer(0, false, "", "");
        Prime(server);
        server.Start();
        try
        {
            using var established = await Connect(server);
            Assert.Contains("profile-level-id=42C00A", await Request(established, Describe(1)));
            Prime(server, high: true);
            Assert.Contains("profile-level-id=64000A", server.BuildSdp());
            Assert.Equal(0, await established.GetStream().ReadAsync(new byte[1].AsMemory()).AsTask().WaitAsync(TimeSpan.FromSeconds(3)));
        }
        finally { server.Dispose(); }
    }

    [Fact]
    public void H264SpsDimensionsAndCroppingUseActualBitstream()
    {
        Assert.True(RtspParameterSets.TrySps(VideoCodec.H264, Sps, out int id, out _, out int w, out int h));
        Assert.Equal((0, 64, 64), (id, w, h));
        Assert.True(RtspParameterSets.TrySps(VideoCodec.H264, HighSps, out id, out _, out w, out h));
        Assert.Equal((0, 128, 72), (id, w, h));
        Assert.False(RtspParameterSets.TrySps(VideoCodec.H264, HighSps[..4], out _, out _, out _, out _));
    }

    private static string Describe(int seq) => $"DESCRIBE rtsp://localhost/live RTSP/1.0\r\nCSeq: {seq}\r\n\r\n";
    private static string Setup(int seq, int track) =>
        $"SETUP rtsp://localhost/live/trackID={track} RTSP/1.0\r\nCSeq: {seq}\r\nTransport: RTP/AVP/TCP;unicast;interleaved={track * 2}-{track * 2 + 1}\r\n\r\n";

    internal static async Task<TcpClient> Connect(RtspServer server)
    {
        var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, server.BoundPort);
        return client;
    }

    internal static async Task<string> Request(TcpClient client, string request)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(6));
        var stream = client.GetStream();
        await stream.WriteAsync(Encoding.ASCII.GetBytes(request), limit.Token);
        var bytes = new List<byte>();
        byte[] one = new byte[1];
        while (!bytes.TakeLast(4).SequenceEqual(new byte[] { 13, 10, 13, 10 }))
        {
            await stream.ReadExactlyAsync(one, limit.Token);
            bytes.Add(one[0]);
        }
        string header = Encoding.ASCII.GetString(bytes.ToArray());
        var length = header.Split("\r\n").FirstOrDefault(s => s.StartsWith("Content-Length:"));
        if (length == null) return header;
        byte[] body = new byte[int.Parse(length.Split(':')[1])];
        await stream.ReadExactlyAsync(body, limit.Token);
        return header + Encoding.UTF8.GetString(body);
    }
}

