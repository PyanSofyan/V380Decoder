using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Xml.Linq;
using Microsoft.AspNetCore.Http;
using V380Decoder.src;
using Xunit;

namespace V380Decoder.Tests;

public class RtpAacTests
{
    // Structural test fixture only, not necessarily decodable AAC. The
    // real synthetic AAC fixture is shared with the FFmpeg streaming tests.
    private static byte[] Adts(byte[] au, bool crc = false)
    {
        int header = crc ? 9 : 7, size = au.Length + header;
        Assert.InRange(size, header + 1, 8191);
        byte[] frame = new byte[size];
        frame[0] = 0xff;
        frame[1] = crc ? (byte)0xf0 : (byte)0xf1;
        frame[2] = 0x6c;
        frame[3] = (byte)(0x40 | (size >> 11));
        frame[4] = (byte)(size >> 3);
        frame[5] = (byte)((size << 5) | 0x1f);
        frame[6] = 0xfc;
        if (crc) { frame[7] = 0x12; frame[8] = 0x34; }
        au.CopyTo(frame, header);
        return frame;
    }

    [Fact]
    public void StripsBothHeaderLengthsAndRejectsWholeMalformedBatch()
    {
        byte[] one = [1, 2, 3], two = [4, 5, 6, 7];
        byte[] batch = [..Adts(one), ..Adts(two, true)];
        Assert.True(RtpAac.TrySplitAdts(batch, out var units));
        Assert.Equal(2, units.Length);
        Assert.Equal(one, units[0]);
        Assert.Equal(two, units[1]);
        Assert.False(RtpAac.TrySplitAdts(batch[..^1], out units));
        Assert.Empty(units);
        Assert.False(RtpAac.TrySplitAdts([..batch, 0], out _));
        var wrongProfile = Adts(one);
        wrongProfile[2] ^= 0x40;
        Assert.False(RtpAac.TrySplitAdts(wrongProfile, out _));
        Assert.False(RtpAac.TrySplitAdts(Enumerable.Repeat(Adts(one), 17).SelectMany(x => x).ToArray(), out _));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(1196)]
    [InlineData(1197)]
    [InlineData(2392)]
    [InlineData(8191)]
    public void Rfc3640FragmentHeadersUseFullSizeAndLastMarker(int size)
    {
        byte[] au = Enumerable.Range(0, size).Select(i => (byte)i).ToArray();
        var packets = RtpAac.Packetize(au).ToArray();
        Assert.Equal((size + 1195) / 1196, packets.Length);
        for (int i = 0; i < packets.Length; i++)
        {
            var packet = packets[i];
            Assert.InRange(packet.Payload.Length, 5, 1200);
            Assert.Equal(16, BinaryPrimitives.ReadUInt16BigEndian(packet.Payload));
            Assert.Equal(size << 3, BinaryPrimitives.ReadUInt16BigEndian(packet.Payload.AsSpan(2)));
            Assert.Equal(i == packets.Length - 1, packet.Marker);
        }
        Assert.Equal(au, packets.SelectMany(p => p.Payload.Skip(4)).ToArray());
    }

    [Fact]
    public void RejectsUnrepresentableRawAccessUnit()
    {
        Assert.Throws<ArgumentException>(() => RtpAac.Packetize([]).ToArray());
        Assert.Throws<ArgumentException>(() => RtpAac.Packetize(new byte[8192]).ToArray());
    }

    [Fact]
    public void SdpHasExactAacConfigAndKeepsLegacyDefault()
    {
        var aac = new RtspServer(0, false, "", "", RtspAudioCodec.Aac);
        var legacy = new RtspServer(0, false, "", "");
        try
        {
            RtspSdpTests.Prime(aac);
            RtspSdpTests.Prime(legacy);
            string sdp = aac.BuildSdp();
            Assert.Contains("m=audio 0 RTP/AVP 99\r\n", sdp);
            Assert.Contains("a=rtpmap:99 MPEG4-GENERIC/8000/1\r\n", sdp);
            Assert.Contains("a=fmtp:99 streamtype=5;profile-level-id=15;mode=AAC-hbr;config=1588;sizeLength=13;indexLength=3;indexDeltaLength=3;constantDuration=1024\r\n", sdp);
            Assert.Contains("a=control:trackID=1\r\n", sdp);
            Assert.Contains("a=rtpmap:8 PCMA/8000/1\r\n", legacy.BuildSdp());
            Assert.DoesNotContain("AAC-hbr", legacy.BuildSdp());
            RtspAudio.ValidateOnvif(RtspAudioCodec.Aac, true);
            Assert.Throws<ArgumentException>(() => RtspAudio.BytesPerSample(RtspAudioCodec.Aac));
        }
        finally { aac.Dispose(); legacy.Dispose(); }
    }

