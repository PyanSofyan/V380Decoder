using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Xml.Linq;
using Microsoft.AspNetCore.Http;
using V380Decoder.src;
using Xunit;

namespace V380Decoder.Tests;

public class NvrCompatibilityRegressionTests
{
    private const string Soap11 = "http://schemas.xmlsoap.org/soap/envelope/";
    private const string Soap12 = "http://www.w3.org/2003/05/soap-envelope";
    private const string User = "test-user";
    private const string Password = "test-password";
    private const string RtspUrl = "rtsp://localhost:8554/live";

    [Theory]
    [InlineData(Soap11, "GetStreamUri", "rtsp://localhost:8554/live")]
    [InlineData(Soap12, "GetStreamUri", "rtsp://localhost:8554/live")]
    [InlineData(Soap12, "GetSnapshotUri", "http://localhost:8080/snapshot")]
    public void OnvifMediaUriIsNotConfusedWithPtzStop(string soap, string operation, string uri)
    {
        string request = Envelope(soap, $"<trt:{operation}><trt:ProfileToken>Profile_1</trt:ProfileToken></trt:{operation}>");
        XElement response = Invoke(operation, request);
        Assert.Equal(operation + "Response", response.Name.LocalName);
        Assert.Equal(uri, Assert.Single(response.Descendants(), x => x.Name.LocalName == "Uri").Value);
    }

    [Fact]
    public void SoapBodyDeterminesExactOperationRatherThanSoapAction()
    {
        string request = Envelope(Soap12, "<trt:GetProfile><trt:ProfileToken>Profile_1</trt:ProfileToken></trt:GetProfile>");
        XElement response = Invoke("GetProfiles", request);
        Assert.Equal("GetProfileResponse", response.Name.LocalName);
    }

    [Fact]
    public void UnknownOperationDoesNotMatchAValidOperationPrefix()
    {
        XElement response = Invoke("GetProfilesExtra", Envelope(Soap12, "<trt:GetProfilesExtra/>"));
        Assert.Equal("Fault", response.Name.LocalName);
    }

    [Theory]
    [InlineData("GetCapabilities")]
    [InlineData("GetScopes")]
    [InlineData("GetSystemDateAndTime")]
    public void PublicDiscoveryOperationsRemainAvailableWithSecureMode(string operation)
    {
        XElement response = Invoke(operation, Envelope(Soap12, $"<tds:{operation}/>"), secure: true);
        Assert.Equal(operation + "Response", response.Name.LocalName);
    }

    [Theory]
    [InlineData(false, "")]
    [InlineData(true, "wrong-password")]
    public void ProtectedOperationRequiresValidCredentialsEvenWithDiscoveryMetadata(bool credentialsPresent, string suppliedPassword)
    {
        // The harmless metadata must not change which operation gets authenticated.
        string header = "<!-- GetCapabilities -->" + (credentialsPresent ? Credentials(suppliedPassword) : "");
        XElement response = Invoke("GetHostname", Envelope(Soap12, "<tds:GetHostname/>", header), secure: true);
        Assert.Equal("Fault", response.Name.LocalName);
        Assert.Contains(credentialsPresent ? "Invalid password" : "Missing UsernameToken", response.Value);
    }

    [Fact]
    public void AuthenticatedProtectedOperationStillWorks()
    {
        XElement response = Invoke("GetHostname", Envelope(Soap12, "<tds:GetHostname/>", Credentials(Password)), secure: true);
        Assert.Equal("GetHostnameResponse", response.Name.LocalName);
    }

    private static string Envelope(string soap, string operation, string header = "") => $$"""
        <s:Envelope xmlns:s="{{soap}}"
                    xmlns:tds="http://www.onvif.org/ver10/device/wsdl"
                    xmlns:trt="http://www.onvif.org/ver10/media/wsdl"
                    xmlns:wsse="http://docs.oasis-open.org/wss/2004/01/oasis-200401-wss-wssecurity-secext-1.0.xsd"
                    xmlns:wstop="http://docs.oasis-open.org/wsn/t-1">
          <s:Header>{{header}}</s:Header>
          <s:Body>{{operation}}</s:Body>
        </s:Envelope>
        """;

    private static string Credentials(string password) =>
        $"<wsse:Security><wsse:UsernameToken><wsse:Username>{User}</wsse:Username><wsse:Password>{password}</wsse:Password></wsse:UsernameToken></wsse:Security>";

