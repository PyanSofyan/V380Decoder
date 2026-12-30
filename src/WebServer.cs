using System.Text;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using System.Xml;
using Microsoft.AspNetCore.Http.Features;
using System.Xml.Linq;

namespace V380Decoder.src
{
    public class WebServer
    {
        private readonly V380Client client;
        private readonly RtspServer rtsp;
        private readonly int httpPort;
        private readonly int rtspPort;
        private readonly bool enableApi;
        private readonly bool enableOnvif;
        private readonly bool enableMjpeg;
        private readonly bool secure;
        private readonly string username;
        private readonly string password;
        private WebApplication app;
        private readonly DigestAuthentication onvifDigest = new();
        private readonly AuthenticationReplayCache onvifReplay = new();
        private readonly OnvifClock onvifClock = new();
        private readonly WebPreviewTicket previewTicket = new();
        private readonly string advertisedHttpUrl, advertisedRtspUrl;
        private readonly string cameraName;
        internal int BoundPort => new Uri(app.Urls.First()).Port;
        public WebServer(
            int httpPort,
            int rtspPort,
            V380Client client,
            bool enableApi,
            bool enableOnvif,
            bool enableMjpeg,
            bool secure,
            string username,
            string password,
            string advertisedHttpUrl = null,
            string advertisedRtspUrl = null,
            string cameraName = null, RtspServer rtsp = null)
        {
            this.httpPort = httpPort;
            this.rtspPort = rtspPort;
            this.client = client;
            this.rtsp = rtsp;
            this.enableApi = enableApi;
            this.enableOnvif = enableOnvif;
            this.enableMjpeg = enableMjpeg;
            this.secure = secure;
            this.username = username;
            this.password = password;
            this.advertisedHttpUrl = advertisedHttpUrl;
            this.advertisedRtspUrl = advertisedRtspUrl;
            this.cameraName = CameraName.Validate(cameraName);
        }

