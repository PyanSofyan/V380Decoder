using System.Net;
using System.Text;
using System.Xml.Linq;
using Microsoft.AspNetCore.Http;
using V380Decoder.src;
using Xunit;

namespace V380Decoder.Tests;

public class OnvifOsdTests
{
    private static readonly XNamespace T = OnvifSoap.Schema;

    [Theory]
    [InlineData(OnvifSoap.Media1, VideoCodec.H264, "VideoSrcCfg_1")]
    [InlineData(OnvifSoap.Media1, VideoCodec.H265, "VideoSrcCfg_H264")]
    [InlineData(OnvifSoap.Media2, VideoCodec.H265, "VideoSrcCfg_1")]
    [InlineData(OnvifSoap.Media2, VideoCodec.H264, "VideoSrcCfg_1")]
    public void OsdNameReferencesSharedSourceAndSupportsTokenReads(string service, VideoCodec codec, string source)
    {
        XNamespace ns = service;
        var ctx = new DefaultHttpContext();
        const string name = "Вход & двор <1>";
        ctx.Items[CameraName.ContextKey] = name;
        var info = new VideoStreamInfo(codec, 1920, 1080, 12);
        XDocument Call(string action, object fields = null) => XDocument.Parse(OnvifMedia.Handle(
            new OnvifSoap(OnvifCompatibilityTests.Soap(action, service, fields)), ctx, info, 8554));
        var capabilities = Call("GetServiceCapabilities").Descendants(ns + "Capabilities").Single();
        Assert.Equal("false", (string)capabilities.Attribute("OSD")); // no claim of full writable/rendered OSD
        var profiles = Call("GetProfiles").Descendants(ns + "Profiles").ToArray();
        Assert.Equal(2, profiles.Length);
        Assert.Equal(new[] { name, name + " Sub" }, profiles.Select(p => p.Elements().First(e => e.Name.LocalName == "Name").Value));
        Assert.All(profiles, profile => Assert.Equal(source, (string)profile.Descendants(ns == OnvifSoap.Media2 ? ns + "VideoSource" : T + "VideoSourceConfiguration").Single().Attribute("token")));
        var osd = Call("GetOSDs").Descendants(ns + "OSDs").Single();
        string token = (string)osd.Attribute("token");
        Assert.Equal(new[] { "VideoSourceConfigurationToken", "Type", "Position", "TextString" }, osd.Elements().Select(e => e.Name.LocalName));
        Assert.Equal(source, osd.Element(T + "VideoSourceConfigurationToken").Value);
        Assert.Equal("Text", osd.Element(T + "Type").Value);
        Assert.Equal("Plain", osd.Element(T + "TextString").Element(T + "Type").Value);
        Assert.Equal(name, osd.Descendants(T + "PlainText").Single().Value);
        Assert.Equal("true", (string)osd.Element(T + "TextString").Attribute("IsPersistentText"));
        var filtered = Call("GetOSDs", new XElement(ns + "ConfigurationToken", source)).Descendants(ns + "OSDs").Single();
        Assert.True(XNode.DeepEquals(osd, filtered));
        var single = Call(service == OnvifSoap.Media1 ? "GetOSD" : "GetOSDs", new XElement(ns + "OSDToken", token));
        Assert.Equal(name, single.Descendants(T + "PlainText").Single().Value);
        Assert.Contains("NoConfig", Call(service == OnvifSoap.Media1 ? "GetOSD" : "GetOSDs", new XElement(ns + "OSDToken", "bad")).ToString());
        Assert.Contains("NoConfig", Call("GetOSDs", new XElement(ns + "ConfigurationToken", "bad")).ToString());
        Assert.Contains("NoConfig", Call("GetOSDOptions").ToString());
        Assert.Contains("InvalidArgVal", Call("GetOSDs", new[] { new XElement(ns + "ConfigurationToken", source), new XElement(ns + "ConfigurationToken", source) }).ToString());
        Assert.Contains("InvalidArgVal", Call("GetOSDs", new XElement(T + "ConfigurationToken", source)).ToString());
        Assert.Contains("InvalidArgVal", Call("GetOSDs", new XElement(ns + "ConfigurationToken", new XElement(ns + "Nested", source))).ToString());
        Assert.Contains("InvalidArgVal", Call("GetOSDs", new XElement(ns + "Wrapper", new XElement(ns + "ConfigurationToken", source))).ToString());
        if (service == OnvifSoap.Media1)
        {
            Assert.Contains("NoConfig", Call("GetOSD").ToString());
            Assert.Contains("InvalidArgVal", Call("GetOSDs", new XElement(ns + "OSDToken", token)).ToString());
        }
        else
            Assert.Contains("ActionNotSupported", Call("GetOSD", new XElement(ns + "OSDToken", token)).ToString());
        var options = Call("GetOSDOptions", new XElement(ns + "ConfigurationToken", source));
        Assert.Equal("1", (string)options.Descendants(T + "MaximumNumberOfOSDs").Single().Attribute("PlainText"));
        Assert.Equal("Plain", options.Descendants(T + "TextOption").Single().Element(T + "Type").Value);
        foreach (string action in new[] { "SetOSD", "CreateOSD", "DeleteOSD" })
            Assert.Contains("ActionNotSupported", Call(action).ToString());
        Assert.Equal(name, Call("GetOSDs").Descendants(T + "PlainText").Single().Value);
    }

