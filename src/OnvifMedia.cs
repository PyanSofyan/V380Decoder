using Microsoft.AspNetCore.Http;
using System.Xml.Linq;

namespace V380Decoder.src;

internal static class OnvifMedia
{
    private static readonly XNamespace T = OnvifSoap.Schema;
    // Both ONVIF profiles reference the same camera feed. For legacy Media1
    // clients of HEVC cameras, both reference the same compatibility encoder.
    internal const int ProfileCount = 2;
    private sealed record MediaProfile(string Token, string EncoderToken, string Name, bool IsSub);
    private static MediaProfile[] Profiles(bool compatibility, string cameraName) => compatibility
        ? [new("Profile_H264", "VideoEnc_H264", CameraName.ProfileName(cameraName, false), false),
           new("Profile_H264_2", "VideoEnc_H264_2", CameraName.ProfileName(cameraName, true), true)]
        : [new("Profile_1", "VideoEnc_1", CameraName.ProfileName(cameraName, false), false),
           new("Profile_2", "VideoEnc_2", CameraName.ProfileName(cameraName, true), true)];

    private static XElement E(string name, object value) => new(T + name, value);
    private static XElement Entity(XName name, string token, string display, int useCount, params object[] fields) =>
        new(name, new XAttribute("token", token), E("Name", display), E("UseCount", useCount), fields);
    private static XElement Resolution(string name, VideoStreamInfo info) => new(T + name, E("Width", info.Width), E("Height", info.Height));
    private static XElement Multicast() => new(T + "Multicast", new XElement(T + "Address", E("Type", "IPv4"), E("IPv4Address", "0.0.0.0")),
        E("Port", 0), E("TTL", 0), E("AutoStart", false));
    private static string VideoSourceToken(bool compatibility) => compatibility ? "VideoSource_H264" : "VideoSource_1";
    internal static string VideoSourceConfigToken(bool compatibility) => compatibility ? "VideoSrcCfg_H264" : "VideoSrcCfg_1";
    private static XElement VideoSource(XName name, VideoStreamInfo info, bool compatibility) =>
        Entity(name, VideoSourceConfigToken(compatibility), "VideoSource", ProfileCount,
        E("SourceToken", VideoSourceToken(compatibility)), new XElement(T + "Bounds", new XAttribute("x", 0), new XAttribute("y", 0),
            new XAttribute("width", info.Width), new XAttribute("height", info.Height)));
    private static XElement AudioSource(XName name) => Entity(name, "AudioSrcCfg_1", "AudioSource", ProfileCount, E("SourceToken", "AudioSource_1"));

    private static XElement VideoEncoder(XName name, VideoStreamInfo info, bool media2, MediaProfile profile)
    {
        var result = Entity(name, profile.EncoderToken, "VideoEncoder", 1, E("Encoding", info.Codec.ToString()), Resolution("Resolution", info));
        if (!media2) result.Add(E("Quality", 5));
        result.Add(new XElement(T + "RateControl", E("FrameRateLimit", info.FrameRate), media2 ? null : E("EncodingInterval", 1), E("BitrateLimit", info.Bitrate)));
        if (media2) { result.SetAttributeValue("GovLength", info.GovLength); result.Add(E("Quality", 5)); }
        else result.Add(new XElement(T + "H264", E("GovLength", info.GovLength), E("H264Profile", info.H264Profile)), Multicast(), E("SessionTimeout", "PT60S"));
        return result;
    }

    private static string AudioEncoding(bool media2, RtspAudioCodec codec) =>
        media2 ? RtspAudio.EncodingName(codec) : codec == RtspAudioCodec.Aac ? "AAC" : "G711";

    private static int AudioBitrate(RtspAudioCodec codec, int aacBitrateKbps) =>
        codec == RtspAudioCodec.Aac ? aacBitrateKbps : 64;

