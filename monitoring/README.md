# Zabbix 7.4 / 8.0 monitoring for V380Decoder

This integration monitors the **camera's decoded media reception**, not only the Docker container or listening TCP port. It works with a V380Decoder build that includes the camera telemetry API, independently of the original camera's SNMP capabilities.

## Decoder requirements

Start one decoder instance per camera with `--output rtsp --enable-api --secure` and a reachable HTTP port. The `--secure` flag is required for metrics. Use the credentials configured with `--username` and `--password`.

Example for a single local decoder (substitute your camera settings):

```sh
./V380Decoder --id 12345678 --ip 192.168.20.50 --port 8800 \
  --username admin --password 'CAMERA_PASSWORD' \
  --output rtsp --enable-api --secure \
  --http-port 8080 --rtsp-port 8554 --camera-name "Entrance"
```

For Docker, publish/map the API's actual HTTP port, and use the decoder's reachable server address, **not** the camera IP, in the `{$V380.HOST}` macro. In a multi-camera deployment, assign each decoder instance a distinct HTTP port (and RTSP port, where relevant).

Test from the Zabbix server or proxy:

```sh
curl --fail --silent --show-error -u admin \
  http://DECODER_HOST:8080/api/metrics
```

Without `--secure`, the metrics endpoint returns HTTP 403. Without `--enable-api`, it is not registered. Basic authentication over ordinary HTTP is not encrypted; use HTTPS via a reverse proxy if traffic crosses untrusted networks, and restrict the HTTP port to monitoring/management systems.

## Install the Zabbix template

1. In Zabbix 7.4 or 8.0, go to **Data collection → Templates → Import**, and select [zabbix_7.4_v380decoder.yaml](zabbix_7.4_v380decoder.yaml).
2. Create one Zabbix host per decoder instance and link **V380 Decoder by HTTP**. **Do not add a host interface**: the HTTP agent resolves the decoder address from `{$V380.HOST}`. No Zabbix agent or SNMP is required.
3. Set `{$V380.HOST}` to the decoder server's reachable IP address or DNS name (for example `192.0.2.10`), and `{$V380.HTTP.PORT}` to the mapped API port (default `8080`). Set `{$V380.USER}` to the configured username and override `{$V380.PASSWORD}` on the **host level as Secret text**. The host macro can be shared at template level if all decoders run on one server. Do not save real credentials in the template.
4. If using an HTTPS reverse proxy, set `{$V380.SCHEME}` to `https`; adjust port as needed. The template verifies the HTTPS certificate and hostname and does not follow redirects. Use the final endpoint URL and a certificate trusted by the Zabbix server or proxy. The default polling interval macro is `{$V380.UPDATE.INTERVAL}=30s`; keep it at 30s or less for the default alert thresholds.
5. Check **Monitoring → Latest data**. The master item `v380.metrics.raw` performs one HTTP request and 122 API fields and one derived reconnect counter are collected via dependent items (124 items total including the master). The master rejects an invalid or unsupported metrics schema.

Upgrade the decoder before importing the newer template; older schema-1 builds lack the new camera-clock fields and those dependent items will be unsupported. Existing item keys and schema version remain unchanged.

The HTTP Agent item uses HTTP Basic authentication. The telemetry build also accepts HTTP Digest, but Basic is sufficient when `--secure` is enabled and HTTPS is used for untrusted transport.

## Measurements

One `GET /api/metrics` JSON object includes the following classes of values:

