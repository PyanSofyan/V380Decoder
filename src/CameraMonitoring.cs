using System.Net;
using System.Net.NetworkInformation;

namespace V380Decoder.src;

// Process-local counters; a short lock keeps each camera snapshot internally consistent.
// Elapsed durations/rates use monotonic time. Unix timestamps are for display only.
internal sealed class CameraMonitoring
{
    private struct TrafficBucket
    {
        public long Second;
        public long VideoFrames, VideoBytes, UpstreamBytes, UpstreamPackets, AudioFrames, AudioBytes;
    }

    private readonly object gate = new();
    private readonly TrafficBucket[] traffic = new TrafficBucket[10];
    private readonly TimeProvider clock;
    private readonly long startedAt, startTimestamp;
    private string connectionState = "starting", lastError = "", audioCodec = "unknown", videoDecryptMode = "unknown";
    private int videoHeaderBytes, videoDecryptScore, deviceVersion, communicationVersion, deviceType, cameraType, vendorId;
    private bool connected, sessionVideo, sessionAudio;
    private long streamStartedMs;
    private long authDurationMs, streamLoginDurationMs, lastErrorAt, lastAuthSuccessAt, lastStreamStartAt;
    private long lastVideoMs = -1, lastAudioMs = -1, lastPacketMs = -1;
    private long lastVideoAt, lastAudioAt, lastPacketAt;
    private long connectionAttempts, authAttempts, authFailures, streamLoginFailures, streamStarts, reconnectAttempts;
    private long receiveErrors, invalidHeaders, unknownPackets, packetsReceived, networkBytesReceived;
    private long videoFrames, videoBytes, videoKeyframes, videoDecodeErrors, audioFrames, audioBytes, audioSkippedFrames;

    public CameraMonitoring(TimeProvider clock = null)
    {
        this.clock = clock ?? TimeProvider.System;
        startedAt = this.clock.GetUtcNow().ToUnixTimeSeconds();
        startTimestamp = this.clock.GetTimestamp();
        for (int i = 0; i < traffic.Length; i++) traffic[i].Second = -1;
    }

    private long NowMs => (long)clock.GetElapsedTime(startTimestamp).TotalMilliseconds;
    private long UnixNow => clock.GetUtcNow().ToUnixTimeSeconds();

    public void BeginConnection()
    {
        lock (gate)
        {
            if (connectionAttempts > 0) reconnectAttempts++;
            connectionAttempts++;
            authAttempts++;
            connected = sessionVideo = sessionAudio = false;
            connectionState = "authenticating";
        }
    }

    public void Authenticated(int version)
    {
        lock (gate)
        {
            deviceVersion = version;
            lastAuthSuccessAt = UnixNow;
            connectionState = "connecting";
        }
    }

    public void AuthenticationFailed(bool fatal)
    {
        lock (gate)
        {
            authFailures++;
            RecordError(fatal ? "authentication_rejected" : "authentication_failed");
            connectionState = fatal ? "authentication_rejected" : "reconnecting";
        }
    }

    public void StreamLoginFailed()
    {
        lock (gate) { streamLoginFailures++; RecordError("stream_login_failed"); }
    }

    public void SetDeviceIdentity(int deviceTypeValue, int cameraTypeValue, int vendorIdValue)
    {
        lock (gate) { deviceType = deviceTypeValue; cameraType = cameraTypeValue; vendorId = vendorIdValue; }
    }

    public void SetAuthDuration(long milliseconds) { lock (gate) authDurationMs = milliseconds; }
    public void SetStreamLoginDuration(long milliseconds) { lock (gate) streamLoginDurationMs = milliseconds; }
    public void SetCommunicationVersion(int version) { lock (gate) communicationVersion = version; }

    public void Streaming()
    {
        lock (gate)
        {
            streamStarts++;
            lastStreamStartAt = UnixNow;
            streamStartedMs = NowMs;
            connected = true;
            sessionVideo = sessionAudio = false;
            connectionState = "streaming";
        }
    }

    public void Disconnected()
    {
        lock (gate)
        {
            connected = sessionVideo = sessionAudio = false;
            if (connectionState != "authentication_rejected") connectionState = "reconnecting";
        }
    }

    public void Stopped()
    {
        lock (gate)
        {
            connected = sessionVideo = sessionAudio = false;
            if (connectionState != "authentication_rejected") connectionState = "stopped";
        }
    }

