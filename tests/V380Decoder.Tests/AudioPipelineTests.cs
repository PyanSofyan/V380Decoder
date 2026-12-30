using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Text;
using V380Decoder.src;
using Xunit;

namespace V380Decoder.Tests;

public class AudioPipelineTests
{
    [Theory]
    [InlineData("pcma", AudioOutputFormat.Pcma)]
    [InlineData("PCM", AudioOutputFormat.Pcm)]
    [InlineData("PCMU", AudioOutputFormat.Pcmu)]
    [InlineData("native", AudioOutputFormat.Native)]
    [InlineData("AAC", AudioOutputFormat.Aac)]
    public void ParsesAudioFormat(string value, AudioOutputFormat expected)
        => Assert.Equal(expected, AudioOutput.Parse(value));

    [Theory]
    [InlineData("")]
    [InlineData("mp3")]
    [InlineData("--output")]
    public void RejectsUnknownAudioFormat(string value)
        => Assert.Throws<ArgumentException>(() => AudioOutput.Parse(value));

    [Theory]
    [InlineData(AudioOutputFormat.Pcma)]
    [InlineData(AudioOutputFormat.Pcm)]
    [InlineData(AudioOutputFormat.Pcmu)]
    [InlineData(AudioOutputFormat.Native)]
    public void StdoutAudioWritesRequestedFormat(AudioOutputFormat format)
    {
        using var client = Client(OutputMode.Audio, format);
        using var stdout = new MemoryStream();
        byte[] block = AudioPayloadDecoderTests.Blocks[..256];
        byte[] frame = AudioPayloadDecoderTests.Frame(16, true, new byte[16], 1, block);
        client.HandleAudioFrame(0x16, frame, true, OutputMode.Audio, null, stdout);
        Assert.Empty(stdout.ToArray());
        client.HandleAudioFrame(0x16, AudioPayloadDecoderTests.WithId(frame, 2), true, OutputMode.Audio, null, stdout);
        byte[] expected = format switch
        {
            AudioOutputFormat.Pcm => ImaAdpcm.DecodeToPcm(block),
            AudioOutputFormat.Pcmu => ImaAdpcm.DecodeToMulaw(block),
            AudioOutputFormat.Native => block,
            _ => ImaAdpcm.DecodeToAlaw(block)
        };
        Assert.Equal(expected, stdout.ToArray());
        // A codec change is safe for normalized outputs, but not a raw native stream.
        byte[] legacy = [..new byte[16], 0xD5, 0x55];
        client.HandleAudioFrame(0x1A, legacy, false, OutputMode.Audio, null, stdout);
        byte[] tail = format switch
        {
            AudioOutputFormat.Native => [],
            AudioOutputFormat.Pcm => ImaAdpcm.DecodeAlawToPcm(legacy.AsSpan(16)),
            AudioOutputFormat.Pcmu => ImaAdpcm.DecodeAlawToMulaw(legacy.AsSpan(16)),
            _ => legacy[16..]
        };
        Assert.Equal(expected.Concat(tail).ToArray(), stdout.ToArray());
        var metrics = client.GetMetrics("Test", null, 8080, 8554);
        Assert.Equal(stdout.Length, metrics.audio_bytes_total);
        Assert.Equal(format == AudioOutputFormat.Native ? 1 : 2, metrics.audio_frames_total);
        Assert.Equal(format == AudioOutputFormat.Native ? 2 : 1, metrics.audio_skipped_frames_total);
    }

    [Fact]
    public void VideoOnlySkipsDetectionAndOutput()
    {
        using var client = Client(OutputMode.Video, AudioOutputFormat.Pcma);
        using var stdout = new MemoryStream();
        byte[] block = AudioPayloadDecoderTests.Blocks[..256];
        byte[] frame = AudioPayloadDecoderTests.Frame(16, false, new byte[16], 1, block);
        client.HandleAudioFrame(0x16, frame, false, OutputMode.Video, null, stdout);
        client.HandleAudioFrame(0x16, AudioPayloadDecoderTests.WithId(frame, 2), false, OutputMode.Video, null, stdout);
        Assert.Empty(stdout.ToArray());
        var metrics = client.GetMetrics("Test", null, 8080, 8554);
        Assert.Equal(0, metrics.audio_frames_total);
        Assert.Equal(0, metrics.audio_skipped_frames_total);
        // The skipped frames must not have primed the decoder.
        client.HandleAudioFrame(0x16, AudioPayloadDecoderTests.WithId(frame, 3), false, OutputMode.Audio, null, stdout);
        Assert.Empty(stdout.ToArray());
        client.HandleAudioFrame(0x16, AudioPayloadDecoderTests.WithId(frame, 4), false, OutputMode.Audio, null, stdout);
        Assert.Equal(505, stdout.Length);
    }

