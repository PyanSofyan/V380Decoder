using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using V380Decoder.src;
using Xunit;

namespace V380Decoder.Tests;

public class ReconnectTests
{
    [Fact]
    public void BackoffIncreasesAndCapsUntilAProductiveSession()
    {
        var backoff = new ReconnectBackoff();
        foreach (int expected in new[] { 2000, 4000, 8000, 16000, 30000, 30000 })
            Assert.Equal(expected, backoff.NextDelayMilliseconds(0));
        for (int i = 0; i < 1000; i++)
            Assert.Equal(30000, backoff.NextDelayMilliseconds(99));
        Assert.Equal(1000, backoff.NextDelayMilliseconds(100));
        Assert.Equal(2000, backoff.NextDelayMilliseconds(0));
        Assert.Equal(1000, backoff.NextDelayMilliseconds(150));
        Assert.Equal(2000, backoff.NextDelayMilliseconds(1));
    }

    [Theory]
    [InlineData(SourceStream.Lan, 0)]
    [InlineData(SourceStream.Lan, 5)]
    [InlineData(SourceStream.Cloud, 14)]
    public async Task TransportLossReauthenticatesWithNewTicketAndSession(SourceStream source, int bytesBeforeEof)
    {
        using var listener = NewListener();
        using var client = NewClient(listener, source);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = stop.Token;
        var run = Task.Run(() => client.RunConnectionLoop(null, ct));
        try
        {
            using (var auth = await listener.AcceptTcpClientAsync(ct))
            {
                await RespondToAuth(auth, 1001, 100, 10, ct);
                Assert.Equal(0, await auth.GetStream().ReadAsync(new byte[1], ct));
            }
            using var first = await listener.AcceptTcpClientAsync(ct);
            await CompleteStreamLogin(first, source, 100, 10, ct);
            await CheckFlowControl(first, ct);

            // Send a partial transport header/payload and close that direction.
            byte[] fragment = new byte[16];
            fragment[0] = 0x7F;
            fragment[1] = 0x5B;
            fragment[3] = 1;
            fragment[7] = 4;
            var elapsed = Stopwatch.StartNew();
            // Retain the stream before half-closing the socket; TcpClient.GetStream()
            // may reject the socket after Shutdown even though reading EOF is valid.
            var firstMedia = first.GetStream();
            if (bytesBeforeEof > 0)
                await firstMedia.WriteAsync(fragment.AsMemory(0, bytesBeforeEof), ct);
            first.Client.Shutdown(SocketShutdown.Send);
            Assert.Equal(0, await firstMedia.ReadAsync(new byte[1], ct));
            Assert.False(client.PtzRight()); // no stale control socket during backoff

            // The very next connection must be cmd 1167, not cmd 301 using ticket 100.
            using (var auth = await listener.AcceptTcpClientAsync(ct))
            {
                Assert.True(elapsed.Elapsed >= TimeSpan.FromMilliseconds(1500));
                await RespondToAuth(auth, 1001, 200, 20, ct);
            }

            using var second = await listener.AcceptTcpClientAsync(ct);
            await CompleteStreamLogin(second, source, 200, 20, ct, extendedFlags: false);
            // Flow-control state must restart with the new connection.
            await CheckFlowControl(second, ct);
            stop.Cancel();
            await run.WaitAsync(TimeSpan.FromSeconds(3));
            Assert.False(client.PtzRight());
            var metrics = client.GetMetrics("Test", null, 8080, 8554);
            Assert.Equal(2, metrics.connection_attempts_total);
            Assert.Equal(2, metrics.auth_attempts_total);
            Assert.Equal(1, metrics.reconnect_attempts_total);
            Assert.Equal(2, metrics.stream_starts_total);
            Assert.Equal(1, metrics.receive_errors_total);
            Assert.Equal(0, metrics.stream_login_failures_total);
            Assert.Equal(0, metrics.stream_connected);
            Assert.Equal("stopped", metrics.connection_state);
            // Cancellation closes the active socket without waiting for a media packet.
            Assert.Equal(0, await second.GetStream().ReadAsync(new byte[1])
                .AsTask().WaitAsync(TimeSpan.FromSeconds(3)));
        }
        finally
        {
            stop.Cancel();
            await run.WaitAsync(TimeSpan.FromSeconds(6));
        }
    }

