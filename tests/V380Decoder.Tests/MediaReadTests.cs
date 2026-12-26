using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using V380Decoder.src;
using Xunit;

namespace V380Decoder.Tests;

public class MediaReadTests
{
    [Fact]
    public async Task ReadsFragmentedBlockAtOffsetWithoutConsumingNextBlock()
    {
        using var sockets = await ConnectedPair.Create();
        byte[] buffer = Enumerable.Repeat((byte)0xFF, 8).ToArray();
        var read = Task.Run(() => CameraStreamProtocol.TryReadMediaExactly(
            sockets.Client, buffer, 2, 4, CancellationToken.None, 4000));
        await sockets.Peer.WriteAsync(new byte[] { 1, 2 });
        await Task.Delay(50);
        Assert.False(read.IsCompleted);
        await sockets.Peer.WriteAsync(new byte[] { 3, 4, 5, 6 });
        Assert.True(await read.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(new byte[] { 0xFF, 0xFF, 1, 2, 3, 4, 0xFF, 0xFF }, buffer);
        Assert.True(CameraStreamProtocol.TryReadMediaExactly(
            sockets.Client, buffer, 0, 2, CancellationToken.None, 1000));
        Assert.Equal(new byte[] { 5, 6 }, buffer[..2]);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(5)]
    public async Task EofRejectsIncompleteBlockImmediately(int partialLength)
    {
        using var sockets = await ConnectedPair.Create();
        if (partialLength > 0) await sockets.Peer.WriteAsync(new byte[partialLength]);
        sockets.Server.Client.Shutdown(SocketShutdown.Send);
        var read = Task.Run(() => CameraStreamProtocol.TryReadMediaExactly(
            sockets.Client, new byte[12], 0, 12, CancellationToken.None));
        Assert.False(await read.WaitAsync(TimeSpan.FromSeconds(3)));
    }

    [Fact]
    public async Task SocketResetRejectsBlockImmediately()
    {
        using var sockets = await ConnectedPair.Create();
        var clientStream = sockets.Client;
        sockets.Server.Client.LingerState = new LingerOption(true, 0);
        sockets.Server.Close();
        var read = Task.Run(() => CameraStreamProtocol.TryReadMediaExactly(
            clientStream, new byte[12], 0, 12, CancellationToken.None));
        Assert.False(await read.WaitAsync(TimeSpan.FromSeconds(3)));
    }

    [Fact]
    public async Task DisposedStreamRejectsBlockImmediately()
    {
        using var sockets = await ConnectedPair.Create();
        var stream = sockets.Client;
        stream.Dispose();
        Assert.False(CameraStreamProtocol.TryReadMediaExactly(
            stream, new byte[12], 0, 12, CancellationToken.None));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(5)]
    public async Task IdleOrPartialBlockTimesOut(int partialLength)
    {
        using var sockets = await ConnectedPair.Create();
        if (partialLength > 0) await sockets.Peer.WriteAsync(new byte[partialLength]);
        var read = Task.Run(() => CameraStreamProtocol.TryReadMediaExactly(
            sockets.Client, new byte[12], 0, 12, CancellationToken.None, 250));
        Assert.False(await read.WaitAsync(TimeSpan.FromSeconds(3)));
    }

    [Fact]
    public async Task TrickleOfBytesCannotExtendTotalDeadline()
    {
        using var sockets = await ConnectedPair.Create();
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(6));
        var read = Task.Run(() => CameraStreamProtocol.TryReadMediaExactly(
            sockets.Client, new byte[128], 0, 128, CancellationToken.None, 800));
        var writer = Task.Run(async () =>
        {
            try
            {
                // Keep feeding bytes until stopped, at intervals below the timeout.
                while (!stop.IsCancellationRequested)
                {
                    await sockets.Peer.WriteAsync(new byte[] { 42 }, stop.Token);
                    await Task.Delay(100, stop.Token);
                }
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        });
        try
        {
            Assert.False(await read.WaitAsync(TimeSpan.FromSeconds(3)));
        }
        finally
        {
            stop.Cancel();
            await writer.WaitAsync(TimeSpan.FromSeconds(3));
        }
    }

    [Fact]
    public async Task CancellationInterruptsIdleRead()
    {
        using var sockets = await ConnectedPair.Create();
        using var stop = new CancellationTokenSource();
        var read = Task.Run(() => CameraStreamProtocol.TryReadMediaExactly(
            sockets.Client, new byte[12], 0, 12, stop.Token));
        stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => read.WaitAsync(TimeSpan.FromSeconds(3)));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(5)]
    [InlineData(14)]
    public async Task EofDuringMediaTriggersReconnectAndDiscardsIncompleteFragment(int bytesBeforeEof)
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var client = new V380Client("127.0.0.1", ((IPEndPoint)listener.LocalEndpoint).Port,
            1, "test", "test", SourceStream.Lan, OutputMode.Rtsp, false);
        var ct = deadline.Token;
        var login = Task.Run(client.StreamLogin);
        using var first = await listener.AcceptTcpClientAsync(ct);
        await CompleteLogin(first, login, client, ct);
        var receive = Task.Run(() => client.ReceiveFrames(OutputMode.Rtsp, null, ct));
        try
        {
            // Complete header with an incomplete payload, or a partial header.
            byte[] fragment = new byte[16];
            fragment[0] = 0x7F;
            fragment[1] = 0x5B;
            fragment[3] = 1;
            fragment[7] = 4;
            if (bytesBeforeEof > 0)
                await first.GetStream().WriteAsync(fragment.AsMemory(0, bytesBeforeEof), ct);
            first.Client.Shutdown(SocketShutdown.Send);

            using var reconnect = CancellationTokenSource.CreateLinkedTokenSource(ct);
            reconnect.CancelAfter(TimeSpan.FromSeconds(4)); // not the old 15 s timeout
            using var second = await listener.AcceptTcpClientAsync(reconnect.Token);
            var media = second.GetStream();
            Assert.Equal(301u, BinaryPrimitives.ReadUInt32LittleEndian(await ReadBytes(media, 256, ct)));
            await media.WriteAsync(LoginResponse(), ct);
            Assert.Equal(303u, BinaryPrimitives.ReadUInt32LittleEndian(await ReadBytes(media, 256, ct)));
            Assert.True(client.PtzRight());
            Assert.Equal(V380Commands.PTZ_RIGHT, await ReadBytes(media, 16, ct));

            // No data is sent on the new media socket: cancellation alone must stop it.
            deadline.Cancel();
            await receive.WaitAsync(TimeSpan.FromSeconds(3));
        }
        finally
        {
            deadline.Cancel();
            await receive.WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    private static async Task CompleteLogin(TcpClient camera, Task<bool> login, V380Client client,
        CancellationToken ct)
    {
        var media = camera.GetStream();
        Assert.Equal(301u, BinaryPrimitives.ReadUInt32LittleEndian(await ReadBytes(media, 256, ct)));
        await media.WriteAsync(LoginResponse(), ct);
        Assert.True(await login.WaitAsync(ct));
        Assert.True(client.StartStream());
        Assert.Equal(303u, BinaryPrimitives.ReadUInt32LittleEndian(await ReadBytes(media, 256, ct)));
    }

    private static byte[] LoginResponse()
    {
        byte[] response = new byte[32];
        BinaryPrimitives.WriteUInt32LittleEndian(response, 401);
        BinaryPrimitives.WriteUInt16LittleEndian(response.AsSpan(8), 20);
        return response;
    }

    private static async Task<byte[]> ReadBytes(NetworkStream stream, int length, CancellationToken ct)
    {
        byte[] bytes = new byte[length];
        await stream.ReadExactlyAsync(bytes.AsMemory(), ct);
        return bytes;
    }

    private sealed class ConnectedPair : IDisposable
    {
        private readonly TcpClient client;
        internal TcpClient Server { get; }
        internal NetworkStream Peer => Server.GetStream();
        internal NetworkStream Client => client.GetStream();

        private ConnectedPair(TcpClient client, TcpClient server)
        {
            this.client = client;
            Server = server;
        }

        internal static async Task<ConnectedPair> Create()
        {
            using var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            var client = new TcpClient();
            await client.ConnectAsync(IPAddress.Loopback, ((IPEndPoint)listener.LocalEndpoint).Port);
            return new ConnectedPair(client, await listener.AcceptTcpClientAsync());
        }

        public void Dispose()
        {
            client.Dispose();
            Server.Dispose();
        }
    }
}
