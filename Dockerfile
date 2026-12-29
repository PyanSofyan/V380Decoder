# The native compiler stage preserves the same glibc ABI as portable releases.
FROM --platform=$BUILDPLATFORM ubuntu:22.04 AS ffmpeg-build
ARG TARGETARCH
ARG TARGETVARIANT
ARG FFMPEG_BUILD_JOBS=2
WORKDIR /src
COPY scripts/build-ffmpeg.sh scripts/FFmpeg-SOURCE-README.md scripts/
COPY .github/workflows/ffmpeg-build.yml .github/workflows/
COPY Dockerfile .
RUN set -eux; \
    case "$TARGETARCH" in \
        amd64) rid=linux-x64; toolchain="gcc-x86-64-linux-gnu libc6-dev-amd64-cross" ;; \
        arm64) rid=linux-arm64; toolchain="gcc-aarch64-linux-gnu libc6-dev-arm64-cross" ;; \
        arm) test "$TARGETVARIANT" = v7; rid=linux-arm; toolchain="gcc-arm-linux-gnueabihf libc6-dev-armhf-cross" ;; \
        *) echo "Unsupported architecture: $TARGETARCH" >&2; exit 1 ;; \
    esac; \
    case "$TARGETARCH:$(dpkg --print-architecture)" in \
        amd64:amd64|arm64:arm64|arm:armhf) toolchain="" ;; \
    esac; \
    apt-get update; \
    apt-get install -y --no-install-recommends build-essential pkg-config nasm git ca-certificates $toolchain; \
    rm -rf /var/lib/apt/lists/*; \
    FFMPEG_PACKAGE_SOURCE=1 BUILD_JOBS="$FFMPEG_BUILD_JOBS" bash scripts/build-ffmpeg.sh "$rid" /out

FROM --platform=$BUILDPLATFORM mcr.microsoft.com/dotnet/sdk:10.0-resolute AS build
ARG TARGETARCH
WORKDIR /src
COPY V380Decoder.csproj .
RUN set -eux; \
    case "$TARGETARCH" in amd64) rid=linux-x64 ;; arm64) rid=linux-arm64 ;; arm) rid=linux-arm ;; *) exit 1 ;; esac; \
    dotnet restore V380Decoder.csproj -r "$rid" -p:SelfContained=false
COPY Program.cs .
COPY src/ src/
RUN set -eux; \
    case "$TARGETARCH" in amd64) rid=linux-x64 ;; arm64) rid=linux-arm64 ;; arm) rid=linux-arm ;; *) exit 1 ;; esac; \
    dotnet publish V380Decoder.csproj -c Release -r "$rid" --self-contained false --no-restore -o /app

FROM mcr.microsoft.com/dotnet/aspnet:10.0-resolute
ENV V380_MJPEG_IDLE_TIMEOUT_SECONDS=5
WORKDIR /app
COPY --from=build /app .
COPY --from=ffmpeg-build /out/ /app/
RUN ln -s /app/ffmpeg /usr/local/bin/ffmpeg
EXPOSE 8554/tcp 8080/tcp
ENTRYPOINT ["./V380Decoder"]