    private static XElement AudioEncoder(XName name, bool media2, RtspAudioCodec audioCodec, int aacBitrateKbps) => media2
        ? Entity(name, "AudioEnc_1", RtspAudio.EncodingName(audioCodec), ProfileCount, E("Encoding", AudioEncoding(media2, audioCodec)), E("Bitrate", AudioBitrate(audioCodec, aacBitrateKbps)), E("SampleRate", 8))
        : Entity(name, "AudioEnc_1", RtspAudio.EncodingName(audioCodec), ProfileCount, E("Encoding", AudioEncoding(media2, audioCodec)), E("Bitrate", AudioBitrate(audioCodec, aacBitrateKbps)), E("SampleRate", 8), Multicast(), E("SessionTimeout", "PT60S"));

    private static XElement Profile(XName name, VideoStreamInfo info, bool media2, bool compatibility, MediaProfile profile, HashSet<string> types, RtspAudioCodec audioCodec, int aacBitrateKbps)
    {
        var result = new XElement(name, new XAttribute("token", profile.Token), new XAttribute("fixed", true));
        XNamespace ns = media2 ? OnvifSoap.Media2 : OnvifSoap.Schema;
        result.Add(new XElement(media2 ? ns + "Name" : T + "Name", profile.Name));
        bool Has(string type) => !media2 || types.Count == 0 || types.Contains("All") || types.Contains(type);
        var configs = new List<XElement>();
        if (Has("VideoSource")) configs.Add(VideoSource(ns + (media2 ? "VideoSource" : "VideoSourceConfiguration"), info, compatibility));
        if (Has("AudioSource")) configs.Add(AudioSource(ns + (media2 ? "AudioSource" : "AudioSourceConfiguration")));
        if (Has("VideoEncoder")) configs.Add(VideoEncoder(ns + (media2 ? "VideoEncoder" : "VideoEncoderConfiguration"), info, media2, profile));
        if (Has("AudioEncoder")) configs.Add(AudioEncoder(ns + (media2 ? "AudioEncoder" : "AudioEncoderConfiguration"), media2, audioCodec, aacBitrateKbps));
        if (Has("PTZ")) configs.Add(Entity(ns + (media2 ? "PTZ" : "PTZConfiguration"), "PTZConfig_1", "PTZ", ProfileCount,
            E("NodeToken", "PTZNode_1"), E("DefaultContinuousPanTiltVelocitySpace", "http://www.onvif.org/ver10/tptz/PanTiltSpaces/VelocityGenericSpace"), E("DefaultPTZTimeout", "PT1S")));
        if (media2) result.Add(new XElement(ns + "Configurations", configs));
        else result.Add(configs);
        return result;
    }

    internal static XElement Capabilities(bool media2, bool snapshots = true)
    {
        XNamespace ns = media2 ? OnvifSoap.Media2 : OnvifSoap.Media1;
        return new XElement(ns + "Capabilities", new XAttribute("SnapshotUri", snapshots),
            // Read-only name metadata is not full ONVIF OSD support.
            new XAttribute("OSD", false),
            new XElement(ns + "ProfileCapabilities", new XAttribute("MaximumNumberOfProfiles", ProfileCount),
                media2 ? new XAttribute("ConfigurationsSupported", "VideoSource AudioSource VideoEncoder AudioEncoder PTZ") : null),
            new XElement(ns + "StreamingCapabilities", media2 ? new XAttribute("RTSPStreaming", true) : null,
                new XAttribute("RTPMulticast", false), new XAttribute("RTP_RTSP_TCP", true)));
    }

