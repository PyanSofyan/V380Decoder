using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.RegularExpressions;
using V380Decoder.src;
using Xunit;

namespace V380Decoder.Tests;

public class WebPageTests
{
    [Theory]
    [InlineData(true, "/mjpeg")]
    [InlineData(true, "/web/mjpeg?ticket=test")]
    [InlineData(false, "/mjpeg")]
    [InlineData(false, "/web/mjpeg?ticket=test")]
    public void LivePreviewOnlyRequestsMjpegWhenAvailable(bool available, string path)
    {
        string html = WebPage.GetHtml(available, path);
        Assert.Contains("Live Stream", html);
        Assert.Contains("PTZ Control", html);
        Assert.Contains("Light Control", html);
        Assert.Contains("Image Mode", html);
        if (available)
        {
            Assert.Contains("<img class='live-frame'", html);
            Assert.Contains($"src='{path}'", html);
            Assert.DoesNotContain("class='preview-note'", html);
        }
        else
        {
            Assert.DoesNotContain($"src='{path}'", html);
            Assert.DoesNotContain("<img class='live-frame'", html);
            Assert.Contains("FFmpeg decoding for this stream is unavailable", html);
        }
    }

    [Fact]
    public void LivePreviewPreservesIntrinsicAspectRatioAndFitsViewport()
    {
        string html = WebPage.GetHtml(true);
        var match = Regex.Match(html, @"\.live-frame\s*\{(?<declarations>[^}]+)\}");
        Assert.True(match.Success);
        string css = match.Groups["declarations"].Value;

        // Both dimensions must stay automatic: a fixed width together with a
        // height cap can otherwise distort portrait and stacked-camera images.
        Assert.Matches(@"(?m)^\s*width:\s*auto;", css);
        Assert.Matches(@"(?m)^\s*height:\s*auto;", css);
        Assert.Matches(@"(?m)^\s*max-width:\s*100%;", css);
        Assert.Matches(@"(?m)^\s*max-height:\s*85vh;", css);
        Assert.Matches(@"(?m)^\s*object-fit:\s*contain;", css);
        Assert.DoesNotContain("aspect-ratio", css);
        Assert.DoesNotContain("cover", css);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task RouteFlagsAndAuthenticationControlMjpegWithoutDecodingAtStartup(bool api, bool mjpeg)
    {
        using var camera = new V380Client("127.0.0.1", 1, 1, "admin", "test", SourceStream.Lan, OutputMode.Rtsp, mjpeg);
        Assert.True(camera.snapshotManager.IsAvailable);
        var server = new WebServer(0, 8554, camera, api, false, mjpeg, true, "admin", "test");
        server.Start();
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            using var http = new HttpClient(new SocketsHttpHandler { MaxResponseDrainSize = 0 })
            { BaseAddress = new Uri($"http://127.0.0.1:{server.BoundPort}") };

            Assert.False(camera.snapshotManager.IsMjpegActive);
            using (var anonymousMjpeg = await http.GetAsync("/mjpeg", timeout.Token))
                Assert.Equal(mjpeg ? HttpStatusCode.Unauthorized : HttpStatusCode.NotFound, anonymousMjpeg.StatusCode);
            using (var anonymousWeb = await http.GetAsync("/web/mjpeg", timeout.Token))
                Assert.Equal(api && !mjpeg ? HttpStatusCode.Unauthorized : HttpStatusCode.NotFound, anonymousWeb.StatusCode);
            using (var anonymous = await http.GetAsync("/", timeout.Token))
                Assert.Equal(api ? HttpStatusCode.Unauthorized : HttpStatusCode.NotFound, anonymous.StatusCode);

            http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
                "Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes("admin:test")));
            using var page = await http.GetAsync("/", timeout.Token);
            Assert.Equal(api ? HttpStatusCode.OK : HttpStatusCode.NotFound, page.StatusCode);
            string path = null;
            if (api)
            {
                string html = await page.Content.ReadAsStringAsync(timeout.Token);
                Assert.Contains("PTZ Control", html);
                var match = Regex.Match(html, @"src='(?<path>/[^']*mjpeg[^']*)'");
                Assert.True(match.Success);
                path = match.Groups["path"].Value;
                Assert.StartsWith(mjpeg ? "/mjpeg" : "/web/mjpeg?ticket=", path);
            }

            // Fetching the page alone must never start FFmpeg.
            Assert.False(camera.snapshotManager.IsMjpegActive);
            Assert.Equal(0, camera.snapshotManager.MjpegSubscriberCount);
            if (!mjpeg)
            {
                using var external = await http.GetAsync("/mjpeg", timeout.Token);
                Assert.Equal(HttpStatusCode.NotFound, external.StatusCode);
                using var noTicket = await http.GetAsync("/web/mjpeg?ticket=bogus", timeout.Token);
                Assert.Equal(api ? HttpStatusCode.Forbidden : HttpStatusCode.NotFound, noTicket.StatusCode);
                Assert.False(camera.snapshotManager.IsMjpegActive);
            }
            if (path == null && !mjpeg) return;
            path ??= "/mjpeg";

            // The ticket alone cannot bypass the configured authentication.
            using (var unauthenticated = new HttpClient { BaseAddress = http.BaseAddress })
            using (var noAuth = await unauthenticated.GetAsync(path, timeout.Token))
                Assert.Equal(HttpStatusCode.Unauthorized, noAuth.StatusCode);

            using (var live = await http.GetAsync(path, HttpCompletionOption.ResponseHeadersRead, timeout.Token))
            {
                Assert.Equal(HttpStatusCode.OK, live.StatusCode);
                Assert.Equal("multipart/x-mixed-replace", live.Content.Headers.ContentType.MediaType);
                Assert.True(camera.snapshotManager.IsMjpegActive);
                Assert.Equal(1, camera.snapshotManager.MjpegSubscriberCount);
            }
            await MjpegLifecycleTests.WaitUntilAsync(() => camera.snapshotManager.MjpegSubscriberCount == 0);
        }
        finally { server.Stop(); }
    }

    [Fact]
    public async Task UnavailablePreviewKeepsAuthenticatedControlsAndDoesNotSubscribe()
    {
        var server = new WebServer(0, 8554, null, true, false, false, true, "admin", "test");
        server.Start();
        try
        {
            using var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{server.BoundPort}") };
            http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
                "Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes("admin:test")));
            using var response = await http.GetAsync("/");
            string html = await response.Content.ReadAsStringAsync();
            Assert.Contains("FFmpeg decoding for this stream is unavailable", html);
            Assert.Contains("PTZ Control", html);
            Assert.DoesNotContain("<img class='live-frame'", html);
        }
        finally { server.Stop(); }
    }

    [Fact]
    public void PreviewTicketsRejectMissingForgedExpiredAndForeignTickets()
    {
        var clock = new TestClock();
        var ticket = new WebPreviewTicket(clock);
        string valid = ticket.Issue();
        Assert.True(ticket.Validate(valid));
        Assert.False(ticket.Validate(null));
        Assert.False(ticket.Validate("invalid"));
        Assert.False(ticket.Validate(valid[..^1] + (valid[^1] == '0' ? "1" : "0")));
        Assert.False(new WebPreviewTicket(clock).Validate(valid));
        clock.Now += TimeSpan.FromMinutes(2);
        Assert.False(ticket.Validate(valid));
    }

    private sealed class TestClock : TimeProvider
    {
        internal DateTimeOffset Now { get; set; } = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => Now;
    }
}