    [Fact]
    public async Task TemporaryResult1002RetriesAuthInsteadOfUsingRejectedTicket()
    {
        using var listener = NewListener();
        using var client = NewClient(listener);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var ct = stop.Token;
        var run = Task.Run(() => client.RunConnectionLoop(null, ct));
        try
        {
            var start = Stopwatch.StartNew();
            using (var first = await listener.AcceptTcpClientAsync(ct))
            {
                await RespondToAuth(first, 1002, 123, 45, ct);
                Assert.Equal(0, await first.GetStream().ReadAsync(new byte[1], ct));
            }
            Assert.False(client.PtzRight());
            using (var second = await listener.AcceptTcpClientAsync(ct))
            {
                // A 1002 response, even with nonzero ticket/session fields, must
                // lead to another auth request after a delay.
                Assert.True(start.Elapsed >= TimeSpan.FromMilliseconds(1400));
                await RespondToAuth(second, 1001, 200, 20, ct);
            }
            using var media = await listener.AcceptTcpClientAsync(ct);
            await CompleteStreamLogin(media, SourceStream.Lan, 200, 20, ct);
            stop.Cancel();
            await run.WaitAsync(TimeSpan.FromSeconds(3));
        }
        finally
        {
            stop.Cancel();
            await run.WaitAsync(TimeSpan.FromSeconds(6));
        }
    }

    [Fact]
    public async Task RejectedStreamLoginClosesSocketAndObtainsFreshTicket()
    {
        using var listener = NewListener();
        using var client = NewClient(listener);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var ct = stop.Token;
        var run = Task.Run(() => client.RunConnectionLoop(null, ct));
        try
        {
            using (var auth = await listener.AcceptTcpClientAsync(ct))
                await RespondToAuth(auth, 1001, 100, 10, ct);

            using (var first = await listener.AcceptTcpClientAsync(ct))
            {
                var media = first.GetStream();
                byte[] request = await ReadBytes(media, 256, ct);
                Assert.Equal(301u, BinaryPrimitives.ReadUInt32LittleEndian(request));
                Assert.Equal(100u, BinaryPrimitives.ReadUInt32LittleEndian(request.AsSpan(14)));
                // A failed 401 reply must never be followed by StartStream.
                byte[] rejected = new byte[8];
                BinaryPrimitives.WriteUInt32LittleEndian(rejected, 401);
                BinaryPrimitives.WriteInt32LittleEndian(rejected.AsSpan(4), -11);
                await media.WriteAsync(rejected, ct);
                Assert.Equal(0, await media.ReadAsync(new byte[1], ct));
            }
            Assert.False(client.PtzRight());

            using (var auth = await listener.AcceptTcpClientAsync(ct))
                await RespondToAuth(auth, 1001, 200, 20, ct);
            using var second = await listener.AcceptTcpClientAsync(ct);
            await CompleteStreamLogin(second, SourceStream.Lan, 200, 20, ct, extendedFlags: false);
            stop.Cancel();
            await run.WaitAsync(TimeSpan.FromSeconds(3));
        }
        finally
        {
            stop.Cancel();
            await run.WaitAsync(TimeSpan.FromSeconds(6));
        }
    }

    [Theory]
    [InlineData(1011)]
    [InlineData(1012)]
    [InlineData(1018)]
    public async Task PermanentCredentialErrorStopsInsteadOfRetrying(int result)
    {
        using var listener = NewListener();
        using var client = NewClient(listener);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        var run = Task.Run(() => client.RunConnectionLoop(null, stop.Token));
        try
        {
            using var auth = await listener.AcceptTcpClientAsync(stop.Token);
            await RespondToAuth(auth, (uint)result, 100, 10, stop.Token);
            await run.WaitAsync(TimeSpan.FromSeconds(2));
            Assert.False(client.PtzRight());
            Assert.Equal(0, await auth.GetStream().ReadAsync(new byte[1], stop.Token));
            Assert.False(listener.Pending());
        }
        finally
        {
            stop.Cancel();
            await run.WaitAsync(TimeSpan.FromSeconds(6));
        }
    }

