using Microsoft.AspNetCore.Http;
using System.Net;
using System.Text;
using System.Xml.Linq;
using V380Decoder.src;
using Xunit;

namespace V380Decoder.Tests;

public class OnvifSubStreamTests
{
    private static readonly XNamespace T = OnvifSoap.Schema;
    private static DefaultHttpContext Context()
    {
        var ctx = new DefaultHttpContext();
        ctx.Request.Scheme = "http";
        ctx.Request.Host = new HostString("192.0.2.10", 8081);
        return ctx;
    }

    private static XDocument Invoke(string ns, string action, VideoStreamInfo info, object fields = null,
        HttpContext ctx = null, RtspAudioCodec codec = RtspAudioCodec.Pcma, XElement header = null) =>
        XDocument.Parse(OnvifMedia.Handle(new OnvifSoap(OnvifCompatibilityTests.Soap(action, ns, fields, header)),
            ctx ?? Context(), info, 8554, codec));

    [Theory]
    [InlineData(OnvifSoap.Media1)]
    [InlineData(OnvifSoap.Media2)]
    public void AutomaticModeAdvertisesNativeOrFallbackWithIndependentUris(string service)
    {
        var ctx = Context();
        ctx.Items[OnvifMedia.NativeModeKey] = true;
        var hd = new VideoStreamInfo(VideoCodec.H264, 1280, 720, 15);
        XNamespace ns = service;
        foreach (var unavailable in new VideoStreamInfo[] { null, hd, new(VideoCodec.H264, 1920, 1080, 15) })
        {
            ctx.Items[OnvifMedia.SubInfoKey] = unavailable;
            var fallback = Invoke(service, "GetProfiles", hd, ctx: ctx).Descendants(ns + "Profiles").ToArray();
            Assert.Equal(new[] { "Profile_1", "Profile_2" }, fallback.Select(p => (string)p.Attribute("token")));
            Assert.Equal(new[] { 1280, 1280 }, fallback.Select(p => (int)p.Descendants(T + "Resolution").Single().Element(T + "Width")));
            Assert.EndsWith("/sub", Invoke(service, "GetStreamUri", hd,
                new XElement(ns + "ProfileToken", "Profile_2"), ctx).Descendants().Single(e => e.Name.LocalName == "Uri").Value);
            Assert.EndsWith("/snapshot/sub", Invoke(service, "GetSnapshotUri", hd,
                new XElement(ns + "ProfileToken", "Profile_2"), ctx).Descendants().Single(e => e.Name.LocalName == "Uri").Value);
        }
        ctx.Items[OnvifMedia.SubInfoKey] = new VideoStreamInfo(VideoCodec.H264, 640, 360, 10, H264Profile: "Baseline");
        var profiles = Invoke(service, "GetProfiles", hd, ctx: ctx).Descendants(ns + "Profiles").ToArray();
        Assert.Equal(2, profiles.Length);
        Assert.Equal(new[] { 1280, 640 }, profiles.Select(p => (int)p.Descendants(T + "Resolution").Single().Element(T + "Width")));
        Assert.Equal(new[] { 720, 360 }, profiles.Select(p => (int)p.Descendants(T + "Resolution").Single().Element(T + "Height")));
        Assert.Equal(new[] { 15, 10 }, profiles.Select(p => (int)p.Descendants(T + "FrameRateLimit").Single()));
        var encoder = Invoke(service, "GetVideoEncoderConfiguration", hd,
            new XElement(ns + "ConfigurationToken", "VideoEnc_2"), ctx);
        Assert.Equal(640, (int)encoder.Descendants(T + "Resolution").Single().Element(T + "Width"));
        Assert.EndsWith("/sub", Invoke(service, "GetStreamUri", hd,
            new XElement(ns + "ProfileToken", "Profile_2"), ctx).Descendants().Single(e => e.Name.LocalName == "Uri").Value);
        Assert.EndsWith("/snapshot/sub", Invoke(service, "GetSnapshotUri", hd,
            new XElement(ns + "ProfileToken", "Profile_2"), ctx).Descendants().Single(e => e.Name.LocalName == "Uri").Value);
    }

