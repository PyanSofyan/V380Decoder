using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Xml.Linq;
using V380Decoder.src;
using Xunit;

namespace V380Decoder.Tests;

public class CameraNamingTests
{
    [Theory]
    [InlineData(null, "V380")]
    [InlineData("  Вход & двор / №1  ", "Вход & двор / №1")]
    [InlineData("Camera <1> % # / 🚪", "Camera <1> % # / 🚪")]
    public void CameraNameValidatesAndEncodesScope(string value, string expected)
    {
        Assert.Equal(expected, CameraName.Validate(value));
        string scope = CameraName.NameScope(expected);
        Assert.DoesNotContain(" ", scope);
        Assert.Equal(expected, Uri.UnescapeDataString(scope.Split("/name/")[1]));
    }

    [Theory]
    [InlineData("")]
    [InlineData(" ")]
    [InlineData(".")]
    [InlineData("..")]
    [InlineData("camera\r\na=control:injected")]
    [InlineData("camera\n")]
    [InlineData("\tCamera")]
    [InlineData("camera\u0000")]
    [InlineData("camera\u2028line")]
    [InlineData("camera\u2029line")]
    [InlineData("camera\uFFFF")]
    public void InvalidNameIsRejected(string name) =>
        Assert.Throws<ArgumentException>(() => CameraName.Validate(name));

    [Fact]
    public void CameraNameCliUsesDefaultAndRejectsMissingValue()
    {
        Assert.Equal("V380", CameraName.Parse([]));
        Assert.Equal("Camera 1", CameraName.Parse(["--camera-name", "Camera 1"]));
        Assert.Throws<ArgumentException>(() => CameraName.Parse(["--camera-name"]));
        Assert.Throws<ArgumentException>(() => CameraName.Parse(["--camera-name", "--secure"]));
    }

    [Fact]
    public void LongNameAndUnicodeSubSuffixStayWithinOnvifLimit()
    {
        Assert.Throws<ArgumentException>(() => CameraName.Validate(new string('x', 65)));
        Assert.Throws<ArgumentException>(() => CameraName.Validate("invalid\uD800"));
        string name = new string('x', 59) + "🚪abc";
        Assert.Equal(64, name.Length);
        Assert.Equal(name, CameraName.ProfileName(CameraName.Validate(name), false));
        string sub = CameraName.ProfileName(name, true);
        Assert.EndsWith(" Sub", sub);
        Assert.True(sub.Length <= 64);
        Assert.Equal(sub, CameraName.Validate(sub)); // never split a surrogate pair
    }

