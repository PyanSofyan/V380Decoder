# Rebuilding the bundled FFmpeg binary

This archive contains the complete FFmpeg and x264 upstream source trees used
by the Docker and release FFmpeg builds, and the build script, Dockerfile and workflow. FFmpeg is
distributed with libx264 under GPL-2.0-or-later. See the included source license
and copyright files. You may modify and rebuild these components independently
of V380Decoder.

Use Ubuntu 22.04 as in the native build container on Ubuntu 26.04 CI.
Keeping this compiler environment preserves the portable Linux glibc ABI.
Install build tools:

```sh
sudo apt-get update
sudo apt-get install -y build-essential pkg-config nasm
```

Install additional tools for the target you want to rebuild:

| Target | Additional packages |
| --- | --- |
| linux-x64 | gcc |
| linux-arm64 | gcc-aarch64-linux-gnu libc6-dev-arm64-cross |
| linux-arm | gcc-arm-linux-gnueabihf libc6-dev-armhf-cross |
| win-x64 | gcc-mingw-w64-x86-64 |
| win-x86 | gcc-mingw-w64-i686 |

From the extracted archive directory, run (replace the target as appropriate):

```sh
FFMPEG_SOURCE_DIR="$PWD" bash ./build-ffmpeg.sh linux-x64 "$PWD/rebuilt"
```

The build script uses the local source trees (including any modifications you
make); it does not fetch another copy from the network. The build info file
provided next to each shipped executable identifies the target, upstream
revisions, build OS, compiler and installed package versions. The builds
statically link FFmpeg and x264, use the system glibc dynamically on Linux,
and use the MinGW compiler runtime and Windows system libraries on Windows.
This is a recipe for rebuilding the binary, not a guarantee of
byte-for-byte reproducibility across environments.