    [Theory]
    [InlineData(OnvifSoap.Media1, "Profile_H264_2", "VideoEnc_H264_2", "/live/h264/sub")]
    [InlineData(OnvifSoap.Media2, "Profile_2", "VideoEnc_2", "/sub")]
    public void MixedCodecSubstreamKeepsTokensWhenFallbackChanges(string service, string token,
        string encoderToken, string path)
    {
        var ctx = Context();
        ctx.Items[OnvifMedia.NativeModeKey] = true;
        XNamespace ns = service;
        var main = new VideoStreamInfo(VideoCodec.H265, 1280, 720, 15);
        foreach (var sd in new VideoStreamInfo[] { null, new(VideoCodec.H264, 640, 360, 10) })
        {
            ctx.Items[OnvifMedia.SubInfoKey] = sd;
            var profile = Invoke(service, "GetProfiles", main, ctx: ctx).Descendants(ns + "Profiles").Last();
            Assert.Equal(token, (string)profile.Attribute("token"));
            var config = Invoke(service, "GetVideoEncoderConfiguration", main,
                new XElement(ns + "ConfigurationToken", encoderToken), ctx).Descendants(ns + "Configuration").Single();
            Assert.Equal(encoderToken, (string)config.Attribute("token"));
            Assert.Equal(sd != null || service == OnvifSoap.Media1 ? "H264" : "H265", config.Element(T + "Encoding").Value);
            Assert.EndsWith(path, Invoke(service, "GetStreamUri", main,
                new XElement(ns + "ProfileToken", token), ctx).Descendants().Single(e => e.Name.LocalName == "Uri").Value);
        }
    }