    public void ReceiveError()
    {
        lock (gate) { receiveErrors++; RecordError("receive_error"); }
    }

    public void InvalidHeader() { lock (gate) invalidHeaders++; }
    public void UnknownPacket() { lock (gate) unknownPackets++; }

    public void PacketReceived(int payloadSize)
    {
        lock (gate)
        {
            packetsReceived++;
            networkBytesReceived += 12L + payloadSize;
            lastPacketMs = NowMs;
            lastPacketAt = UnixNow;
            ref var bucket = ref Bucket(lastPacketMs);
            bucket.UpstreamPackets++;
            bucket.UpstreamBytes += 12L + payloadSize;
        }
    }

    public void VideoDecodeError()
    {
        lock (gate) { videoDecodeErrors++; RecordError("video_payload_invalid"); }
    }

    public void AudioSkipped() { lock (gate) audioSkippedFrames++; }

    public void VideoDecoded(int bytes, bool keyframe, string decryptMode, int headerBytes, int decryptScore)
    {
        lock (gate)
        {
            videoFrames++;
            videoBytes += bytes;
            if (keyframe) videoKeyframes++;
            lastVideoMs = NowMs;
            lastVideoAt = UnixNow;
            sessionVideo = connected;
            videoDecryptMode = decryptMode;
            videoHeaderBytes = headerBytes;
            videoDecryptScore = decryptScore;
            ref var bucket = ref Bucket(lastVideoMs);
            bucket.VideoFrames++;
            bucket.VideoBytes += bytes;
        }
    }

    public void AudioDecoded(int bytes, string codec)
    {
        lock (gate)
        {
            audioFrames++;
            audioBytes += bytes;
            lastAudioMs = NowMs;
            lastAudioAt = UnixNow;
            sessionAudio = connected;
            audioCodec = codec;
            ref var bucket = ref Bucket(lastAudioMs);
            bucket.AudioFrames++;
            bucket.AudioBytes += bytes;
        }
    }

    internal static string AudioCodecName(byte rawType, AudioOutputFormat format)
    {
        return (rawType, format) switch
        {
            (0x18, AudioOutputFormat.Native) => "AAC_ADTS",
            (0x18, AudioOutputFormat.Aac) => "AAC",
            (0x18, AudioOutputFormat.Pcma) => "AAC_to_PCMA",
            (0x18, AudioOutputFormat.Pcmu) => "AAC_to_PCMU",
            (0x18, AudioOutputFormat.Pcm) => "AAC_to_PCM",
            (0x18, AudioOutputFormat.L16) => "AAC_to_L16",
            (0x16, AudioOutputFormat.Native) => "IMA_ADPCM",
            (0x16, AudioOutputFormat.Pcma) => "IMA_ADPCM_to_PCMA",
            (0x16, AudioOutputFormat.Pcmu) => "IMA_ADPCM_to_PCMU",
            (0x16, AudioOutputFormat.Pcm) => "IMA_ADPCM_to_PCM",
            (0x16, AudioOutputFormat.L16) => "IMA_ADPCM_to_L16",
            (0x1A, AudioOutputFormat.Native or AudioOutputFormat.Pcma) => "G711_PCMA",
            (0x1A, AudioOutputFormat.Pcmu) => "G711_PCMA_to_PCMU",
            (0x1A, AudioOutputFormat.Pcm) => "G711_PCMA_to_PCM",
            (0x1A, AudioOutputFormat.L16) => "G711_PCMA_to_L16",
            _ => "unknown"
        };
    }

    private void RecordError(string category)
    {
        // Only fixed categories, never exception strings or credentials.
        lastError = category;
        lastErrorAt = UnixNow;
    }

    private ref TrafficBucket Bucket(long nowMs)
    {
        long second = nowMs / 1000;
        ref var bucket = ref traffic[(int)(second % traffic.Length)];
        if (bucket.Second != second) bucket = new TrafficBucket { Second = second };
        return ref bucket;
    }

