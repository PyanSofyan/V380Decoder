using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using V380Decoder.src;
using Xunit;

namespace V380Decoder.Tests;

public class CameraLoginLifecycleTests
{
    [Theory]
    [InlineData(32, 1001)]
    [InlineData(64, 0)]
    [InlineData(412, 1001)]
    public async Task LoginStartsPromptlyWithShortOrFullFragmentedReply(int length, int result)
    {
        using var listener = NewListener();
        using var client = NewClient(listener);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var ct = deadline.Token;
        Assert.False(client.StartStream());
        var login = Task.Run(() => client.StreamLogin(ct));
        using var camera = await listener.AcceptTcpClientAsync(ct);
        var media = camera.GetStream();
        Assert.Equal(301u, BinaryPrimitives.ReadUInt32LittleEndian(await ReadBytes(media, 256, ct)));

        // No START or PTZ writes may interrupt an incomplete login.
        Assert.False(client.StartStream());
        Assert.False(client.PtzRight());
        byte[] response = LoginResponse(length, result);
        await media.WriteAsync(response.AsMemory(0, 8), ct);
        await Task.Delay(80, ct);
        await media.WriteAsync(response.AsMemory(8), ct);

        // A 32-byte reply (issue #14) must not wait for the full five-second deadline.
        using var startDeadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        startDeadline.CancelAfter(TimeSpan.FromSeconds(3));
        Assert.True(await login.WaitAsync(startDeadline.Token));
        Assert.False(client.PtzRight());
        Assert.True(client.StartStream());
        Assert.Equal(303u, BinaryPrimitives.ReadUInt32LittleEndian(
            await ReadBytes(media, 256, startDeadline.Token)));
        var mediaStart = await ReadBytes(media, 16, startDeadline.Token);
        Assert.Equal(0x2101u, BinaryPrimitives.ReadUInt32LittleEndian(mediaStart));
        Assert.Equal(0x1001u, BinaryPrimitives.ReadUInt32LittleEndian(mediaStart.AsSpan(8)));
        Assert.True(client.StartStream()); // idempotent; do not send a second START
        Assert.True(client.PtzRight());
        Assert.Equal(V380Commands.PTZ_RIGHT,
            await ReadBytes(media, V380Commands.PTZ_RIGHT.Length, ct));
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(-11)]
    [InlineData(-12)]
    [InlineData(int.MinValue)]
    public async Task EveryNegativeLoginResultRejectsStartAndClosesSocket(int error)
    {
        using var listener = NewListener();
        using var client = NewClient(listener);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(6));
        var ct = deadline.Token;
        var login = Task.Run(() => client.StreamLogin(ct));
        using var camera = await listener.AcceptTcpClientAsync(ct);
        var media = camera.GetStream();
        Assert.Equal(301u, BinaryPrimitives.ReadUInt32LittleEndian(await ReadBytes(media, 256, ct)));
        await media.WriteAsync(LoginResponse(8, error), ct);
        Assert.False(await login.WaitAsync(ct));
        Assert.False(client.StartStream());
        Assert.False(client.PtzRight());
        Assert.Equal(0, await media.ReadAsync(new byte[1], ct));
    }

    [Fact]
    public async Task CancelledDirectLoginClosesSocketAndCannotStart()
    {
        using var listener = NewListener();
        using var client = NewClient(listener);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(6));
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
        var ct = deadline.Token;
        var login = Task.Run(() => client.StreamLogin(stop.Token));
        using var camera = await listener.AcceptTcpClientAsync(ct);
        var media = camera.GetStream();
        Assert.Equal(301u, BinaryPrimitives.ReadUInt32LittleEndian(await ReadBytes(media, 256, ct)));
        await media.WriteAsync(new byte[4], ct);
        stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => login.WaitAsync(ct));
        Assert.False(client.StartStream());
        Assert.False(client.PtzRight());
        Assert.Equal(0, await media.ReadAsync(new byte[1], ct));
    }

    [Fact]
    public async Task RejectedSecondLoginClearsPreviouslyAcceptedSession()
    {
        using var listener = NewListener();
        using var client = NewClient(listener);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        var ct = deadline.Token;
        var firstLogin = Task.Run(() => client.StreamLogin(ct));
        using var first = await listener.AcceptTcpClientAsync(ct);
        var firstMedia = first.GetStream();
        Assert.Equal(301u, BinaryPrimitives.ReadUInt32LittleEndian(await ReadBytes(firstMedia, 256, ct)));
        await firstMedia.WriteAsync(LoginResponse(32, 1001), ct);
        Assert.True(await firstLogin.WaitAsync(ct));
        Assert.True(client.StartStream());
        Assert.Equal(303u, BinaryPrimitives.ReadUInt32LittleEndian(await ReadBytes(firstMedia, 256, ct)));
        Assert.Equal(0x2101u, BinaryPrimitives.ReadUInt32LittleEndian(await ReadBytes(firstMedia, 16, ct)));

        var secondLogin = Task.Run(() => client.StreamLogin(ct));
        using var second = await listener.AcceptTcpClientAsync(ct);
        var secondMedia = second.GetStream();
        Assert.Equal(0, await firstMedia.ReadAsync(new byte[1], ct));
        Assert.Equal(301u, BinaryPrimitives.ReadUInt32LittleEndian(await ReadBytes(secondMedia, 256, ct)));
        Assert.False(client.StartStream());
        Assert.False(client.PtzRight());
        await secondMedia.WriteAsync(LoginResponse(8, -1), ct);
        Assert.False(await secondLogin.WaitAsync(ct));
        Assert.False(client.StartStream());
        Assert.False(client.PtzRight());
        Assert.Equal(0, await secondMedia.ReadAsync(new byte[1], ct));
    }

    private static TcpListener NewListener()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return listener;
    }

    private static V380Client NewClient(TcpListener listener) =>
        new("127.0.0.1", ((IPEndPoint)listener.LocalEndpoint).Port, 1, "admin", "test",
            SourceStream.Lan, OutputMode.Rtsp, false);

    private static byte[] LoginResponse(int length, int result)
    {
        byte[] response = new byte[length];
        BinaryPrimitives.WriteUInt32LittleEndian(response, 401);
        BinaryPrimitives.WriteInt32LittleEndian(response.AsSpan(4), result);
        if (length >= 10)
            BinaryPrimitives.WriteUInt16LittleEndian(response.AsSpan(8), 20);
        if (length >= 18)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(response.AsSpan(10), 1280);
            BinaryPrimitives.WriteUInt32LittleEndian(response.AsSpan(14), 720);
        }
        return response;
    }

    private static async Task<byte[]> ReadBytes(NetworkStream stream, int length, CancellationToken ct)
    {
        byte[] data = new byte[length];
        await stream.ReadExactlyAsync(data.AsMemory(), ct);
        return data;
    }
}