    [Theory]
    [InlineData(OnvifSoap.Media1, VideoCodec.H264, "Profile_1", "Profile_2", "VideoEnc_1", "VideoEnc_2", "H264", 1920, 3240, "/live", "/sub")]
    [InlineData(OnvifSoap.Media2, VideoCodec.H264, "Profile_1", "Profile_2", "VideoEnc_1", "VideoEnc_2", "H264", 1920, 3240, "/live", "/sub")]
    [InlineData(OnvifSoap.Media2, VideoCodec.H265, "Profile_1", "Profile_2", "VideoEnc_1", "VideoEnc_2", "H265", 1920, 3240, "/live", "/sub")]
    [InlineData(OnvifSoap.Media1, VideoCodec.H265, "Profile_H264", "Profile_H264_2", "VideoEnc_H264", "VideoEnc_H264_2", "H264", 640, 1080, "/live/h264", "/live/h264/sub")]
    public void ProfilesEncoderConfigurationsAndUrisAreConsistent(string service, VideoCodec codec,
        string mainToken, string subToken, string mainEncoder, string subEncoder, string encoding,
        int width, int height, string mainPath, string subPath)
    {
        var info = new VideoStreamInfo(codec, 1920, 3240, 15);
        XNamespace ns = service;
        bool media2 = service == OnvifSoap.Media2;
        XNamespace configNs = media2 ? ns : T;
        XName videoName = configNs + (media2 ? "VideoEncoder" : "VideoEncoderConfiguration");
        XName audioName = configNs + (media2 ? "AudioEncoder" : "AudioEncoderConfiguration");
        var listed = Invoke(service, "GetProfiles", info, codec: RtspAudioCodec.Pcmu)
            .Descendants(ns + "Profiles").ToArray();
        Assert.Equal(new[] { mainToken, subToken }, listed.Select(p => (string)p.Attribute("token")));
        var encoders = Invoke(service, "GetVideoEncoderConfigurations", info)
            .Descendants(ns + "Configurations").ToArray();
        Assert.Equal(new[] { mainEncoder, subEncoder }, encoders.Select(e => (string)e.Attribute("token")));
        foreach (var (index, token, encoderToken, path) in new[] {
            (0, mainToken, mainEncoder, mainPath), (1, subToken, subEncoder, subPath) })
        {
            var profile = listed[index];
            var selection = Invoke(service, media2 ? "GetProfiles" : "GetProfile", info,
                new XElement(ns + (media2 ? "Token" : "ProfileToken"), token), codec: RtspAudioCodec.Pcmu)
                .Descendants(ns + (media2 ? "Profiles" : "Profile")).Single();
            Assert.Equal(token, (string)selection.Attribute("token"));
            Assert.True(profile.Elements().Zip(selection.Elements()).All(p => XNode.DeepEquals(p.First, p.Second)));
            var configuration = profile.Descendants(videoName).Single();
            Assert.Equal(encoderToken, (string)configuration.Attribute("token"));
            Assert.Equal(encoding, configuration.Element(T + "Encoding").Value);
            Assert.Equal(width, (int)configuration.Element(T + "Resolution").Element(T + "Width"));
            Assert.Equal(height, (int)configuration.Element(T + "Resolution").Element(T + "Height"));
            Assert.Equal(15, (int)configuration.Element(T + "RateControl").Element(T + "FrameRateLimit"));
            Assert.Equal(1, (int)configuration.Element(T + "UseCount"));
            Assert.Equal("AudioEnc_1", (string)profile.Descendants(audioName).Single().Attribute("token"));
            Assert.Equal(media2 ? "PCMU" : "G711", profile.Descendants(audioName).Single().Element(T + "Encoding").Value);
            foreach (var name in new[] { media2 ? "AudioSource" : "AudioSourceConfiguration",
                media2 ? "VideoSource" : "VideoSourceConfiguration", media2 ? "PTZ" : "PTZConfiguration" })
                Assert.Equal(2, (int)profile.Descendants(configNs + name).Single().Element(T + "UseCount"));
            Assert.Equal(2, (int)profile.Descendants(audioName).Single().Element(T + "UseCount"));

            var individualEncoder = Invoke(service, "GetVideoEncoderConfiguration", info,
                new XElement(ns + "ConfigurationToken", encoderToken)).Descendants(ns + "Configuration").Single();
            Assert.Equal(encoderToken, (string)individualEncoder.Attribute("token"));
            Assert.True(individualEncoder.Elements().Zip(encoders[index].Elements()).All(pair => XNode.DeepEquals(pair.First, pair.Second)));
            var filtered = Invoke(service, "GetVideoEncoderConfigurations", info,
                new XElement(ns + "ConfigurationToken", encoderToken)).Descendants(ns + "Configurations").Single();
            Assert.Equal(encoderToken, (string)filtered.Attribute("token"));
            Assert.Equal("rtsp://192.0.2.10:8554" + path, Invoke(service, "GetStreamUri", info,
                new XElement(ns + "ProfileToken", token)).Descendants().Single(e => e.Name.LocalName == "Uri").Value);
            Assert.Equal("http://192.0.2.10:8081/snapshot", Invoke(service, "GetSnapshotUri", info,
                new XElement(ns + "ProfileToken", token)).Descendants().Single(e => e.Name.LocalName == "Uri").Value);
        }
        Assert.Equal(2, (int)Invoke(service, "GetServiceCapabilities", info)
            .Descendants(ns + "ProfileCapabilities").Single().Attribute("MaximumNumberOfProfiles"));
    }