    [Theory]
    [InlineData(AudioOutputFormat.Pcma, RtspAudioCodec.Pcma)]
    [InlineData(AudioOutputFormat.Pcmu, RtspAudioCodec.Pcmu)]
    [InlineData(AudioOutputFormat.Pcm, RtspAudioCodec.L16)]
    [InlineData(AudioOutputFormat.Aac, RtspAudioCodec.Aac)]
    public void AudioFormatMapsToRtspEncoding(AudioOutputFormat format, RtspAudioCodec codec) =>
        Assert.Equal(codec, RtspAudio.FromOutputFormat(format));

    [Fact]
    public void NativeOutputIsNotAnRtpEncoding() =>
        Assert.Throws<ArgumentException>(() => RtspAudio.FromOutputFormat(AudioOutputFormat.Native));

    [Fact]
    public void OnvifRejectsL16ButAllowsBothG711Encodings()
    {
        RtspAudio.ValidateOnvif(RtspAudioCodec.Pcma, true);
        RtspAudio.ValidateOnvif(RtspAudioCodec.Pcmu, true);
        RtspAudio.ValidateOnvif(RtspAudioCodec.L16, false);
        Assert.Throws<ArgumentException>(() => RtspAudio.ValidateOnvif(RtspAudioCodec.L16, true));
    }

    [Theory]
    [InlineData(RtspAudioCodec.Pcma, "PCMA")]
    [InlineData(RtspAudioCodec.Pcmu, "PCMU")]
    public void OnvifProfileMatchesRtspG711Encoding(RtspAudioCodec codec, string name)
    {
        using var client = Client(OutputMode.Rtsp, AudioOutputFormat.Pcma, codec);
        var context = new Microsoft.AspNetCore.Http.DefaultHttpContext();
        const string request = """
            <s:Envelope xmlns:s="http://www.w3.org/2003/05/soap-envelope" xmlns:trt="http://www.onvif.org/ver10/media/wsdl">
              <s:Body><trt:GetProfile><trt:ProfileToken>Profile_1</trt:ProfileToken></trt:GetProfile></s:Body>
            </s:Envelope>
            """;
        var response = System.Xml.Linq.XDocument.Parse(OnvifHandler.Handle("GetProfile", request, context, client, 8080, 8554));
        var audio = Assert.Single(response.Descendants().Where(e => e.Name.LocalName == "AudioEncoderConfiguration"));
        Assert.Equal(name, Assert.Single(audio.Elements().Where(e => e.Name.LocalName == "Name")).Value);
        Assert.Equal("G711", Assert.Single(audio.Elements().Where(e => e.Name.LocalName == "Encoding")).Value);
    }

