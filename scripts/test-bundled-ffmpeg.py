"""Smoke-test the shipped decoder, JPEG encoder, and H.264 encoder without a camera."""
import base64
import subprocess
import sys

ffmpeg = sys.argv[1]
# Real 64x64 HEVC keyframe used by the C# compatibility tests.
hevc = base64.b64decode(
    "AAAAAUABDAH//wFgAAADAJAAAAMAAAMAHpWYCQAAAAFCAQEBYAAAAwCQ"
    "AAADAAADAB6gIIEFllZpJMrwFoCAAAADAIAAAAMAhAAAAAFEAcFytCJ"
    "AAAABKAGvE4DmaOP//RfPx/bP"
)

def run(data, *args):
    return subprocess.run(
        [ffmpeg, "-hide_banner", "-loglevel", "error", *args],
        input=data, capture_output=True, timeout=30, check=True
    ).stdout

def jpeg(data, codec):
    return run(data, "-f", codec, "-i", "pipe:0", "-frames:v", "1",
               "-threads", "1", "-f", "image2pipe", "-vcodec", "mjpeg", "pipe:1")

h264 = run(hevc, "-threads", "1", "-f", "hevc", "-i", "pipe:0",
           "-frames:v", "1", "-vf", "scale=64:64", "-pix_fmt", "yuv420p",
           "-threads", "1", "-c:v", "libx264", "-preset", "ultrafast",
           "-tune", "zerolatency", "-profile:v", "baseline", "-f", "h264", "pipe:1")
assert h264.startswith(b"\x00\x00\x00\x01"), "H.264 bitstream missing"
for frame, codec in [(hevc, "hevc"), (h264, "h264")]:
    image = jpeg(frame, codec)
    assert image.startswith(b"\xff\xd8") and image.endswith(b"\xff\xd9"), codec
    pixels = run(image, "-f", "mjpeg", "-i", "pipe:0", "-frames:v", "1",
                 "-f", "rawvideo", "-pix_fmt", "rgb24", "pipe:1")
    assert len(pixels) == 64 * 64 * 3, codec
print("HEVC, libx264, H.264 and JPEG smoke tests passed")
