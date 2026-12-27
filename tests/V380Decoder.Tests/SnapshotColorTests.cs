using System.Diagnostics;
using System.Xml.Linq;
using Microsoft.AspNetCore.Http;
using V380Decoder.src;
using Xunit;

namespace V380Decoder.Tests;

public class SnapshotColorTests
{
    [Fact]
    public void ResolverPrefersExplicitOrBundledAndIgnoresRelativePathEntries()
    {
        string app = Path.GetFullPath("app");
        string system = Path.GetFullPath("system");
        string explicitFile = Path.GetFullPath("custom-ffmpeg");
        string name = OperatingSystem.IsWindows() ? "ffmpeg.exe" : "ffmpeg";
        Assert.Equal(new[] { explicitFile }, FFmpegResolver.Candidates(explicitFile, app, system));
        string[] candidates = FFmpegResolver.Candidates(null, app, "relative" + Path.PathSeparator + system).ToArray();
        Assert.Equal(new[] { Path.Combine(app, name), Path.Combine(system, name) }, candidates);
        FFmpegInstallation selected = FFmpegResolver.Resolve(candidates, path => new(path, true, true, true));
        Assert.Equal(candidates[0], selected.Path);
        Assert.Null(FFmpegResolver.Resolve(candidates, _ => null));
    }

    [Fact]
    public async Task MissingFFmpegDoesNotStartSnapshotPipeline()
    {
        using var snapshots = new SnapshotManager(null);
        snapshots.SetMjpegActive(true);
        snapshots.UpdateFrame(VideoPayloadDecoderTests.BuildHevcAccessUnit(), 64, 64, true, VideoCodec.H265);
        Assert.False(snapshots.IsAvailable);
        Assert.Null(await snapshots.GetSnapshotAsync());
    }

    [Theory]
    [InlineData(OnvifSoap.Media1)]
    [InlineData(OnvifSoap.Media2)]
    public void OnvifDoesNotAdvertiseUnavailableSnapshots(string ns)
    {
        var ctx = new DefaultHttpContext();
        var info = new VideoStreamInfo(VideoCodec.H264, 64, 64, 12);
        string Reply(string action) => OnvifMedia.Handle(new OnvifSoap(
            $"<s:Envelope xmlns:s='{OnvifSoap.Soap12}'><s:Body><m:{action} xmlns:m='{ns}'/></s:Body></s:Envelope>"),
            ctx, info, 8554, snapshots: false);
        var capabilities = XDocument.Parse(Reply("GetServiceCapabilities"));
        Assert.Equal("false", capabilities.Descendants().Single(e => e.Name.LocalName == "Capabilities").Attribute("SnapshotUri").Value);
        Assert.Contains("ActionNotSupported", Reply("GetSnapshotUri"));
    }

    [Fact]
    public async Task MultipleSmallJpegsInOneReadAreAllPublished()
    {
        byte[] first = [0xff, 0xd8, 1, 0xff, 0xd9];
        byte[] second = [0xff, 0xd8, 2, 0xff, 0xd9];
        using var stream = new MemoryStream([1, 2, ..first, ..second]);
        var frames = new List<byte[]>();
        await SnapshotManager.ReadJpegs(stream, frames.Add, CancellationToken.None);
        Assert.Equal(2, frames.Count);
        Assert.Equal(first, frames[0]);
        Assert.Equal(second, frames[1]);
    }

    [Fact]
    public async Task OversizedJpegRejected()
    {
        using var source = new MemoryStream(new byte[SnapshotManager.MaximumJpegBytes + 1]);
        using var destination = new MemoryStream();
        await Assert.ThrowsAsync<IOException>(() => SnapshotManager.ReadBounded(source, destination, CancellationToken.None));
    }

    [Fact]
    public async Task RealHevcAndH264SnapshotsDecodeWithCorrectColors()
    {
        FFmpegInstallation installation = FFmpegResolver.Current;
        Assert.NotNull(installation);
        Assert.True(installation.HevcSnapshots && installation.H264Snapshots && installation.H264Compatibility);
        using var snapshots = new SnapshotManager(installation);
        snapshots.UpdateFrame(VideoPayloadDecoderTests.BuildHevcAccessUnit(), 64, 64, true, VideoCodec.H265);
        byte[] jpeg = await snapshots.GetSnapshotAsync();
        Assert.NotNull(jpeg);
        Assert.True(SnapshotManager.IsJpeg(jpeg));
        snapshots.ResetStream();
        Assert.Null(snapshots.GetSnapshot());
        Assert.Null(await snapshots.GetSnapshotAsync());
        byte[] bgr = Enumerable.Range(0, 64 * 64).SelectMany(_ => new byte[] { 0, 0, 255 }).ToArray();
        byte[] h264 = await Convert(installation, bgr, "-f", "rawvideo", "-pixel_format", "bgr24",
            "-video_size", "64x64", "-i", "pipe:0", "-frames:v", "1", "-c:v", "libx264",
            "-pix_fmt", "yuv420p", "-threads", "1", "-f", "h264", "pipe:1");
        snapshots.UpdateFrame(h264, 64, 64, true, VideoCodec.H264);
        Assert.Null(snapshots.GetSnapshot()); // no stale HEVC JPEG on codec change
        jpeg = await snapshots.GetSnapshotAsync();
        Assert.NotNull(jpeg);
        byte[] rgb = await Convert(installation, jpeg, "-f", "mjpeg", "-i", "pipe:0", "-frames:v", "1",
            "-f", "rawvideo", "-pix_fmt", "rgb24", "pipe:1");
        Assert.Equal(64 * 64 * 3, rgb.Length);
        Assert.True(rgb[0] > 230 && rgb[2] < 25);
    }

    [Fact]
    public async Task RealMjpegWithHevcProducesDecodableFramesAndDisposes()
    {
        using var snapshots = new SnapshotManager();
        snapshots.SetMjpegActive(true);
        var result = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var subscriber = snapshots.Subscribe(jpeg => result.TrySetResult(jpeg));
        byte[] hevc = VideoPayloadDecoderTests.BuildHevcAccessUnit();
        for (int i = 0; i < 160 && !result.Task.IsCompleted; i++)
        {
            snapshots.UpdateFrame(hevc, 64, 64, true, VideoCodec.H265);
            await Task.Delay(20);
        }
        byte[] image = await result.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(SnapshotManager.IsJpeg(image));
        Assert.NotNull(await snapshots.GetSnapshotAsync());
    }

    private static async Task<byte[]> Convert(FFmpegInstallation installation, byte[] input, params string[] args)
    {
        using var process = Process.Start(FFmpegResolver.StartInfo(installation.Path, ["-hide_banner", "-loglevel", "error", ..args]))!;
        using var output = new MemoryStream();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        Task read = process.StandardOutput.BaseStream.CopyToAsync(output, timeout.Token);
        Task<string> errors = process.StandardError.ReadToEndAsync(timeout.Token);
        try
        {
            await process.StandardInput.BaseStream.WriteAsync(input, timeout.Token);
            process.StandardInput.Close();
            await Task.WhenAll(read, errors, process.WaitForExitAsync(timeout.Token)).WaitAsync(timeout.Token);
            Assert.True(process.ExitCode == 0, errors.Result);
            return output.ToArray();
        }
        finally { FFmpegResolver.Kill(process); }
    }
}
