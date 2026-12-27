using Microsoft.AspNetCore.Http;
using System.Xml;

namespace V380Decoder.src;

internal static class CameraName
{
    internal const string Default = "V380";
    internal const string ContextKey = "V380.CameraName";
    private const int MaxLength = 64;

    internal static string Parse(string[] args)
    {
        string name = ArgParser.GetArg(args, "--camera-name", Default);
        if (name.StartsWith("--", StringComparison.Ordinal))
            throw new ArgumentException("--camera-name requires a name, not another option");
        return Validate(name);
    }

    internal static string Validate(string value)
    {
        if (value == null) return Default;
        // Reject controls BEFORE trimming; a trailing CR/LF must not be silently accepted.
        if (value.Any(c => char.IsControl(c) || c is '\u2028' or '\u2029'))
            throw new ArgumentException("--camera-name must not contain control characters or line separators");
        value = value.Trim();
        if (value.Length is 0 or > MaxLength || value is "." or "..")
            throw new ArgumentException("--camera-name must contain 1-64 characters and must not be a dot segment");
        try { XmlConvert.VerifyXmlChars(value); }
        catch (XmlException) { throw new ArgumentException("--camera-name contains invalid XML characters"); }
        return value;
    }

    internal static string From(HttpContext ctx) => ctx.Items[ContextKey] as string ?? Default;
    internal static string NameScope(string name) => "onvif://www.onvif.org/name/" + Uri.EscapeDataString(name);

    internal static string ProfileName(string name, bool sub)
    {
        // Preserve the original default ONVIF profile and SDP name.
        if (name == Default) return sub ? "V380 Sub" : "V380 Live";
        if (!sub) return name;
        const string suffix = " Sub";
        int length = Math.Min(name.Length, MaxLength - suffix.Length);
        if (char.IsHighSurrogate(name[length - 1])) length--;
        return name[..length] + suffix;
    }
}
