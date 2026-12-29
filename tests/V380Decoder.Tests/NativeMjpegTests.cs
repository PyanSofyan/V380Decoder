using System.Diagnostics;
using System.Net.Sockets;
using System.Text;
using System.Xml.Linq;
using Microsoft.AspNetCore.Http;
using V380Decoder.src;
using Xunit;

namespace V380Decoder.Tests;

public class NativeMjpegTests
{
    // Generated from a flat 64x48 RGB image using FFmpeg (no camera/user data).
    internal static byte[] Jpeg() => Convert.FromBase64String(
        "/9j//gAQTGF2YzYxLjE5LjEwMQD/2wBDAAgEBAQEBAUFBQUFBQYGBgYGBgYGBgYGBgYHBwcICAgHBwcGBgcHCAgICAkJCQgICAgJCQoKCgwMCwsODg4RERT/xABMAAEBAAAAAAAAAAAAAAAAAAAAAwEBAQAAAAAAAAAAAAAAAAAAAAUQAQAAAAAAAAAAAAAAAAAAAAARAQAAAAAAAAAAAAAAAAAAAAD/wAARCAAwAEADARIAAhIAAxIA/9oADAMBAAIRAxEAPwCIqiYAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAP/Z");

    private static byte[] Frame(byte[] jpeg)
    {
        byte[] frame = new byte[16 + jpeg.Length];
        frame[4] = 9;
        frame[6] = 16;
        jpeg.CopyTo(frame, 16);
        return frame;
    }

    [Fact]
    public void CompleteFrameUsesExactHeaderAndDimensions()
    {
        byte[] jpeg = Jpeg();
        Assert.True(JpegPayloadDecoder.TryDecode(Frame(jpeg), out var decoded, out int w, out int h));
        Assert.Equal(jpeg, decoded);
        Assert.Equal(64, w);
        Assert.Equal(48, h);
        Assert.True(new FrameData { RawType = 9 }.IsKeyframe);
    }

    [Fact]
    public void MetadataMarkerBytesDoNotEndImage()
    {
        byte[] jpeg = Jpeg();
        byte[] withExif = [..jpeg[..2], 0xff, 0xe1, 0, 10, 69, 120, 105, 102, 0xff, 0xd9, 0, 0, ..jpeg[2..]];
        Assert.True(JpegPayloadDecoder.TryDecode(Frame(withExif), out var decoded, out _, out _));
        Assert.Equal(withExif, decoded);
    }

    [Fact]
    public void RejectsWrongOffsetTruncationPaddingAndInvalidSizes()
    {
        byte[] jpeg = Jpeg();
        byte[] wrongOffset = [0, ..jpeg];
        Assert.False(JpegPayloadDecoder.TryDecode(Frame(wrongOffset), out _, out _, out _));
        for (int i = 0; i < jpeg.Length; i++)
            Assert.False(JpegPayloadDecoder.TryDecode(Frame(jpeg[..i]), out _, out _, out _));
        Assert.False(JpegPayloadDecoder.TryDecode(Frame([..jpeg, 0]), out _, out _, out _));
        Assert.False(JpegPayloadDecoder.TryDecode(Frame([..jpeg, ..jpeg]), out _, out _, out _));
        Assert.False(JpegPayloadDecoder.TryDecode(Frame(new byte[JpegPayloadDecoder.MaximumBytes + 1]), out _, out _, out _));
        int sof = Array.FindIndex(jpeg, x => x == 0xc0);
        Assert.True(sof > 0);
        jpeg[sof + 4] = 0xff;
        jpeg[sof + 5] = 0xff;
        Assert.False(JpegPayloadDecoder.TryDecode(Frame(jpeg), out _, out _, out _));
    }

    [Fact]
    public void FragmentGapsAndOversizedAssembliesAreRejected()
    {
        byte[] frame = Frame(Jpeg());
        var assembler = new V380Client.FragmentAssembler("MJPEG", frame.Length);
        Assert.False(assembler.TryAppend(9, 3, 0, frame[..20], 20, out _));
        Assert.False(assembler.TryAppend(9, 3, 2, frame[20..], frame.Length - 20, out _));
        Assert.False(assembler.TryAppend(9, 2, 0, frame, frame.Length, out _));
        Assert.False(assembler.TryAppend(9, 2, 1, new byte[1], 1, out _));
        Assert.True(assembler.TryAppend(9, 1, 0, frame, frame.Length, out var assembled));
        Assert.Equal(frame, assembled);
    }

