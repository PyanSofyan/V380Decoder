"""Generate representative metrics from the decoder's actual schema, not the template."""
import re
from pathlib import Path

ROOT = Path(__file__).resolve().parents[2]
TEMPLATE = ROOT / "monitoring/zabbix_7.4_v380decoder.yaml"
TEMPLATE_NAME = "V380 Decoder by HTTP"
MASTER = "v380.metrics.raw"
DELTA = "v380.reconnect_attempts_delta"
SIGNED = {"video_frame_age_seconds", "audio_frame_age_seconds", "packet_age_seconds", "video_decrypt_score"}


def fields():
    source = (ROOT / "src/CameraMonitoring.cs").read_text(encoding="utf-8")
    snapshot = source.split("public sealed class CameraMetricsSnapshot", 1)[1]
    result = dict((name, kind) for kind, name in re.findall(
        r"public (int|long|double|string) (\w+) \{ get; set; \}", snapshot))
    if not result:
        raise AssertionError("CameraMetricsSnapshot contract not found")
    return result


def fixture_values():
    types = fields()
    values = {name: {"string": "", "int": 7, "long": 11, "double": 12.5}[kind]
              for name, kind in types.items()}
    values.update(schema_version=1, camera_id="12345678", camera_name="CI camera",
                  source="LAN", upstream_address="192.0.2.1",
                  stream_connected=1, video_healthy=1, audio_healthy=0,
                  audio_codec="IMA_ADPCM_to_PCMU", video_codec="H264",
                  audio_frame_age_seconds=-1, video_decrypt_score=-7,
                  rtcp_reporting_tracks=2, rtcp_max_loss_percent=3.125,
                  rtcp_max_jitter_ms=12.5, rtcp_max_rtt_ms=-1,
                  rtsp_camera_clock_mode="camera", rtsp_camera_clock_activations_total=4,
                  rtsp_camera_clock_fallbacks_total=3, rtsp_camera_clock_validation_losses_total=2,
                  rtsp_camera_clock_trial_rejections_total=5, rtsp_camera_clock_active_seconds=70.5,
                  rtsp_camera_clock_elapsed_seconds=100, rtsp_camera_clock_active_percent=70.5,
                  rtsp_camera_clock_last_loss="reason=MappedAhead track=video observed_ms=112 limit_ms=100",
                  rtsp_camera_clock_last_rejection="reason=AudioCadence track=audio observed_ms=240 limit_ms=200",
                  reconnect_attempts_total=10, connection_state="streaming")
    for name in types:
        if name.startswith(("rtsp_camera_clock_rejected_", "rtsp_camera_clock_loss_", "rtsp_camera_clock_reset_")):
            values[name] = 0
    values.update(rtsp_camera_clock_rejected_mapped_ahead_total=2,
                  rtsp_camera_clock_loss_mapped_ahead_total=1,
                  rtsp_camera_clock_rejected_audio_cadence_total=5,
                  rtsp_camera_clock_loss_audio_cadence_total=1,
                  rtsp_camera_clock_reset_quality_change_total=1)
    return values