    [Theory]
    [InlineData(OnvifSoap.Media1)]
    [InlineData(OnvifSoap.Media2)]
    public void TokenSelectionUsesTheExactSoapParameter(string service)
    {
        var info = new VideoStreamInfo(VideoCodec.H264, 1280, 720, 12);
        XNamespace ns = service;
        Assert.Contains("NoProfile", Invoke(service, "GetStreamUri", info, new XElement(ns + "ProfileToken", "Profile_3")).ToString());
        Assert.Contains("NoConfig", Invoke(service, "GetVideoEncoderConfiguration", info, new XElement(ns + "ConfigurationToken", "VideoEnc_3")).ToString());
        Assert.Contains("NoConfig", Invoke(service, "GetVideoEncoderConfigurationOptions", info, new XElement(ns + "ConfigurationToken", "Profile_2")).ToString());
        var duplicate = new[] { new XElement(ns + "ProfileToken", "Profile_1"), new XElement(ns + "ProfileToken", "Profile_2") };
        Assert.Contains("InvalidArgVal", Invoke(service, "GetStreamUri", info, duplicate).ToString());
        var duplicateEncoder = new[] { new XElement(ns + "ConfigurationToken", "VideoEnc_1"), new XElement(ns + "ConfigurationToken", "VideoEnc_2") };
        Assert.Contains("InvalidArgVal", Invoke(service, "GetVideoEncoderConfiguration", info, duplicateEncoder).ToString());
        // Unrelated header or a nested/foreign-namespace token must not select the sub profile.
        var misleading = new[] { new XElement((XNamespace)"urn:foreign" + "ProfileToken", "Profile_2"),
            new XElement(ns + "Extension", new XElement(ns + "ProfileToken", "Profile_2")) };
        Assert.Equal("rtsp://192.0.2.10:8554/live", Invoke(service, "GetStreamUri", info, misleading,
            header: new XElement(ns + "ProfileToken", "Profile_2")).Descendants().Single(e => e.Name.LocalName == "Uri").Value);
    }

    [Theory]
    [InlineData("rtsp://192.0.2.10:9554/live", "rtsp://192.0.2.10:9554/sub")]
    [InlineData("rtsp://192.0.2.10:9554/cam/live", "rtsp://192.0.2.10:9554/cam/sub")]
    [InlineData("rtsp://192.0.2.10:9554/cam/main", "rtsp://192.0.2.10:9554/cam/main/sub")]
    [InlineData("rtsp://[2001:db8::1]:9554/live", "rtsp://[2001:db8::1]:9554/sub")]
    public void AdvertisedRtspOverridePreservesHostPortAndPrefix(string main, string sub)
    {
        var ctx = Context();
        ctx.Items[OnvifEndpoints.RtspKey] = main;
        Assert.Equal(main, OnvifEndpoints.StreamUri(ctx, 8554));
        Assert.Equal(sub, OnvifEndpoints.SubStreamUri(ctx, 8554, compatibility: false));
        Assert.Equal(main + "/h264/sub", OnvifEndpoints.SubStreamUri(ctx, 8554, compatibility: true));
    }

    [Fact]
    public async Task SecureSubProfileRequiresCredentialsThroughRealOnvifHttpEndpoint()
    {
        var server = new WebServer(0, 8554, null, false, true, false, true, "admin", "test");
        server.Start();
        try
        {
            using var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{server.BoundPort}") };
            XNamespace ns = OnvifSoap.Media1, device = OnvifSoap.Device;
            const string target = "/onvif/media_service";
            var xml = OnvifCompatibilityTests.Soap("GetStreamUri", ns.NamespaceName,
                new XElement(ns + "ProfileToken", "Profile_2"), new XElement(device + "GetCapabilities"));
            using var initial = await http.PostAsync(target, new StringContent(xml, Encoding.UTF8, "application/soap+xml"));
            Assert.Equal(HttpStatusCode.Unauthorized, initial.StatusCode);
            string challenge = initial.Headers.WwwAuthenticate.Single().ToString();
            using var request = new HttpRequestMessage(HttpMethod.Post, target) { Content = new StringContent(xml, Encoding.UTF8, "application/soap+xml") };
            request.Headers.TryAddWithoutValidation("Authorization", OnvifCompatibilityTests.Digest(challenge, "POST", target));
            using var response = await http.SendAsync(request);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.EndsWith("/sub", XDocument.Parse(await response.Content.ReadAsStringAsync()).Descendants(T + "Uri").Single().Value);
        }
        finally { server.Stop(); }
    }
}

