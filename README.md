# V380 Decoder

Extract video and audio from encrypted V380 camera. Newer V380 cameras use encryption for video and audio streams. This project is the result of reverse engineering the V380 Pro APK to discover the decryption methods.

This is a port of [prsyahmi/v380](https://github.com/prsyahmi/v380) with significant enhancements:
- ✅ Audio and video decryption
- ✅ RTSP server output
- ✅ ONVIF support
- ✅ Web UI and REST API for camera control
- ✅ Snapshot API
- ✅ Cloud relay streaming support
- ✅ H.265/HEVC streams (`0x28` keyframes and `0x29` inter frames)
- Experimental native MJPEG input (`0x09`): validated JPEG frames (including protocol encryption and trailing fragment padding), direct snapshots/web preview, native RTP/JPEG when representable and on-demand H.264 RTSP (see #27; physical camera confirmation pending)
- ✅ Automatic media decryption layout detection for protocol versions 20/21

## Media streaming compatibility

The decoder includes an
encrypted HEVC/cloud-stream decoder, automatic 16/20-byte header detection,
and protocol 20/21 decryption selection. H.265 RTP payload type 97 matches
its SDP description; legacy H.264 uses payload type 96.

RTSP uses increasing video/audio clocks even when camera timestamps repeat
or go backwards. Video uses the frame header rate when valid, otherwise
12 fps. MJPEG decoding uses an ordered, bounded background queue so FFmpeg
backpressure cannot block camera reception; after overflow it resumes at
a keyframe.

Run the decryption, SDP, RTP transport, and snapshot, FFmpeg and color regression tests:

```bash
dotnet test --project tests/V380Decoder.Tests/V380Decoder.Tests.csproj --configuration Release
```

## Camera reconnection

Some cameras return a short stream-login (401) reply instead of all 412
bytes (see #14). After at least eight bytes have arrived, the decoder
allows a 300 ms idle interval for additional TCP fragments, within a
five-second overall deadline. Full replies return immediately; fixed
authentication replies still require all 256 bytes. Negative stream-login
results are rejected, and the response length is logged without exposing
credentials or tickets. A failed or cancelled login closes the socket;
start and control commands are permitted only after successful login
and stream start, respectively.

When a media connection fails, the decoder closes the old session and
obtains a fresh authentication ticket. Unproductive attempts retry after
2, 4, 8, 16 and up to 30 seconds; after 100 valid frames for the requested
output mode the next retry waits one second. Connection, reply, media read
and backoff waits observe cancellation. Reauthentication normally uses the same
relay in cloud mode; bounded relay rediscovery can recover from media silence
or repeated short sessions (see #22 and Cloud Streaming below).

After command `303`, the decoder sends the independent `MediaStart` request
(`0x2101`) on both LAN and cloud: `0x1001` for RTSP/audio or `0x1000` for
video-only output (#27). Periodic fragment acknowledgements (`0x138D`) are
enabled on cloud connections and remain enabled on LAN for device version 31
with media protocol 20 (#24). Camera compatibility still depends on the
firmware; additional physical-camera testing is welcome.

## Audio compatibility

Legacy `0x1A` G.711 A-law (PCMA) audio is preserved. For `0x16` audio,
the decoder accepts complete 256-byte mono IMA/DVI ADPCM blocks at 8 kHz,
detects the 16/18/20-byte transport header before decryption, and converts
each block to 505 samples for RTSP. FFmpeg is not needed for G.711 or IMA audio.
Experimental `0x18` AAC-LC support accepts complete ADTS access units at
8 kHz mono (one raw data block per ADTS frame). Both clear and partially
AES-encrypted payloads are validated before decoding; unsupported AAC profiles,
sample rates, channel layouts and partial ADTS frames are rejected. Native
ADTS stdout does not need FFmpeg. For the normalized formats, a bounded,
persistent FFmpeg decoder converts AAC to PCM for the existing audio pipeline.
A missing or failed decoder mutes AAC without interrupting video; buffered
audio is discarded on discontinuity or overload (at most 16 outstanding AAC access units, about 2 seconds). Physical camera confirmation
of this experimental AAC layout is still pending.

The decoder requires two distinct, consecutive, unambiguous frames with the
same layout; duplicate identities do not confirm a format. Invalid blocks,
ambiguous plaintext/ciphertext, fragment discontinuities and reconnects
reset detection. Unsupported data is muted, with a rate-limited diagnostic.
Audio frames are limited to 256 KiB of media plus the transport header.
Video-only output skips audio processing. RTSP sends audio only when its
track has been set up by the client.

Select the encoding once with `--audio-format pcma|pcmu|pcm|aac|native`.
The active output mode determines its representation; all normalized formats
are 8 kHz mono.

| Format | `--output audio` (raw stdout) | `--output rtsp` (SDP/RTP) |
|---|---|---|
| `pcma` (default) | G.711 A-law | PCMA, PT 8, 64 kbit/s |
| `pcmu` | G.711 μ-law | PCMU, PT 0, 64 kbit/s |
| `pcm` | Signed 16-bit little-endian PCM | L16 (signed 16-bit big-endian), PT 98, 128 kbit/s |
| `aac` | Validated AAC-LC ADTS only | MPEG4-GENERIC, PT 99 (RFC 3640 AAC-hbr) |
| `native` | Decrypted PCMA for 0x1A, validated raw 256-byte IMA blocks for 0x16, or ADTS AAC-LC for 0x18 | Not supported |

For example, pipe PCM to `ffplay -f s16le -ar 8000 -ac 1 -i pipe:0`.
Native output has no container header or codec signaling; inspect the
startup audio diagnostic and use a decoder appropriate to the format.
If the camera changes codec, native output refuses to mix codecs in
the same stdout stream. The default PCMA normalizes supported codecs; callers
that previously consumed raw 0x16 data can explicitly select native.
ONVIF Media1 announces PCMA and PCMU as G711; SDP distinguishes them.
Opt in to `--audio-format aac` for cameras providing the validated 8 kHz mono
AAC-LC ADTS (`0x18`) layout. Native AAC RTSP strips ADTS headers (including any
single-block CRC field), carries complete or fragmented raw access units using
RFC 3640 AAC-hbr, and advances the RTP clock by 1024 samples per access unit.
No FFmpeg process is needed for audio in this mode. Explicit `aac` also emits
ADTS on stdout, whereas `native` accepts whichever supported source codec is
first confirmed. Non-AAC input in explicit AAC mode is muted with a rate-limited
diagnostic; video continues and the advertised codec never silently changes.
Use the default PCMA for mixed camera types and older video recorders.
ONVIF Media1 reports AAC, Media2 reports MPEG4-GENERIC; the reported bitrate is
an estimate from validated compressed access units, 0 until known (not an
encoder setting). Native AAC is experimental and needs physical camera/client
validation.

PCM/L16 is supported for standalone RTSP, not ONVIF; enabling ONVIF
with PCM RTSP is rejected. Legacy PCMA audio passes through in PCMA mode
and is converted for PCMU or PCM. Native IMA WAV blocks are not RTP DVI4 packets.

RTP video and audio share a monotonic server time reference (90 kHz video,
8 kHz audio), with independently randomized timestamp origins. Video timing
uses frame receipt times; audio uses exact sample counts and re-anchors
forward after a significant arrival gap (over 200 ms) or source reconnect.
Native AAC access units advance by 1024 samples; AAC converted by FFmpeg
retains the input access-unit timing. The server sends compound RTCP Sender
Reports with SDES CNAME for active tracks, over the negotiated TCP control
channels or UDP RTCP ports, including during media gaps. Receiver Reports
on those negotiated channels/ports provide loss, jitter and RTT estimates
for recent client tracks; silence or malformed feedback does not affect RTP.
A BYE from the receiver SSRC previously identified by a matching report
ends only that track until a new SETUP. Metrics are exposed through
`/api/metrics` and the Zabbix template; missing feedback is not treated as
zero loss and no adaptive bitrate or retransmission is enabled.

Receipt-time synchronization remains the default. For experimental
source-clock timing, set the environment variable
`V380_RTSP_CAMERA_CLOCK=1` (for Docker, add `-e V380_RTSP_CAMERA_CLOCK=1`).
Five authorized LAN/WAN capture files show the 64-bit little-endian header
field at bytes 8–15 advancing approximately 1,000 units per second in
H.264/H.265 and IMA audio (0x16), with a common relative A/V epoch. This
supports a millisecond interpretation, not a verified sensor capture instant
or an absolute UTC clock. AAC, legacy PCMA and JPEG were not validated.

With the experimental mode enabled, the bridge starts with receipt timing
and uses the candidate clock only after both native video and IMA audio
have at least ten observations spanning at least two seconds, with bounded
rate, decoded-audio cadence, and cross-track offset error. Video timestamps
must be strictly increasing. Audio with decoded samples permits one isolated
zero delta, not a second consecutive zero delta or a backward timestamp.
The audio cadence check compares decoded duration with source elapsed time
over the most recent 32 measured intervals, retaining signed time surplus
only until it leaves the window. A separate cumulative signed balance,
with surplus capped at 200 ms, detects small sustained deficits that could
otherwise be hidden by a short window. A positive deficit above 200 ms
in either check rejects the clock; genuine gaps remain supported.
An incomplete startup window can recover from a burst, but the limit is
enforced once the window is full,
before the clock can be confirmed, and throughout active timing.
Implausible jumps, stalled or backward timestamps, repeated video timestamps,
missing/unsupported timestamps, stale tracks, source reconnects, and
quality/codec changes reset validation. It also
falls back whenever the H.264 compatibility encoder is active, because
converted video does not retain source timing. The log reports
`timing=validated-camera-ms` or `timing=receipt` on transitions.
Validation-loss lines include the precise reason, track, measured relative
deviation (`observed_ms`) and applicable bound (`limit_ms`) when available.
For audio cadence failures and non-increasing audio timestamps, diagnostics
also include decoded `audio_samples`, `audio_duration_ms`, the relative
`source_delta_ms` and `receipt_delta_ms`, and `audio_lead_before_ms`.
For `AudioCadence`, `observed_ms` is the signed rolling-window balance
after the current block (positive when decoded duration exceeds source
elapsed time); `audio_lead_before_ms` is the previous rolling balance.
If only the cumulative guard fails, `cadence_scope=drift` identifies the
cumulative value in `observed_ms` and includes `window_balance_ms` and
`drift_before_ms` for context. For `NonIncreasing`, `observed_ms` is the rejected source timestamp delta,
and cadence is not updated. The audio cadence limit and initial
source/receipt rate error limit remain separate constants, both 200 ms.
Trial-rejection logs are rate-limited to one per 15 seconds, but all rejected
observations are counted. Each automatic validation-loss or logged trial
rejection also emits a single `timing=audio-clock-history` line when audio
observations are available. It contains at most the last 32 decoded audio
blocks, oldest first, as semicolon-separated rows with the column names
provided in the line. Source and receipt deltas are relative to the preceding
observed audio block, even across automatic validation resets. The lead fields
are the signed balances of the cadence window before and after the current
observation, including expiration of its oldest interval at capacity; `na` marks
an unavailable delta or a cadence calculation that was not performed. The
mode before processing and the result (rejection reason or `None`) identify
which observations were accepted, rejected, or part of a validation trial.
The diagnostic ring is cleared on explicit source resets and is populated
only while the experimental clock is being evaluated. It does not retain
audio payloads or add playback buffering. The authenticated metrics API and Zabbix template
expose mode, cumulative active/elapsed time, active share, activations,
fallbacks, validation losses, trial rejections, last reasons and per-reason
counters. The diagnostic instrumentation and rolling cadence check do not
change RTP timestamp generation or add a media buffer. See
[monitoring/README.md](monitoring/README.md).
RTP clocks never move backwards; audio still advances by the exact sample
count, leaving gaps after significant losses. RTCP retains the same
monotonic server NTP/RTP reference, not the camera's wall clock.

No audio resampling, gap concealment or additional video buffering is
introduced. The experimental mode still needs real camera/NVR A/V
synchronization and long-duration drift measurements before becoming
the default.


## Tested Cameras

H.264 device-version-31 cameras and encrypted H.265 device-version-32
cloud streams are supported. V380 is a protocol family rather than one fixed
camera format, so logs from additional models are welcome.

**Camera 1:**
- Software: `AppEV2W_VA3_V2.5.9.5_20231211`
- Firmware: `Hw_AWT3710D_XHR_V1.0_WF_20230519`

**Camera 2:**
- Software: `AppEV2W_VA3_V1.3.7.0_20231211`
- Firmware: `Hw_AWT3610E_XHR_E_V1.0_WF_20230607`

The following additional software/firmware combinations were tested by [AspirantDrago](https://github.com/AspirantDrago):

**Camera 3:**
- Software: `AppV380E12_V2.6.8.8_20210820`
- Firmware: `HwV380E12_WF6_AKPTZ_3610S2_D_20180628`

**Camera 4:**
- Software: `AppV380E31_V1.1.3.5_20211122`
- Firmware: `HwV380E31_WF6_PTZ_WIFI_20201218`

**Camera 5:**
- Software: `AppEV3L_VG2_V1.0.5.2_20250102`
- Firmware: `Hw_HsAkQQWL_4G_QQ_20240412`

## Requirements

- .NET 10 SDK (for building from source)
- FFmpeg (included in release archives and Docker; required for H.264/H.265 snapshots, MJPEG and HEVC-to-H.264 compatibility; required for AAC conversion to PCM/G.711; optional for native H.264/H.265 RTSP and G.711/IMA/native AAC audio)

## Command Line Arguments

| Argument | Default | Required | Description |
|----------|---------|----------|-------------|
| `--id` | - | ✅ Yes | Camera device ID |
| `--username` | `admin` | ✅ Yes | Camera username |
| `--password` | - | ✅ Yes | Camera password |
| `--ip` | - | ⚠️ If LAN | Camera IP address (required for LAN source) |
| `--port` | `8800` | No | Camera port |
| `--source` | `lan` | No | Connection source: `lan` or `cloud` |
| `--relay-refresh-minutes` | `5` | No | Cloud relay rediscovery interval/cooldown; `0` disables |
| `--output` | `rtsp` | No | Output mode: `video`, `audio`, or `rtsp` |
| `--quality` | `hd` | No | Requested camera quality: `sd` (0) or `hd` (1) |
| `--audio-format` | `pcma` | No | Audio encoding: `pcma`, `pcmu`, `pcm`, `aac` (native AAC), or `native` (stdout only); PCM RTSP requires ONVIF disabled |
| `--onvif-url` | - | No | Externally reachable ONVIF HTTP base URL |
| `--rtsp-url` | - | No | Externally reachable RTSP stream URI |
| `--enable-onvif` | `false` | No | Enable ONVIF server (requires `output=rtsp`) |
| `--enable-api` | `false` | No | Enable Web UI and REST API |
| `--enable-mjpeg` | `false` | No | Enable standalone MJPEG endpoint (on demand) |
| `--ffmpeg-path` | bundled/system | No | Explicit FFmpeg executable path (also `V380_FFMPEG_PATH`) |
| `--rtsp-port` | `8554` | No | RTSP server port |
| `--http-port` | `8080` | No | Web server port (for ONVIF/API) |
| `--camera-name` | `V380` | No | Advertised camera name (ONVIF discovery, profiles and RTSP SDP) |
| `--secure` | `false` | No | Enable authentication for ONVIF, RTSP and API. Uses the same username and password as the V380 camera |
| `--debug` | `false` | No | Enable debug logging |
| `--discover` | `false` | No | Discover camera |
| `--help` | `false` | No | Print help |

## Usage Examples

Download Latest [Release](https://github.com/PyanSofyan/V380decoder/releases/latest)

### Find Camera Device
```bash
./V380Decoder --discover
```
### Video Output (pipe to FFplay)
```bash
# H.264 camera
./V380Decoder --id 12345678 --username admin --password password --ip 192.168.1.2 --output video | ffplay -f h264 -i pipe:0

# H.265 camera
./V380Decoder --id 12345678 --username admin --password password --source cloud --output video | ffplay -f hevc -i pipe:0
```

### Audio Output (pipe to FFplay)
```bash
./V380Decoder --id 12345678 --username admin --password password --ip 192.168.1.2 --output audio | ffplay -f alaw -ar 8000 -ac 1 -i pipe:0
```

### RTSP Server
```bash
# Default (RTSP mode)
./V380Decoder --id 12345678 --username admin --password password --ip 192.168.1.2

# Or explicitly specify
./V380Decoder --id 12345678 --username admin --password password --ip 192.168.1.2 --output rtsp
```

**Access stream:**
```
rtsp://192.168.1.3:8554/live
```

Each playing RTSP client has an independent bounded media queue and sender.
A slow or disconnected TCP/UDP client cannot block camera reception, another
subscriber, or the shared H.264 compatibility encoder. The queue holds at
most 64 complete video/audio frames and 32 MiB of payload, plus one in-flight
frame. On overflow, the oldest complete queued frames are discarded to keep
the most recent footage. An oversized frame is discarded without evicting
other media. Transmission continues without waiting for a keyframe; temporary
video artifacts or audio gaps may occur, depending on the decoder. RTP
timestamps account for discarded media, and sequence numbers remain consecutive
for packets actually sent. Overflow alone does not close the session. A socket
send error or three-second send timeout still disconnects only that client.
No additional CLI flags are required.

**Access snapshot:**
```
http://192.168.1.3:8080/snapshot
```

### Cloud Streaming
Streaming via relay server (relay IP automatically detected):
```bash
./V380Decoder --id 12345678 --username admin --password password --source cloud
```

Ordinary reconnects keep the current relay. In cloud mode, V380Decoder can
rediscover a relay without restarting the process or its RTSP/ONVIF/HTTP listeners:

- After the configured number of minutes without a **validated frame for the
  requested output** (video for RTSP/video modes, audio for audio mode). Control
  packets, invalid frames and irrelevant audio/video do not reset this timer.
- After at least five unexpectedly ended stream sessions shorter than 60 seconds
  within five minutes, once the process has been running for at least three
  minutes (#22). This check runs before reconnecting, never interrupts a
  productive stream, and excludes shutdown and deliberate quality changes.

Use `--relay-refresh-minutes 8` or set `V380_RELAY_REFRESH_MINUTES=8` in the
container environment; the CLI option takes precedence. The default is five
whole minutes. Both triggers share this minimum interval between automatic dispatcher
lookups (including unsuccessful lookups); `0` disables automatic rediscovery
but not the existing reconnects or startup discovery. LAN mode is unaffected.
Each lookup is bounded to ten seconds; candidate TCP probes use the configured
camera port. A different reachable relay is preferred; if none is available,
the current address is retained. The next connection always gets fresh auth.
A responsive TCP port does not guarantee a reliable media stream; the cloud
service must offer another relay for rediscovery to help.

For newer encrypted cameras, startup logs should report the detected codec and
decryption layout, for example:

```text
[VIDEO] codec=H265 decrypt=FullBlocks header=16
[RTSP] video codec=H265
```

If the media protocol version is absent from a relay response, the decoder
validates Annex-B NAL units and automatically chooses between the version-20
selective `64/80` AES layout and version-21 full-block AES.

## ONVIF Support

Tested with [Onvif Device Manager](https://sourceforge.net/projects/onvifdm/) (ODM), [Onvif Integration](https://www.home-assistant.io/integrations/onvif/) Home Assistant and [Shinobi](https://shinobi.video/)

The bridge provides read-only media profiles, HTTP Digest and
WS-Security UsernameToken authentication when `--secure` is enabled. RTSP
accepts Digest or Basic authentication and supports UDP unicast, TCP
interleaving, and `GET_PARAMETER` keepalives. Unsupported operations return SOAP faults.
SOAP responses (including WS-Discovery replies and faults) use compact XML
without indentation for compatibility with older NVRs. Both media profiles
and the XML data are preserved.

H.264 cameras are exposed through Media1 and Media2 without transcoding.
For H.265 cameras, Media2 (`/onvif/media2_service`) and RTSP `/live` preserve
the native HEVC stream. Media1 clients (including older NVRs and ONVIF tools)
instead receive `Profile_H264` and RTSP `/live/h264`: a real Baseline H.264
stream encoded by FFmpeg, with the selected audio format. Its resolution fits within
1920x1080 while preserving aspect ratio and even dimensions; the original
HEVC resolution is unchanged. Media2 accepts both `RtspUnicast` (UDP) and
`RTSP` (TCP) stream requests.

By default, both ONVIF media services advertise two fixed profiles for NVRs that require a
main and sub-stream slot (including Dahua DMSS and the NVR web interface):

| Service / camera codec | Main profile and URI | Sub profile and URI |
| --- | --- | --- |
| Media1 or Media2 / H.264 | `Profile_1` — `/live` | `Profile_2` — `/sub` |
| Media2 / H.265 | `Profile_1` — `/live` | `Profile_2` — `/sub` |
| Media1 / H.265 | `Profile_H264` — `/live/h264` | `Profile_H264_2` — `/live/h264/sub` |

Both profiles share the ONVIF video source, audio and PTZ configuration and
have distinct encoder tokens and RTSP URLs. `/sub` prefers an independent
native SD stream with its observed format; if unavailable, it serves the
main stream with matching encoder metadata. Additional viewers consume
network bandwidth. With an advertised RTSP URL ending in `/live`, the sub
URL replaces that suffix with `/sub`; other custom paths append `/sub`.
For Media1 HEVC compatibility the sub URL appends `/h264/sub` to the main
native URL. If using a proxy, route the additional paths as well.

The compatibility encoder starts on RTSP DESCRIBE, is shared by all H.264
viewers of the same camera, and stops when the last viewer disconnects.
It uses additional CPU while active. FFmpeg with `libx264` is required
(included in the Docker image). If it cannot start, RTSP returns `503` and
logs the encoder error instead of mislabeling HEVC as H.264. Video codec,
resolution, and frame rate for the native stream are taken from the
received video, including HEVC SPS dimensions.

`GetNode` returns the same PTZ node as `GetNodes`. NVR
`SetSystemDateAndTime` requests update only the bridge's in-memory ONVIF
clock and time-zone metadata; they never change the host or camera clock.
Manual time advances from the requested UTC time, and NTP mode follows
the host UTC clock. These settings reset when the bridge restarts.

Each decoder instance can advertise a custom name, for example
`--camera-name "Вход"` in the container arguments. Names must contain 1–64
UTF-16 code units after trimming and cannot contain control characters, line
separators, invalid XML characters or the names `.` and `..`; a name cannot
start with `--` in the CLI. Names are advertised in ONVIF discovery
and GetScopes, media profiles and RTSP SDP; the sub profile has a distinct
` Sub` suffix (the prefix is shortened if necessary to stay within the ONVIF
64-character name limit). The default retains the existing `V380 Live` / `V380 Sub`
profile names. The name does not change device identity, profile tokens or URLs.

For recorders that query OSD, the decoder also exposes a read-only title via
Media1/Media2 `GetOSDs`, Media1 `GetOSD` and `GetOSDOptions`. Both profile
slots share the title because they share the video source. This is metadata
only: it does not draw text into the video or accept OSD write operations.
Full ONVIF OSD support is not advertised, because the required write and
rendering operations are not implemented. Recorders that require that full
capability may not query the title. Successful reads are logged without the
name or credentials. Actual NVR display behavior depends on the client.

For Dahua or another NVR, enable `--enable-onvif` and add the **decoder
server's IP and HTTP port** as an ONVIF device. Use the camera credentials
configured for the bridge when `--secure` is enabled. Each camera container
needs its own HTTP and RTSP ports; discovery identities are stable and
unique per camera ID. Remove the old failed NVR entry before re-adding so
it can refresh cached service and profile data.

Docker host networking is recommended for multicast discovery and UDP RTP.
With published ports or a reverse proxy, advertise externally reachable
URLs explicitly (adjust these example addresses and ports):

```text
--onvif-url http://192.168.1.3:8081
--rtsp-url rtsp://192.168.1.3:8555/live
```

For Docker bridge networking, use RTSP over TCP on the recorder; the bridge's
UDP RTP ports are allocated dynamically. Advertised URL overrides do not
publish ports or enable multicast forwarding.

ONVIF errors are logged with HTTP status without request credentials or SOAP contents.
SOAP requests are limited to 1 MiB. Duplicate HTTP Digest credentials and
WS-Security password-digest nonces are rejected within their validity windows.
Legacy clients may use MD5, SHA-1 or plaintext authentication; `--secure`
enables authentication, not transport encryption. Keep the bridge on a trusted
network or use appropriately secured network access. An initial Digest `401` challenge is
normal when followed by a successful authenticated request. NVR-specific
behavior still requires validation on the actual recorder.

**Enable ONVIF:**
```bash
./V380Decoder --id 12345678 --username admin --password password --ip 192.168.1.2 --enable-onvif
```

**Access ONVIF endpoint:**
```
http://192.168.1.3:8080/onvif/device_service
```

**Features:**
- ✅ Live video
- ✅ PTZ control (pan/tilt)
- ✅ Imaging settings (light control)
- ✅ Media profiles
- ✅ Device discovery

## Camera monitoring

Enable the read-only JSON endpoint with `--enable-api --secure` (RTSP mode):

```bash
curl --digest -u admin http://192.168.1.3:8080/api/metrics
```

The existing `GET /api/status` behavior is unchanged. Metrics require authentication (Basic or Digest);
without `--secure`, the endpoint returns HTTP 403, and without `--enable-api`, it is not registered.
Use a trusted management network or HTTPS reverse proxy; HTTP Basic does not encrypt credentials.
Responses are not cacheable. Credentials, tickets, AES keys and exception text are not returned.

The flat JSON schema (`schema_version: 1`) includes camera identity, last successful connection information,
connection attempts, protocol errors, validated transport fragments, media statistics and RTSP subscribers.
It is intended for a single poll with dependent Zabbix items.
For installation and configuration, see [Zabbix 7.4 / 8.0 monitoring](monitoring/README.md).

- `*_total` counters are process-local and survive reconnects, but reset on process restart.
  Reconnect attempts count each new attempt after the first (including deliberate quality changes).
  Deliberate cancellation is not a receive error.
- `stream_connected` means stream login and start succeeded, not that media has arrived.
  Video/audio health requires a validated frame in the **current** stream within 15 seconds;
  disconnected/awaiting media reports unhealthy. Codec details apply to the current session.
  Frame and packet ages track the last observation across reconnects; -1 means never observed.
  Unix timestamps use wall time; ages, rates and uptime use monotonic time.
- `*_10s` rates are approximate rolling rates over ten one-second buckets, divided by ten
  (including startup/idle periods). Upstream bytes count only complete valid 12-byte
  media headers and their payloads, not handshake traffic, TCP/IP overhead or partial fragments.
  Media bytes count validated output payloads, not RTP overhead or total bytes sent to clients.
- `audio_codec` identifies input encoding and, when converted, output encoding (e.g. `IMA_ADPCM_to_PCMU`).
  `audio_skipped_frames_total` counts attempted audio frames rejected or awaiting confirmation,
  not audio intentionally ignored in video-only mode.
- RTSP clients count active TCP sessions; playing clients and track subscribers are subsets.
  UDP clients have at least one configured UDP track and are playing. Compatibility clients
  request the H.264-compatible route, not necessarily transcoding.

## Web UI & REST API

Control your camera through a web interface or REST API.

The control panel enabled by `--enable-api` includes a live camera preview
when FFmpeg can decode the video stream. `--enable-mjpeg` is only needed
for the standalone `/mjpeg` endpoint. Both use a shared MJPEG decoder
that starts on demand and stops after the last viewer disconnects.
The preview preserves the complete frame and its aspect ratio, including
portrait and stacked multi-lens streams. MJPEG decoding uses additional CPU
while viewers are connected.

**Enable MJPEG Stream:**
```bash
./V380Decoder --id 12345678 --username admin --password password --ip 192.168.1.2 --enable-mjpeg
```

### Cameras with native MJPEG input (experimental)

Type `0x09` accepts structurally valid, self-contained 8-bit JPEG images
(baseline, extended sequential or progressive) immediately after the 16-byte
camera frame header. Plaintext is accepted first; when login indicates
encryption, the payload may use the protocol's AES video transform (full
blocks for v21, selective 64-of-80 otherwise), independently of Annex-B
codec detection. A bounded trailing fragment pad after the structurally
validated EOI is removed before output (including nonzero padding).
Frames are limited to 16 MiB and 16 megapixels. Unknown encryption, missing
tables and unsupported JPEG variants are rejected rather than guessed.
`--output video` emits concatenated JPEG images (use `ffplay -f mjpeg -i pipe:0`);
the snapshot and web MJPEG endpoints pass through the source JPEG without
FFmpeg, even if FFmpeg is unavailable.

RTSP selects a wire format when negotiating the session:

| RTSP path | Video |
|---|---|
| `/live`, `/sub` | Native H.264/HEVC or RFC 2435 JPEG when representable; otherwise H.264 conversion for MJPEG input |
| `/live/mjpeg` | Native RFC 2435 JPEG, or RTSP 503 if unavailable (no transcoding) |
| `/live/h264`, `/live/h264/sub` | H.264, using one shared on-demand FFmpeg encoder if needed |

RTSP waits up to three seconds for a known source format and matching
H.264 SPS/PPS or HEVC VPS/SPS/PPS before replying to DESCRIBE (or video PLAY
without prior DESCRIBE). JPEG does not need Annex-B parameter sets. If the
source is still unavailable, the server replies with RTSP 503 and
`Retry-After: 3`; the client may retry on the same connection. Conversion
can additionally take up to eight seconds to produce its own H.264 data.
SDP advertises only the selected codec and its actual parameter sets;
there is no speculative multi-codec SDP. A camera disconnect, quality
change or changed codec/parameter sets invalidates the old video description:
clients with negotiated video reconnect, while pending DESCRIBEs can wait
for fresh data. Audio-only PLAY does not require the initial video SDP.

Native RTP/JPEG uses payload type 26, 90 kHz timestamps and RFC 2435 types
0/1/64/65 (4:2:2 or 4:2:0, baseline, standard Huffman tables, dimensions
divisible by eight and no larger than 2040). The original compressed scan
and current quantization coefficients are transmitted, not re-encoded.
With restart markers, the receiver reassembles the whole frame.
TCP interleaved RTP and UDP are supported. Each frame is independent; lost
fragments may affect that frame but not the next one.

A session retains its negotiated payload type. Unsupported individual JPEGs
are skipped for native JPEG clients; after three consecutive incompatible
frames those sessions are closed so clients can renegotiate. Existing H.264
clients keep playing. The encoder drops stale queued JPEG frames on overload
and is not started for native JPEG viewers.

Both ONVIF media services still expose H.264 Baseline for MJPEG cameras
using both existing profiles, preserving legacy NVR compatibility. Use the
explicit native RTSP URI for clients that support RTP/JPEG.
Testing on a real type-0x09 camera is still required.

### MJPEG Endpoint
```
http://192.168.1.3:8080/mjpeg
```

**Enable API:**
```bash
./V380Decoder --id 12345678 --username admin --password password --ip 192.168.1.2 --enable-api
```

### Web UI
```
http://192.168.1.3:8080
```

### REST API Endpoints

**PTZ Control:**
```bash
curl -X POST http://192.168.1.3:8080/api/ptz/right
curl -X POST http://192.168.1.3:8080/api/ptz/left
curl -X POST http://192.168.1.3:8080/api/ptz/up
curl -X POST http://192.168.1.3:8080/api/ptz/down
```

**Light Control:**
```bash
curl -X POST http://192.168.1.3:8080/api/light/on
curl -X POST http://192.168.1.3:8080/api/light/off
curl -X POST http://192.168.1.3:8080/api/light/auto
```
**Siren:**
```bash
curl -X POST "http://192.168.1.3:8080/api/siren/on?seconds=10"   # sound for 10 s (default 5, max 300)
curl -X POST http://192.168.1.3:8080/api/siren/off
```
The camera keeps the siren on only while the command keeps arriving, so `/api/siren/on` repeats it every 500 ms
in the background (the official app does the same) until `/api/siren/off` or the time runs out.
Both endpoints return HTTP 503 when the command could not be sent (no active stream).

> Tested only on firmware (device version) 32, model `HsXMQQFC`, over the cloud relay. LAN mode and
> device-version 31 cameras are not verified; opcode `0xb9` may not exist on other models.


**Image Mode:**
```bash
curl -X POST http://192.168.1.3:8080/api/image/color   # Day mode (color)
curl -X POST http://192.168.1.3:8080/api/image/bw      # Night mode (B&W with IR)
curl -X POST http://192.168.1.3:8080/api/image/auto    # Auto switch
curl -X POST http://192.168.1.3:8080/api/image/flip    # Flip image 180°
```

**Camera stream quality (SD / HD):**

Start with `--quality sd` or `--quality hd` (default). The camera decides whether
it supports the requested quality. Numeric aliases `0` and `1` are also accepted.
The login flags contributed in #18 were reported working with Anyka KM01.
Further V380 Pro captures from four physical cameras (nine LAN and thirteen
cloud logins, SD and HD) consistently contained `01 01 01` at LAN offsets
30–32 and cloud offsets 88–90. The decoder uses these values by default for
both transports, independently of device identity. If the authenticated
stream login/start fails or no usable requested media arrives within 15 seconds
of starting, the decoder tries the previous `00 00 00` format once using a new
connection and authentication ticket. A working legacy format is remembered
in memory; if both fail, the extended format resumes with normal reconnect
backoff, without alternating indefinitely. Authentication failures and
intentional quality changes do not consume the fallback attempt.
The captures confirm the official app's wire format, not that every camera
accepts the new decoder build. Other cloud protocol fields are unchanged.

With `--enable-api --secure`, change quality without stopping V380Decoder:

```bash
curl --digest -u admin -H 'X-V380-Quality: change' -X POST http://192.168.1.3:8080/api/quality/sd
curl --digest -u admin -H 'X-V380-Quality: change' -X POST http://192.168.1.3:8080/api/quality/hd
curl --digest -u admin http://192.168.1.3:8080/api/quality
```

A changed request returns HTTP 202; an identical request returns 200 without
reconnecting. `requestedQuality` records the selection, and `connectedQuality`
is null until a connection has started using that selection. Neither field
guarantees the actual resolution. A quality change closes the previous media
session, reauthenticates, and invalidates cached video data; RTSP clients need
to reconnect. This selects the primary camera stream; independent native SD
remains on demand when HD is requested. The setting is in memory; use `--quality` for the
desired startup value after restarting the application.

**Automatic native SD and HD:**

`/live` retains the primary connection (HD by default). `/sub` automatically
opens a separate authenticated native SD connection when needed. Multiple SD
viewers share it; the last disconnect releases it. If the primary quality is
already SD, `/sub` shares that native SD connection without a second login.
The same source selection applies to `/live/h264/sub`, `/sub/h264`,
`/sub/mjpeg` and `/snapshot/sub` (codec/FFmpeg prerequisites apply per source).
SD requests never deliberately reconfigure the primary camera connection.

If the camera ignores SD (same or larger resolution), rejects the connection,
or provides no confirmed SD format within eight seconds, `/sub` falls back to
the main feed. New requests retry native SD after a 15-second cooldown;
negotiated RTSP sessions keep their selected source until reconnecting.
ONVIF Media1 and Media2 advertise the corresponding codec, resolution and
frame rate, keep stable profile/encoder tokens as SD availability changes,
and use separate stream/snapshot URIs. Format observations are cached for up
to 60 seconds when there is no active SD connection. Codec conversion errors
are not treated as absence of native SD.

The camera/relay must support simultaneous sessions; some firmware may reject
a second connection or interrupt its first connection. Each active source
consumes its own upstream bandwidth, and any required compatibility encoder
is separate.

**Status:**
```bash
curl http://192.168.1.3:8080/api/status
```

## Build from Source

1. **Install .NET 10 SDK**
   - Download from: https://dotnet.microsoft.com/download/dotnet/10.0

2. **Clone repository**
   ```bash
   git clone https://github.com/PyanSofyan/V380Decoder.git
   cd V380Decoder
   ```

3. **Build**
   ```bash
   dotnet build
   ```
4. **Run with arguments**
   ```bash
   dotnet run -- --id 12345678 --username admin --password password --ip 192.168.1.2
   ```

5. **Publish (optional - for deployment)**
   ```bash
   # Linux x64
   dotnet publish -c Release -r linux-x64 --self-contained true -p:PublishSingleFile=true -p:EnableCompressionInSingleFile=true -p:PublishTrimmed=true -o ./publish/linux-x64
   
   # Linux ARM64 (Raspberry Pi 3+)
   dotnet publish -c Release -r linux-arm64 --self-contained true -p:PublishSingleFile=true -p:EnableCompressionInSingleFile=true -p:PublishTrimmed=true -o ./publish/linux-arm64

   # Linux ARM (Raspberry Pi, etc)
   dotnet publish -c Release -r linux-arm --self-contained true -p:PublishSingleFile=true -p:EnableCompressionInSingleFile=true -p:PublishTrimmed=true -o ./publish/linux-arm

   # Windows x64
   dotnet publish -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:EnableCompressionInSingleFile=true -p:PublishTrimmed=true -o ./publish/win-x64

   # Windows x86 (Built without trimming due to IL Trimmer compatibility)
   dotnet publish -c Release -r win-x86 --self-contained true -p:PublishSingleFile=true -p:EnableCompressionInSingleFile=true -o ./publish/win-x86
   
   ```

## Run as System Service

### Linux (systemd)

Create `/etc/systemd/system/v380decoder.service`:
```ini
[Unit]
Description=V380 Camera Decoder
After=network.target

[Service]
Type=simple
User=YOUR_USERNAME
WorkingDirectory=/home/YOUR_USERNAME/v380decoder
ExecStart=/home/YOUR_USERNAME/v380decoder/V380Decoder --id 12345678 --username admin --password password --ip 192.168.1.2 --enable-onvif --enable-api
Restart=always
RestartSec=5

[Install]
WantedBy=multi-user.target
```

Enable and start:
```bash
sudo systemctl daemon-reload
sudo systemctl enable v380decoder
sudo systemctl start v380decoder
sudo systemctl status v380decoder
```

### Docker

Build and run:
```bash
docker build --pull -t v380decoder .
docker run -d --restart unless-stopped --network host v380decoder --id 12345678 --username admin --password password --ip 192.168.1.2 --enable-onvif --enable-api
```

The .NET 10 SDK and ASP.NET runtime Docker images use Ubuntu 26.04.
The image includes a pinned FFmpeg 9.1 maintenance-branch build and stable
libx264 from the same source recipe used for portable releases. H.264/H.265
snapshots and MJPEG work without additional packages. The first build takes
longer because it compiles FFmpeg; subsequent builds reuse its build layer.
Linux amd64, arm64 and arm/v7 images are covered by CI smoke tests.
The bundled binary is intentionally limited to the media operations needed by
V380Decoder; it is not a full general-purpose system FFmpeg.

#### Safely update standalone Docker containers

On a Linux host with local Docker Engine (API 1.41+), Git and Python 3, use
[`scripts/recreate_v380.sh`](scripts/recreate_v380.sh). No environment variables are required. The script
automatically discovers V380Decoder containers across all image versions,
including stopped containers and images referenced by ID rather than tag.
It identifies V380Decoder by the image's configured application launch command,
not the container name. Retained backups are excluded. Review the list before applying:

```bash
sudo sh ./scripts/recreate_v380.sh
sudo sh ./scripts/recreate_v380.sh --apply
```

Running without arguments is the same as `--dry-run`: no Git fetch, build or
container change is performed. The script updates all discovered containers
with a single build; containers already using that image are left unchanged.

Optional environment overrides (normally not needed):

| Variable | Default |
| --- | --- |
| `V380_DIR` | Repository containing the script |
| `V380_EXPECTED_REPOSITORY` | The configured GitHub `origin` for V380Decoder (original or fork) |
| `V380_IMAGE` | `v380decoder:latest` |
| `V380_REFERENCE` | All recognized V380Decoder images |
| `V380_CHECK_SECONDS` | `5` (1–600 seconds) |

Set `V380_REFERENCE` to a container name or ID to retain the previous
selection behavior: update only containers using that exact image ID.
This also supports custom images whose launch commands are not recognized.
Set `V380_EXPECTED_REPOSITORY` to explicitly pin a trusted GitHub repository
or use a renamed fork. The script accepts the configured GitHub origin via
HTTPS or SSH; credential-bearing or unrelated URLs are rejected.
The working tree must be clean and on `main`.
The script fast-forwards to the fetched upstream commit, builds an image
without changing the destination tag (with Docker `--pull` to refresh base
images), then recreates containers by immutable
image ID. Both Docker CLI and API use the same local Unix socket. It does not
publish the new tag until startup checks succeed.
Use `--apply --refresh-dependencies` to additionally bypass cached layers
when rebuilding packages and the native FFmpeg toolchain. This takes longer
but leaves the existing rollback behavior unchanged.

Supported settings include command/entrypoint, environment, restart policy,
fixed published ports, bind mounts, named and anonymous volumes, and local
bridge/host networking. Compose/Swarm, remote Docker contexts, shared namespaces,
dynamic host ports, static network addresses, and unsupported mounts/networks
are rejected before stopping containers. Use the original orchestration tool
for managed containers.

The script attempts to restore all changed containers if a replacement fails,
including on SIGINT/SIGTERM. Running containers must remain running without
restarts for the configured interval; when a health check exists it must become
healthy. Stopped containers stay stopped. A successful startup check **does
not** validate RTSP, audio, ONVIF or real cameras.

By default, the original containers remain stopped as
`v380backup-<transaction>-<name>` with restart disabled. After checking live
streams, remove those specific backups with `docker rm <backup-name>` (without
`-v`). To restore one manually, stop and remove its replacement without `-v`,
rename its backup to the original name, restore the restart policy printed by
the script (including the original retry count for an `on-failure` policy),
and start it only if it was previously running. Inspect container IDs before
manual changes. Add `--remove-backups` to `--apply` only if you deliberately
want automatic removal after startup checks.

Container writable layers are **not** migrated to replacements; use volumes or
bind mounts for persistent data. Backups and replacements share mounted data:
rollback cannot undo writes to that data. Back up important volumes separately.
Plan for downtime, do not modify the affected containers concurrently, and
inspect retained originals if the host/daemon crashes or the script is forcibly
killed. Automatic rollback is best-effort if Docker becomes unavailable.

## Acknowledgements

- [prsyahmi/v380](https://github.com/prsyahmi/v380) - Original V380 reverse engineering work
- [Cyberlink Security](https://cyberlinksecurity.ie/vulnerabilities-to-exploit-a-chinese-ip-camera/) - V380 vulnerability research
- Tools used: [Wireshark](https://www.wireshark.org/), [PacketSender](https://packetsender.com/), [JADX](https://github.com/skylot/jadx), [Ghidra](https://github.com/NationalSecurityAgency/ghidra), [Frida](https://github.com/frida/frida)

### FFmpeg distribution and RTSP-only installations

Release archives ship an architecture-matched FFmpeg executable alongside
V380Decoder. No separate installation is needed for those archives. When
building from source, supply a system FFmpeg with H.264/HEVC decoders, MJPEG
encoder and (for legacy HEVC viewers) libx264, or use the bundled build script.
The resolver checks an explicit `--ffmpeg-path` / `V380_FFMPEG_PATH` first,
then the application directory, then absolute directories in PATH. An invalid
explicit override fails startup rather than silently selecting another binary.

Without FFmpeg, native H.264/H.265 RTSP and G.711/IMA audio remain available; AAC is available as native ADTS stdout or RFC 3640 RTSP. Snapshot
and MJPEG routes for H.264/H.265 sources return HTTP 503 rather than silently waiting, and ONVIF
reports that snapshots are unavailable. Native HEVC clients use Media2; Media1
HEVC-to-H.264 and MJPEG-to-H.264 compatibility require FFmpeg with libx264 and the respective decoder.

ImageSharp and H264Sharp are no longer required, even when building from source.
The prior H.264-only JPEG fallback is intentionally removed; source-only users
who need snapshots/MJPEG should install FFmpeg or use a packaged release.

The release workflow builds pinned FFmpeg and x264 source for each supported
architecture, and tests decoding, encoding and JPEG output. FFmpeg is
GPL-2.0-or-later when built with libx264. License notices and the executable
checksum are included with the binary; the corresponding source and build
script are distributed as `ffmpeg-sources.tar.gz` (with a SHA-256 checksum)
in the same release. The source archive includes offline rebuild instructions
and the exact build script; each platform archive includes third-party notices
and compiler/build information. FFmpeg runs as a separate process, rather
than being linked into V380Decoder.

Linux FFmpeg builds use the system glibc and do not bundle the C library.
The Ubuntu 22.04 compiler container intentionally preserves compatibility
with older glibc-based Linux hosts, while CI runners and the .NET Docker
SDK/runtime are Ubuntu 26.04. Alpine/musl-only systems need a compatible
system FFmpeg. Docker includes the same FFmpeg executable build recipe,
license notices, build provenance and corresponding source archive in /app.
Redistributors must also account for the licenses and corresponding sources
of all other packages in the image.

The .NET 10 test runner uses Microsoft.Testing.Platform (xUnit v3),
and CI requires at least the 323 tests executed before migration.
CI checks the production image, audits NuGet dependencies (including transitives),
and reports high/critical image findings with Trivy. Docker image findings are
report-only while upstream package fixes are tracked; the NuGet high/critical
policy blocks the build. Dependabot proposes weekly dependency and action
updates; external GitHub Actions are pinned to full commit SHAs.

CI also records the resolved NuGet graph and package license declarations,
CycloneDX SBOMs for all three Docker platforms, and dependency inventories in
all five portable release archives. See [Dependency inventory](docs/dependency-inventory.md)
for artifact locations, scope and limitations. These reports do not establish
license compliance or license the application itself.

The PR workflow uses the same packaging steps as release builds, verifies both
the archive and executable checksums, and smoke-tests the executable from the
final archive on native x64 Linux and Windows runners. It never publishes a
release for a pull request.

#### Publishing a new release

Use the Release workflow on `main` with an unused version (for example,
`v1.1.0`), or push a new version tag at the intended commit. A manual run on
a matching existing **unpublished** tag is also allowed. The workflow rejects
an existing release (including a draft) or a tag that points at a different
commit, before building and again immediately before publication. A missing
manual tag is created only after the package checks succeed, at the exact
build commit. The workflow never moves tags or replaces release assets.

Each platform archive contains `V380Decoder-build-info.json` with its exact
source commit, release tag, runtime identifier, workflow run ID and native
source pins. The release includes `release-manifest.json` and its SHA-256
checksum, recording the five platform archives and corresponding FFmpeg source
archive. PR packages have no release tag and cannot be published by CI.

If publication fails after reserving a tag, rerun the same commit with that
unpublished tag. If a release or draft already exists, review it manually;
CI deliberately does not overwrite or resume it. Use a new version for a new
commit. Repository tag/release protection is recommended to prevent changes
by other writers outside this workflow.

## License

V380Decoder's own source code is licensed under the [MIT License](LICENSE),
retaining the original copyright notice of
[prsyahmi/v380](https://github.com/prsyahmi/v380).

The bundled FFmpeg executable (built with libx264) remains under
GPL-2.0-or-later and is distributed separately from V380Decoder; see the
FFmpeg license notices and corresponding source included with each release
archive and in the Docker image.
