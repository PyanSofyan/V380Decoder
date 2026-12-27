using Microsoft.AspNetCore.Http;

namespace V380Decoder.src;

internal static class OnvifEndpoints
{
    internal const string HttpKey = "V380.OnvifHttpUrl", RtspKey = "V380.OnvifRtspUrl";
    public static string HttpBase(HttpContext ctx) => (ctx.Items[HttpKey] as string ?? $"{(string.IsNullOrEmpty(ctx.Request.Scheme) ? "http" : ctx.Request.Scheme)}://{ctx.Request.Host}").TrimEnd('/');
    public static string StreamUri(HttpContext ctx, int port) => ctx.Items[RtspKey] as string ??
        new UriBuilder("rtsp", new Uri(HttpBase(ctx)).Host, port, "/live").Uri.AbsoluteUri;
    public static string SnapshotUri(HttpContext ctx) => HttpBase(ctx) + "/snapshot";
    public static string CompatibilityStreamUri(HttpContext ctx, int port) => StreamUri(ctx, port).TrimEnd('/') + "/h264";

    public static string SubStreamUri(HttpContext ctx, int port, bool compatibility)
    {
        if (compatibility) return CompatibilityStreamUri(ctx, port).TrimEnd('/') + "/sub";
        var builder = new UriBuilder(StreamUri(ctx, port));
        string path = builder.Path.TrimEnd('/');
        // Preserve the original contributor's /sub RTSP alias. For a
        // published prefix keep the prefix; custom main paths get a child.
        builder.Path = path.EndsWith("/live", StringComparison.Ordinal)
            ? path[..^5] + "/sub" : path + "/sub";
        return builder.Uri.AbsoluteUri;
    }

    public static string Validate(string value, params string[] schemes)
    {
        if (string.IsNullOrEmpty(value)) return null;
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri) || !schemes.Contains(uri.Scheme) || string.IsNullOrEmpty(uri.Host) || uri.UserInfo != "" ||
            uri.Query != "" || uri.Fragment != "") throw new ArgumentException("Invalid advertised endpoint URL");
        return uri.AbsoluteUri.TrimEnd('/');
    }
}