    [Theory]
    [InlineData(RtspAudioCodec.Pcma, 8, 1, "PCMA")]
    [InlineData(RtspAudioCodec.Pcmu, 0, 1, "PCMU")]
    [InlineData(RtspAudioCodec.L16, 98, 2, "L16")]
    public async Task EncryptedImaToRtpPreservesPayloadClockAndNegotiatedTracksAfterLossAndReset(RtspAudioCodec codec, int pt, int bytesPerSample, string name)
    {
        using var client = Client(OutputMode.Rtsp, AudioOutputFormat.Native, codec); // stdout format is independent.
        var server = new RtspServer(0, false, "", "", codec);
        RtspSdpTests.Prime(server);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        server.Start();
        try
        {
            using var video = new TcpClient();
            using var audio = new TcpClient();
            await video.ConnectAsync(IPAddress.Loopback, server.BoundPort, deadline.Token);
            await audio.ConnectAsync(IPAddress.Loopback, server.BoundPort, deadline.Token);
            NetworkStream v = video.GetStream(), a = audio.GetStream();
            await Request(v, "SETUP rtsp://localhost/live/trackID=0 RTSP/1.0\r\nCSeq: 1\r\nTransport: RTP/AVP/TCP;unicast;interleaved=6-7\r\n\r\n", deadline.Token);
            await Request(a, "SETUP rtsp://localhost/live/trackID=1 RTSP/1.0\r\nCSeq: 1\r\nTransport: RTP/AVP/TCP;unicast;interleaved=10-11\r\n\r\n", deadline.Token);
            await Request(v, "PLAY rtsp://localhost/live RTSP/1.0\r\nCSeq: 2\r\n\r\n", deadline.Token);
            await Request(a, "PLAY rtsp://localhost/live RTSP/1.0\r\nCSeq: 2\r\n\r\n", deadline.Token);
            // A subsequent request confirms the read loop has finished PLAY.
            await Request(v, "OPTIONS rtsp://localhost/live RTSP/1.0\r\nCSeq: 3\r\n\r\n", deadline.Token);
            await Request(a, "OPTIONS rtsp://localhost/live RTSP/1.0\r\nCSeq: 3\r\n\r\n", deadline.Token);

            byte[] block = AudioPayloadDecoderTests.Blocks[..256];
            byte[] packet = AudioPayloadDecoderTests.Frame(16, true, new byte[16], 1, block);
            byte[] expected = codec switch
            {
                RtspAudioCodec.Pcma => ImaAdpcm.DecodeToAlaw(block),
                RtspAudioCodec.Pcmu => ImaAdpcm.DecodeToMulaw(block),
                _ => ImaAdpcm.DecodeToPcm(block, bigEndian: true)
            };
            uint clock = 0; ushort sequence = 0;
            uint? start = null;
            void Feed(uint id) => client.HandleAudioFrame(0x16, AudioPayloadDecoderTests.WithId(packet, id),
                true, OutputMode.Rtsp, server, null);

            // Confirmation and duplicate do not emit audio.
            Feed(1);
            Feed(1);
            // Over twelve seconds of synthetic audio, with a missing frame and
            // a decoder reset representing a new media session. RTP advances
            // only by samples actually transmitted, without a clock reset.
            for (uint id = 2; id <= 205; id++)
            {
                if (id == 80)
                {
                    client.HandleAudioFrame(0x16, new byte[8], true, OutputMode.Rtsp, server, null);
                    continue;
                }
                if (id == 130) client.ResetAudioDecoder();
                Feed(id);
                if (id is 81 or 130) continue; // fresh confirmation
                var received = new List<byte>();
                while (received.Count < expected.Length)
                {
                    var (channel, rtp) = await ReadRtp(a, deadline.Token);
                    Assert.Equal(10, channel);
                    Assert.Equal(pt, rtp[1] & 127);
                    Assert.Equal(0, (rtp.Length - 12) % bytesPerSample);
                    Assert.Equal(sequence++, BinaryPrimitives.ReadUInt16BigEndian(rtp.AsSpan(2)));
                    uint timestamp = BinaryPrimitives.ReadUInt32BigEndian(rtp.AsSpan(4));
                    start ??= timestamp;
                    Assert.Equal(clock, unchecked(timestamp - start.Value));
                    received.AddRange(rtp[12..]);
                    clock += (uint)((rtp.Length - 12) / bytesPerSample);
                }
                Assert.Equal(expected, received.ToArray());

                if (id == 2)
                {
                    // A video-only subscriber must receive video first, never audio.
                    server.PushVideo(new FrameData { Payload = [0,0,0,1,0x65,0x11], Codec = VideoCodec.H264, FrameRate = 12 });
                    var (channel, rtp) = await ReadRtp(v, deadline.Token);
                    Assert.Equal(6, channel);
                    Assert.Equal(96, rtp[1] & 127);
                    // The audio-only subscriber must not receive that video packet;
                    // the next loop iteration verifies its next packet is audio.
                }
            }
            Assert.Equal(201u * 505u, clock);
            Assert.Contains($"m=audio 0 RTP/AVP {pt}", server.BuildSdp());
            Assert.Contains($"a=rtpmap:{pt} {name}/8000/1", server.BuildSdp());
        }
        finally { server.Dispose(); }
    }