    [Fact]
    public async Task CancellationInterruptsAuthReplyWait()
    {
        using var listener = NewListener();
        using var client = NewClient(listener);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        var run = Task.Run(() => client.RunConnectionLoop(null, stop.Token));
        try
        {
            using var auth = await listener.AcceptTcpClientAsync(stop.Token);
            Assert.Equal(1167u, BinaryPrimitives.ReadUInt32LittleEndian(
                await ReadBytes(auth.GetStream(), 520, stop.Token)));
            // A partial reply does not satisfy the fixed 256 byte auth requirement.
            await auth.GetStream().WriteAsync(new byte[8], stop.Token);
            stop.Cancel();
            await run.WaitAsync(TimeSpan.FromSeconds(2));
            Assert.Equal(0, await auth.GetStream().ReadAsync(new byte[1])
                .AsTask().WaitAsync(TimeSpan.FromSeconds(3)));
        }
        finally
        {
            stop.Cancel();
            await run.WaitAsync(TimeSpan.FromSeconds(6));
        }
    }

    [Fact]
    public async Task CancellationInterruptsStreamLoginReplyWait()
    {
        using var listener = NewListener();
        using var client = NewClient(listener);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        var run = Task.Run(() => client.RunConnectionLoop(null, stop.Token));
        try
        {
            using (var auth = await listener.AcceptTcpClientAsync(stop.Token))
                await RespondToAuth(auth, 1001, 100, 10, stop.Token);
            using var media = await listener.AcceptTcpClientAsync(stop.Token);
            Assert.Equal(301u, BinaryPrimitives.ReadUInt32LittleEndian(
                await ReadBytes(media.GetStream(), 256, stop.Token)));
            stop.Cancel();
            await run.WaitAsync(TimeSpan.FromSeconds(2));
            Assert.False(client.PtzRight());
            Assert.Equal(0, await media.GetStream().ReadAsync(new byte[1])
                .AsTask().WaitAsync(TimeSpan.FromSeconds(3)));
        }
        finally
        {
            stop.Cancel();
            await run.WaitAsync(TimeSpan.FromSeconds(6));
        }
    }

    [Fact]
    public async Task CancellationInterruptsRetryBackoff()
    {
        using var listener = NewListener();
        using var client = NewClient(listener);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        var run = Task.Run(() => client.RunConnectionLoop(null, stop.Token));
        try
        {
            using var auth = await listener.AcceptTcpClientAsync(stop.Token);
            await RespondToAuth(auth, 1002, 100, 10, stop.Token);
            Assert.Equal(0, await auth.GetStream().ReadAsync(new byte[1], stop.Token));
            stop.Cancel();
            await run.WaitAsync(TimeSpan.FromSeconds(1));
            Assert.False(listener.Pending());
        }
        finally
        {
            stop.Cancel();
            await run.WaitAsync(TimeSpan.FromSeconds(6));
        }
    }

    [Theory]
    [InlineData(SourceStream.Lan)]
    [InlineData(SourceStream.Cloud)]
    public async Task QualityChangeClosesStreamAndAuthenticatesWithFreshTicket(SourceStream source)
    {
        using var listener = NewListener();
        using var client = NewClient(listener, source);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = stop.Token;
        var run = Task.Run(() => client.RunConnectionLoop(null, ct));
        try
        {
            using (var auth = await listener.AcceptTcpClientAsync(ct))
                await RespondToAuth(auth, 1001, 100, 10, ct, anyka: true);
            using var first = await listener.AcceptTcpClientAsync(ct);
            await CompleteStreamLogin(first, source, 100, 10, ct, CameraQuality.Hd);
            Assert.False(client.RequestQuality(CameraQuality.Hd));
            Assert.True(client.RequestQuality(CameraQuality.Sd));
            Assert.False(client.RequestQuality(CameraQuality.Sd));
            Assert.Equal(new QualityResponse("sd", null), client.GetQualityState());
            Assert.Equal(0, await first.GetStream().ReadAsync(new byte[1], ct));
            using (var auth = await listener.AcceptTcpClientAsync(ct))
                await RespondToAuth(auth, 1001, 200, 20, ct, anyka: true);
            using var second = await listener.AcceptTcpClientAsync(ct);
            await CompleteStreamLogin(second, source, 200, 20, ct, CameraQuality.Sd);
            await CheckFlowControl(second, ct);
            Assert.Equal(new QualityResponse("sd", "sd"), client.GetQualityState());
            Assert.False(client.RequestQuality(CameraQuality.Sd));
            stop.Cancel();
            await run.WaitAsync(TimeSpan.FromSeconds(3));
            Assert.Null(client.GetQualityState().ConnectedQuality);
        }
        finally
        {
            stop.Cancel();
            await run.WaitAsync(TimeSpan.FromSeconds(6));
        }
    }

