using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using V380Decoder.src;
using Xunit;

namespace V380Decoder.Tests;

public class CameraMonitoringTests
{
    [Fact]
    public void MetricsReflectDecodedFramesAndConnectionState()
    {
        var metrics = new CameraMonitoring();
        var info = new VideoStreamInfo(VideoCodec.H265, 1920, 1080, 20);
        var before = metrics.Snapshot("123", "Yard", "192.168.1.10", 8800, "lan", info, null, null, 8080, 8554);
        Assert.Equal(0, before.stream_connected);
        Assert.Equal(-1, before.video_frame_age_seconds);
        Assert.Equal(0, before.video_healthy);
        Assert.Equal(0, before.rtcp_reporting_tracks);
        Assert.Equal(-1, before.rtcp_max_loss_percent);
        Assert.Equal(-1, before.rtcp_max_jitter_ms);
        Assert.Equal(-1, before.rtcp_max_rtt_ms);
        Assert.Equal("disabled", before.rtsp_camera_clock_mode);
        Assert.Equal(-1d, before.rtsp_camera_clock_active_percent);
        Assert.Equal("none", before.rtsp_camera_clock_last_loss);
        Assert.Equal(0, before.rtsp_camera_clock_fallbacks_total);

        metrics.BeginConnection();
        metrics.Authenticated(32);
        metrics.SetCommunicationVersion(21);
        metrics.Streaming();
        metrics.PacketReceived(2048);
        metrics.VideoDecoded(1024, true, "FullBlocks", 16, 50);
        metrics.VideoDecoded(512, false, "FullBlocks", 16, 50);
        metrics.AudioSkipped();
        metrics.AudioDecoded(505, "IMA_ADPCM_to_PCMA");
        metrics.InvalidHeader();
        metrics.UnknownPacket();

        var current = metrics.Snapshot("123", "Yard", "192.168.1.10", 8800, "lan", info, null, null, 8080, 8554);
        Assert.Equal(1, current.stream_connected);
        Assert.Equal(1, current.video_healthy);
        Assert.Equal(1, current.audio_healthy);
        Assert.Equal(32, current.device_version);
        Assert.Equal(21, current.communication_version);
        Assert.Equal(2, current.video_frames_total);
        Assert.Equal(1536, current.video_bytes_total);
        Assert.Equal(1, current.video_keyframes_total);
        Assert.Equal(1, current.audio_frames_total);
        Assert.Equal(505, current.audio_bytes_total);
        Assert.Equal(1, current.audio_skipped_frames_total);
        Assert.Equal(1, current.invalid_headers_total);
        Assert.Equal(1, current.unknown_packets_total);
        Assert.Equal(1, current.packets_received_total);
        Assert.Equal(2060, current.network_bytes_received_total);
        Assert.Equal("H265", current.video_codec);
        Assert.Equal(1920, current.video_width);
        Assert.Equal(1080, current.video_height);
        Assert.Equal(20, current.video_reported_fps);
        Assert.Equal("FullBlocks", current.video_decrypt_mode);
        Assert.Equal("IMA_ADPCM_to_PCMA", current.audio_codec);
        Assert.Equal(0.2, current.video_measured_fps_10s);
        Assert.Equal(0, current.video_decode_errors_total);

        metrics.Disconnected();
        var disconnected = metrics.Snapshot("123", "Yard", "192.168.1.10", 8800, "lan", info, null, null, 8080, 8554);
        Assert.Equal(0, disconnected.stream_connected);
        Assert.Equal(0, disconnected.video_healthy);
        Assert.Equal(0, disconnected.stream_uptime_seconds);
        Assert.Equal("unknown", disconnected.video_codec);
        Assert.Equal("unknown", disconnected.audio_codec);
    }

    [Fact]
    public void RejectedAuthenticationIsObservableWithoutExposingCredentials()
    {
        var metrics = new CameraMonitoring();
        metrics.BeginConnection();
        metrics.AuthenticationFailed(true);
        metrics.Disconnected();
        metrics.Stopped();
        var result = metrics.Snapshot("123", "Entry", "192.168.1.10", 8800,
            "lan", new VideoStreamInfo(VideoCodec.H264, 1280, 720, 12, false),
            null, null, 8080, 8554);
        Assert.Equal("authentication_rejected", result.connection_state);
        Assert.Equal("authentication_rejected", result.last_error);
        Assert.Equal(1, result.auth_failures_total);
        Assert.Equal(0, result.video_width);
        Assert.Equal(-1, result.audio_frame_age_seconds);
    }