    [Theory]
    [InlineData(RtspAudioCodec.Pcma, 8, 1)]
    [InlineData(RtspAudioCodec.Pcmu, 0, 1)]
    [InlineData(RtspAudioCodec.L16, 98, 2)]
    public async Task AacToRtpUsesNegotiatedCodecAndSampleClock(RtspAudioCodec codec, int pt, int sampleBytes)
    {
        Assert.True(FFmpegResolver.Current?.AacAudio == true);
        using var client = Client(OutputMode.Rtsp, AudioOutputFormat.Pcma, codec);
        var server = new RtspServer(0, false, "", "", codec);
        RtspSdpTests.Prime(server);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        server.Start();
        try
        {
            using var video = new TcpClient();
            using var audio = new TcpClient();
            await video.ConnectAsync(IPAddress.Loopback, server.BoundPort, deadline.Token);
            await audio.ConnectAsync(IPAddress.Loopback, server.BoundPort, deadline.Token);
            NetworkStream v = video.GetStream(), a = audio.GetStream();
            await Request(v, "SETUP rtsp://localhost/live/trackID=0 RTSP/1.0\r\nCSeq: 1\r\nTransport: RTP/AVP/TCP;unicast;interleaved=6-7\r\n\r\n", deadline.Token);
            await Request(a, "SETUP rtsp://localhost/live/trackID=1 RTSP/1.0\r\nCSeq: 1\r\nTransport: RTP/AVP/TCP;unicast;interleaved=10-11\r\n\r\n", deadline.Token);
            await Request(v, "PLAY rtsp://localhost/live RTSP/1.0\r\nCSeq: 2\r\n\r\n", deadline.Token);
            await Request(a, "PLAY rtsp://localhost/live RTSP/1.0\r\nCSeq: 2\r\n\r\n", deadline.Token);
            await Request(v, "OPTIONS rtsp://localhost/live RTSP/1.0\r\nCSeq: 3\r\n\r\n", deadline.Token);
            await Request(a, "OPTIONS rtsp://localhost/live RTSP/1.0\r\nCSeq: 3\r\n\r\n", deadline.Token);

            for (uint id = 1; id <= 2; id++)
                client.HandleAudioFrame(0x18, AacAudioTests.Frame(id, AacAudioTests.Adts, encrypted: true),
                    true, OutputMode.Rtsp, server, null);

            uint clock = 0;
            uint? start = null;
            ushort sequence = 0;
            while (clock < 4096)
            {
                var (channel, rtp) = await ReadRtp(a, deadline.Token);
                Assert.Equal(10, channel);
                Assert.Equal(pt, rtp[1] & 127);
                Assert.Equal(sequence++, BinaryPrimitives.ReadUInt16BigEndian(rtp.AsSpan(2)));
                uint timestamp = BinaryPrimitives.ReadUInt32BigEndian(rtp.AsSpan(4));
                start ??= timestamp;
                Assert.Equal(clock, unchecked(timestamp - start.Value));
                Assert.Equal(0, (rtp.Length - 12) % sampleBytes);
                clock += (uint)((rtp.Length - 12) / sampleBytes);
            }
            Assert.Equal(4096u, clock);
            server.PushVideo(new FrameData { Payload = [0,0,0,1,0x65,0x11], Codec = VideoCodec.H264, FrameRate = 12 });
            var (videoChannel, videoRtp) = await ReadRtp(v, deadline.Token);
            Assert.Equal(6, videoChannel);
            Assert.Equal(96, videoRtp[1] & 127);
        }
        finally { client.ResetAudioDecoder(); server.Dispose(); }
    }