    [Fact]
    public async Task ReassembledSourceFrameReachesStdoutAndSnapshotEvenWhenDecryptRequested()
    {
        byte[] jpeg = Jpeg(), data = Frame(jpeg);
        var assembler = new V380Client.FragmentAssembler("MJPEG", JpegPayloadDecoder.MaximumBytes + 16);
        Assert.False(assembler.TryAppend(9, 2, 0, data[..40], 40, out _));
        Assert.True(assembler.TryAppend(9, 2, 1, data[40..], data.Length - 40, out byte[] assembled));
        using var camera = new V380Client("127.0.0.1", 1, 1, "test", "test", SourceStream.Lan, OutputMode.Video, false);
        using var output = new MemoryStream();
        camera.HandleVideoFrame(9, assembled, true, OutputMode.Video, null, output);
        Assert.Equal(jpeg, output.ToArray());
        Assert.Equal(jpeg, await camera.snapshotManager.GetSnapshotAsync());
        Assert.Equal(VideoCodec.Mjpeg, camera.StreamInfo.Codec);
        Assert.Equal(64, camera.StreamInfo.Width);
        Assert.Equal(16, camera.StreamInfo.FrameRate);
        camera.HandleVideoFrame(9, Frame(jpeg[..^1]), true, OutputMode.Video, null, output);
        Assert.Equal(jpeg, output.ToArray());
    }

    [Fact]
    public async Task NativeSnapshotAndPreviewWorkWithoutFFmpegAndResetCleanly()
    {
        using var snapshots = new SnapshotManager(null, TimeSpan.Zero);
        byte[] jpeg = Jpeg();
        Assert.False(snapshots.IsAvailable);
        snapshots.UpdateFrame(jpeg, 64, 48, true, VideoCodec.Mjpeg);
        Assert.True(snapshots.IsAvailable);
        Assert.Equal(jpeg, await snapshots.GetSnapshotAsync());
        var received = new List<byte[]>();
        using (snapshots.Subscribe(received.Add))
        {
            snapshots.UpdateFrame(jpeg, 64, 48, true, VideoCodec.Mjpeg);
            Assert.Equal(jpeg, Assert.Single(received));
            Assert.Equal(0, snapshots.MjpegProcessId);
        }
        Assert.Equal(jpeg, await snapshots.GetSnapshotAsync());
        snapshots.ResetStream();
        Assert.False(snapshots.IsAvailable);
        Assert.Null(await snapshots.GetSnapshotAsync());
    }

    [Theory]
    [InlineData(OnvifSoap.Media1)]
    [InlineData(OnvifSoap.Media2)]
    public void OnvifAdvertisesActualH264OutputAndRequiresEncoder(string ns)
    {
        var ctx = new DefaultHttpContext();
        ctx.Request.Host = new HostString("127.0.0.1", 8080);
        var info = new VideoStreamInfo(VideoCodec.Mjpeg, 64, 48, 16);
        string Reply(string action, bool available) => OnvifMedia.Handle(new OnvifSoap(
            $"<s:Envelope xmlns:s='{OnvifSoap.Soap12}'><s:Body><m:{action} xmlns:m='{ns}'/></s:Body></s:Envelope>"),
            ctx, info, 8554, compatibilityAvailable: available);
        var profiles = XDocument.Parse(Reply("GetProfiles", true));
        Assert.Equal(2, profiles.Descendants().Count(e => e.Name.LocalName == "Profiles"));
        Assert.All(profiles.Descendants().Where(e => e.Name.LocalName == "Encoding" && e.Value.StartsWith("H")), e => Assert.Equal("H264", e.Value));
        Assert.Contains("H264", Reply("GetProfiles", true));
        Assert.Contains("ActionNotSupported", Reply("GetProfiles", false));
        Assert.Contains("/live/h264", Reply("GetStreamUri", true));
    }

