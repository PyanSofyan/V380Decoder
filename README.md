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

Run the decryption, SDP, RTP transport, and snapshot color regression tests:

```bash
dotnet test tests/V380Decoder.Tests/V380Decoder.Tests.csproj --configuration Release
```

## Camera reconnection

Stream-login replies can be shorter than 412 bytes. The decoder reads the
available response and allows a 200 ms gap for TCP fragments, then sends the
start command promptly. Fixed-size authentication replies still require all
256 bytes. A negative stream-login result is reported as a failure.

If the camera closes its media socket, the decoder closes the old session,
obtains a fresh authentication ticket, and retries with delays of 1, 2, 4, 8,
and up to 15 seconds. Control commands are accepted only after streaming has
started, and packet writes are serialized with socket teardown. Idle reads
and retry waits respond to cancellation.

## Audio compatibility

Legacy `0x1A` G.711 A-law audio passes through unchanged. For `0x16` audio,
the decoder recognizes complete 256-byte mono IMA/DVI ADPCM blocks, decrypts
at the media boundary (16/18/20-byte transport header), and converts each
block to 505 PCMA samples. RTSP continues to advertise `PCMA/8000/1`, so
clients need no ADPCM support. This conversion is in-process and does not
require FFmpeg. `--output audio` also emits A-law for recognized IMA frames.

The same valid block layout must occur on two consecutive frames before
sound is forwarded. Unsupported layouts stay muted and produce an
`[AUDIO] unsupported 0x16 layout bytes=...` diagnostic. Successful detection
logs `[AUDIO] type=0x16 codec=IMA-ADPCM header=... output=PCMA/8000/1`.

The previous `0x16` path discarded 20 bytes before AES decryption and skipped
RTSP audio entirely. Cameras with a 16-byte transport header consequently
lost four media bytes and decrypted misaligned AES blocks.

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

## Requirements

- .NET 10 SDK (for building from source)
- FFmpeg (required for H.265 snapshots/MJPEG; optional for H.264-only use)

## Command Line Arguments

| Argument | Default | Required | Description |
|----------|---------|----------|-------------|
| `--id` | - | ✅ Yes | Camera device ID |
| `--username` | `admin` | ✅ Yes | Camera username |
| `--password` | - | ✅ Yes | Camera password |
| `--ip` | - | ⚠️ If LAN | Camera IP address (required for LAN source) |
| `--port` | `8800` | No | Camera port |
| `--source` | `lan` | No | Connection source: `lan` or `cloud` |
| `--relay-refresh-minutes` | `5` | No | Cloud relay rediscovery after this many minutes without media. `0` disables it. |
| `--output` | `rtsp` | No | Output mode: `video`, `audio`, or `rtsp` |
| `--enable-onvif` | `false` | No | Enable ONVIF server (requires `output=rtsp`) |
| `--enable-api` | `false` | No | Enable Web UI and REST API |
| `--enable-mjpeg` | `false` | No | Enable Mjpeg stream |
| `--rtsp-port` | `8554` | No | RTSP server port |
| `--http-port` | `8080` | No | Web server port (for ONVIF/API) |
| `--camera-name` | `V380` | No | Camera name advertised through ONVIF and RTSP |
| `--secure` | `false` | No | Enable authentication for ONVIF, RTSP and API. Uses the same username and password as the V380 camera |
| `--debug` | `false` | No | Enable debug logging |
| `--discover` | `false` | No | Discover camera |
| `--help` | `false` | No | Print help |

## Usage Examples

