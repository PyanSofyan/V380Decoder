using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using V380Decoder.src;
using Xunit;

namespace V380Decoder.Tests;

[CollectionDefinition("Console logging", DisableParallelization = true)]
public class ConsoleLoggingCollection { }

[Collection("Console logging")]
public class SecretLoggingTests
{
    [Fact]
    public async Task CameraLoginAndSecureRtspStartupNeverPrintCredentialsOrMediaKey()
    {
        const uint ticket = 0xDEADBEEF, session = 0x1234ABCD;
        const string password = "unique-test-secret-58a9!";
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        async Task FakeCamera()
        {
            using (var auth = await listener.AcceptTcpClientAsync(deadline.Token))
            {
                var stream = auth.GetStream();
                await stream.ReadExactlyAsync(new byte[520], deadline.Token);
                var response = new byte[256];
                BinaryPrimitives.WriteUInt32LittleEndian(response, 1168);
                BinaryPrimitives.WriteUInt32LittleEndian(response.AsSpan(4), 1001);
                response[12] = 31;
                BinaryPrimitives.WriteUInt32LittleEndian(response.AsSpan(13), ticket);
                BinaryPrimitives.WriteUInt32LittleEndian(response.AsSpan(17), session);
                await stream.WriteAsync(response, deadline.Token);
            }
            using var media = await listener.AcceptTcpClientAsync(deadline.Token);
            var mediaStream = media.GetStream();
            await mediaStream.ReadExactlyAsync(new byte[256], deadline.Token);
            var login = new byte[412];
            BinaryPrimitives.WriteUInt32LittleEndian(login, 401);
            BinaryPrimitives.WriteUInt32LittleEndian(login.AsSpan(4), 1001);
            BinaryPrimitives.WriteUInt16LittleEndian(login.AsSpan(8), 20);
            await mediaStream.WriteAsync(login, deadline.Token);
        }

        Task camera = FakeCamera();
        var original = Console.Error;
        bool debug = LogUtils.enableDebug;
        using var capture = new StringWriter();
        using var client = new V380Client("127.0.0.1", port, 1, "test-user", password,
            SourceStream.Lan, OutputMode.Rtsp, false);
        var rtsp = new RtspServer(0, true, "test-user", password);
        try
        {
            Console.SetError(capture);
            LogUtils.enableDebug = true;
            Assert.Equal(1, await Task.Run(() => client.GetAuthTicket()));
            Assert.True(await Task.Run(() => client.StreamLogin()));
            await camera;
            rtsp.Start();
        }
        finally
        {
            rtsp.Dispose();
            Console.SetError(original);
            LogUtils.enableDebug = debug;
        }

        string logs = capture.ToString();
        Assert.Contains("[AUTH] success", logs);
        Assert.Contains("[STREAM] login OK", logs);
        Assert.Contains("[RTSP]", logs);
        Assert.DoesNotContain(password, logs);
        Assert.DoesNotContain(ticket.ToString(), logs);
        Assert.DoesNotContain(session.ToString(), logs);
        Assert.DoesNotContain(ticket.ToString("X"), logs, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(session.ToString("X"), logs, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("EFBEADDE5C79142C46238161F00D8082", logs, StringComparison.OrdinalIgnoreCase);
    }
}
