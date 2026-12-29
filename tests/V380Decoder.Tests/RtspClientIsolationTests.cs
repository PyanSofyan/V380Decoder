using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Text;
using V380Decoder.src;
using Xunit;

namespace V380Decoder.Tests;

public class RtspClientIsolationTests
{
    [Fact]
    public void QueuePreservesMixedMediaOrderAndStopsAtFrameLimit()
    {
        var queue = new RtspMediaQueue();
        var video = new FrameData { Payload = [1] };
        var audio = new FrameData { Payload = [2] };
        Assert.True(queue.TryEnqueue(video, true));
        Assert.True(queue.TryEnqueue(audio, false));
        Assert.True(queue.TryTake(out var first));
        Assert.Same(video, first.Frame);
        Assert.True(first.Video);
        Assert.True(queue.TryTake(out var second));
        Assert.Same(audio, second.Frame);
        Assert.False(second.Video);

        for (int i = 0; i < RtspMediaQueue.MaxFrames; i++)
            Assert.True(queue.TryEnqueue(video, true));
        Assert.False(queue.TryEnqueue(audio, false));
        Assert.True(queue.Overflowed);
        Assert.True(queue.Stopped);
        Assert.False(queue.TryTake(out _));
        Assert.False(queue.TryEnqueue(video, true));
    }

    [Fact]
    public void QueueEnforcesByteLimitAndReleasesCapacityWhenDequeued()
    {
        var queue = new RtspMediaQueue();
        var frame = new FrameData { Payload = new byte[1024 * 1024] };
        for (int i = 0; i < RtspMediaQueue.MaxBytes / frame.Payload.Length; i++)
            Assert.True(queue.TryEnqueue(frame, true));
        Assert.True(queue.TryTake(out _));
        Assert.True(queue.TryEnqueue(frame, true));
        Assert.False(queue.TryEnqueue(new FrameData { Payload = [1] }, false));
        Assert.True(queue.Overflowed);
        Assert.False(queue.TryTake(out _));

        var oversized = new RtspMediaQueue();
        Assert.False(oversized.TryEnqueue(new FrameData { Payload = new byte[RtspMediaQueue.MaxBytes + 1] }, true));
        Assert.True(oversized.Overflowed);
    }

    [Fact]
    public async Task StopWakesIdleConsumerAndRejectsLateFrames()
    {
        var queue = new RtspMediaQueue();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<bool> waiting = Task.Run(() =>
        {
            started.SetResult();
            return queue.TryTake(out _);
        });
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        queue.Stop();
        Assert.False(await waiting.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.False(queue.Overflowed);
        Assert.False(queue.TryEnqueue(new FrameData { Payload = [1] }, true));
    }

    [Fact]
    public async Task BlockedSocketDoesNotBlockPublisherAndClosesOnlyItsSession()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var receiver = new TcpClient { ReceiveBufferSize = 4096 };
        await receiver.ConnectAsync((IPEndPoint)listener.LocalEndpoint, limit.Token);
        using var sender = await listener.AcceptTcpClientAsync(limit.Token);
        sender.SendBufferSize = 4096;
        var server = new RtspServer(0, false, "", "");
        var session = new RtspSession(1, sender, server);
        var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int notifications = 0;
        session.OnClose += () => { Interlocked.Increment(ref notifications); closed.TrySetResult(); };
        session.Start();
        try
        {
            await Play(receiver.GetStream(), "trackID=0", "RTP/AVP/TCP;unicast;interleaved=6-7", limit.Token);
            // Do not read RTP. This access unit cannot fit in the socket buffers.
            var large = Frame(2 * 1024 * 1024);
            var tiny = Frame(32);
            await Task.Run(() => session.PushVideo(large)).WaitAsync(TimeSpan.FromSeconds(2));
            // Verify that the sender actually began the large frame before
            // filling its backlog; then stop consuming its media.
            Assert.Equal(6, (await ReadRtp(receiver.GetStream(), limit.Token)).Channel);
            await Task.Run(() =>
            {
                for (int i = 0; i <= RtspMediaQueue.MaxFrames; i++) session.PushVideo(tiny);
            }).WaitAsync(TimeSpan.FromSeconds(2));
            await closed.Task.WaitAsync(TimeSpan.FromSeconds(8));
            Assert.False(session.SubscriberMetrics().Playing);
            session.Close();
            Assert.Equal(1, Volatile.Read(ref notifications));
        }
        finally { session.Close(); server.Dispose(); }
    }