    [Theory]
    [InlineData(OnvifSoap.Media1, "AAC")]
    [InlineData(OnvifSoap.Media2, "MPEG4-GENERIC")]
    public void OnvifAdvertisesAacAndObservedBitrate(string service, string encoding)
    {
        using var cam = Camera(OutputMode.Rtsp);
        Assert.Equal(0, cam.AacBitrateKbps);
        cam.HandleAudioFrame(0x18, AacAudioTests.Frame(1, AacAudioTests.Adts), false, OutputMode.Rtsp, null, null);
        cam.HandleAudioFrame(0x18, AacAudioTests.Frame(2, AacAudioTests.Adts), false, OutputMode.Rtsp, null, null);
        Assert.True(cam.AacBitrateKbps > 0);
        var context = new DefaultHttpContext();
        XDocument Reply(string operation) => XDocument.Parse(OnvifHandler.Handle(operation,
            OnvifCompatibilityTests.Soap(operation, service, ""), context, cam, 8080, 8554));

        foreach (string op in new[] { "GetProfiles", "GetAudioEncoderConfigurations", "GetAudioEncoderConfiguration",
                                      "GetCompatibleAudioEncoderConfigurations", "GetAudioEncoderConfigurationOptions" })
        {
            var xml = Reply(op);
            var encodings = xml.Descendants().Where(e => e.Name.LocalName == "Encoding" && e.Value != "H264").ToArray();
            Assert.NotEmpty(encodings);
            Assert.All(encodings, e => Assert.Equal(encoding, e.Value));
            if (op.EndsWith("Options"))
                Assert.Equal(cam.AacBitrateKbps.ToString(), xml.Descendants().Single(e => e.Name.LocalName == "BitrateList").Elements().Single().Value);
            else
                Assert.All(xml.Descendants().Where(e => e.Name.LocalName == "Bitrate"), e => Assert.Equal(cam.AacBitrateKbps.ToString(), e.Value));
        }
        cam.ResetAudioDecoder();
        Assert.Equal(0, cam.AacBitrateKbps);
    }

    [Fact]
    public void ExplicitAacStdoutNeverMixesInputCodecsAndDoesNotNeedFfmpeg()
    {
        using var cam = Camera(OutputMode.Audio);
        using var output = new MemoryStream();
        void Feed(byte type, uint id, byte[] data) =>
            cam.HandleAudioFrame(type, AacAudioTests.Frame(id, data), false, OutputMode.Audio, null, output);
        Feed(0x1A, 1, [0x55, 0xD5]);
        Feed(0x16, 2, AudioPayloadDecoderTests.Blocks[..256]);
        Feed(0x18, 3, AacAudioTests.Adts);
        Assert.Empty(output.ToArray());
        Feed(0x18, 4, AacAudioTests.Adts);
        Assert.Equal(AacAudioTests.Adts, output.ToArray());
        Feed(0x1A, 5, [0x55]);
        Assert.Equal(0, cam.AacBitrateKbps);
        Feed(0x18, 6, AacAudioTests.Adts);
        Feed(0x18, 7, AacAudioTests.Adts);
        Assert.Equal(AacAudioTests.Adts.Concat(AacAudioTests.Adts).ToArray(), output.ToArray());
        Assert.Equal(2, cam.GetMetrics("Test", null, 8080, 8554).audio_frames_total);
    }

