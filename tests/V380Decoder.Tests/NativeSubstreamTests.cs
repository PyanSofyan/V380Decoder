using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using V380Decoder.src;
using Xunit;

namespace V380Decoder.Tests;

public class NativeSubstreamTests
{
    [Theory]
    [InlineData("/sub", true)]
    [InlineData("/live/h264/sub", true)]
    [InlineData("/sub/h264/trackID=0", true)]
    [InlineData("/cam/live/sub/trackID=1", true)]
    [InlineData("/live", false)]
    [InlineData("/live/h264/trackID=0", false)]
    public void RoutesSelectIndependentSource(string path, bool sub) =>
        Assert.Equal(sub, RtspSession.IsSubPath("rtsp://localhost" + path));

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NativeSourceUsesSeparateTicketsAndStopsAfterLastViewer(bool ignoreSd)
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = deadline.Token;
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        V380Client Create(CameraQuality quality) => new("127.0.0.1", port, 1, "test", "test",
            SourceStream.Lan, OutputMode.Rtsp, false, quality: quality);
        var main = new RtspServer(0, false, "", "");
        using var hd = Create(CameraQuality.Hd);
        main.EnableNativeSubstream(() => Create(CameraQuality.Sd));
        main.Start();
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var hdWorker = Task.Run(() => hd.RunConnectionLoop(main, stop.Token));
        try
        {
            using var primary = await ConnectCamera(listener, 100, CameraQuality.Hd, ct);
            await primary.GetStream().WriteAsync(Video(true), ct);
            using var hdViewer = await RtspSdpTests.Connect(main);
            string hdSdp = await RtspSdpTests.Request(hdViewer, Describe("/live"));
            Assert.Contains(Convert.ToBase64String(RtspSdpTests.HighSps), hdSdp);
            Assert.False(listener.Pending()); // ordinary HD demand has no SD login
            using var first = await RtspSdpTests.Connect(main);
            using var second = await RtspSdpTests.Connect(main);
            var firstSdp = RtspSdpTests.Request(first, Describe("/sub"));
            var secondSdp = RtspSdpTests.Request(second, Describe("/sub"));
            using var secondary = await ConnectCamera(listener, 101, CameraQuality.Sd, ct);
            await secondary.GetStream().WriteAsync(Video(ignoreSd), ct);
            foreach (var response in await Task.WhenAll(firstSdp, secondSdp))
            {
                Assert.StartsWith("RTSP/1.0 200", response);
                if (ignoreSd) Assert.Contains(Convert.ToBase64String(RtspSdpTests.HighSps), response);
                else
                {
                    Assert.Contains(Convert.ToBase64String(RtspSdpTests.Sps), response);
                    Assert.DoesNotContain(Convert.ToBase64String(RtspSdpTests.HighSps), response);
                }
            }
            Assert.False(listener.Pending()); // both viewers share the same camera connection
            Assert.Equal(128, main.LastConfirmedVideoInfo.Width);
            if (!ignoreSd)
            {
                Assert.Equal(64, main.NativeSubstream.CachedInfo.Width);
                await Play(first, "/sub");
                await Play(hdViewer, "/live");
                await secondary.GetStream().WriteAsync(Video(false), ct);
                await primary.GetStream().WriteAsync(Video(true), ct);
                Assert.Equal(RtspSdpTests.Sps, await ReadSps(first, ct));
                Assert.Equal(RtspSdpTests.HighSps, await ReadSps(hdViewer, ct));
                first.Dispose();
                // The second viewer still owns the SD session.
                await secondary.GetStream().WriteAsync(Video(false), ct);
                Assert.Equal(64, main.NativeSubstream.CachedInfo.Width);
                second.Dispose();
            }
            else
            {
                Assert.Null(main.NativeSubstream.CachedInfo);
                Assert.Null(await main.NativeSubstream.ProbeAsync(ct));
                Assert.False((await main.NativeSubstream.SnapshotAsync(ct)).HasNative);
                await Play(first, "/sub");
                await primary.GetStream().WriteAsync(Video(true), ct);
                Assert.Equal(RtspSdpTests.HighSps, await ReadSps(first, ct));
                using var third = await RtspSdpTests.Connect(main);
                Assert.Contains(Convert.ToBase64String(RtspSdpTests.HighSps),
                    await RtspSdpTests.Request(third, Describe("/sub")));
                Assert.False(listener.Pending()); // failed SD probe is shared/cached
            }
            Assert.Equal(0, await secondary.GetStream().ReadAsync(new byte[1], ct));
            // SD teardown must not reset HD parameters or its camera session.
            using var laterHd = await RtspSdpTests.Connect(main);
            Assert.Contains(Convert.ToBase64String(RtspSdpTests.HighSps),
                await RtspSdpTests.Request(laterHd, Describe("/live")));
            await primary.GetStream().WriteAsync(Video(true), ct);
            Assert.False(listener.Pending());
        }
        finally
        {
            stop.Cancel();
            try { await hdWorker.WaitAsync(TimeSpan.FromSeconds(6)); } finally { main.Dispose(); }
        }
    }

    [Fact]
    public async Task MissingSdFallsBackAndNewViewersRetryWithoutMovingExistingSession()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = deadline.Token;
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        V380Client Create(CameraQuality quality) => new("127.0.0.1", port, 1, "test", "test",
            SourceStream.Lan, OutputMode.Rtsp, false, quality: quality);
        var main = new RtspServer(0, false, "", "");
        using var hd = Create(CameraQuality.Hd);
        main.EnableNativeSubstream(() => Create(CameraQuality.Sd),
            probeTimeout: TimeSpan.FromSeconds(1), retryDelay: TimeSpan.FromMilliseconds(300));
        main.Start();
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var hdWorker = Task.Run(() => hd.RunConnectionLoop(main, stop.Token));
        try
        {
            using var primary = await ConnectCamera(listener, 200, CameraQuality.Hd, ct);
            await primary.GetStream().WriteAsync(Video(true), ct);
            using var hdViewer = await RtspSdpTests.Connect(main);
            Assert.StartsWith("RTSP/1.0 200", await RtspSdpTests.Request(hdViewer, Describe("/live")));
            using var fallback = await RtspSdpTests.Connect(main);
            var fallbackSdp = RtspSdpTests.Request(fallback, Describe("/sub"));
            using var silent = await ConnectCamera(listener, 201, CameraQuality.Sd, ct);
            Assert.Contains(Convert.ToBase64String(RtspSdpTests.HighSps), await fallbackSdp);
            await Play(fallback, "/sub");
            Assert.Equal(0, await silent.GetStream().ReadAsync(new byte[1], ct));
            await Task.Delay(350, ct);
            using var native = await RtspSdpTests.Connect(main);
            var nativeSdp = RtspSdpTests.Request(native, Describe("/sub"));
            using var secondary = await ConnectCamera(listener, 202, CameraQuality.Sd, ct);
            await secondary.GetStream().WriteAsync(Video(false), ct);
            Assert.Contains(Convert.ToBase64String(RtspSdpTests.Sps), await nativeSdp);
            await Play(native, "/sub");
            await primary.GetStream().WriteAsync(Video(true), ct);
            await secondary.GetStream().WriteAsync(Video(false), ct);
            Assert.Equal(RtspSdpTests.HighSps, await ReadSps(fallback, ct));
            Assert.Equal(RtspSdpTests.Sps, await ReadSps(native, ct));
        }
        finally
        {
            stop.Cancel();
            try { await hdWorker.WaitAsync(TimeSpan.FromSeconds(6)); } finally { main.Dispose(); }
        }
    }

    [Fact]
    public async Task PrimarySdDoesNotOpenSecondConnection()
    {
        var main = new RtspServer(0, false, "", "");
        int attempts = 0;
        main.EnableNativeSubstream(() => { Interlocked.Increment(ref attempts); throw new IOException(); },
            shouldProbe: () => false);
        try
        {
            Assert.Null(await main.NativeSubstream.AcquireNativeAsync());
            Assert.Null(await main.NativeSubstream.ProbeAsync(CancellationToken.None));
            Assert.False((await main.NativeSubstream.SnapshotAsync(CancellationToken.None)).HasNative);
            Assert.Equal(0, attempts);
        }
        finally { main.Dispose(); }
    }

    private static async Task Play(TcpClient viewer, string path)
    {
        Assert.StartsWith("RTSP/1.0 200", await RtspSdpTests.Request(viewer,
            $"SETUP rtsp://localhost{path}/trackID=0 RTSP/1.0\r\nCSeq: 2\r\nTransport: RTP/AVP/TCP;unicast;interleaved=0-1\r\n\r\n"));
        Assert.StartsWith("RTSP/1.0 200", await RtspSdpTests.Request(viewer,
            $"PLAY rtsp://localhost{path} RTSP/1.0\r\nCSeq: 3\r\n\r\n"));
    }

    private static async Task<byte[]> ReadSps(TcpClient viewer, CancellationToken ct)
    {
        while (true)
        {
            var header = await Read(viewer, 4, ct);
            Assert.Equal((byte)'$', header[0]);
            var packet = await Read(viewer, BinaryPrimitives.ReadUInt16BigEndian(header.AsSpan(2)), ct);
            if (header[1] == 0 && packet.Length > 12 && (packet[12] & 31) == 7) return packet[12..];
        }
    }

    private static string Describe(string path, int seq = 1) => $"DESCRIBE rtsp://localhost{path} RTSP/1.0\r\nCSeq: {seq}\r\n\r\n";

    private static byte[] Video(bool high)
    {
        byte[] nals = high ? RtspSdpTests.Annex(RtspSdpTests.HighSps,
            Convert.FromHexString("68ebe3cb22c0"), Convert.FromHexString("6588840033fffef6ecbe053614c85097112cc5da4a703e2cbba739a92423accaa0b0833680004841bd")) :
            RtspSdpTests.Annex(RtspSdpTests.Sps, RtspSdpTests.Pps, Convert.FromHexString("6588840cf2628000b0bc9c9c9d75d75d75d75d75d75e"));
        var packet = new byte[28 + nals.Length];
        packet[0] = 0x7f; packet[3] = 1;
        BinaryPrimitives.WriteUInt16LittleEndian(packet.AsSpan(7), (ushort)(16 + nals.Length));
        BinaryPrimitives.WriteUInt16LittleEndian(packet.AsSpan(18), 12);
        nals.CopyTo(packet, 28);
        return packet;
    }

    private static async Task<TcpClient> ConnectCamera(TcpListener listener, uint ticket, CameraQuality quality, CancellationToken ct)
    {
        using (var auth = await listener.AcceptTcpClientAsync(ct))
        {
            Assert.Equal(1167u, BinaryPrimitives.ReadUInt32LittleEndian(await Read(auth, 520, ct)));
            byte[] response = new byte[256];
            BinaryPrimitives.WriteUInt32LittleEndian(response, 1168);
            BinaryPrimitives.WriteUInt32LittleEndian(response.AsSpan(4), 1001);
            response[12] = 30; // plaintext media, no extended flow control
            BinaryPrimitives.WriteUInt32LittleEndian(response.AsSpan(13), ticket);
            await auth.GetStream().WriteAsync(response, ct);
        }
        var media = await listener.AcceptTcpClientAsync(ct);
        try
        {
            byte[] login = await Read(media, 256, ct);
            Assert.Equal(301u, BinaryPrimitives.ReadUInt32LittleEndian(login));
            Assert.Equal(ticket, BinaryPrimitives.ReadUInt32LittleEndian(login.AsSpan(14)));
            Assert.Equal((uint)quality, BinaryPrimitives.ReadUInt32LittleEndian(login.AsSpan(26)));
            byte[] reply = new byte[412];
            BinaryPrimitives.WriteUInt32LittleEndian(reply, 401);
            BinaryPrimitives.WriteUInt16LittleEndian(reply.AsSpan(8), 20);
            await media.GetStream().WriteAsync(reply, ct);
            Assert.Equal(303u, BinaryPrimitives.ReadUInt32LittleEndian(await Read(media, 256, ct)));
            var start = await Read(media, 16, ct);
            Assert.Equal(0x2101u, BinaryPrimitives.ReadUInt32LittleEndian(start));
            Assert.Equal(0x1001u, BinaryPrimitives.ReadUInt32LittleEndian(start.AsSpan(8)));
            return media;
        }
        catch { media.Dispose(); throw; }
    }

    private static async Task<byte[]> Read(TcpClient client, int count, CancellationToken ct)
    {
        byte[] bytes = new byte[count];
        await client.GetStream().ReadExactlyAsync(bytes, ct);
        return bytes;
    }
}