        public void Start()
        {
            string ipAddress = NetworkHelper.GetLocalIPAddress();
            var builder = WebApplication.CreateBuilder();
            builder.WebHost.UseUrls($"http://*:{httpPort}");

            builder.Logging.ClearProviders();
            builder.Services.ConfigureHttpJsonOptions(options =>
            {
                options.SerializerOptions.TypeInfoResolverChain.Insert(0, AppJsonSerializerContext.Default);
            });

            app = builder.Build();

            RouteGroupBuilder api = app.MapGroup("/");
            if (secure)
            {
                api.AddEndpointFilter(async (context, next) =>
                {
                    var http = context.HttpContext;

                    var auth = http.Request.Headers.Authorization.ToString();
                    string target = http.Features.Get<IHttpRequestFeature>()?.RawTarget;
                    if (string.IsNullOrEmpty(target)) target = http.Request.PathBase + http.Request.Path + http.Request.QueryString;
                    if (!DigestAuthentication.VerifyBasic(auth, username, password) &&
                        !onvifDigest.Verify(auth, http.Request.Method, target, username, password))
                    {
                        http.Response.StatusCode = 401;
                        http.Response.Headers.Append("WWW-Authenticate", onvifDigest.Challenge());
                        http.Response.Headers.Append("WWW-Authenticate", @"Basic realm=""V380 Authentication""");
                        return Results.Empty;
                    }

                    return await next(context);
                });
            }

            Console.Error.WriteLine($"[SNAPSHOT] http://{ipAddress}:{httpPort}/snapshot");
            api.MapGet("/snapshot", async (HttpContext ctx) =>
            {
                if (!client.snapshotManager.IsAvailable)
                    return Results.Problem("FFmpeg snapshot decoding is unavailable", statusCode: 503);
                var jpeg = await client.snapshotManager.GetSnapshotAsync(timeoutMs: 5000, cancellation: ctx.RequestAborted);

                if (jpeg == null)
                    return Results.Problem("No snapshot available yet", statusCode: 503);

                ctx.Response.Headers.CacheControl = "no-cache";
                return Results.File(jpeg, "image/jpeg");
            });

            if (rtsp?.NativeSubstream is { } nativeSub)
                api.MapGet("/snapshot/sub", async (HttpContext ctx) =>
                {
                    var (hasNative, jpeg) = await nativeSub.SnapshotAsync(ctx.RequestAborted);
                    if (!hasNative)
                        jpeg = await client.snapshotManager.GetSnapshotAsync(timeoutMs: 5000, cancellation: ctx.RequestAborted);
                    if (jpeg == null) return Results.Problem("No substream snapshot available yet", statusCode: 503);
                    ctx.Response.Headers.CacheControl = "no-cache";
                    return Results.File(jpeg, "image/jpeg");
                });

            if (enableMjpeg)
            {
                Console.Error.WriteLine($"[MJPEG] http://{ipAddress}:{httpPort}/mjpeg");
                api.MapGet("/mjpeg", (HttpContext ctx, CancellationToken ct) => StreamMjpeg(ctx, ct));
            }

            if (enableApi)
            {
                Console.Error.WriteLine($"[WEB] http://{ipAddress}:{httpPort}");
                Console.Error.WriteLine($"[API] http://{ipAddress}:{httpPort}/api/");

                api.MapGet("/", (HttpContext ctx) =>
                {
                    bool available = client?.snapshotManager.IsAvailable == true;
                    ctx.Response.Headers.CacheControl = "no-store";
                    ctx.Response.Headers["Referrer-Policy"] = "no-referrer";
                    string previewUrl = enableMjpeg ? "/mjpeg" : "/web/mjpeg?ticket=" + previewTicket.Issue();
                    return Results.Content(WebPage.GetHtml(available, previewUrl), "text/html");
                });

                if (!enableMjpeg)
                {
                    // The UI can request a preview without enabling the public MJPEG endpoint.
                    // A short-lived page ticket limits direct/unsolicited requests; it never
                    // replaces the normal authentication filter above.
                    api.MapGet("/web/mjpeg", async (HttpContext ctx, CancellationToken ct) =>
                    {
                        if (!previewTicket.Validate(ctx.Request.Query["ticket"].ToString()))
                        {
                            ctx.Response.StatusCode = 403;
                            return;
                        }
                        await StreamMjpeg(ctx, ct);
                    });
                }

                api.MapGet("/api/quality", () => Results.Ok(client.GetQualityState()));
                api.MapPost("/api/quality/{quality}", (string quality, HttpContext ctx) =>
                {
                    if (!secure) return Results.Problem("Changing quality requires --secure", statusCode: 403);
                    // A non-simple header prevents cross-site browser forms from switching the live stream.
                    if (ctx.Request.Headers["X-V380-Quality"] != "change")
                        return Results.Problem("X-V380-Quality: change is required", statusCode: 400);
                    CameraQuality parsed;
                    try { parsed = CameraQualityOption.Parse(quality); }
                    catch (ArgumentException ex) { return Results.Problem(ex.Message, statusCode: 400); }
                    bool changed = client.RequestQuality(parsed);
                    return Results.Json(client.GetQualityState(), statusCode: changed ? 202 : 200);
                });

                api.MapPost("/api/ptz/right", () => { client.PtzRight(); LogUtils.debug("[API] PTZ Right"); return Results.Ok(new StatusResponse { status = "ok", timestamp = DateTime.UtcNow }); });
                api.MapPost("/api/ptz/left", () => { client.PtzLeft(); LogUtils.debug("[API] PTZ Left"); return Results.Ok(new StatusResponse { status = "ok", timestamp = DateTime.UtcNow }); });
                api.MapPost("/api/ptz/up", () => { client.PtzUp(); LogUtils.debug("[API] PTZ Up"); return Results.Ok(new StatusResponse { status = "ok", timestamp = DateTime.UtcNow }); });
                api.MapPost("/api/ptz/down", () => { client.PtzDown(); LogUtils.debug("[API] PTZ Down"); return Results.Ok(new StatusResponse { status = "ok", timestamp = DateTime.UtcNow }); });
                api.MapPost("/api/ptz/stop", () => { client.PtzStop(); LogUtils.debug("[API] PTZ Stop"); return Results.Ok(new StatusResponse { status = "ok", timestamp = DateTime.UtcNow }); });

                api.MapPost("/api/light/on", () => { client.LightOn(); LogUtils.debug("[API] Light On"); return Results.Ok(new StatusResponse { status = "ok", timestamp = DateTime.UtcNow }); });
                api.MapPost("/api/light/off", () => { client.LightOff(); LogUtils.debug("[API] Light Off"); return Results.Ok(new StatusResponse { status = "ok", timestamp = DateTime.UtcNow }); });
                api.MapPost("/api/siren/on", (int? seconds) => { var duration = Math.Clamp(seconds ?? 5, 1, 300); if (!client.SirenOn(duration)) return Results.Problem("Siren command could not be sent (no active stream)", statusCode: 503); LogUtils.debug($"[API] Siren On {duration}s"); return Results.Ok(new StatusResponse { status = "ok", timestamp = DateTime.UtcNow }); });
                api.MapPost("/api/siren/off", () => { if (!client.SirenOff()) return Results.Problem("Siren command could not be sent (no active stream)", statusCode: 503); LogUtils.debug("[API] Siren Off"); return Results.Ok(new StatusResponse { status = "ok", timestamp = DateTime.UtcNow }); });
                api.MapPost("/api/light/auto", () => { client.LightAuto(); LogUtils.debug("[API] Light Auto"); return Results.Ok(new StatusResponse { status = "ok", timestamp = DateTime.UtcNow }); });

                api.MapPost("/api/image/color", () => { client.ImageColor(); LogUtils.debug("[API] Image Color"); return Results.Ok(new StatusResponse { status = "ok", timestamp = DateTime.UtcNow }); });
                api.MapPost("/api/image/bw", () => { client.ImageBW(); LogUtils.debug("[API] Image B&W"); return Results.Ok(new StatusResponse { status = "ok", timestamp = DateTime.UtcNow }); });
                api.MapPost("/api/image/auto", () => { client.ImageAuto(); LogUtils.debug("[API] Image Auto"); return Results.Ok(new StatusResponse { status = "ok", timestamp = DateTime.UtcNow }); });
                api.MapPost("/api/image/flip", () => { client.ImageFlip(); LogUtils.debug("[API] Image Flip"); return Results.Ok(new StatusResponse { status = "ok", timestamp = DateTime.UtcNow }); });

                api.MapGet("/api/status", () => Results.Ok(new StatusResponse
                {
                    status = "running",
                    timestamp = DateTime.Now
                }));

                // Identity, network and health details are available only in secure mode.
                api.MapGet("/api/metrics", (HttpContext ctx) =>
                {
                    ctx.Response.Headers.CacheControl = "no-store";
                    if (!secure) return Results.Problem("Metrics require --secure", statusCode: 403);
                    return Results.Ok(client.GetMetrics(cameraName, rtsp, BoundPort, rtspPort));
                });
            }

            if (enableOnvif)
            {
                if (secure)
                    Console.Error.WriteLine($"[ONVIF] http://{ipAddress}:{httpPort}/onvif/device_service (authentication enabled)");
                else
                    Console.Error.WriteLine($"[ONVIF] http://{ipAddress}:{httpPort}/onvif/device_service");

                var onvifGroup = app.MapGroup("/");

                onvifGroup.MapPost("/onvif/device_service", async (HttpContext ctx) =>
                await HandleOnvif(ctx));

                onvifGroup.MapPost("/onvif/media_service", async (HttpContext ctx) =>
                    await HandleOnvif(ctx));

                onvifGroup.MapPost("/onvif/media2_service", async (HttpContext ctx) =>
                    await HandleOnvif(ctx));

                onvifGroup.MapPost("/onvif/ptz_service", async (HttpContext ctx) =>
                    await HandleOnvif(ctx));

                onvifGroup.MapPost("/onvif/imaging_service", async (HttpContext ctx) =>
                    await HandleOnvif(ctx));
            }

            app.StartAsync().GetAwaiter().GetResult();
        }

