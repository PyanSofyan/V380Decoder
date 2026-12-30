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

# Synthetic 8 kHz mono sine encoded as four AAC-LC ADTS access units.
aac = base64.b64decode(
    "//FsQC2f/N4CAExhdmM2MS4xOS4xMDEAAjSnWunI5qr9Zfb9P14XKq9pJHJESRcDMWYcxZhzFmH1r131r13176j3V2r3V2r3V2r+"
    "2/a/rv2v8b+rTVM01bNNWzFp5mKeaapnMWadja12NzbFp5mKnbKxHL2YeLuqfsUyjjrdmdx9H419+U2uDVumqdsr3HrXberdF2rX"
    "cqxuOsNyynXspx2NsVxsVxsVxsVZrVZrUa/Rr8+vz6qUqlKpSqUrlL8pVKVSlUSUSUSUSUSUSUSUSUSUSUSUSUSUSUSUSUSUSUSU"
    "SUSUSUSUSUSUSUSUSUSUSUSU4KcFOHMsssssssssssssssssssssssssssssssssssssssssssssssssssssssssssssssssssss"
    "ssssssssssssssssssssssssssssssssssssssspkyZAwMDAwMDAwMDAwMDAwMDAwMDAwMDAwMDAwMDAwMDA+P/xbEAnv/wA9J7Z"
    "sWF1wiHVmRMZZjJCj+M//b/29r1xxctK9/z/6f+f3svUuTf2+3/4f+v6h1Wrj9v2/7f+f6xJpetJl0Yo8DLoxJxy6MUeHh7UFNJf"
    "TiNA0UGoo3UUUUbqI8Fl+Qucn68F2CBwi+sK5xnXC4w3XB8JN8fT8np9Hl6y5kWMxa4StqJ9gvWKyGZj5Ye0YGasDJlnllr2zZ2X"
    "vs2Rb2zZsI76RcI2iXF/2nsI7NmyPa/I33i2RuuhpXxV3cs55lyn1JPUJumS1Iegd4B3gtPL05+nOkxHsSBGybxg4C2wXfZvv3a7"
    "rCO28jrpc5555551CdSlTzzz7J1G+jfRRS/OpetKH/T0cbXYN8TtUsrRC9Tn9x/VUdMGy8d7JS2N1Ra+jAwMSJXiQMqciQg+z5bO"
    "PGtyaeXg//FsQCBf/ADa861wNImh3y/+OKn2/t/7W03d3JcuJLJeOeGDpkiEpFCiK1kVGIgC+cO+3Z2CSCIkEGzoc3d+/bf8v/j9"
    "95pcG/srAGGGGLAVKlYVlKKYiaoNGU9T06kc29uu2ncR419Z/AnWxLhUABxr2r2r2To3FfZxTJVWVjVU4o62ampqWSTK11/ytFLG"
    "gppxQUUcaCmnFBR14QU08QUFPaCgqogoKcaCmnFc0CnhBQV4goKTWgoK9gUFPaCgr2BQUtwUFUUCgpdsIK7hXIluNBcXCgp+16L0"
    "U++qDg+A6V0qXdy8pP7qxCAaYewDTCwZIhET+0DAANEPPAzh3gQO//FsQB2f/ADeM6BWFiWOiqsyOk88/MX4//q//++qXzrNfbzz"
    "+PX1+hV8fb71IqAIgih84YgiCJKmyL1MKxV01010kBGRkbtXyuprprpYXM5Y6kmlnLAo5pawZ0AZ0tncrGAFwTy9PLLC16henl6Y"
    "pkqZiaFGFGFGFGFfBRhRhRrpq6urq6v+OKurq6vndXV1dKAF+oAaBdXXbm6uhXd4yLq6cLq6uifaASCcAiEA90PcAXkAa/vgBYA1"
    "9gBfPIDHtABIA1NoCujEA36gBPbQAr02gAYc8gI+5ABrgCgBukA3cEAvkADw9gBvgHA="
)
pcm = run(aac, "-xerror", "-probesize", "32", "-analyzeduration", "0",
          "-f", "aac", "-i", "pipe:0", "-map", "0:a:0", "-vn", "-sn", "-dn",
          "-ac", "1", "-ar", "8000", "-c:a", "pcm_s16le", "-flush_packets", "1",
          "-f", "s16le", "pipe:1")
assert len(pcm) == 4 * 1024 * 2 and any(pcm), "AAC decoding failed"
print("AAC-LC ADTS to PCM smoke test passed")
