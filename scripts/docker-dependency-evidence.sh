#!/usr/bin/env bash
# Record actual runtime/native inputs separately from the automated image SBOM.
set -euo pipefail

image=${1:?image required}
platform=${2:?platform required}
out=${3:?output directory required}
case "$platform" in
    linux/amd64|linux/arm64|linux/arm/v7) ;;
    *) echo "Unsupported image platform: $platform" >&2; exit 1 ;;
esac
mkdir -p "$out"
[[ "${GITHUB_SHA:?source commit required}" =~ ^[0-9a-f]{40}$ ]]
image_id=$(docker image inspect --format '{{.Id}}' "$image")
[[ "$image_id" =~ ^sha256:[0-9a-f]{64}$ ]]
printf 'Source commit: %s\nPlatform: %s\nImage ID: %s\n' \
    "$GITHUB_SHA" "$platform" "$image_id" > "$out/image-info.txt"
docker run --rm --network none --platform "$platform" --entrypoint dotnet "$image" \
    --list-runtimes > "$out/dotnet-runtimes.txt"
cid=$(docker create --platform "$platform" "$image")
trap 'docker rm "$cid" >/dev/null' EXIT
docker cp "$cid:/app/FFmpeg-build-info.txt" "$out/FFmpeg-build-info.txt"
docker cp "$cid:/app/FFmpeg.sha256" "$out/FFmpeg.sha256"
docker cp "$cid:/app/FFmpeg-NOTICE.txt" "$out/FFmpeg-NOTICE.txt"
for path in image-info.txt dotnet-runtimes.txt FFmpeg-build-info.txt FFmpeg.sha256 FFmpeg-NOTICE.txt; do
    test -s "$out/$path"
done
