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
    [InlineData(true, true, true, null)]
    [InlineData(true, false, false, "FFmpeg decoding for this stream is unavailable")]
    [InlineData(false, true, false, "--enable-mjpeg")]
    [InlineData(false, false, false, "--enable-mjpeg")]
    public void LivePreviewOnlyRequestsMjpegWhenEnabledAndAvailable(
        bool enabled, bool available, bool expectedImage, string expectedNotice)
    {
        string html = WebPage.GetHtml(enabled, available);

        Assert.Contains("Live Stream", html);
        Assert.Contains("PTZ Control", html);
        Assert.Contains("Light Control", html);
        Assert.Contains("Image Mode", html);
        if (expectedImage)
        {
            Assert.Contains("<img class='live-frame'", html);
            Assert.Contains("src='/mjpeg'", html);
            Assert.DoesNotContain("class='preview-note'", html);
        }
        else
        {
            Assert.DoesNotContain("src='/mjpeg'", html);
            Assert.DoesNotContain("<img class='live-frame'", html);
            Assert.Contains("class='preview-note'", html);
            Assert.Contains(expectedNotice, html);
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

    [Fact]
    public async Task DisabledPreviewKeepsAuthenticatedControlsAndDoesNotExposeMjpeg()
    {
        var server = new WebServer(0, 8554, null, true, false, false, true, "admin", "test");
        server.Start();
        try
        {
            using var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{server.BoundPort}") };
            using var anonymous = await http.GetAsync("/");
            Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);

            http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
                "Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes("admin:test")));
            using var response = await http.GetAsync("/");
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            string html = await response.Content.ReadAsStringAsync();
            Assert.Contains("--enable-mjpeg", html);
            Assert.Contains("PTZ Control", html);
            Assert.DoesNotContain("src='/mjpeg'", html);

            using var mjpeg = await http.GetAsync("/mjpeg");
            Assert.Equal(HttpStatusCode.NotFound, mjpeg.StatusCode);
        }
        finally { server.Stop(); }
    }
}