    [Theory]
    [InlineData(SourceStream.Lan)]
    [InlineData(SourceStream.Cloud)]
    public async Task ControlOnlyStartupTriggersOneLegacyAttemptThenResumesExtended(SourceStream source)
    {
        using var listener = NewListener();
        using var client = NewClient(listener, source);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        var ct = stop.Token;
        var run = Task.Run(() => client.RunConnectionLoop(null, ct, initialMediaTimeoutMilliseconds: 1500));
        try
        {
            using (var auth = await listener.AcceptTcpClientAsync(ct))
                await RespondToAuth(auth, 1001, 100, 10, ct);
            using (var first = await listener.AcceptTcpClientAsync(ct))
            {
                await CompleteStreamLogin(first, source, 100, 10, ct);
                // Valid control fragments are not media and must not satisfy the startup deadline.
                await CheckFlowControl(first, ct);
                Assert.Equal(0, await first.GetStream().ReadAsync(new byte[1], ct)
                    .AsTask().WaitAsync(TimeSpan.FromSeconds(6)));
            }
            using (var auth = await listener.AcceptTcpClientAsync(ct))
                await RespondToAuth(auth, 1001, 200, 20, ct);
            using (var legacy = await listener.AcceptTcpClientAsync(ct))
            {
                await CompleteStreamLogin(legacy, source, 200, 20, ct, extendedFlags: false);
                await CheckFlowControl(legacy, ct);
                Assert.Equal(0, await legacy.GetStream().ReadAsync(new byte[1], ct)
                    .AsTask().WaitAsync(TimeSpan.FromSeconds(6)));
            }
            using (var auth = await listener.AcceptTcpClientAsync(ct))
                await RespondToAuth(auth, 1001, 300, 30, ct);
            using var third = await listener.AcceptTcpClientAsync(ct);
            await CompleteStreamLogin(third, source, 300, 30, ct);
        }
        finally
        {
            stop.Cancel();
            await run.WaitAsync(TimeSpan.FromSeconds(6));
        }
    }

    [Theory]
    [InlineData(SourceStream.Lan)]
    [InlineData(SourceStream.Cloud)]
    public async Task ProductiveLegacyAttemptDisablesStartupDeadlineAndSurvivesQualityChange(SourceStream source)
    {
        using var listener = NewListener();
        using var client = NewClient(listener, source);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        var ct = stop.Token;
        var run = Task.Run(() => client.RunConnectionLoop(null, ct, initialMediaTimeoutMilliseconds: 2000));
        try
        {
            using (var auth = await listener.AcceptTcpClientAsync(ct))
                await RespondToAuth(auth, 1001, 100, 10, ct);
            using (var first = await listener.AcceptTcpClientAsync(ct))
            {
                await CompleteStreamLogin(first, source, 100, 10, ct);
                Assert.Equal(0, await first.GetStream().ReadAsync(new byte[1], ct)
                    .AsTask().WaitAsync(TimeSpan.FromSeconds(6)));
            }
            using (var auth = await listener.AcceptTcpClientAsync(ct))
                await RespondToAuth(auth, 1001, 200, 20, ct);
            using var legacy = await listener.AcceptTcpClientAsync(ct);
            await CompleteStreamLogin(legacy, source, 200, 20, ct, extendedFlags: false);

            // Synthetic unencrypted H.264 keyframe; no camera capture content.
            byte[] video = new byte[12 + 16 + 8];
            video[0] = 0x7f;
            video[3] = 1;
            video[7] = 24;
            byte[] nal = [0, 0, 0, 1, 0x65, 0x88, 0x84, 0x55];
            nal.CopyTo(video, 28);
            await legacy.GetStream().WriteAsync(video, ct);
            await CheckFlowControl(legacy, ct, count: 29, expectedAck: 30);
            await Task.Delay(2500, ct);
            await CheckFlowControl(legacy, ct, expectedAck: 60);

            Assert.True(client.RequestQuality(CameraQuality.Sd));
            Assert.Equal(0, await legacy.GetStream().ReadAsync(new byte[1], ct));
            using (var auth = await listener.AcceptTcpClientAsync(ct))
                await RespondToAuth(auth, 1001, 300, 30, ct);
            using var third = await listener.AcceptTcpClientAsync(ct);
            await CompleteStreamLogin(third, source, 300, 30, ct, CameraQuality.Sd, extendedFlags: false);
        }
        finally
        {
            stop.Cancel();
            await run.WaitAsync(TimeSpan.FromSeconds(6));
        }
    }