    private static XElement Invoke(string action, string xml, bool secure = false)
    {
        var ctx = new DefaultHttpContext();
        ctx.Request.Host = new HostString("localhost", 8080);
        // All operations exercised here are independent of a physical camera.
        string response = OnvifHandler.Handle(action, xml, ctx, null, 8080, 8554, secure, User, Password);
        var document = XDocument.Parse(response);
        XElement body = Assert.Single(document.Root.Elements(), x => x.Name.LocalName == "Body");
        return Assert.Single(body.Elements());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task InterleavedRtcpDoesNotCorruptFollowingKeepAlive(bool fragmented)
    {
        await WithSession(async (stream, ct) =>
        {
            await Write(stream, $"SETUP {RtspUrl}/trackID=0 RTSP/1.0\r\nCSeq: 1\r\nTransport: RTP/AVP/TCP;unicast;interleaved=0-1\r\n\r\n", ct);
            await Reply(stream, 1, 200, ct);
            await Write(stream, Request("PLAY", 2), ct);
            await Reply(stream, 2, 200, ct);

            // An empty Receiver Report (8 bytes), framed on the negotiated RTCP channel.
            byte[] rr = [0x24, 1, 0, 8, 0x80, 201, 0, 1, 0, 0, 0, 1];
            byte[] options = Encoding.ASCII.GetBytes(Request("OPTIONS", 3));
            if (fragmented)
            {
                await stream.WriteAsync(rr.AsMemory(0, 2), ct);
                await Task.Delay(20, ct);
                await stream.WriteAsync(rr.AsMemory(2, 5), ct);
                await Task.Delay(20, ct);
                byte[] tail = [..rr[7..], ..options];
                await stream.WriteAsync(tail, ct);
            }
            else
            {
                byte[] combined = [..rr, ..options];
                await stream.WriteAsync(combined, ct);
            }

            string response = await Reply(stream, 3, 200, ct);
            Assert.Contains("GET_PARAMETER", response);
            Assert.Contains("SET_PARAMETER", response);
            await Write(stream, Request("TEARDOWN", 4), ct);
            await Reply(stream, 4, 200, ct);
        });
    }

    [Fact]
    public async Task KeepAlivesAndPipelinedRequestsRespectContentLength()
    {
        await WithSession(async (stream, ct) =>
        {
            const string body = "ping: pong\r\n\r\n";
            string setParameter = $"SET_PARAMETER {RtspUrl} RTSP/1.0\r\nCSeq: 1\r\nContent-Type: text/parameters\r\ncontent-length: {Encoding.ASCII.GetByteCount(body)}\r\n\r\n";
            await Write(stream, setParameter + body[..3], ct);
            await Task.Delay(20, ct);
            await Write(stream, body[3..] + Request("GET_PARAMETER", 2) + Request("OPTIONS", 3), ct);

            Assert.Contains("Session: 1", await Reply(stream, 1, 200, ct));
            Assert.Contains("Session: 1", await Reply(stream, 2, 200, ct));
            string options = await Reply(stream, 3, 200, ct);
            Assert.Contains("GET_PARAMETER", options);
            Assert.Contains("SET_PARAMETER", options);
        });
    }

    [Fact]
    public async Task SecureRtspKeepAlivesStillRequireAuthentication()
    {
        await WithSession(async (stream, ct) =>
        {
            await Write(stream, Request("GET_PARAMETER", 1), ct);
            await Reply(stream, 1, 401, ct);

            string credentials = Convert.ToBase64String(Encoding.ASCII.GetBytes($"{User}:{Password}"));
            await Write(stream, $"SET_PARAMETER {RtspUrl} RTSP/1.0\r\nCSeq: 2\r\nAuthorization: Basic {credentials}\r\n\r\n", ct);
            await Reply(stream, 2, 200, ct);
            await Write(stream, Request("GET_PARAMETER", 3), ct);
            await Reply(stream, 3, 200, ct);
        }, secure: true);
    }

    private static string Request(string method, int sequence) =>
        $"{method} {RtspUrl} RTSP/1.0\r\nCSeq: {sequence}\r\n\r\n";

    private static async Task WithSession(Func<NetworkStream, CancellationToken, Task> test, bool secure = false)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var receiver = new TcpClient { NoDelay = true };
        await receiver.ConnectAsync(IPAddress.Loopback, ((IPEndPoint)listener.LocalEndpoint).Port, limit.Token);
        using var sender = await listener.AcceptTcpClientAsync(limit.Token);
        var server = new RtspServer(0, secure, User, Password);
        RtspSdpTests.Prime(server);
        var session = new RtspSession(1, sender, server, secure);
        session.Start();
        try { await test(receiver.GetStream(), limit.Token); }
        finally { session.Close(); server.Dispose(); }
    }

    private static async Task Write(NetworkStream stream, string request, CancellationToken ct) =>
        await stream.WriteAsync(Encoding.ASCII.GetBytes(request), ct);

    private static async Task<string> Reply(NetworkStream stream, int sequence, int status, CancellationToken ct)
    {
        var response = new List<byte>();
        var one = new byte[1];
        while (true)
        {
            await stream.ReadExactlyAsync(one.AsMemory(), ct);
            response.Add(one[0]);
            int n = response.Count;
            Assert.True(n <= 16 * 1024, "RTSP response header is too large");
            if (n >= 4 && response[n - 4] == 13 && response[n - 3] == 10 &&
                response[n - 2] == 13 && response[n - 1] == 10) break;
        }
        string header = Encoding.ASCII.GetString(response.ToArray());
        Assert.StartsWith($"RTSP/1.0 {status} ", header);
        Assert.Contains($"\r\nCSeq: {sequence}\r\n", header);
        return header;
    }
}