    public CameraMetricsSnapshot Snapshot(string cameraId, string cameraName, string upstreamAddress,
        int upstreamPort, string source, VideoStreamInfo videoInfo, DeviceInfo device,
        RtspServer rtsp, int httpPort, int rtspPort)
    {
        // Do not hold the camera lock while collecting independent RTSP state.
        var clients = rtsp?.GetSubscriberMetrics() ?? default;
        var feedback = rtsp?.GetFeedbackMetrics() ?? RtcpFeedbackMetrics.Empty;
        var timing = rtsp?.MediaClock.GetCameraClockMetrics() ?? RtspCameraClockMetrics.Disabled;
        lock (gate)
        {
            long nowMs = NowMs, nowSecond = nowMs / 1000;
            long vf = 0, vb = 0, af = 0, ab = 0, nb = 0, np = 0;
            foreach (var bucket in traffic)
                if (bucket.Second >= 0 && bucket.Second >= nowSecond - 9 && bucket.Second <= nowSecond)
                {
                    vf += bucket.VideoFrames;
                    vb += bucket.VideoBytes;
                    af += bucket.AudioFrames;
                    ab += bucket.AudioBytes;
                    nb += bucket.UpstreamBytes;
                    np += bucket.UpstreamPackets;
                }

            long videoAge = AgeSeconds(nowMs, lastVideoMs);
            long audioAge = AgeSeconds(nowMs, lastAudioMs);
            long packetAge = AgeSeconds(nowMs, lastPacketMs);
            long sessionUptime = connected ? (nowMs - streamStartedMs) / 1000 : 0;

            return new CameraMetricsSnapshot
            {
                schema_version = 1,
                timestamp_unixtime = clock.GetUtcNow().ToUnixTimeSeconds(),
                camera_id = cameraId,
                camera_name = cameraName,
                source = source,
                upstream_address = SafeHost(upstreamAddress),
                upstream_port = upstreamPort,
                device_mac = SafeMac(device?.Mac),
                discovered_device_ip = SafeIp(device?.Ip),
                discovered_subnet = SafeIp(device?.Subnet),
                discovered_gateway = SafeIp(device?.Gateway),
                device_version = deviceVersion,
                communication_version = communicationVersion,
                device_type = deviceType,
                camera_type = cameraType,
                vendor_id = vendorId,
                last_auth_duration_ms = authDurationMs,
                last_stream_login_duration_ms = streamLoginDurationMs,
                process_uptime_seconds = nowMs / 1000,
                process_started_unixtime = startedAt,
                connection_state = connectionState,
                stream_connected = connected ? 1 : 0,
                video_healthy = connected && sessionVideo && videoAge >= 0 && nowMs - lastVideoMs <= 15000 ? 1 : 0,
                audio_healthy = connected && sessionAudio && audioAge >= 0 && nowMs - lastAudioMs <= 15000 ? 1 : 0,
                stream_uptime_seconds = sessionUptime,
                last_auth_success_unixtime = lastAuthSuccessAt,
                last_stream_start_unixtime = lastStreamStartAt,
                last_video_unixtime = lastVideoAt,
                last_audio_unixtime = lastAudioAt,
                last_packet_unixtime = lastPacketAt,
                video_frame_age_seconds = videoAge,
                audio_frame_age_seconds = audioAge,
                packet_age_seconds = packetAge,
                last_error = lastError,
                last_error_unixtime = lastErrorAt,
                connection_attempts_total = connectionAttempts,
                auth_attempts_total = authAttempts,
                auth_failures_total = authFailures,
                stream_login_failures_total = streamLoginFailures,
                stream_starts_total = streamStarts,
                reconnect_attempts_total = reconnectAttempts,
                receive_errors_total = receiveErrors,
                invalid_headers_total = invalidHeaders,
                unknown_packets_total = unknownPackets,
                packets_received_total = packetsReceived,
                network_bytes_received_total = networkBytesReceived,
                upstream_bitrate_bps_10s = nb * 8.0 / 10.0,
                upstream_packets_per_second_10s = np / 10.0,
                video_frames_total = videoFrames,
                video_bytes_total = videoBytes,
                video_keyframes_total = videoKeyframes,
                video_decode_errors_total = videoDecodeErrors,
                audio_frames_total = audioFrames,
                audio_bytes_total = audioBytes,
                audio_skipped_frames_total = audioSkippedFrames,
                video_codec = sessionVideo && videoInfo.Known ? videoInfo.Codec.ToString() : "unknown",
                video_width = sessionVideo && videoInfo.Known ? videoInfo.Width : 0,
                video_height = sessionVideo && videoInfo.Known ? videoInfo.Height : 0,
                video_reported_fps = sessionVideo && videoInfo.Known ? videoInfo.FrameRate : 0,
                video_measured_fps_10s = vf / 10.0,
                video_bitrate_bps_10s = vb * 8.0 / 10.0,
                audio_measured_fps_10s = af / 10.0,
                audio_bitrate_bps_10s = ab * 8.0 / 10.0,
                audio_codec = sessionAudio ? audioCodec : "unknown",
                video_decrypt_mode = sessionVideo ? videoDecryptMode : "unknown",
                video_header_bytes = sessionVideo ? videoHeaderBytes : 0,
                video_decrypt_score = sessionVideo ? videoDecryptScore : 0,
                rtsp_port = rtspPort,
                http_port = httpPort,
                rtsp_clients = clients.Total,
                rtsp_playing_clients = clients.Playing,
                rtsp_h264_compatibility_clients = clients.Compatibility,
                rtsp_video_subscribers = clients.Video,
                rtsp_audio_subscribers = clients.Audio,
                rtsp_udp_clients = clients.Udp,
                rtcp_reporting_tracks = feedback.Tracks,
                rtcp_max_loss_percent = feedback.LossPercent,
                rtcp_max_jitter_ms = feedback.JitterMs,
                rtcp_max_rtt_ms = feedback.RttMs,
                rtsp_camera_clock_mode = timing.Mode,
                rtsp_camera_clock_activations_total = timing.Activations,
                rtsp_camera_clock_fallbacks_total = timing.Fallbacks,
                rtsp_camera_clock_validation_losses_total = timing.ValidationLosses,
                rtsp_camera_clock_trial_rejections_total = timing.TrialRejections,
                rtsp_camera_clock_active_seconds = timing.ActiveSeconds,
                rtsp_camera_clock_elapsed_seconds = timing.ElapsedSeconds,
                rtsp_camera_clock_active_percent = timing.ActivePercent,
                rtsp_camera_clock_last_loss = timing.LastLoss,
                rtsp_camera_clock_last_rejection = timing.LastRejection,
                rtsp_camera_clock_rejected_missing_timestamp_total = timing.Count(CameraClockReason.MissingTimestamp),
                rtsp_camera_clock_rejected_zero_timestamp_total = timing.Count(CameraClockReason.ZeroTimestamp),
                rtsp_camera_clock_rejected_relative_range_total = timing.Count(CameraClockReason.RelativeRange),
                rtsp_camera_clock_rejected_non_increasing_total = timing.Count(CameraClockReason.NonIncreasing),
                rtsp_camera_clock_rejected_source_gap_total = timing.Count(CameraClockReason.SourceGap),
                rtsp_camera_clock_rejected_receipt_backwards_total = timing.Count(CameraClockReason.ReceiptBackwards),
                rtsp_camera_clock_rejected_receipt_gap_total = timing.Count(CameraClockReason.ReceiptGap),
                rtsp_camera_clock_rejected_other_track_stale_total = timing.Count(CameraClockReason.OtherTrackStale),
                rtsp_camera_clock_rejected_cross_track_skew_total = timing.Count(CameraClockReason.CrossTrackSkew),
                rtsp_camera_clock_rejected_audio_cadence_total = timing.Count(CameraClockReason.AudioCadence),
                rtsp_camera_clock_rejected_observation_timeout_total = timing.Count(CameraClockReason.ObservationTimeout),
                rtsp_camera_clock_rejected_mapped_negative_total = timing.Count(CameraClockReason.MappedNegative),
                rtsp_camera_clock_rejected_mapped_ahead_total = timing.Count(CameraClockReason.MappedAhead),
                rtsp_camera_clock_rejected_mapped_behind_total = timing.Count(CameraClockReason.MappedBehind),
                rtsp_camera_clock_loss_missing_timestamp_total = timing.LossCount(CameraClockReason.MissingTimestamp),
                rtsp_camera_clock_loss_zero_timestamp_total = timing.LossCount(CameraClockReason.ZeroTimestamp),
                rtsp_camera_clock_loss_relative_range_total = timing.LossCount(CameraClockReason.RelativeRange),
                rtsp_camera_clock_loss_non_increasing_total = timing.LossCount(CameraClockReason.NonIncreasing),
                rtsp_camera_clock_loss_source_gap_total = timing.LossCount(CameraClockReason.SourceGap),
                rtsp_camera_clock_loss_receipt_backwards_total = timing.LossCount(CameraClockReason.ReceiptBackwards),
                rtsp_camera_clock_loss_receipt_gap_total = timing.LossCount(CameraClockReason.ReceiptGap),
                rtsp_camera_clock_loss_other_track_stale_total = timing.LossCount(CameraClockReason.OtherTrackStale),
                rtsp_camera_clock_loss_cross_track_skew_total = timing.LossCount(CameraClockReason.CrossTrackSkew),
                rtsp_camera_clock_loss_audio_cadence_total = timing.LossCount(CameraClockReason.AudioCadence),
                rtsp_camera_clock_loss_observation_timeout_total = timing.LossCount(CameraClockReason.ObservationTimeout),
                rtsp_camera_clock_loss_mapped_negative_total = timing.LossCount(CameraClockReason.MappedNegative),
                rtsp_camera_clock_loss_mapped_ahead_total = timing.LossCount(CameraClockReason.MappedAhead),
                rtsp_camera_clock_loss_mapped_behind_total = timing.LossCount(CameraClockReason.MappedBehind),
                rtsp_camera_clock_reset_source_total = timing.Count(CameraClockReason.SourceReset),
                rtsp_camera_clock_reset_stream_disconnect_total = timing.Count(CameraClockReason.StreamDisconnect),
                rtsp_camera_clock_reset_quality_change_total = timing.Count(CameraClockReason.QualityChange),
                rtsp_camera_clock_reset_video_format_change_total = timing.Count(CameraClockReason.VideoFormatChange),
                rtsp_camera_clock_reset_compatibility_encoder_total = timing.Count(CameraClockReason.CompatibilityEncoder)
            };
        }
    }