    [Fact]
    public async Task CloudSilenceRotatesRelayWithFreshAuthAndUpdatesMetrics()
    {
        using var firstListener = NewListener();
        int port = ((IPEndPoint)firstListener.LocalEndpoint).Port;
        using var secondListener = new TcpListener(IPAddress.Parse("127.0.0.2"), port);
        secondListener.Start();
        var clock = new RelayRefreshPolicyTests.ManualClock();
        int lookups = 0;
        var policy = new RelayRefreshPolicy(SourceStream.Cloud, 5, clock, (id, selectedPort, current, _) =>
        {
            Assert.Equal(1, id);
            Assert.Equal(port, selectedPort);
            Assert.Equal("127.0.0.1", current);
            Interlocked.Increment(ref lookups);
            return Task.FromResult("127.0.0.2");
        });
        using var client = new V380Client("127.0.0.1", port, 1, "test", "test",
            SourceStream.Cloud, OutputMode.Rtsp, false, policy);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = stop.Token;
        var run = Task.Run(() => client.RunConnectionLoop(null, ct));
        try
        {
            using (var auth = await firstListener.AcceptTcpClientAsync(ct))
                await RespondToAuth(auth, 1001, 100, 10, ct);
            using var first = await firstListener.AcceptTcpClientAsync(ct);
            await CompleteStreamLogin(first, SourceStream.Cloud, 100, 10, ct);

            byte[] video = new byte[12 + 16 + 8];
            video[0] = 0x7f;
            video[3] = 1;
            video[7] = 24;
            new byte[] { 0, 0, 0, 1, 0x65, 0x88, 0x84, 0x55 }.CopyTo(video, 28);
            await first.GetStream().WriteAsync(video, ct);
            await CheckFlowControl(first, ct, count: 29, expectedAck: 30);
            Assert.Equal(1, client.GetMetrics("Test", null, 8080, 8554).video_frames_total);
            clock.AdvanceSeconds(300);
            // Wake the read loop with a valid control packet, not usable media.
            // The receive loop may already have noticed the deadline between
            // fragments. Either EOF or a reset is valid during this close.
            try
            {
                var oldStream = first.GetStream();
                await oldStream.WriteAsync(new byte[] { 0x7f, 0x5b, 0, 1, 0, 0, 0, 1, 0, 0, 0, 0, 0 }, ct);
                Assert.Equal(0, await oldStream.ReadAsync(new byte[1], ct));
            }
            catch (IOException) { }

            using (var auth = await secondListener.AcceptTcpClientAsync(ct))
                await RespondToAuth(auth, 1001, 200, 20, ct);
            using var second = await secondListener.AcceptTcpClientAsync(ct);
            await CompleteStreamLogin(second, SourceStream.Cloud, 200, 20, ct);
            Assert.Equal(1, Volatile.Read(ref lookups));
            Assert.Equal("127.0.0.2", client.GetMetrics("Test", null, 8080, 8554).upstream_address);
        }
        finally
        {
            stop.Cancel();
            await run.WaitAsync(TimeSpan.FromSeconds(6));
        }
    }

