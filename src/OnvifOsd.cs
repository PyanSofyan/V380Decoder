using Microsoft.AspNetCore.Http;
using System.Xml.Linq;

namespace V380Decoder.src;

// Read-only channel title metadata for recorders that explicitly query OSD.
// The bridge does not render an overlay and does not claim full OSD support.
internal static class OnvifOsd
{
    internal static bool IsOperation(string action) =>
        action is "GetOSDs" or "GetOSD" or "GetOSDOptions" or "SetOSD" or "CreateOSD" or "DeleteOSD";

    internal static string Handle(OnvifSoap request, HttpContext ctx, bool compatibility)
    {
        XNamespace ns = request.Namespace, t = OnvifSoap.Schema;
        bool media2 = ns == OnvifSoap.Media2;
        if (request.Action is "SetOSD" or "CreateOSD" or "DeleteOSD" || (media2 && request.Action == "GetOSD"))
            return OnvifSoap.Fault("ActionNotSupported", "Channel title is read-only; configure --camera-name");

        // Both profiles share this configuration, so there is exactly one title per source.
        string source = OnvifMedia.VideoSourceConfigToken(compatibility);
        string token = compatibility ? "OSD_Name_H264" : "OSD_Name_1";

        // Reject duplicate, nested and wrong-namespace token parameters rather than treating them as absent.
        foreach (var parameter in new[] { "ConfigurationToken", "OSDToken" })
        {
            var fields = request.Operation.Descendants().Where(e => e.Name.LocalName == parameter).ToArray();
            if (fields.Length > 1 || fields.Any(e => e.Parent != request.Operation || e.Name.Namespace != ns || e.HasElements || string.IsNullOrEmpty(e.Value)))
                return OnvifSoap.Fault("InvalidArgVal", "Invalid OSD token parameter");
        }
        string configuration = request.Parameter("ConfigurationToken");
        string suppliedToken = request.Parameter("OSDToken");
        if ((request.Action == "GetOSD" && configuration != null) ||
            (request.Action == "GetOSDs" && !media2 && suppliedToken != null) ||
            (request.Action == "GetOSDOptions" && suppliedToken != null))
            return OnvifSoap.Fault("InvalidArgVal", "Unexpected OSD token parameter");
        if (configuration != null && configuration != source)
            return OnvifSoap.Fault("NoConfig", "Unknown video source configuration token");
        if ((suppliedToken != null && suppliedToken != token) || (request.Action == "GetOSD" && suppliedToken == null))
            return OnvifSoap.Fault("NoConfig", "Unknown OSD token");

        string Reply(XElement value) => OnvifSoap.Envelope(new XElement(ns + (request.Action + "Response"), value));
        switch (request.Action)
        {
            case "GetOSDs":
            case "GetOSD":
                return Reply(new XElement(ns + (request.Action == "GetOSDs" ? "OSDs" : "OSD"), new XAttribute("token", token),
                    new XElement(t + "VideoSourceConfigurationToken", source), new XElement(t + "Type", "Text"),
                    new XElement(t + "Position", new XElement(t + "Type", "LowerLeft")),
                    new XElement(t + "TextString", new XAttribute("IsPersistentText", true),
                        new XElement(t + "Type", "Plain"), new XElement(t + "PlainText", CameraName.From(ctx)))));
            case "GetOSDOptions":
                if (configuration == null) return OnvifSoap.Fault("NoConfig", "Missing video source configuration token");
                return Reply(new XElement(ns + "OSDOptions",
                    new XElement(t + "MaximumNumberOfOSDs", new XAttribute("Total", 1), new XAttribute("PlainText", 1)),
                    new XElement(t + "Type", "Text"), new XElement(t + "PositionOption", "LowerLeft"),
                    new XElement(t + "TextOption", new XElement(t + "Type", "Plain"))));
            default:
                return OnvifSoap.Fault("ActionNotSupported", "Unsupported OSD operation");
        }
    }
}