    private static long AgeSeconds(long nowMs, long eventMs) =>
        eventMs < 0 ? -1 : (nowMs - eventMs) / 1000;

    private static string SafeIp(string value) =>
        IPAddress.TryParse(value, out var address) ? address.ToString() : "";

    private static string SafeHost(string value) =>
        Uri.CheckHostName(value) != UriHostNameType.Unknown ? value : "";

    private static string SafeMac(string value) =>
        PhysicalAddress.TryParse(value, out var address) && address.GetAddressBytes().Length == 6 ? value : "";
}

public sealed class CameraMetricsSnapshot
{
    public int schema_version { get; set; }
    public long timestamp_unixtime { get; set; }
    public string camera_id { get; set; }
    public string camera_name { get; set; }
    public string source { get; set; }
    public string upstream_address { get; set; }
    public int upstream_port { get; set; }
    public string device_mac { get; set; }
    public string discovered_device_ip { get; set; }
    public string discovered_subnet { get; set; }
    public string discovered_gateway { get; set; }
    public int device_version { get; set; }
    public int communication_version { get; set; }
    public int device_type { get; set; }
    public int camera_type { get; set; }
    public int vendor_id { get; set; }
    public long last_auth_duration_ms { get; set; }
    public long last_stream_login_duration_ms { get; set; }
    public long process_uptime_seconds { get; set; }
    public long process_started_unixtime { get; set; }
    public string connection_state { get; set; }
    public int stream_connected { get; set; }
    public int video_healthy { get; set; }
    public int audio_healthy { get; set; }
    public long stream_uptime_seconds { get; set; }
    public long last_auth_success_unixtime { get; set; }
    public long last_stream_start_unixtime { get; set; }
    public long last_video_unixtime { get; set; }
    public long last_audio_unixtime { get; set; }
    public long last_packet_unixtime { get; set; }
    public long video_frame_age_seconds { get; set; }
    public long audio_frame_age_seconds { get; set; }
    public long packet_age_seconds { get; set; }
    public string last_error { get; set; }
    public long last_error_unixtime { get; set; }
    public long connection_attempts_total { get; set; }
    public long auth_attempts_total { get; set; }
    public long auth_failures_total { get; set; }
    public long stream_login_failures_total { get; set; }
    public long stream_starts_total { get; set; }
    public long reconnect_attempts_total { get; set; }
    public long receive_errors_total { get; set; }
    public long invalid_headers_total { get; set; }
    public long unknown_packets_total { get; set; }
    public long packets_received_total { get; set; }
    public long network_bytes_received_total { get; set; }
    public double upstream_bitrate_bps_10s { get; set; }
    public double upstream_packets_per_second_10s { get; set; }
    public long video_frames_total { get; set; }
    public long video_bytes_total { get; set; }
    public long video_keyframes_total { get; set; }
    public long video_decode_errors_total { get; set; }
    public long audio_frames_total { get; set; }
    public long audio_bytes_total { get; set; }
    public long audio_skipped_frames_total { get; set; }
    public string video_codec { get; set; }
    public int video_width { get; set; }
    public int video_height { get; set; }
    public int video_reported_fps { get; set; }
    public double video_measured_fps_10s { get; set; }
    public double video_bitrate_bps_10s { get; set; }
    public double audio_measured_fps_10s { get; set; }
    public double audio_bitrate_bps_10s { get; set; }
    public string audio_codec { get; set; }
    public string video_decrypt_mode { get; set; }
    public int video_header_bytes { get; set; }
    public int video_decrypt_score { get; set; }
    public int rtsp_port { get; set; }
    public int http_port { get; set; }
    public int rtsp_clients { get; set; }
    public int rtsp_playing_clients { get; set; }
    public int rtsp_h264_compatibility_clients { get; set; }
    public int rtsp_video_subscribers { get; set; }
    public int rtsp_audio_subscribers { get; set; }
    public int rtsp_udp_clients { get; set; }
    public int rtcp_reporting_tracks { get; set; }
    public double rtcp_max_loss_percent { get; set; }
    public double rtcp_max_jitter_ms { get; set; }
    public double rtcp_max_rtt_ms { get; set; }
    public string rtsp_camera_clock_mode { get; set; }
    public long rtsp_camera_clock_activations_total { get; set; }
    public long rtsp_camera_clock_fallbacks_total { get; set; }
    public long rtsp_camera_clock_validation_losses_total { get; set; }
    public long rtsp_camera_clock_trial_rejections_total { get; set; }
    public double rtsp_camera_clock_active_seconds { get; set; }
    public double rtsp_camera_clock_elapsed_seconds { get; set; }
    public double rtsp_camera_clock_active_percent { get; set; }
    public string rtsp_camera_clock_last_loss { get; set; }
    public string rtsp_camera_clock_last_rejection { get; set; }
    public long rtsp_camera_clock_rejected_missing_timestamp_total { get; set; }
    public long rtsp_camera_clock_rejected_zero_timestamp_total { get; set; }
    public long rtsp_camera_clock_rejected_relative_range_total { get; set; }
    public long rtsp_camera_clock_rejected_non_increasing_total { get; set; }
    public long rtsp_camera_clock_rejected_source_gap_total { get; set; }
    public long rtsp_camera_clock_rejected_receipt_backwards_total { get; set; }
    public long rtsp_camera_clock_rejected_receipt_gap_total { get; set; }
    public long rtsp_camera_clock_rejected_other_track_stale_total { get; set; }
    public long rtsp_camera_clock_rejected_cross_track_skew_total { get; set; }
    public long rtsp_camera_clock_rejected_audio_cadence_total { get; set; }
    public long rtsp_camera_clock_rejected_observation_timeout_total { get; set; }
    public long rtsp_camera_clock_rejected_mapped_negative_total { get; set; }
    public long rtsp_camera_clock_rejected_mapped_ahead_total { get; set; }
    public long rtsp_camera_clock_rejected_mapped_behind_total { get; set; }
    public long rtsp_camera_clock_loss_missing_timestamp_total { get; set; }
    public long rtsp_camera_clock_loss_zero_timestamp_total { get; set; }
    public long rtsp_camera_clock_loss_relative_range_total { get; set; }
    public long rtsp_camera_clock_loss_non_increasing_total { get; set; }
    public long rtsp_camera_clock_loss_source_gap_total { get; set; }
    public long rtsp_camera_clock_loss_receipt_backwards_total { get; set; }
    public long rtsp_camera_clock_loss_receipt_gap_total { get; set; }
    public long rtsp_camera_clock_loss_other_track_stale_total { get; set; }
    public long rtsp_camera_clock_loss_cross_track_skew_total { get; set; }
    public long rtsp_camera_clock_loss_audio_cadence_total { get; set; }
    public long rtsp_camera_clock_loss_observation_timeout_total { get; set; }
    public long rtsp_camera_clock_loss_mapped_negative_total { get; set; }
    public long rtsp_camera_clock_loss_mapped_ahead_total { get; set; }
    public long rtsp_camera_clock_loss_mapped_behind_total { get; set; }
    public long rtsp_camera_clock_reset_source_total { get; set; }
    public long rtsp_camera_clock_reset_stream_disconnect_total { get; set; }
    public long rtsp_camera_clock_reset_quality_change_total { get; set; }
    public long rtsp_camera_clock_reset_video_format_change_total { get; set; }
    public long rtsp_camera_clock_reset_compatibility_encoder_total { get; set; }
}