    [Fact]
    public async Task MetricsEndpointUsesExistingSecureAuthentication()
    {
        using var client = new V380Client("127.0.0.1", 8800, 123u, "admin", "secret",
            SourceStream.Lan, OutputMode.Rtsp, false);
        var server = new WebServer(0, 8554, client, true, false, false, true, "admin", "secret");
        server.Start();
        try
        {
            using var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{server.BoundPort}") };
            using var unauthorized = await http.GetAsync("/api/metrics");
            Assert.Equal(HttpStatusCode.Unauthorized, unauthorized.StatusCode);

            string challenge = unauthorized.Headers.WwwAuthenticate.Single(h => h.Scheme == "Digest").ToString();
            using var digest = new HttpRequestMessage(HttpMethod.Get, "/api/metrics");
            digest.Headers.TryAddWithoutValidation("Authorization", OnvifCompatibilityTests.Digest(challenge, "GET", "/api/metrics", password: "secret"));
            using var digestResult = await http.SendAsync(digest);
            Assert.Equal(HttpStatusCode.OK, digestResult.StatusCode);

            http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic",
                Convert.ToBase64String(Encoding.UTF8.GetBytes("admin:wrong")));
            using var wrong = await http.GetAsync("/api/metrics");
            Assert.Equal(HttpStatusCode.Unauthorized, wrong.StatusCode);

            http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
                "Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes("admin:secret")));
            using var authorized = await http.GetAsync("/api/metrics");
            Assert.Equal(HttpStatusCode.OK, authorized.StatusCode);
            Assert.True(authorized.Headers.CacheControl?.NoStore == true);
            string body = await authorized.Content.ReadAsStringAsync();
            Assert.DoesNotContain("secret", body);
            using var json = JsonDocument.Parse(body);
            Assert.Equal(122, json.RootElement.EnumerateObject().Count());
            // Camera-clock telemetry is additive and uses the existing authenticated endpoint.
            Assert.Equal(0, json.RootElement.GetProperty("rtsp_camera_clock_activations_total").GetInt64());
            Assert.Equal(0, json.RootElement.GetProperty("rtsp_camera_clock_validation_losses_total").GetInt64());
            Assert.Equal("none", json.RootElement.GetProperty("rtsp_camera_clock_last_loss").GetString());
            Assert.Equal("none", json.RootElement.GetProperty("rtsp_camera_clock_last_rejection").GetString());
            Assert.Equal("123", json.RootElement.GetProperty("camera_id").GetString());
            Assert.Equal(0, json.RootElement.GetProperty("stream_connected").GetInt32());
            Assert.Equal(-1, json.RootElement.GetProperty("video_frame_age_seconds").GetInt64());
            Assert.False(json.RootElement.TryGetProperty("password", out _));

            using var status = await http.GetAsync("/api/status");
            Assert.Equal(HttpStatusCode.OK, status.StatusCode);
        }
        finally { server.Stop(); }
    }

    [Theory]
    [InlineData(true, false, HttpStatusCode.Forbidden)]
    [InlineData(false, false, HttpStatusCode.NotFound)]
    [InlineData(false, true, HttpStatusCode.NotFound)]
    public async Task MetricsRequireEnabledApiAndSecureMode(bool enabled, bool secure, HttpStatusCode expected)
    {
        using var client = new V380Client("127.0.0.1", 8800, 123, "admin", "secret",
            SourceStream.Lan, OutputMode.Rtsp, false);
        var server = new WebServer(0, 8554, client, enabled, false, false, secure, "admin", "secret");
        server.Start();
        try
        {
            using var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{server.BoundPort}") };
            using var response = await http.GetAsync("/api/metrics");
            Assert.Equal(expected, response.StatusCode);
            using var status = await http.GetAsync("/api/status");
            Assert.Equal(enabled ? HttpStatusCode.OK : HttpStatusCode.NotFound, status.StatusCode);
        }
        finally { server.Stop(); }
    }

    private sealed class ManualClock : TimeProvider
    {
        private long ticks;
        private DateTimeOffset wall = DateTimeOffset.FromUnixTimeSeconds(1234567890);
        public override long TimestampFrequency => 1000;
        public override long GetTimestamp() => ticks;
        public override DateTimeOffset GetUtcNow() => wall;
        public void Advance(long ms) { ticks += ms; wall = wall.AddMilliseconds(ms); }
        public void ShiftWall(TimeSpan delta) => wall += delta;
    }

    private static CameraMetricsSnapshot Read(CameraMonitoring monitoring) =>
        monitoring.Snapshot("1", "Test", "127.0.0.1", 8800, "lan",
            new VideoStreamInfo(VideoCodec.H264, 640, 480, 15), null, null, 8080, 8554);

    [Fact]
    public void RollingRatesAndAgesUseMonotonicTimeEvenWhenWallClockJumps()
    {
        var clock = new ManualClock();
        var m = new CameraMonitoring(clock);
        m.BeginConnection();
        m.Streaming();
        m.PacketReceived(1000);
        m.VideoDecoded(1000, true, "FullBlocks", 16, 50);
        m.AudioDecoded(250, "G711_PCMA");
        Assert.Equal(0, Read(m).video_frame_age_seconds);
        Assert.Equal(800, Read(m).video_bitrate_bps_10s);
        Assert.Equal(809.6, Read(m).upstream_bitrate_bps_10s, 6);
        Assert.Equal(200, Read(m).audio_bitrate_bps_10s);
        clock.Advance(9000);
        clock.ShiftWall(TimeSpan.FromDays(-5));
        Assert.Equal(9, Read(m).video_frame_age_seconds);
        Assert.Equal(9, Read(m).stream_uptime_seconds);
        Assert.Equal(800, Read(m).video_bitrate_bps_10s);
        clock.Advance(1000);
        clock.ShiftWall(TimeSpan.FromDays(10));
        Assert.Equal(0, Read(m).video_bitrate_bps_10s);
        Assert.Equal(1, Read(m).video_frames_total);
        Assert.Equal(1, Read(m).video_healthy);
        clock.Advance(5001);
        Assert.Equal(0, Read(m).video_healthy);
        Assert.Equal(0, Read(m).audio_healthy);
    }

    [Fact]
    public void NewSessionDoesNotInheritPreviousMediaHealthOrCodec()
    {
        var clock = new ManualClock();
        var m = new CameraMonitoring(clock);
        m.BeginConnection();
        m.Streaming();
        m.VideoDecoded(50, true, "FullBlocks", 16, 50);
        m.AudioDecoded(40, "G711_PCMA");
        m.Disconnected();
        clock.Advance(2000);
        m.BeginConnection();
        m.Streaming();
        var next = Read(m);
        Assert.Equal(1, next.stream_connected);
        Assert.Equal(0, next.video_healthy);
        Assert.Equal(0, next.audio_healthy);
        Assert.Equal(2, next.video_frame_age_seconds);
        Assert.Equal(1, next.reconnect_attempts_total);
        Assert.Equal(2, next.connection_attempts_total);
        Assert.Equal(2, next.stream_starts_total);
        Assert.Equal(1, next.video_frames_total);
        Assert.Equal("unknown", next.video_codec);
        m.VideoDecoded(60, true, "FullBlocks", 16, 55);
        Assert.Equal(1, Read(m).video_healthy);
        Assert.Equal(0, Read(m).audio_healthy);
        Assert.Equal(110, Read(m).video_bytes_total);
    }

    [Fact]
    public void SnapshotCountersRemainConsistentDuringConcurrentReads()
    {
        var m = new CameraMonitoring();
        m.BeginConnection();
        m.Streaming();
        Parallel.Invoke(() => Parallel.For(0, 1000, _ => m.VideoDecoded(100, true, "FullBlocks", 16, 20)),
            () =>
            {
                for (int i = 0; i < 1000; i++)
                {
                    var snap = Read(m);
                    Assert.Equal(snap.video_frames_total * 100, snap.video_bytes_total);
                    Assert.Equal(snap.video_frames_total, snap.video_keyframes_total);
                }
            });
        Assert.Equal(1000, Read(m).video_frames_total);
    }

    [Fact]
    public void MalformedNetworkIdentifiersAreNotExposed()
    {
        var m = new CameraMonitoring();
        var snapshot = m.Snapshot("1", "Test", "rtsp://user:secret@camera", 8800, "lan",
            new VideoStreamInfo(VideoCodec.H264, 640, 480, 15),
            new DeviceInfo { Mac = "secret", Ip = "secret", Subnet = "255.255.255.0", Gateway = "192.168.1.1" },
            null, 8080, 8554);
        Assert.Equal("", snapshot.upstream_address);
        Assert.Equal("", snapshot.device_mac);
        Assert.Equal("", snapshot.discovered_device_ip);
        Assert.Equal("255.255.255.0", snapshot.discovered_subnet);
        Assert.Equal("192.168.1.1", snapshot.discovered_gateway);
    }

    [Theory]
    [InlineData(0x16, AudioOutputFormat.Pcma, "IMA_ADPCM_to_PCMA")]
    [InlineData(0x16, AudioOutputFormat.Pcmu, "IMA_ADPCM_to_PCMU")]
    [InlineData(0x16, AudioOutputFormat.Pcm, "IMA_ADPCM_to_PCM")]
    [InlineData(0x16, AudioOutputFormat.L16, "IMA_ADPCM_to_L16")]
    [InlineData(0x16, AudioOutputFormat.Native, "IMA_ADPCM")]
    [InlineData(0x1A, AudioOutputFormat.Native, "G711_PCMA")]
    [InlineData(0x1A, AudioOutputFormat.Pcma, "G711_PCMA")]
    [InlineData(0x1A, AudioOutputFormat.Pcmu, "G711_PCMA_to_PCMU")]
    [InlineData(0x1A, AudioOutputFormat.Pcm, "G711_PCMA_to_PCM")]
    [InlineData(0x1A, AudioOutputFormat.L16, "G711_PCMA_to_L16")]
    public void AudioMetricIdentifiesActualInputAndOutput(int rawType, AudioOutputFormat format, string expected) =>
        Assert.Equal(expected, CameraMonitoring.AudioCodecName((byte)rawType, format));
}