    [Fact]
    public async Task StalledTcpViewerCannotInterruptHealthyTcpOrUdpAndCanReconnect()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        CancellationToken ct = limit.Token;
        var server = new RtspServer(0, false, "", "");
        server.Start();
        using var slow = new TcpClient { ReceiveBufferSize = 4096 };
        using var fast = new TcpClient();
        using var udpControl = new TcpClient();
        using var audio = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        using var rtcp = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        try
        {
            foreach (var client in new[] { slow, fast, udpControl })
                await client.ConnectAsync(IPAddress.Loopback, server.BoundPort, ct);
            await Play(slow.GetStream(), "trackID=0", "RTP/AVP/TCP;unicast;interleaved=0-1", ct);
            await Play(fast.GetStream(), "trackID=0", "RTP/AVP/TCP;unicast;interleaved=6-7", ct);
            await Play(udpControl.GetStream(), "trackID=1",
                $"RTP/AVP;unicast;client_port={((IPEndPoint)audio.Client.LocalEndPoint).Port}-{((IPEndPoint)rtcp.Client.LocalEndPoint).Port}", ct);
            Assert.Equal((3, 3, 0, 2, 1, 1), server.GetSubscriberMetrics());

            var frame = Frame(128 * 1024);
            var sound = new FrameData { Payload = Enumerable.Repeat((byte)0xD5, 160).ToArray() };
            ushort sequence = 0;
            uint timestamp = 0, audioTimestamp = 0;
            // Each iteration waits for the healthy consumers, not for the stalled
            // socket. Send far more than its kernel buffer can hold.
            for (int i = 0; i < 160; i++)
            {
                await Task.Run(() =>
                {
                    server.PushVideo(frame);
                    server.PushAudio(sound);
                }).WaitAsync(TimeSpan.FromSeconds(2));
                timestamp += 3600;
                int received = 0;
                do
                {
                    var (channel, rtp) = await ReadRtp(fast.GetStream(), ct);
                    Assert.Equal(6, channel);
                    Assert.Equal(96, rtp[1] & 127);
                    Assert.Equal(sequence++, BinaryPrimitives.ReadUInt16BigEndian(rtp.AsSpan(2)));
                    Assert.Equal(timestamp, BinaryPrimitives.ReadUInt32BigEndian(rtp.AsSpan(4)));
                    Assert.Equal(28, rtp[12] & 31);
                    received += rtp.Length - 14;
                    if ((rtp[1] & 128) != 0) break;
                } while (true);
                Assert.Equal(frame.Payload.Length - 5, received);
                var datagram = (await audio.ReceiveAsync(ct)).Buffer;
                Assert.Equal(8, datagram[1]);
                Assert.Equal((ushort)i, BinaryPrimitives.ReadUInt16BigEndian(datagram.AsSpan(2)));
                Assert.Equal(audioTimestamp, BinaryPrimitives.ReadUInt32BigEndian(datagram.AsSpan(4)));
                Assert.Equal(sound.Payload, datagram[12..]);
                audioTimestamp += 160;
                if (server.GetSubscriberMetrics().Total == 2) break;
            }

            // The slow writer may still be unwinding its bounded socket timeout.
            using (var removed = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                removed.CancelAfter(TimeSpan.FromSeconds(8));
                while (server.GetSubscriberMetrics().Total != 2)
                    await Task.Delay(20, removed.Token);
            }
            Assert.Equal((2, 2, 0, 1, 1, 1), server.GetSubscriberMetrics());
            await Request(fast.GetStream(), "GET_PARAMETER rtsp://localhost/live RTSP/1.0\r\nCSeq: 4\r\n\r\n", ct);

            using var reconnected = new TcpClient();
            await reconnected.ConnectAsync(IPAddress.Loopback, server.BoundPort, ct);
            await Play(reconnected.GetStream(), "trackID=0", "RTP/AVP/TCP;unicast;interleaved=2-3", ct);
            server.PushVideo(Frame(32));
            var (fastChannel, fastPacket) = await ReadRtp(fast.GetStream(), ct);
            var (newChannel, newPacket) = await ReadRtp(reconnected.GetStream(), ct);
            Assert.Equal(6, fastChannel);
            Assert.Equal(sequence, BinaryPrimitives.ReadUInt16BigEndian(fastPacket.AsSpan(2)));
            Assert.Equal(timestamp + 3600, BinaryPrimitives.ReadUInt32BigEndian(fastPacket.AsSpan(4)));
            Assert.Equal(2, newChannel);
            Assert.Equal((ushort)0, BinaryPrimitives.ReadUInt16BigEndian(newPacket.AsSpan(2)));
            Assert.Equal(3600u, BinaryPrimitives.ReadUInt32BigEndian(newPacket.AsSpan(4)));
            await Request(reconnected.GetStream(), "TEARDOWN rtsp://localhost/live RTSP/1.0\r\nCSeq: 4\r\n\r\n", ct);
            // Closing a playing session must release its waiting sender.
            while (server.GetSubscriberMetrics().Total != 2)
                await Task.Delay(10, ct);
        }
        finally { server.Dispose(); }
    }

    private static FrameData Frame(int size)
    {
        byte[] payload = Enumerable.Repeat((byte)0x55, size).ToArray();
        payload[0] = payload[1] = payload[2] = 0;
        payload[3] = 1;
        payload[4] = 0x65;
        return new FrameData { Codec = VideoCodec.H264, FrameRate = 25, Payload = payload };
    }

    private static async Task Play(NetworkStream stream, string track, string transport, CancellationToken ct)
    {
        await Request(stream, $"SETUP rtsp://localhost/live/{track} RTSP/1.0\r\nCSeq: 1\r\nTransport: {transport}\r\n\r\n", ct);
        await Request(stream, "PLAY rtsp://localhost/live RTSP/1.0\r\nCSeq: 2\r\n\r\n", ct);
        await Request(stream, "OPTIONS rtsp://localhost/live RTSP/1.0\r\nCSeq: 3\r\n\r\n", ct);
    }

    private static async Task Request(NetworkStream stream, string request, CancellationToken ct)
    {
        await stream.WriteAsync(Encoding.ASCII.GetBytes(request), ct);
        var header = new List<byte>();
        byte[] one = new byte[1];
        while (true)
        {
            await stream.ReadExactlyAsync(one, ct);
            header.Add(one[0]);
            Assert.True(header.Count < 16384);
            if (header.Count >= 4 && header.TakeLast(4).SequenceEqual(new byte[] { 13, 10, 13, 10 })) break;
        }
        Assert.StartsWith("RTSP/1.0 200", Encoding.ASCII.GetString(header.ToArray()));
    }

    private static async Task<(int Channel, byte[] Rtp)> ReadRtp(NetworkStream stream, CancellationToken ct)
    {
        byte[] header = new byte[4];
        await stream.ReadExactlyAsync(header, ct);
        Assert.Equal(0x24, header[0]);
        byte[] rtp = new byte[BinaryPrimitives.ReadUInt16BigEndian(header.AsSpan(2))];
        await stream.ReadExactlyAsync(rtp, ct);
        return (header[1], rtp);
    }
}