    [Fact]
    public async Task TcpAndUdpPreserveAacBytesClockAndTrackIsolation()
    {
        using var cam = Camera(OutputMode.Rtsp);
        var server = new RtspServer(0, false, "", "", RtspAudioCodec.Aac);
        RtspSdpTests.Prime(server);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        var ct = deadline.Token;
        server.Start();
        try
        {
            using var tcp = new TcpClient();
            using var udpControl = new TcpClient();
            using var video = new TcpClient();
            using var udp = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
            using var rtcp = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
            foreach (var client in new[] { tcp, udpControl, video })
                await client.ConnectAsync(IPAddress.Loopback, server.BoundPort, ct);

            async Task Setup(TcpClient client, int track, string transport)
            {
                var stream = client.GetStream();
                await AudioPipelineTests.Request(stream, $"SETUP rtsp://localhost/live/trackID={track} RTSP/1.0\r\nCSeq: 1\r\nTransport: {transport}\r\n\r\n", ct);
                await AudioPipelineTests.Request(stream, "PLAY rtsp://localhost/live RTSP/1.0\r\nCSeq: 2\r\n\r\n", ct);
                await AudioPipelineTests.Request(stream, "OPTIONS rtsp://localhost/live RTSP/1.0\r\nCSeq: 3\r\n\r\n", ct);
            }
            await Setup(tcp, 1, "RTP/AVP/TCP;unicast;interleaved=10-11");
            await Setup(udpControl, 1, $"RTP/AVP;unicast;client_port={((IPEndPoint)udp.Client.LocalEndPoint).Port}-{((IPEndPoint)rtcp.Client.LocalEndPoint).Port}");
            await Setup(video, 0, "RTP/AVP/TCP;unicast;interleaved=6-7");

            void Feed(byte type, uint id, byte[] data) => cam.HandleAudioFrame(type,
                AacAudioTests.Frame(id, data, encrypted: true), true, OutputMode.Rtsp, server, null);
            // Real AAC, four AUs in one camera frame. First frame confirms
            // nothing, duplicate identity cannot confirm either.
            Feed(0x18, 1, AacAudioTests.Adts);
            Feed(0x18, 1, AacAudioTests.Adts);
            Assert.Equal(0, cam.AacBitrateKbps);
            Feed(0x18, 2, AacAudioTests.Adts);
            Assert.True(RtpAac.TrySplitAdts(AacAudioTests.Adts, out var units));
            ushort sequence = 0;
            uint clock = 0;
            uint? start = null;
            async Task Check(byte[] au)
            {
                var received = new List<byte>();
                while (received.Count < au.Length)
                {
                    var (channel, packet) = await AudioPipelineTests.ReadRtp(tcp.GetStream(), ct);
                    byte[] datagram = (await udp.ReceiveAsync(ct)).Buffer;
                    Assert.Equal(10, channel);
                    foreach (byte[] p in new[] { packet, datagram })
                    {
                        Assert.Equal(99, p[1] & 127);
                        Assert.Equal(sequence, BinaryPrimitives.ReadUInt16BigEndian(p.AsSpan(2)));
                        uint timestamp = BinaryPrimitives.ReadUInt32BigEndian(p.AsSpan(4));
                        start ??= timestamp;
                        Assert.Equal(clock, unchecked(timestamp - start.Value));
                        Assert.Equal(16, BinaryPrimitives.ReadUInt16BigEndian(p.AsSpan(12)));
                        Assert.Equal(au.Length << 3, BinaryPrimitives.ReadUInt16BigEndian(p.AsSpan(14)));
                        Assert.InRange(p.Length, 17, 1212);
                    }
                    // SSRC is per client; the payload is identical.
                    Assert.Equal(packet[12..], datagram[12..]);
                    received.AddRange(packet[16..]);
                    Assert.Equal(received.Count == au.Length, (packet[1] & 0x80) != 0);
                    Assert.Equal(packet[1], datagram[1]);
                    sequence++;
                }
                Assert.Equal(au, received.ToArray());
                clock += 1024;
            }

            foreach (byte[] au in units) await Check(au);
            // Wrong source codecs and a truncated batch must not appear on
            // either audio track. Then re-confirm after the codec transitions.
            Feed(0x1A, 3, [0x55, 0xD5]);
            Feed(0x16, 4, AudioPayloadDecoderTests.Blocks[..256]);
            Feed(0x18, 5, AacAudioTests.Adts[..^1]);
            Assert.Equal(0, cam.AacBitrateKbps);
            byte[] large = Enumerable.Repeat((byte)0x35, 2500).ToArray();
            byte[] batch = [..Adts(large, true), ..Adts([1, 2, 3])];
            Feed(0x18, 6, batch);
            Feed(0x18, 7, batch);
            await Check(large);
            await Check([1, 2, 3]);
            Assert.Equal(6144u, clock);

            // Video-only subscriber's first RTP packet must still be video.
            RtspSdpTests.Prime(server);
            var (videoChannel, videoRtp) = await AudioPipelineTests.ReadRtp(video.GetStream(), ct);
            Assert.Equal(6, videoChannel);
            Assert.Equal(96, videoRtp[1] & 127);
        }
        finally { cam.ResetAudioDecoder(); server.Dispose(); }
    }

    [Fact]
    public void DroppedAacUnitsStillAdvanceQueueClock()
    {
        var queue = new RtspMediaQueue();
        for (int i = 0; i <= RtspMediaQueue.MaxFrames; i++)
            Assert.True(queue.TryEnqueue(new FrameData { Payload = [1], AacAccessUnit = true },
                false, (uint)i * RtpAac.SamplesPerAccessUnit));
        Assert.Equal((0L, 1L), queue.DropCounts);
        Assert.True(queue.TryTake(out var item));
        Assert.Equal(1024u, item.Timestamp);
        queue.Stop();
    }

    private static V380Client Camera(OutputMode mode) => new("127.0.0.1", 8800, 1, "test", "test",
        SourceStream.Lan, mode, false, AudioOutputFormat.Aac, RtspAudioCodec.Aac);
}