    [Theory]
    [InlineData(null, "V380", OnvifSoap.Media1, "/onvif/media_service")]
    [InlineData("Вход & двор", "Вход & двор", OnvifSoap.Media1, "/onvif/media_service")]
    [InlineData("Камера 2", "Камера 2", OnvifSoap.Media2, "/onvif/media2_service")]
    public async Task OsdReadsRequireAuthenticationAndAdvertiseNoFullOsdSupport(string name, string expected, string service, string path)
    {
        var server = new WebServer(0, 8554, null, false, true, false, true, "admin", "test", cameraName: name);
        server.Start();
        try
        {
            using var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{server.BoundPort}") };
            string xml = OnvifCompatibilityTests.Soap("GetOSDs", service);
            using var initial = await http.PostAsync(path, new StringContent(xml, Encoding.UTF8, "application/soap+xml"));
            Assert.Equal(HttpStatusCode.Unauthorized, initial.StatusCode);
            string challenge = initial.Headers.WwwAuthenticate.Single().ToString();
            using var request = new HttpRequestMessage(HttpMethod.Post, path)
            { Content = new StringContent(xml, Encoding.UTF8, "application/soap+xml") };
            request.Headers.TryAddWithoutValidation("Authorization", OnvifCompatibilityTests.Digest(challenge, "POST", path));
            using var response = await http.SendAsync(request);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Equal(expected, XDocument.Parse(await response.Content.ReadAsStringAsync()).Descendants(T + "PlainText").Single().Value);

            var ctx = new DefaultHttpContext();
            ctx.Request.Scheme = "http";
            ctx.Request.Host = new HostString("localhost", server.BoundPort);
            var services = XDocument.Parse(OnvifServices.GetServices(ctx, true));
            foreach (string ns in new[] { OnvifSoap.Media1, OnvifSoap.Media2 })
                Assert.Equal("false", (string)services.Descendants((XNamespace)ns + "Capabilities").Single().Attribute("OSD"));
        }
        finally { server.Stop(); }
    }

    [Theory]
    [InlineData(OnvifSoap.Media1)]
    [InlineData(OnvifSoap.Media2)]
    public void OsdCannotBypassSoapAuthorization(string service)
    {
        var ctx = new DefaultHttpContext();
        ctx.Items[CameraName.ContextKey] = "Private name";
        string request = OnvifCompatibilityTests.Soap("GetOSDs", service, new XElement((XNamespace)service + "ConfigurationToken", "GetScopes"));
        string response = OnvifHandler.Handle("GetScopes", request, ctx, null, 8080, 8554, secure: true, username: "admin", password: "test");
        Assert.Contains("NotAuthorized", response);
        Assert.DoesNotContain("Private name", response);
    }
}