    private static TcpListener NewListener()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return listener;
    }

    private static V380Client NewClient(TcpListener listener, SourceStream source = SourceStream.Lan) =>
        new("127.0.0.1", ((IPEndPoint)listener.LocalEndpoint).Port, 1, "test", "test",
            source, OutputMode.Rtsp, false);

    private static async Task RespondToAuth(TcpClient camera, uint result, uint ticket, uint session,
        CancellationToken ct, bool anyka = false)
    {
        var stream = camera.GetStream();
        Assert.Equal(1167u, BinaryPrimitives.ReadUInt32LittleEndian(await ReadBytes(stream, 520, ct)));
        byte[] response = new byte[256];
        BinaryPrimitives.WriteUInt32LittleEndian(response, 1168);
        BinaryPrimitives.WriteUInt32LittleEndian(response.AsSpan(4), result);
        response[12] = 31;
        if (anyka) { response[21] = 1; response[23] = 1; }
        BinaryPrimitives.WriteUInt32LittleEndian(response.AsSpan(13), ticket);
        BinaryPrimitives.WriteUInt32LittleEndian(response.AsSpan(17), session);
        await stream.WriteAsync(response, ct);
    }

    private static async Task CompleteStreamLogin(TcpClient camera, SourceStream source, uint ticket,
        uint session, CancellationToken ct, CameraQuality quality = CameraQuality.Hd, bool extendedFlags = true)
    {
        var media = camera.GetStream();
        byte[] request = await ReadBytes(media, 256, ct);
        Assert.Equal(301u, BinaryPrimitives.ReadUInt32LittleEndian(request));
        int ticketOffset = source == SourceStream.Lan ? 14 : 66;
        Assert.Equal(ticket, BinaryPrimitives.ReadUInt32LittleEndian(request.AsSpan(ticketOffset)));
        if (source == SourceStream.Cloud)
            Assert.Equal(session, BinaryPrimitives.ReadUInt32LittleEndian(request.AsSpan(70)));
        Assert.Equal((uint)quality, BinaryPrimitives.ReadUInt32LittleEndian(request.AsSpan(source == SourceStream.Lan ? 26 : 74)));
        int flagsOffset = source == SourceStream.Lan ? 30 : 88;
        Assert.Equal(extendedFlags ? new byte[] { 1, 1, 1 } : new byte[] { 0, 0, 0 },
            request[flagsOffset..(flagsOffset + 3)]);

        byte[] response = new byte[32];
        BinaryPrimitives.WriteUInt32LittleEndian(response, 401);
        BinaryPrimitives.WriteUInt16LittleEndian(response.AsSpan(8), 20);
        await media.WriteAsync(response, ct);
        Assert.Equal(303u, BinaryPrimitives.ReadUInt32LittleEndian(await ReadBytes(media, 256, ct)));
        byte[] mediaStart = await ReadBytes(media, 16, ct);
        Assert.Equal(0x2101u, BinaryPrimitives.ReadUInt32LittleEndian(mediaStart));
        Assert.Equal(0x1001u, BinaryPrimitives.ReadUInt32LittleEndian(mediaStart.AsSpan(8)));
    }

    private static async Task CheckFlowControl(TcpClient camera, CancellationToken ct, int count = 30, ushort expectedAck = 30)
    {
        var media = camera.GetStream();
        byte[] fragments = new byte[count * 13];
        for (int i = 0; i < count; i++)
        {
            int offset = i * 13;
            fragments[offset] = 0x7F;
            fragments[offset + 1] = 0x5B;
            fragments[offset + 3] = 1;
            fragments[offset + 7] = 1;
        }
        await media.WriteAsync(fragments, ct);
        var ack = await ReadBytes(media, 16, ct);
        Assert.Equal(0x138Du, BinaryPrimitives.ReadUInt32LittleEndian(ack));
        Assert.Equal(expectedAck, BinaryPrimitives.ReadUInt16LittleEndian(ack.AsSpan(4)));
    }

    private static async Task<byte[]> ReadBytes(NetworkStream stream, int length, CancellationToken ct)
    {
        byte[] bytes = new byte[length];
        await stream.ReadExactlyAsync(bytes.AsMemory(), ct);
        return bytes;
    }
}
