#!/usr/bin/env bash
# Build the small, offline FFmpeg distribution used by Docker and release workflows.
set -euo pipefail

rid=${1:?Usage: build-ffmpeg.sh RID OUTPUT_DIR}
dest=$(realpath -m "${2:?Missing output directory}")
repo=$(cd "$(dirname "$0")/.." && pwd)
# Auditable immutable upstream source commits (FFmpeg release/9.1 (post-9.1 fixes); x264 stable).
ffmpeg_commit=6348f3be9f19bfe5c84143d41e4e93fc566030c9
x264_commit=31e19f92f00c7003fa115047ce50978bc98c3a0d
case "$rid" in
  linux-x64)   host=x86_64-linux-gnu;    arch=x86_64; os=linux;   ext="" ;;
  linux-arm64) host=aarch64-linux-gnu;   arch=aarch64; os=linux;  ext="" ;;
  linux-arm)   host=arm-linux-gnueabihf; arch=arm; os=linux;      ext="" ;;
  win-x64)     host=x86_64-w64-mingw32;  arch=x86_64; os=mingw32; ext=.exe ;;
  win-x86)     host=i686-w64-mingw32;    arch=x86; os=mingw32;    ext=.exe ;;
  *) echo "Unsupported RID: $rid" >&2; exit 1 ;;
esac
work=$(mktemp -d)
cleanup() {
  local status=$?
  if (( status != 0 )); then
    for log in "$work/x264/config.log" "$work/ffmpeg/ffbuild/config.log"; do
      if [[ -f "$log" ]]; then echo "=== $log ===" >&2; tail -n 100 "$log" >&2; fi
    done
  fi
  rm -rf "$work"
}
trap cleanup EXIT
prefix="$work/prefix"
mkdir -p "$dest" "$prefix"

checkout() {
  local url=$1 sha=$2 target=$3
  git init -q "$target"
  git -C "$target" remote add origin "$url"
  git -C "$target" fetch -q --depth=1 origin "$sha"
  git -C "$target" checkout -q --detach FETCH_HEAD
  test "$(git -C "$target" rev-parse HEAD)" = "$sha"
}
if [[ -n "${FFMPEG_SOURCE_DIR:-}" ]]; then
  cp -a "$FFMPEG_SOURCE_DIR/ffmpeg" "$work/ffmpeg"
  cp -a "$FFMPEG_SOURCE_DIR/x264" "$work/x264"
else
  checkout https://github.com/FFmpeg/FFmpeg.git "$ffmpeg_commit" "$work/ffmpeg"
  checkout https://github.com/mirror/x264.git "$x264_commit" "$work/x264"
fi