    public static string Handle(OnvifSoap request, HttpContext ctx, VideoStreamInfo info, int rtspPort, RtspAudioCodec audioCodec = RtspAudioCodec.Pcma, bool snapshots = true, bool compatibilityAvailable = true, int aacBitrateKbps = 0)
    {
        bool media2 = request.Namespace == OnvifSoap.Media2;
        if (!media2 && request.Namespace != OnvifSoap.Media1) return null;
        bool jpeg = info.Codec == VideoCodec.Mjpeg;
        bool compatibility = jpeg || (!media2 && info.Codec == VideoCodec.H265);
        if (compatibility) info = H264CompatibilityStream.OutputInfo(info);
        XNamespace ns = media2 ? OnvifSoap.Media2 : OnvifSoap.Media1;
        string action = request.Action;
        if (OnvifOsd.IsOperation(action))
            return OnvifOsd.Handle(request, ctx, compatibility);
        if (compatibility && !compatibilityAvailable && action is
            "GetProfiles" or "GetProfile" or "GetStreamUri" or
            "GetVideoEncoderConfigurations" or "GetVideoEncoderConfiguration" or
            "GetVideoEncoderConfigurationOptions" or "GetCompatibleVideoEncoderConfigurations")
            return OnvifSoap.Fault("ActionNotSupported", jpeg ? "FFmpeg with MJPEG decoder and libx264 is required for RTSP" : "FFmpeg with libx264 is required; use Media2 for native HEVC");
        string Reply(params object[] fields) => OnvifSoap.Envelope(new XElement(ns + (action + "Response"), fields));

        // Never search the SOAP body with regex or rewrite serialized XML.
        // Match only the exact, namespace-qualified request parameters.
        var profiles = Profiles(compatibility, CameraName.From(ctx));
        string profileParameter = media2 && action == "GetProfiles" ? "Token" : "ProfileToken";
        if (request.Operation.Elements(ns + profileParameter).Skip(1).Any() ||
            request.Operation.Elements(ns + "ConfigurationToken").Skip(1).Any())
            return OnvifSoap.Fault("InvalidArgVal", "Duplicate profile or configuration token");
        string profile = request.Parameter(profileParameter);
        var selectedProfile = profile == null ? profiles[0] : profiles.SingleOrDefault(p => p.Token == profile);
        if (selectedProfile == null) return OnvifSoap.Fault("NoProfile", "Unknown profile token");
        string token = request.Parameter("ConfigurationToken");
        bool videoEncoder = action is "GetVideoEncoderConfigurations" or "GetVideoEncoderConfiguration" or
            "GetCompatibleVideoEncoderConfigurations" or "GetVideoEncoderConfigurationOptions";
        var selectedEncoder = videoEncoder && token != null
            ? profiles.SingleOrDefault(p => p.EncoderToken == token) : selectedProfile;
        string expectedToken = action.Contains("AudioEncoder") ? "AudioEnc_1" :
            action.Contains("VideoSource") ? VideoSourceConfigToken(compatibility) :
            action.Contains("AudioSource") ? "AudioSrcCfg_1" : null;
        if (token != null && (videoEncoder ? selectedEncoder == null : token != expectedToken))
            return OnvifSoap.Fault("NoConfig", "Unknown configuration token");
        switch (action)
        {
            case "GetProfiles":
            case "GetProfile":
                var types = request.Operation.Elements(ns + "Type").Select(e => e.Value).ToHashSet();
                if (action == "GetProfile")
                    return Reply(Profile(ns + "Profile", info, media2, compatibility, selectedProfile, types, audioCodec, aacBitrateKbps));
                var requestedProfiles = profile == null ? profiles : new[] { selectedProfile };
                return Reply(requestedProfiles.Select(p => Profile(ns + "Profiles", info, media2, compatibility, p, types, audioCodec, aacBitrateKbps)).ToArray());
            case "GetStreamUri":
                string protocol = request.Operation.Descendants().FirstOrDefault(e => e.Name.LocalName == "Protocol")?.Value;
                string streamType = request.Operation.Descendants().FirstOrDefault(e => e.Name.LocalName == "Stream")?.Value;
                if ((media2 && protocol != null && protocol != "RtspUnicast" && protocol != "RTSP") ||
                    (!media2 && (streamType == "RTP-Multicast" || protocol == "HTTP")))
                    return OnvifSoap.Fault("ActionNotSupported", "Only unicast RTSP streaming is supported");
                string uri = selectedProfile.IsSub ? OnvifEndpoints.SubStreamUri(ctx, rtspPort, compatibility) :
                    compatibility ? OnvifEndpoints.CompatibilityStreamUri(ctx, rtspPort) : OnvifEndpoints.StreamUri(ctx, rtspPort);
                return media2 ? Reply(new XElement(ns + "Uri", uri)) : Reply(new XElement(ns + "MediaUri",
                    E("Uri", uri), E("InvalidAfterConnect", false), E("InvalidAfterReboot", false), E("Timeout", "PT0S")));
            case "GetSnapshotUri":
                if (!snapshots) return OnvifSoap.Fault("ActionNotSupported", "FFmpeg snapshot decoding is unavailable");
                string snapshot = OnvifEndpoints.SnapshotUri(ctx);
                return media2 ? Reply(new XElement(ns + "Uri", snapshot)) : Reply(new XElement(ns + "MediaUri",
                    E("Uri", snapshot), E("InvalidAfterConnect", false), E("InvalidAfterReboot", false), E("Timeout", "PT0S")));
            case "GetVideoEncoderConfigurations":
            case "GetVideoEncoderConfiguration":
            case "GetCompatibleVideoEncoderConfigurations":
                if (action == "GetVideoEncoderConfiguration")
                    return Reply(VideoEncoder(ns + "Configuration", info, media2, selectedEncoder));
                var encoders = token == null ? profiles : new[] { selectedEncoder };
                return Reply(encoders.Select(p => VideoEncoder(ns + "Configurations", info, media2, p)).ToArray());
            case "GetAudioEncoderConfigurations":
            case "GetAudioEncoderConfiguration":
            case "GetCompatibleAudioEncoderConfigurations":
                return Reply(AudioEncoder(ns + (action == "GetAudioEncoderConfiguration" ? "Configuration" : "Configurations"), media2, audioCodec, aacBitrateKbps));
            case "GetVideoSourceConfigurations":
            case "GetVideoSourceConfiguration":
            case "GetCompatibleVideoSourceConfigurations":
                return Reply(VideoSource(ns + (action == "GetVideoSourceConfiguration" ? "Configuration" : "Configurations"), info, compatibility));
            case "GetAudioSourceConfigurations":
            case "GetAudioSourceConfiguration":
            case "GetCompatibleAudioSourceConfigurations":
                return Reply(AudioSource(ns + (action == "GetAudioSourceConfiguration" ? "Configuration" : "Configurations")));
            case "GetVideoSources":
                return Reply(new XElement(ns + "VideoSources", new XAttribute("token", VideoSourceToken(compatibility)), E("Framerate", info.FrameRate), Resolution("Resolution", info)));
            case "GetAudioSources": return Reply(new XElement(ns + "AudioSources", new XAttribute("token", "AudioSource_1"), E("Channels", 1)));
            case "GetVideoEncoderConfigurationOptions":
                var range = new XElement(T + "QualityRange", E("Min", 5), E("Max", 5));
                if (media2) return Reply(new XElement(ns + "Options", new XAttribute("GovLengthRange", "30 30"),
                    new XAttribute("FrameRatesSupported", info.FrameRate), E("Encoding", info.Codec.ToString()), range,
                    Resolution("ResolutionsAvailable", info), new XElement(T + "BitrateRange", E("Min", 4096), E("Max", 4096))));
                return Reply(new XElement(ns + "Options", range, new XElement(T + "H264", Resolution("ResolutionsAvailable", info),
                    new XElement(T + "GovLengthRange", E("Min", info.GovLength), E("Max", info.GovLength)), new XElement(T + "FrameRateRange", E("Min", info.FrameRate), E("Max", info.FrameRate)),
                    new XElement(T + "EncodingIntervalRange", E("Min", 1), E("Max", 1)), E("H264ProfilesSupported", info.H264Profile))));
            case "GetAudioEncoderConfigurationOptions":
                var option = new XElement(media2 ? ns + "Options" : T + "Options", E("Encoding", AudioEncoding(media2, audioCodec)),
                    new XElement(T + "BitrateList", E("Items", AudioBitrate(audioCodec, aacBitrateKbps))), new XElement(T + "SampleRateList", E("Items", 8)));
                return media2 ? Reply(option) : Reply(new XElement(ns + "Options", option));
            case "GetServiceCapabilities":
                return Reply(Capabilities(media2, snapshots));
            default: return media2 ? OnvifSoap.Fault("ActionNotSupported", action) : null;
        }
    }
}