- **Identity:** camera ID and configured name; LAN/cloud mode; upstream address/port; discovered MAC, IP, subnet, gateway (when UDP discovery succeeds); protocol/device type and vendor identifiers from the authentication response.
- **Availability:** upstream connection state; whether streaming has started; fresh video and audio flags; elapsed time since the last packet and decoded frame; last authentication, stream start and error timestamps; process and current session uptime; authentication/login duration.
- **Video:** negotiated H.264/H.265 codec, resolution, header-reported FPS, measured 10-second FPS and decoded-payload bitrate, total decoded frames/bytes, keyframes and malformed video payloads, decryption mode/header size/validation score.
- **Audio:** input and output encoding (e.g. G.711 PCMA or IMA-ADPCM converted to PCMU; depends on the configured audio format), age since last decoded audio, 10-second audio frame/bitrate measurements, output frames/bytes and skipped audio frames.
- **Transport:** upstream packets/bytes (complete valid media fragment payloads plus their 12-byte headers, excluding handshake and partial fragments), rolling 10-second upstream bitrate and packet rate, invalid fragment headers, unknown protocol packets and receive errors.
- **RTSP:** all connected RTSP sessions, sessions actively playing, H.264 compatibility sessions, video/audio subscribers and clients using UDP.
- **RTCP:** number of tracks with a receiver report in the last 30 seconds and maximum reported interval packet loss, interarrival jitter and valid RTT across those tracks. Negative values (-1) mean no usable report or RTT; zero means a measured zero. These describe the decoder-to-viewer link, not the camera-to-decoder link. No per-client addresses or SSRCs are exported. No new automatic alerts.
- **Camera clock (experimental):** last-known mode (disabled/receipt/camera/compatibility), activations, fallbacks, automatic validation losses, trial rejections, elapsed/active time and active-time share, last fallback and rejection with measured relative deviations and limits, individual rejection categories (all observations and separate active-mode losses) and explicit active-mode reset counters. The denominator includes startup, reconnects and compatibility mode; -1 percent means disabled. An active clock mode does not imply fresh media, so check frame age/health alongside it. Audio cadence and non-increasing audio timestamp diagnostics include the sample count, decoded duration, source/receipt deltas and the prior signed 32-interval cadence balance in the existing last-loss and last-rejection strings. For AudioCadence, `observed_ms` is the updated cadence balance (a positive deficit above 200 ms); `cadence_scope=drift` indicates the separate cumulative deficit guard with bounded 200 ms surplus credit and includes its previous balance plus the current rolling-window balance. For NonIncreasing, it is the rejected source delta before any cadence update. Isolated repeated audio timestamps are allowed when decoded samples are available; repeated video timestamps and a second consecutive zero audio delta still reject. No raw camera timestamps or camera identifiers are in rejection diagnostics. For deeper field investigation, the decoder log also includes a bounded 32-observation `timing=audio-clock-history` line on validation losses and rate-limited trial rejections. This history is log-only; existing API fields and Zabbix item types remain unchanged. No new alerts; these metrics are intended for field investigation.
- **Recovery:** authentication attempts/failures, stream login failures, connection/stream starts, reconnect attempts and categorized last error.

Health flags are numeric: `stream_connected=1` means that the upstream stream has been started and its session has not yet ended; `video_healthy=1` and `audio_healthy=1` additionally require a respective decoded frame within the previous **15 seconds**. Health requires a frame in the current session; frame and packet ages track the last observation across reconnects and are **-1** if never observed. Video health is independent of RTSP viewer count.

The measured 10-second rates divide traffic in the last ten whole-second buckets by 10, including zero-traffic intervals. Bitrate describes decoded/received application payload, not physical link throughput, HTTP or RTP overhead. The video FPS from a frame header is nominal, not independently measured. Counters reset when the decoder process restarts.

## Alerts

Six template triggers detect missing HTTP metrics, an upstream connection down for 2 minutes, absent video for 2 minutes, a new authentication failure, at least 3 reconnect attempts within 5 minutes, and new video decode failures. The connection/video triggers require historical samples spanning the threshold, so a first unhealthy sample alone does not fire them. The video trigger requires an active upstream stream; when metrics become unavailable, the no-data trigger reports the monitoring outage instead of relying on stale samples. Reconnect increases are calculated between samples; counter decreases on restart are discarded. Reconnects include deliberate quality changes. Adjust trigger intervals to your environment. Audio is monitored but does **not** trigger an alert by default, since some cameras do not provide supported audio.

At the default 30-second interval, a host can produce up to roughly 357,120 item samples per day. Adjust polling interval together with trigger thresholds and history/trend retention for your deployment. Raw JSON is retained for one day.

## Limits

V380's current reverse-engineered protocol **does not expose reliable battery level, Wi-Fi signal, SD card wear/free space, camera-side CPU/memory load, precise firmware build, IR LED state, or motion-event count** through this decoder. These are deliberately not fabricated. `device_version` is a protocol/device version field from the camera's login reply, not a firmware version string. LAN discovery metadata can be blank in Docker/cloud mode.

The original `GET /api/status` behavior remains unchanged for compatibility. Use `GET /api/metrics` for Zabbix; a running HTTP server by itself is not proof of live video.

## Test

```sh
dotnet test --project tests/V380Decoder.Tests/V380Decoder.Tests.csproj --configuration Release
```

Tests include telemetry counter updates and security of the metrics endpoint. The monitoring workflow additionally validates all API field mappings against the C# snapshot definition, imports and re-imports the template into disposable Zabbix 7.4 and 8.0 installations (PostgreSQL 19.0), links it to a host and polls an authenticated HTTP fixture using the same schema. See `tests/monitoring`. Physical camera behavior and your own deployment/network configuration still need local verification.
