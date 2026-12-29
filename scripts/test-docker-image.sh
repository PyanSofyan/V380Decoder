#!/usr/bin/env bash
# Check the actual final Docker image, not just the intermediate compiler stage.
set -euo pipefail
export V380_TEST_IMAGE=${1:?Usage: test-docker-image.sh IMAGE PLATFORM}
export V380_TEST_PLATFORM=${2:?Missing target platform}
repo=$(cd "$(dirname "$0")/.." && pwd)
pin=$(sed -n 's/^ffmpeg_commit=//p' "$repo/scripts/build-ffmpeg.sh")
docker run --rm --platform "$V380_TEST_PLATFORM" --entrypoint sh "$V380_TEST_IMAGE" -ec '
  . /etc/os-release
  test "$ID" = ubuntu
  test "$VERSION_ID" = 26.04
  test "$V380_MJPEG_IDLE_TIMEOUT_SECONDS" = 5
  cd /app
  test "$(command -v ffmpeg)" = /usr/local/bin/ffmpeg
  test "$(readlink -f "$(command -v ffmpeg)")" = /app/ffmpeg
  sha256sum -c FFmpeg.sha256
  grep -Fx "FFmpeg commit: $1" FFmpeg-build-info.txt
  for file in LICENSE-FFmpeg.txt LICENSE-x264.txt FFmpeg-LICENSE-details.md FFmpeg-NOTICE.txt FFmpeg-build-info.txt ffmpeg-sources.tar.gz; do
    test -s "$file"
  done
  tar -tzf ffmpeg-sources.tar.gz > /tmp/ffmpeg-sources
  grep -Fx ./ffmpeg/configure /tmp/ffmpeg-sources
  grep -Fx ./x264/configure /tmp/ffmpeg-sources
  grep -Fx ./build-ffmpeg.sh /tmp/ffmpeg-sources
  ffmpeg -version
  dotnet --list-runtimes
' sh "$pin"
docker run --rm --platform "$V380_TEST_PLATFORM" "$V380_TEST_IMAGE" --help
work=$(mktemp -d)
trap 'rm -rf "$work"' EXIT
cat > "$work/ffmpeg" <<'WRAPPER'
#!/bin/sh
exec docker run --rm -i --platform "$V380_TEST_PLATFORM" --entrypoint /app/ffmpeg "$V380_TEST_IMAGE" "$@"
WRAPPER
chmod +x "$work/ffmpeg"
python3 "$repo/scripts/test-bundled-ffmpeg.py" "$work/ffmpeg"