    [Fact]
    public async Task NativeJpegProducesRealH264ThroughSharedEncoder()
    {
        Assert.True(FFmpegResolver.Current?.MjpegCompatibility == true, "FFmpeg MJPEG decoder and libx264 required");
        using var output = new MemoryStream();
        var produced = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int frames = 0;
        var encoder = new H264CompatibilityStream(new VideoStreamInfo(VideoCodec.Mjpeg, 64, 48, 12), frame =>
        {
            Assert.Equal(VideoCodec.H264, frame.Codec);
            lock (output) output.Write(frame.Payload);
            if (Interlocked.Increment(ref frames) >= 3) produced.TrySetResult();
        });
        try
        {
            byte[] jpeg = Jpeg();
            for (int i = 0; i < 160 && !produced.Task.IsCompleted; i++)
            {
                encoder.Push(new FrameData { Codec = VideoCodec.Mjpeg, RawType = 9, FrameRate = 12, Payload = jpeg });
                await Task.Delay(25);
            }
            await produced.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await encoder.Ready;
        }
        finally { encoder.Dispose(); await encoder.Completion.WaitAsync(TimeSpan.FromSeconds(3)); }
        byte[] encoded;
        lock (output) encoded = output.ToArray();
        using var process = Process.Start(FFmpegResolver.StartInfo(FFmpegResolver.Current.Path,
            "-hide_banner", "-loglevel", "error", "-f", "h264", "-i", "pipe:0",
            "-frames:v", "1", "-f", "rawvideo", "-pix_fmt", "yuv420p", "pipe:1"));
        Task<string> errors = process.StandardError.ReadToEndAsync();
        using var pixels = new MemoryStream();
        Task read = process.StandardOutput.BaseStream.CopyToAsync(pixels);
        await process.StandardInput.BaseStream.WriteAsync(encoded);
        process.StandardInput.Close();
        await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
        await read;
        Assert.True(process.ExitCode == 0, await errors);
        Assert.Equal(64 * 48 * 3 / 2, pixels.Length);
    }

    [Fact]
    public async Task BothRtspRoutesNegotiateH264AndSendRtp()
    {
        var server = new RtspServer(0, false, "", "");
        byte[] jpeg = Jpeg();
        var frame = new FrameData { Codec = VideoCodec.Mjpeg, RawType = 9, FrameRate = 12, Payload = jpeg, Width = 64, Height = 48 };
        server.PushVideo(frame);
        server.Start();
        using var native = new TcpClient();
        using var legacy = new TcpClient();
        using var stop = new CancellationTokenSource();
        Task feed = Task.Run(async () =>
        {
            while (!stop.IsCancellationRequested)
            {
                server.PushVideo(frame);
                await Task.Delay(30);
            }
        });
        try
        {
            await native.ConnectAsync("127.0.0.1", server.BoundPort);
            await legacy.ConnectAsync("127.0.0.1", server.BoundPort);
            string root = $"rtsp://127.0.0.1:{server.BoundPort}/live";
            foreach (var (client, path) in new[] { (native, root), (legacy, root + "/h264") })
            {
                var stream = client.GetStream();
                string sdp = await Request(stream, $"DESCRIBE {path} RTSP/1.0\r\nCSeq: 1\r\n\r\n");
                Assert.Contains("H264/90000", sdp);
                Assert.Contains("sprop-parameter-sets=", sdp);
                Assert.DoesNotContain("H265/90000", sdp);
                await Request(stream, $"SETUP {path}/trackID=0 RTSP/1.0\r\nCSeq: 2\r\nTransport: RTP/AVP/TCP;unicast;interleaved=0-1\r\n\r\n");
                await Request(stream, $"PLAY {path} RTSP/1.0\r\nCSeq: 3\r\n\r\n");
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                byte[] header = new byte[4];
                await stream.ReadExactlyAsync(header, timeout.Token);
                Assert.Equal(0x24, header[0]);
                byte[] rtp = new byte[(header[2] << 8) | header[3]];
                await stream.ReadExactlyAsync(rtp, timeout.Token);
                Assert.Equal(96, rtp[1] & 0x7f);
            }
        }
        finally { stop.Cancel(); await feed; server.Dispose(); }
    }

    private static async Task<string> Request(NetworkStream stream, string request)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        await stream.WriteAsync(Encoding.ASCII.GetBytes(request), timeout.Token);
        var header = new List<byte>();
        byte[] one = new byte[1];
        while (true)
        {
            await stream.ReadExactlyAsync(one, timeout.Token);
            header.Add(one[0]);
            if (header.Count >= 4 && header.TakeLast(4).SequenceEqual(new byte[] { 13, 10, 13, 10 })) break;
            Assert.True(header.Count < 16384);
        }
        string text = Encoding.ASCII.GetString(header.ToArray());
        Assert.StartsWith("RTSP/1.0 200", text);
        string length = text.Split("\r\n").FirstOrDefault(l => l.StartsWith("Content-Length:"));
        if (length != null)
        {
            byte[] body = new byte[int.Parse(length.Split(':')[1])];
            await stream.ReadExactlyAsync(body, timeout.Token);
            text += Encoding.UTF8.GetString(body);
        }
        return text;
    }
}