    [Fact]
    public async Task MjpegSourceSharesConvertedImaAudioAcrossAllRtspVideoRoutes()
    {
        using var client = Client(OutputMode.Rtsp, AudioOutputFormat.Pcma);
        var server = new RtspServer(0, false, "", "", RtspAudioCodec.Pcma);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var ct = deadline.Token;
        byte[] jpeg = RtpJpegTests.Fixture();
        byte[] jpegFrame = new byte[16 + jpeg.Length];
        jpegFrame[4] = 9;
        jpegFrame[6] = 12;
        jpeg.CopyTo(jpegFrame, 16);
        client.HandleVideoFrame(9, jpegFrame, false, OutputMode.Rtsp, server, null);
        Assert.Equal(VideoCodec.Mjpeg, client.StreamInfo.Codec);
        Assert.Contains("JPEG/90000", server.BuildSdp());
        server.Start();

        try
        {
            using var auto = new TcpClient();
            using var native = new TcpClient();
            using var compatibility = new TcpClient();
            var routes = new[] { (auto, "/live"), (native, "/live/mjpeg"), (compatibility, "/live/h264") };
            foreach (var (viewer, route) in routes)
            {
                await viewer.ConnectAsync(IPAddress.Loopback, server.BoundPort, ct);
                var stream = viewer.GetStream();
                await Request(stream, $"SETUP rtsp://localhost{route}/trackID=1 RTSP/1.0\r\nCSeq: 1\r\nTransport: RTP/AVP/TCP;unicast;interleaved=2-3\r\n\r\n", ct);
                await Request(stream, $"PLAY rtsp://localhost{route} RTSP/1.0\r\nCSeq: 2\r\n\r\n", ct);
                await Request(stream, $"OPTIONS rtsp://localhost{route} RTSP/1.0\r\nCSeq: 3\r\n\r\n", ct);
            }

            byte[] block = AudioPayloadDecoderTests.Blocks[..256];
            byte[] frame = AudioPayloadDecoderTests.Frame(16, false, new byte[16], 1, block);
            client.HandleAudioFrame(0x16, frame, false, OutputMode.Rtsp, server, null);
            client.HandleAudioFrame(0x16, AudioPayloadDecoderTests.WithId(frame, 2), false, OutputMode.Rtsp, server, null);
            byte[] expected = ImaAdpcm.DecodeToAlaw(block);
            foreach (var (viewer, _) in routes)
            {
                var actual = new List<byte>();
                while (actual.Count < expected.Length)
                {
                    var (channel, rtp) = await ReadRtp(viewer.GetStream(), ct);
                    Assert.Equal(2, channel);
                    Assert.Equal(8, rtp[1] & 127);
                    actual.AddRange(rtp[12..]);
                }
                Assert.Equal(expected, actual.ToArray());
            }
            Assert.False(server.CompatibilityEncoderActive); // only audio was requested
        }
        finally { server.Dispose(); }
    }

    private static V380Client Client(OutputMode mode, AudioOutputFormat format, RtspAudioCodec codec = RtspAudioCodec.Pcma) =>
        new("127.0.0.1", 8800, 1, "test", "test", SourceStream.Lan, mode, false, format, codec);

    internal static async Task Request(NetworkStream stream, string request, CancellationToken ct)
    {
        await stream.WriteAsync(Encoding.ASCII.GetBytes(request), ct);
        var response = new List<byte>();
        var one = new byte[1];
        while (true)
        {
            await stream.ReadExactlyAsync(one.AsMemory(), ct);
            if (response.Count == 0 && one[0] == 0x24)
            {
                byte[] framing = new byte[3];
                await stream.ReadExactlyAsync(framing, ct);
                await stream.ReadExactlyAsync(new byte[BinaryPrimitives.ReadUInt16BigEndian(framing.AsSpan(1))], ct);
                continue;
            }
            response.Add(one[0]);
            int n = response.Count;
            Assert.True(n <= 16 * 1024);
            if (n >= 4 && response[n-4] == 13 && response[n-3] == 10 && response[n-2] == 13 && response[n-1] == 10)
                break;
        }
        Assert.StartsWith("RTSP/1.0 200 OK", Encoding.ASCII.GetString(response.ToArray()));
    }

    internal static async Task<(int channel, byte[] rtp)> ReadRtp(NetworkStream stream, CancellationToken ct)
    {
        while (true)
        {
            var (channel, packet) = await ReadInterleaved(stream, ct);
            if (packet.Length >= 28 && packet[0] == 0x80 && packet[1] == 200) continue;
            return (channel, packet);
        }
    }

    internal static async Task<(int channel, byte[] packet)> ReadInterleaved(NetworkStream stream, CancellationToken ct)
    {
        var header = new byte[4];
        await stream.ReadExactlyAsync(header.AsMemory(), ct);
        Assert.Equal(0x24, header[0]);
        var packet = new byte[BinaryPrimitives.ReadUInt16BigEndian(header.AsSpan(2))];
        await stream.ReadExactlyAsync(packet.AsMemory(), ct);
        return (header[1], packet);
    }
}