jobs=${BUILD_JOBS:-2}
# Link the codec libraries statically, but use the Linux system libc dynamically.
# On Windows use the MinGW runtimes and OS DLLs without a separate codec DLL.
system_ldflags=""
if [[ "$os" == mingw32 ]]; then system_ldflags="-static"; fi
(
  cd "$work/x264"
  ./configure --host="$host" --cross-prefix="$host-" --prefix="$prefix" \
      --enable-static --disable-cli --disable-opencl --enable-pic
  make -j"$jobs"
  make install
)
(
  cd "$work/ffmpeg"
  export PKG_CONFIG_LIBDIR="$prefix/lib/pkgconfig"
  export PKG_CONFIG_PATH="$prefix/lib/pkgconfig"
  ./configure --arch="$arch" --target-os="$os" --cross-prefix="$host-" \
    --enable-cross-compile --enable-static --disable-shared --enable-gpl --enable-libx264 \
    --pkg-config=pkg-config --pkg-config-flags=--static --extra-cflags="-I$prefix/include" \
    --extra-ldflags="-L$prefix/lib $system_ldflags" \
    --disable-autodetect --disable-network --disable-doc --disable-debug \
    --disable-ffplay --disable-ffprobe --disable-everything --enable-ffmpeg --enable-swresample \
    --enable-protocol=pipe,file --enable-demuxer=h264,hevc,mjpeg,rawvideo,image2,image2pipe,aac \
    --enable-muxer=h264,mjpeg,image2,image2pipe,rawvideo,null,pcm_s16le \
    --enable-parser=h264,hevc,mjpeg,aac --enable-decoder=h264,hevc,mjpeg,rawvideo,aac \
    --enable-encoder=libx264,mjpeg,rawvideo,pcm_s16le --enable-filter=scale,format,null,buffer,buffersink,trim,setpts,fps,aresample,aformat,anull,abuffer,abuffersink,atrim,asetpts
  make -j"$jobs"
  cp "ffmpeg$ext" "$dest/ffmpeg$ext"
  cp COPYING.GPLv2 "$dest/LICENSE-FFmpeg.txt"
  cp LICENSE.md "$dest/FFmpeg-LICENSE-details.md"
  cp "$work/x264/COPYING" "$dest/LICENSE-x264.txt"
)
# Include source/build provenance and the corresponding source in the release.
cat > "$dest/FFmpeg-NOTICE.txt" <<NOTICE
FFmpeg, built with GPL libx264 (GPL-2.0-or-later)
FFmpeg source: https://github.com/FFmpeg/FFmpeg/commit/$ffmpeg_commit
x264 source: https://github.com/mirror/x264/commit/$x264_commit
Target: $rid
FFmpeg and x264 are separate third-party software, not authored by V380Decoder.
FFmpeg: https://ffmpeg.org/ ; x264: https://www.videolan.org/developers/x264.html
The corresponding source and build instructions can be downloaded from the
same GitHub release page as this binary, in ffmpeg-sources.tar.gz, or found
in the Docker image at /app/ffmpeg-sources.tar.gz.
License texts are included alongside the binary. The software is distributed
without warranty; see the included license texts.
NOTICE
{
  echo "Target: $rid"
  echo "FFmpeg commit: $ffmpeg_commit"
  echo "x264 commit: $x264_commit"
  cat /etc/os-release
  "$host-gcc" --version
  if command -v dpkg-query >/dev/null; then
    dpkg-query -W -f='${Package} ${Version}\n' | sort
  fi
} > "$dest/FFmpeg-build-info.txt"
# Preserve the notices for the distro-provided compiler/runtime packages used
# in the build (particularly the MinGW runtime on Windows).
if [[ -d /usr/share/doc ]]; then
  {
    for doc in /usr/share/doc/{gcc-*,libgcc-*,mingw-w64*,libwinpthread*}/copyright; do
      [[ -f "$doc" ]] || continue
      printf '\n=== %s ===\n' "$doc"
      cat "$doc"
    done
  } > "$dest/FFmpeg-toolchain-notices.txt"
fi
(
  cd "$dest"
  sha256sum "ffmpeg$ext" > FFmpeg.sha256
)
if [[ -z "${FFMPEG_SOURCE_DIR:-}" && ( "$rid" == linux-x64 || "${FFMPEG_PACKAGE_SOURCE:-0}" == 1 ) ]]; then
  mkdir -p "$work/sources"
  git -C "$work/ffmpeg" archive --prefix=ffmpeg/ "$ffmpeg_commit" | tar -xf - -C "$work/sources"
  git -C "$work/x264" archive --prefix=x264/ "$x264_commit" | tar -xf - -C "$work/sources"
  cp "$repo/scripts/build-ffmpeg.sh" "$work/sources/"
  cp "$repo/scripts/FFmpeg-SOURCE-README.md" "$work/sources/README.md"
  cp "$repo/.github/workflows/ffmpeg-build.yml" "$work/sources/"
  cp "$repo/Dockerfile" "$work/sources/"
  cp "$dest/FFmpeg-NOTICE.txt" "$work/sources/"
  tar -czf "$dest/ffmpeg-sources.tar.gz" -C "$work/sources" .
fi
