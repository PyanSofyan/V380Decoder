using System.Buffers.Binary;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using V380Decoder.src;
using Xunit;

namespace V380Decoder.Tests;

public class CameraQualityTests
{
    [Theory]
    [InlineData("sd", CameraQuality.Sd)]
    [InlineData("0", CameraQuality.Sd)]
    [InlineData("HD", CameraQuality.Hd)]
    [InlineData("1", CameraQuality.Hd)]
    public void ParseQuality(string value, CameraQuality expected) =>
        Assert.Equal(expected, CameraQualityOption.Parse(value));

    [Theory]
    [InlineData("2")]
    [InlineData("-1")]
    [InlineData("auto")]
    [InlineData("")]
    [InlineData(null)]
    public void InvalidQualityIsRejected(string value) =>
        Assert.Throws<ArgumentException>(() => CameraQualityOption.Parse(value));

    // Sanitized wire-field fixtures: 9 LAN / 13 WAN cmd301 observations
    // from the official app. No device ID, password, ticket or media is retained.
    [Theory]
    [InlineData(SourceStream.Lan, CameraQuality.Sd, 26, 30)]
    [InlineData(SourceStream.Lan, CameraQuality.Hd, 26, 30)]
    [InlineData(SourceStream.Cloud, CameraQuality.Sd, 74, 88)]
    [InlineData(SourceStream.Cloud, CameraQuality.Hd, 74, 88)]
    public void QualityAltersOnlyExpectedWireFields(SourceStream source, CameraQuality quality,
        int qualityOffset, int flagsOffset)
    {
        byte[] packet = new byte[256];
        Array.Fill(packet, (byte)0xab);
        byte[] expected = (byte[])packet.Clone();
        BinaryPrimitives.WriteUInt32LittleEndian(expected.AsSpan(qualityOffset), (uint)quality);
        expected[flagsOffset] = expected[flagsOffset + 1] = expected[flagsOffset + 2] = 1;

        CameraStreamProtocol.ApplyQuality(packet, source, quality);
        Assert.Equal(expected, packet);

        expected[flagsOffset] = expected[flagsOffset + 1] = expected[flagsOffset + 2] = 0;
        CameraStreamProtocol.ApplyQuality(packet, source, quality, extendedFlags: false);
        Assert.Equal(expected, packet);
    }

    [Fact]
    public void LegacyFallbackIsBoundedAndRearmedOnlyAfterExtendedMedia()
    {
        var compatibility = new StreamLoginCompatibility();
        Assert.True(compatibility.UseExtendedFlags);
        compatibility.ObserveAttempt(true, false, false);
        Assert.False(compatibility.UseExtendedFlags);
        compatibility.ObserveAttempt(true, false, false);
        Assert.True(compatibility.UseExtendedFlags);
        for (int i = 0; i < 10; i++)
        {
            compatibility.ObserveAttempt(true, false, false);
            Assert.True(compatibility.UseExtendedFlags);
        }
        compatibility.ObserveAttempt(true, true, false);
        compatibility.ObserveAttempt(true, false, false);
        Assert.False(compatibility.UseExtendedFlags);
    }

    [Fact]
    public void WorkingLegacyFormatSurvivesReconnectAndQualityChange()
    {
        var compatibility = new StreamLoginCompatibility();
        compatibility.ObserveAttempt(true, false, false);
        Assert.False(compatibility.UseExtendedFlags);
        compatibility.ObserveAttempt(true, true, true);
        compatibility.ObserveAttempt(true, false, true);
        compatibility.ObserveAttempt(false, false, false);
        compatibility.ObserveAttempt(true, false, false);
        Assert.False(compatibility.UseExtendedFlags);
    }

    [Fact]
    public void AuthenticationFailureAndDeliberateCancellationDoNotConsumeFallback()
    {
        var compatibility = new StreamLoginCompatibility();
        compatibility.ObserveAttempt(false, false, false);
        compatibility.ObserveAttempt(true, false, true);
        Assert.True(compatibility.UseExtendedFlags);
        compatibility.ObserveAttempt(true, false, false);
        compatibility.ObserveAttempt(false, false, false);
        compatibility.ObserveAttempt(true, false, true);
        Assert.False(compatibility.UseExtendedFlags);
    }

    [Fact]
    public void RtspDoesNotReusePreviousQualityParameterSets()
    {
        var server = new RtspServer(0, false, "", "");
        byte[] first = [0,0,0,1,0x67,0x42,0,0x1e,0,0,0,1,0x68,0x01,0,0,0,1,0x65,0x01];
        byte[] next = [0,0,0,1,0x67,0x64,0,0x28,0,0,0,1,0x68,0x02,0,0,0,1,0x65,0x02];
        server.PushVideo(new FrameData { Codec = VideoCodec.H264, RawType = 0, Payload = first });
        string old = server.Describe(false);
        Assert.Contains("sprop-parameter-sets=", old);
        server.ResetForQualityChange();
        Assert.True(server.QualityVideoPending);
        Assert.Throws<IOException>(() => server.Describe(false));
        Assert.Throws<IOException>(() => server.Describe(true));
        server.PushVideo(new FrameData { Codec = VideoCodec.H264, RawType = 0, Payload = next });
        Assert.False(server.QualityVideoPending);
        Assert.NotEqual(old, server.Describe(false));
        Assert.Contains(Convert.ToBase64String(new byte[] {0x67,0x64,0,0x28}), server.Describe(false));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task QualityApiRequiresAuthenticationAndExplicitChangeHeader(bool secure)
    {
        using var camera = new V380Client("127.0.0.1", 1, 1, "admin", "test", SourceStream.Lan, OutputMode.Rtsp, false);
        var server = new WebServer(0, 8554, camera, true, false, false, secure, "admin", "test");
        server.Start();
        try
        {
            using var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{server.BoundPort}") };
            http.DefaultRequestHeaders.Add("X-V380-Quality", "change");
            using var denied = await http.PostAsync("/api/quality/sd", null);
            Assert.Equal(secure ? HttpStatusCode.Unauthorized : HttpStatusCode.Forbidden, denied.StatusCode);
            Assert.Equal("hd", camera.GetQualityState().RequestedQuality);
            if (!secure) return;
            http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes("admin:test")));
            http.DefaultRequestHeaders.Remove("X-V380-Quality");
            using var missing = await http.PostAsync("/api/quality/sd", null);
            Assert.Equal(HttpStatusCode.BadRequest, missing.StatusCode);
            http.DefaultRequestHeaders.Add("X-V380-Quality", "change");
            using var invalid = await http.PostAsync("/api/quality/2", null);
            Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
            using var changed = await http.PostAsync("/api/quality/sd", null);
            Assert.Equal(HttpStatusCode.Accepted, changed.StatusCode);
            using var duplicate = await http.PostAsync("/api/quality/sd", null);
            Assert.Equal(HttpStatusCode.OK, duplicate.StatusCode);
            using var state = JsonDocument.Parse(await http.GetStringAsync("/api/quality"));
            Assert.Equal("sd", state.RootElement.GetProperty("requestedQuality").GetString());
            Assert.Equal(JsonValueKind.Null, state.RootElement.GetProperty("connectedQuality").ValueKind);
        }
        finally { server.Stop(); }
    }
}