    [Theory]
    [InlineData(null, "V380", "V380 Live", "V380 Sub")]
    [InlineData("Вход & двор / №1", "Вход & двор / №1", "Вход & двор / №1", "Вход & двор / №1 Sub")]
    public async Task ContainerNameAppearsInScopesProfilesAndDiscovery(string configured, string expected, string main, string sub)
    {
        var server = new WebServer(0, 8554, null, false, true, false, false, "", "", cameraName: configured);
        server.Start();
        try
        {
            using var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{server.BoundPort}") };
            const string device = OnvifSoap.Device;
            using var scopes = await http.PostAsync("/onvif/device_service", new StringContent(OnvifCompatibilityTests.Soap("GetScopes", device), Encoding.UTF8, "application/soap+xml"));
            Assert.Equal(HttpStatusCode.OK, scopes.StatusCode);
            var doc = XDocument.Parse(await scopes.Content.ReadAsStringAsync());
            string scope = doc.Descendants((XNamespace)OnvifSoap.Schema + "ScopeItem").Single(e => e.Value.Contains("/name/")).Value;
            Assert.DoesNotContain(" ", scope);
            Assert.Equal(expected, Uri.UnescapeDataString(scope.Split("/name/")[1]));
            foreach (string service in new[] { OnvifSoap.Media1, OnvifSoap.Media2 })
            {
                XNamespace ns = service;
                using var profiles = await http.PostAsync(service == OnvifSoap.Media1 ? "/onvif/media_service" : "/onvif/media2_service",
                    new StringContent(OnvifCompatibilityTests.Soap("GetProfiles", service), Encoding.UTF8, "application/soap+xml"));
                Assert.Equal(HttpStatusCode.OK, profiles.StatusCode);
                doc = XDocument.Parse(await profiles.Content.ReadAsStringAsync());
                var elements = doc.Descendants(ns + "Profiles").ToArray();
                Assert.Equal(new[] { "Profile_1", "Profile_2" }, elements.Select(p => (string)p.Attribute("token")));
                Assert.Equal(new[] { main, sub }, elements.Select(p => p.Elements().First(e => e.Name.LocalName == "Name").Value));
            }

            const string d = "http://schemas.xmlsoap.org/ws/2005/04/discovery", w = "http://schemas.xmlsoap.org/ws/2004/08/addressing";
            string probe = OnvifCompatibilityTests.Soap("Probe", d, header: new XElement((XNamespace)w + "MessageID", "urn:uuid:test"));
            using var discovery = new OnvifDiscovery(8080, "1234", cameraName: configured);
            doc = XDocument.Parse(discovery.BuildProbeMatch(probe, "127.0.0.1"));
            Assert.Contains(scope, doc.Descendants((XNamespace)d + "Scopes").Single().Value.Split(' '));
            using var renamed = new OnvifDiscovery(8080, "1234", cameraName: "another");
            var renamedDoc = XDocument.Parse(renamed.BuildProbeMatch(probe, "127.0.0.1"));
            Assert.Equal(doc.Descendants((XNamespace)w + "Address").Last().Value,
                renamedDoc.Descendants((XNamespace)w + "Address").Last().Value);
        }
        finally { server.Stop(); }
    }

    [Theory]
    [InlineData(null, "/live", "V380 Live", false)]
    [InlineData("Вход & двор 🚪", "/live", "Вход & двор 🚪", false)]
    [InlineData("Вход & двор 🚪", "/sub", "Вход & двор 🚪 Sub", true)]
    public async Task RtspDescribeUsesUtf8AndCorrectContentLength(string configured, string path, string expected, bool sub)
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var receiver = new TcpClient();
        await receiver.ConnectAsync((IPEndPoint)listener.LocalEndpoint);
        using var sender = await listener.AcceptTcpClientAsync();
        var server = new RtspServer(0, false, "", "", RtspAudioCodec.Pcmu, cameraName: configured);
        RtspSdpTests.Prime(server);
        var session = new RtspSession(1, sender, server);
        session.Start();
        try
        {
            var stream = receiver.GetStream();
            await stream.WriteAsync(Encoding.ASCII.GetBytes($"DESCRIBE rtsp://localhost{path} RTSP/1.0\r\nCSeq: 1\r\n\r\n"));
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var bytes = new List<byte>();
            byte[] one = new byte[1];
            while (!bytes.TakeLast(4).SequenceEqual(new byte[] { 13, 10, 13, 10 }))
            {
                await stream.ReadExactlyAsync(one, timeout.Token);
                bytes.Add(one[0]);
            }
            string header = Encoding.ASCII.GetString(bytes.ToArray());
            Assert.StartsWith("RTSP/1.0 200 OK", header);
            int length = int.Parse(header.Split("\r\n").Single(s => s.StartsWith("Content-Length:")).Split(':')[1]);
            byte[] body = new byte[length];
            await stream.ReadExactlyAsync(body, timeout.Token);
            var sdp = new UTF8Encoding(false, true).GetString(body);
            Assert.Equal(server.BuildSdp(sub), sdp);
            Assert.Equal(Encoding.UTF8.GetByteCount(sdp), length);
            Assert.Contains("s=" + expected + "\r\n", sdp);
            Assert.Contains("PCMU/8000/1", sdp);
        }
        finally { session.Close(); server.Dispose(); }
    }
}
