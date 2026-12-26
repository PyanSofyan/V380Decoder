using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using V380Decoder.src;
using Xunit;

namespace V380Decoder.Tests;

public class CameraStreamProtocolTests
{
    [Theory]
    [InlineData(30, 20, false)]
    [InlineData(31, 20, true)]
    [InlineData(31, 21, false)]
    [InlineData(31, 0, false)]
    [InlineData(32, 20, false)]
    [InlineData(32, 21, false)]
    public void StartRequestIsLimitedToVerifiedFirmware(int device, int communication, bool extended)
    {
        Assert.Equal(extended, CameraStreamProtocol.RequiresFlowControl((ushort)device, (ushort)communication));
        var commands = new List<byte[]>();
        Assert.True(CameraStreamProtocol.Start(p => { commands.Add(p); return true; }, extended));
        Assert.Equal(extended ? 2 : 1, commands.Count);
        var start = new byte[256];
        start[0] = 0x2F; start[1] = 0x01; start[4] = 0x01; start[5] = 0x30;
        Assert.Equal(start, commands[0]);
        if (extended)
            Assert.Equal(new byte[] { 1, 0x21, 0, 0, 0, 0, 0, 0, 0, 0x10, 0, 0, 0, 0, 0, 0 }, commands[1]);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public void StartFailureStopsImmediately(int failAt)
    {
        int count = 0;
        Assert.False(CameraStreamProtocol.Start(_ => ++count != failAt, true));
        Assert.Equal(failAt, count);
    }

    [Fact]
    public void AcknowledgesEveryThirtyFragmentsWithElapsedTimeAndZeroPadding()
    {
        long now = 0;
        var flow = new StreamFlowControl(() => now);
        var packets = new List<byte[]>();
        for (int i = 1; i <= 91; i++)
        {
            now += 10;
            Assert.True(flow.FragmentReceived(p => { packets.Add(p); return true; }));
            Assert.Equal(i / 30, packets.Count);
        }
        for (int i = 0; i < 3; i++)
        {
            var expected = new byte[16];
            BinaryPrimitives.WriteUInt32LittleEndian(expected, 0x138D);
            BinaryPrimitives.WriteUInt16LittleEndian(expected.AsSpan(4), (ushort)((i + 1) * 30));
            BinaryPrimitives.WriteUInt16LittleEndian(expected.AsSpan(6), 300);
            Assert.Equal(expected, packets[i]);
        }
    }

    [Fact]
    public void CounterWrapDoesNotChangeAckCadenceAndElapsedTimeSaturates()
    {
        long now = 0;
        var flow = new StreamFlowControl(() => now);
        int acks = 0;
        for (int i = 1; i <= 65580; i++)
        {
            now += 3000;
            int index = i;
            Assert.True(flow.FragmentReceived(p =>
            {
                acks++;
                Assert.Equal(0, index % 30);
                Assert.Equal(unchecked((ushort)index), BinaryPrimitives.ReadUInt16LittleEndian(p.AsSpan(4)));
                Assert.Equal(ushort.MaxValue, BinaryPrimitives.ReadUInt16LittleEndian(p.AsSpan(6)));
                return true;
            }));
        }
        Assert.Equal(65580 / 30, acks);
    }

    [Fact]
    public void FailedAckIsReportedAndNewConnectionResetsCounterAndTimer()
    {
        long now = 100;
        var old = new StreamFlowControl(() => now);
        int calls = 0;
        for (int i = 0; i < 29; i++)
            Assert.True(old.FragmentReceived(_ => { calls++; return false; }));
        Assert.False(old.FragmentReceived(_ => { calls++; return false; }));
        Assert.Equal(1, calls);

        now = 5000;
        var fresh = new StreamFlowControl(() => now);
        for (int i = 0; i < 29; i++)
            Assert.True(fresh.FragmentReceived(_ => throw new InvalidOperationException("early ACK")));
        now = 5020;
        Assert.True(fresh.FragmentReceived(p =>
        {
            Assert.Equal((ushort)30, BinaryPrimitives.ReadUInt16LittleEndian(p.AsSpan(4)));
            Assert.Equal((ushort)20, BinaryPrimitives.ReadUInt16LittleEndian(p.AsSpan(6)));
            return true;
        }));
    }

    [Fact]
    public async Task AuthWaitsForAllBytesEvenAfterIdleInterval()
    {
        using var sockets = await ConnectedPair.Create();
        byte[] response = Enumerable.Range(0, 256).Select(i => (byte)i).ToArray();
        await sockets.Peer.WriteAsync(response.AsMemory(0, 40));
        var read = Task.Run(() => CameraStreamProtocol.ReadReply(sockets.Client, 256, 256, 3000, 50));
        await Task.Delay(150);
        Assert.False(read.IsCompleted);
        await sockets.Peer.WriteAsync(response.AsMemory(40));
        Assert.Equal(response, await read.WaitAsync(TimeSpan.FromSeconds(4)));
    }

    [Fact]
    public async Task ShortStreamReplyRetainsMetadataAcrossTcpReadBoundaries()
    {
        using var sockets = await ConnectedPair.Create();
        byte[] response = new byte[32];
        BinaryPrimitives.WriteUInt32LittleEndian(response, 401);
        BinaryPrimitives.WriteUInt16LittleEndian(response.AsSpan(8), 20);
        BinaryPrimitives.WriteUInt32LittleEndian(response.AsSpan(10), 1280);
        BinaryPrimitives.WriteUInt32LittleEndian(response.AsSpan(14), 720);
        await sockets.Peer.WriteAsync(response.AsMemory(0, 4));
        var read = Task.Run(() => CameraStreamProtocol.ReadReply(sockets.Client, 8, 412, 3000, 300));
        await Task.Delay(100);
        await sockets.Peer.WriteAsync(response.AsMemory(4, 4));
        await Task.Delay(100);
        await sockets.Peer.WriteAsync(response.AsMemory(8));
        Assert.Equal(response, await read.WaitAsync(TimeSpan.FromSeconds(4)));
    }

    [Fact]
    public async Task FullStreamReplyReturnsWithoutWaitingForIdle()
    {
        using var sockets = await ConnectedPair.Create();
        var response = new byte[412];
        await sockets.Peer.WriteAsync(response);
        var read = Task.Run(() => CameraStreamProtocol.ReadReply(sockets.Client, 8, 412, 5000, 4000));
        Assert.Equal(response, await read.WaitAsync(TimeSpan.FromSeconds(2)));
    }

    [Theory]
    [InlineData(256, 256, 255)]
    [InlineData(8, 412, 7)]
    [InlineData(8, 412, 0)]
    public async Task IncompleteReplyDoesNotSucceed(int min, int max, int size)
    {
        using var sockets = await ConnectedPair.Create();
        if (size > 0) await sockets.Peer.WriteAsync(new byte[size]);
        var read = Task.Run(() => CameraStreamProtocol.ReadReply(sockets.Client, min, max, 300, 50));
        Assert.Null(await read.WaitAsync(TimeSpan.FromSeconds(2)));
    }

    [Fact]
    public async Task PeerEofRejectsPartialResponseEvenWithMinimumBytes()
    {
        using var sockets = await ConnectedPair.Create();
        await sockets.Peer.WriteAsync(new byte[8]);
        sockets.Server.Client.Shutdown(SocketShutdown.Send);
        var read = Task.Run(() => CameraStreamProtocol.ReadReply(sockets.Client, 8, 412, 3000, 300));
        Assert.Null(await read.WaitAsync(TimeSpan.FromSeconds(2)));
    }

    [Theory]
    [InlineData(31, 20, true, SourceStream.Lan)]
    [InlineData(31, 20, true, SourceStream.Cloud)]
    [InlineData(30, 20, false, SourceStream.Lan)]
    [InlineData(32, 21, false, SourceStream.Lan)]
    public async Task CameraLoginAndStartKeepLegacyWireSequence(int device, int communication, bool extended, SourceStream source)
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        var ct = deadline.Token;
        using var client = new V380Client("127.0.0.1", ((IPEndPoint)listener.LocalEndpoint).Port,
            1, "test", "test", source, OutputMode.Rtsp, false);
        var auth = Task.Run(client.GetAuthTicket);
        using (var socket = await listener.AcceptTcpClientAsync(ct))
        {
            var stream = socket.GetStream();
            var request = await ReadBytes(stream, 520, ct);
            Assert.Equal(1167u, BinaryPrimitives.ReadUInt32LittleEndian(request));
            var response = new byte[256];
            BinaryPrimitives.WriteUInt32LittleEndian(response, 1168);
            BinaryPrimitives.WriteUInt32LittleEndian(response.AsSpan(4), 1001);
            response[12] = (byte)device;
            BinaryPrimitives.WriteUInt32LittleEndian(response.AsSpan(13), 1);
            await stream.WriteAsync(response, ct);
            Assert.Equal(1, await auth.WaitAsync(ct));
        }
        var login = Task.Run(client.StreamLogin);
        using var camera = await listener.AcceptTcpClientAsync(ct);
        var media = camera.GetStream();
        var cmd301 = await ReadBytes(media, 256, ct);
        Assert.Equal(301u, BinaryPrimitives.ReadUInt32LittleEndian(cmd301));
        Assert.False(client.PtzRight()); // no control commands may interrupt login
        var reply = new byte[32];
        BinaryPrimitives.WriteUInt32LittleEndian(reply, 401);
        BinaryPrimitives.WriteUInt16LittleEndian(reply.AsSpan(8), (ushort)communication);
        await media.WriteAsync(reply, ct);
        Assert.True(await login.WaitAsync(ct));
        Assert.True(client.StartStream());
        var cmd303 = await ReadBytes(media, 256, ct);
        Assert.Equal(303u, BinaryPrimitives.ReadUInt32LittleEndian(cmd303));
        if (extended)
        {
            var start = await ReadBytes(media, 16, ct);
            Assert.Equal(0x2101u, BinaryPrimitives.ReadUInt32LittleEndian(start));
        }

        Assert.True(client.PtzRight());
        Assert.Equal(V380Commands.PTZ_RIGHT, await ReadBytes(media, 16, ct));
        if (!extended) return;

        // A 12-byte service preamble isn't a media fragment. Valid audio,
        // video and other transport fragments count even if no frame is emitted.
        using var receiveCancellation = new CancellationTokenSource();
        var receive = Task.Run(() => client.ReceiveFrames(OutputMode.Rtsp, null, receiveCancellation.Token));
        try
        {
            var preamble = new byte[12];
            preamble[0] = 0x1F; preamble[1] = 0x80;
            using var batch = new MemoryStream();
            batch.Write(preamble);
            for (int i = 1; i <= 60; i++)
                batch.Write(Fragment(i % 3 == 0 ? (byte)0x16 : i % 3 == 1 ? (byte)0x00 : (byte)0x5B));
            await media.WriteAsync(batch.ToArray(), ct);
            for (int expected = 30; expected <= 60; expected += 30)
            {
                var ack = await ReadBytes(media, 16, ct);
                Assert.Equal(0x138Du, BinaryPrimitives.ReadUInt32LittleEndian(ack));
                Assert.Equal((ushort)expected, BinaryPrimitives.ReadUInt16LittleEndian(ack.AsSpan(4)));
            }
        }
        finally
        {
            receiveCancellation.Cancel();
            // Unblock the existing synchronous media reader; its redesign is #20/#30.
            try { await media.WriteAsync(Fragment(0x5B), ct); } catch { }
            await receive.WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    private static byte[] Fragment(byte type)
    {
        var packet = new byte[13];
        packet[0] = 0x7F; packet[1] = type; packet[3] = 1; packet[7] = 1;
        return packet;
    }

    private static async Task<byte[]> ReadBytes(NetworkStream stream, int length, CancellationToken ct)
    {
        var buffer = new byte[length];
        await stream.ReadExactlyAsync(buffer.AsMemory(), ct);
        return buffer;
    }

    private sealed class ConnectedPair : IDisposable
    {
        private readonly TcpClient client;
        internal TcpClient Server { get; }
        internal NetworkStream Peer => Server.GetStream();
        internal NetworkStream Client => client.GetStream();
        private ConnectedPair(TcpClient client, TcpClient server) { this.client = client; Server = server; }

        internal static async Task<ConnectedPair> Create()
        {
            using var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            var client = new TcpClient();
            await client.ConnectAsync(IPAddress.Loopback, ((IPEndPoint)listener.LocalEndpoint).Port);
            return new ConnectedPair(client, await listener.AcceptTcpClientAsync());
        }

        public void Dispose() { client.Dispose(); Server.Dispose(); }
    }
}
