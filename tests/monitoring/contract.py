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
                  reconnect_attempts_total=10, connection_state="streaming")
    return values