        internal async Task HandleOnvif(HttpContext ctx)
        {
            const int maximum = OnvifSoap.MaximumRequestBytes;
            if (ctx.Request.ContentLength > maximum)
            {
                ctx.Response.StatusCode = 413;
                return;
            }
            using var data = new MemoryStream();
            byte[] buffer = new byte[8192];
            while (true)
            {
                int read = await ctx.Request.Body.ReadAsync(buffer.AsMemory(0, Math.Min(buffer.Length, maximum + 1 - (int)data.Length)), ctx.RequestAborted);
                if (read == 0) break;
                data.Write(buffer, 0, read);
                if (data.Length > maximum)
                {
                    ctx.Response.StatusCode = 413;
                    return;
                }
            }
            data.Position = 0;
            using var reader = new StreamReader(data, Encoding.UTF8);
            string body = await reader.ReadToEndAsync(ctx.RequestAborted);
            OnvifSoap request;
            try { request = new OnvifSoap(body); }
            catch (XmlException)
            {
                ctx.Response.StatusCode = 400;
                ctx.Response.ContentType = "application/soap+xml; charset=utf-8";
                await ctx.Response.WriteAsync(OnvifSoap.Fault("InvalidArgVal", "Invalid SOAP request"));
                Console.Error.WriteLine("[ONVIF] Invalid SOAP request status=400");
                return;
            }
            ctx.Items[OnvifClock.ContextKey] = onvifClock;
            ctx.Items[CameraName.ContextKey] = cameraName;
            ctx.Items[OnvifSoap.ReplayKey] = onvifReplay;
            if (advertisedHttpUrl != null) ctx.Items[OnvifEndpoints.HttpKey] = advertisedHttpUrl;
            if (advertisedRtspUrl != null) ctx.Items[OnvifEndpoints.RtspKey] = advertisedRtspUrl;
            bool transportAuthenticated = false;
            string authorization = ctx.Request.Headers.Authorization.ToString();
            bool anonymous = request.IsAnonymousDiscovery;
            if (secure && (authorization != "" || (!anonymous && request.UsernameToken == null)))
            {
                string target = ctx.Features.Get<IHttpRequestFeature>()?.RawTarget;
                if (string.IsNullOrEmpty(target)) target = ctx.Request.PathBase + ctx.Request.Path + ctx.Request.QueryString;
                transportAuthenticated = onvifDigest.Verify(authorization, ctx.Request.Method, target, username, password);
                if (!transportAuthenticated)
                {
                    ctx.Response.StatusCode = 401;
                    ctx.Response.Headers.WWWAuthenticate = onvifDigest.Challenge();
                    Console.Error.WriteLine("[ONVIF] status=401 HTTP Digest challenge");
                    return;
                }
            }
            ctx.Response.ContentType = request.EnvelopeNamespace == OnvifSoap.Soap11 ? "text/xml; charset=utf-8" : "application/soap+xml; charset=utf-8";
            string response = OnvifHandler.Authorize(request, ctx, secure, username, password, transportAuthenticated);
            if (response == null && client != null && !client.StreamInfo.Known &&
                request.Namespace is OnvifSoap.Media1 or OnvifSoap.Media2 &&
                request.Action is "GetProfiles" or "GetProfile" or "GetVideoEncoderConfigurations" or "GetVideoEncoderConfiguration" or "GetVideoEncoderConfigurationOptions" or "GetCompatibleVideoEncoderConfigurations" or "GetVideoSources" or "GetVideoSourceConfigurations" or "GetVideoSourceConfiguration" or "GetCompatibleVideoSourceConfigurations" or "GetStreamUri" or "GetSnapshotUri" or "GetOSDs" or "GetOSD" or "GetOSDOptions")
            {
                try { await client.VideoReady.WaitAsync(TimeSpan.FromSeconds(3), ctx.RequestAborted); }
                catch (TimeoutException)
                {
                    ctx.Response.StatusCode = 503;
                    response = OnvifSoap.Fault("ActionNotSupported", "Camera video format is not available yet; retry after the camera connects");
                }
            }
            if (response == null && rtsp?.NativeSubstream is { } sub &&
                request.Namespace is OnvifSoap.Media1 or OnvifSoap.Media2)
            {
                ctx.Items[OnvifMedia.NativeModeKey] = true;
                if (rtsp.LastConfirmedVideoInfo is { } mainInfo) ctx.Items[OnvifMedia.MainInfoKey] = mainInfo;
                bool needsVideo = request.Action is "GetProfiles" or "GetProfile" or "GetStreamUri" or
                    "GetVideoEncoderConfigurations" or "GetVideoEncoderConfiguration" or
                    "GetCompatibleVideoEncoderConfigurations" or "GetVideoEncoderConfigurationOptions" or "GetSnapshotUri";
                // Explicit requests for the main profile never start a second camera session.
                string profile = request.Parameter(request.Namespace == OnvifSoap.Media2 && request.Action == "GetProfiles" ? "Token" : "ProfileToken");
                string configuration = request.Parameter("ConfigurationToken");
                bool mainOnly = profile is "Profile_1" or "Profile_H264" ||
                    configuration is "VideoEnc_1" or "VideoEnc_H264";
                var info = needsVideo && !mainOnly ? await sub.ProbeAsync(ctx.RequestAborted) : sub.CachedInfo;
                if (info != null) ctx.Items[OnvifMedia.SubInfoKey] = info;
            }
            response ??= OnvifHandler.Dispatch(request, ctx, client, httpPort, rtspPort);
            response = request.FormatResponse(response);
            if (ctx.Response.StatusCode >= 400)
                Console.Error.WriteLine($"[ONVIF] status={ctx.Response.StatusCode}");
            else if (request.Action is "GetServices" or "GetProfiles" or "GetStreamUri" or "GetOSDs" or "GetOSD" or "GetOSDOptions")
                Console.Error.WriteLine($"[ONVIF] {request.Action} status={ctx.Response.StatusCode}");
            else LogUtils.debug($"[ONVIF] status={ctx.Response.StatusCode}");
            await ctx.Response.WriteAsync(response);
        }