Download Latest [Release](https://github.com/AspirantDrago/V380Decoder/releases/latest)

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

**Access snapshot:**
```
http://192.168.1.3:8080/snapshot
```

### Cloud Streaming
Streaming via relay server (relay IP automatically detected):
```bash
./V380Decoder --id 12345678 --username admin --password password --source cloud
```

For newer encrypted cameras, startup logs should report the detected codec and
decryption layout, for example:

```text
[VIDEO] codec=H265 decrypt=FullBlocks header=16
[RTSP] video codec=H265
```

Use `--relay-refresh-minutes 8` or set `V380_RELAY_REFRESH_MINUTES=8` in the
container environment (for example, `docker run -e V380_RELAY_REFRESH_MINUTES=8 …`).
The command-line option takes precedence. Values are whole minutes, with a
default of `5`. A value of `0` disables reconnects triggered by the media
silence timer and relay rediscovery. Reconnects after a dropped connection
still use the current relay. The setting applies only to cloud sources.

If the media protocol version is absent from a relay response, the decoder
validates Annex-B NAL units and automatically chooses between the version-20
selective `64/80` AES layout and version-21 full-block AES.

## ONVIF Support

Tested with [Onvif Device Manager](https://sourceforge.net/projects/onvifdm/) (ODM), [Onvif Integration](https://www.home-assistant.io/integrations/onvif/) Home Assistant and [Shinobi](https://shinobi.video/)

The bridge provides complete read-only media profiles, HTTP Digest and
WS-Security UsernameToken authentication when `--secure` is enabled. RTSP
accepts Digest or Basic authentication and supports UDP unicast, TCP
interleaving, and `GET_PARAMETER` keepalives. Unsupported operations return
SOAP faults rather than claiming that a camera setting was changed.

H.264 cameras are exposed through Media1 and Media2 without transcoding.
For H.265 cameras, Media2 (`/onvif/media2_service`) and RTSP `/live` preserve
the native HEVC stream. Media1 clients (including older NVRs and ONVIF tools)
instead receive `Profile_H264` and RTSP `/live/h264`: a real Baseline H.264
stream encoded by FFmpeg, with PCMA audio. Its resolution fits within
1920x1080 while preserving aspect ratio and even dimensions; the original
HEVC resolution is unchanged. Media2 accepts both `RtspUnicast` (UDP) and
`RTSP` (TCP) stream requests.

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

Set the camera name in the container arguments with `--camera-name "Вход"`.
The default is `V380`. The value is used in ONVIF discovery, media profile
names, the RTSP session name, and read-only ONVIF OSD title metadata
(`GetOSDs`, Media1 `GetOSD`, `GetOSDOptions`). Each container can have its own
value. OSD reads return a persistent `Text` / `Plain` title associated with
the selected video source configuration, including the H.264 compatibility
source. The title is configured only through `--camera-name`; ONVIF OSD
write operations return a fault. This metadata does not burn text into the
video image. Successful OSD reads are logged as `[ONVIF] ... GetOSDs ...`
so a recorder's title retrieval can be verified.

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

ONVIF errors are logged with operation name and HTTP status. Enable
`--debug` for all ONVIF operation names. An initial Digest `401` challenge is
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

The JSON `GET /api/metrics` endpoint (requires `--enable-api`) reports camera identity, connection and media health, upstream traffic, RTSP subscribers, errors and reconnects. Existing `GET /api/status` behavior is preserved. With `--secure`, the metrics endpoint uses the same Basic/Digest authentication as the REST API. Restrict access to management systems and use HTTPS for untrusted transport.

## Web UI & REST API

Control your camera through a web interface or REST API.

**Enable MJPEG Stream:**
```bash
./V380Decoder --id 12345678 --username admin --password password --ip 192.168.1.2 --enable-mjpeg
```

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

**Status:**
```bash
curl http://192.168.1.3:8080/api/status
```

## Build from Source

1. **Install .NET 10 SDK**
   - Download from: https://dotnet.microsoft.com/download/dotnet/10.0

2. **Clone repository**
   ```bash
   git clone https://github.com/AspirantDrago/V380Decoder.git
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
docker build -t v380decoder .
docker run -d --restart unless-stopped --network host v380decoder --id 12345678 --username admin --password password --ip 192.168.1.2 --enable-onvif --enable-api
```

The Docker image includes FFmpeg, so H.265 snapshots and MJPEG work without an
additional package installation.

## Acknowledgements

- [prsyahmi/v380](https://github.com/prsyahmi/v380) - Original V380 reverse engineering work
- [Cyberlink Security](https://cyberlinksecurity.ie/vulnerabilities-to-exploit-a-chinese-ip-camera/) - V380 vulnerability research
- Tools used: [Wireshark](https://www.wireshark.org/), [PacketSender](https://packetsender.com/), [JADX](https://github.com/skylot/jadx), [Ghidra](https://github.com/NationalSecurityAgency/ghidra), [Frida](https://github.com/frida/frida)