        private async Task StreamMjpeg(HttpContext ctx, CancellationToken requestAborted)
        {
            if (client?.snapshotManager.IsAvailable != true)
            {
                ctx.Response.StatusCode = 503;
                await ctx.Response.WriteAsync("FFmpeg MJPEG decoding is unavailable", requestAborted);
                return;
            }

            using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(requestAborted, app.Lifetime.ApplicationStopping);
            CancellationToken ct = lifetime.Token;
            const string boundary = "mjpegframe";
            ctx.Response.ContentType = $"multipart/x-mixed-replace; boundary={boundary}";
            ctx.Response.Headers.CacheControl = "no-store";

            var ch = System.Threading.Channels.Channel.CreateBounded<byte[]>(
                new System.Threading.Channels.BoundedChannelOptions(2)
                {
                    FullMode = System.Threading.Channels.BoundedChannelFullMode.DropOldest
                });

            using var sub = client.snapshotManager.Subscribe(jpeg => ch.Writer.TryWrite(jpeg));
            try
            {
                // Send headers even if the camera has not produced a keyframe yet.
                await ctx.Response.StartAsync(ct);
                await ctx.Response.Body.FlushAsync(ct);
                await foreach (var jpeg in ch.Reader.ReadAllAsync(ct))
                {
                    var header = Encoding.ASCII.GetBytes(
                        $"--{boundary}\r\nContent-Type: image/jpeg\r\nContent-Length: {jpeg.Length}\r\n\r\n");

                    await ctx.Response.Body.WriteAsync(header, ct);
                    await ctx.Response.Body.WriteAsync(jpeg, ct);
                    await ctx.Response.Body.WriteAsync("\r\n"u8.ToArray(), ct);
                    await ctx.Response.Body.FlushAsync(ct);
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
            catch (IOException) { /* Disconnected viewer. The subscription is always released. */ }
            finally { ch.Writer.TryComplete(); }
        }

        public void Stop()
        {
            app?.StopAsync().Wait();
            app?.DisposeAsync().AsTask().Wait();
        }
    }
}

