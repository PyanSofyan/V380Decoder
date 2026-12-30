using Microsoft.AspNetCore.Http;
using System.Xml.Linq;

namespace V380Decoder.src
{
  public class OnvifHandler
  {
    private static Timer ptzStopTimer;
    private static long ptzGeneration;
    private static readonly object ptzLock = new();

    public static string Handle(string action, string body, HttpContext ctx, V380Client camera, int httpPort, int rtspPort, bool secure = false, string username = "", string password = "", bool transportAuthenticated = false)
    {
      var request = new OnvifSoap(body);
      return Authorize(request, ctx, secure, username, password, transportAuthenticated)
          ?? Dispatch(request, ctx, camera, httpPort, rtspPort);
    }

    internal static string Authorize(OnvifSoap request, HttpContext ctx, bool secure, string username, string password, bool transportAuthenticated)
    {
      var clock = ctx.Items[OnvifClock.ContextKey] as OnvifClock ?? new OnvifClock();
      // The parsed SOAP operation is the single source of truth for dispatch and authentication (#25).
      if (secure && (request.UsernameToken != null || (!request.IsAnonymousDiscovery && !transportAuthenticated)))
      {
        string error = request.ValidateUsernameToken(username, password, clock.UtcNow,
            ctx.Items[OnvifSoap.ReplayKey] as AuthenticationReplayCache);
        if (error != null)
        {
          ctx.Response.StatusCode = 400;
          return OnvifSoap.Fault("NotAuthorized", error);
        }
      }
      return null;
    }

    internal static string Dispatch(OnvifSoap request, HttpContext ctx, V380Client camera, int httpPort, int rtspPort)
    {
      string action = request.Action;
      var clock = ctx.Items[OnvifClock.ContextKey] as OnvifClock ?? new OnvifClock();
      var info = ctx.Items[OnvifMedia.MainInfoKey] as VideoStreamInfo ?? camera?.StreamInfo ?? new VideoStreamInfo(VideoCodec.H264, 1280, 720, 12);
      string media = OnvifMedia.Handle(request, ctx, info, rtspPort, camera?.StreamAudioCodec ?? RtspAudioCodec.Pcma,
        camera?.snapshotManager.IsAvailable ?? true, camera == null || (info.Codec == VideoCodec.Mjpeg ? FFmpegResolver.Current?.MjpegCompatibility == true : FFmpegResolver.Current?.H264Compatibility == true), camera?.AacBitrateKbps ?? 0);
      if (media != null)
      {
        if (XDocument.Parse(media).Descendants().Any(e => e.Name.LocalName == "Fault")) ctx.Response.StatusCode = 400;
        return media;
      }
      bool device = request.Namespace == OnvifSoap.Device;
      bool ptz = request.Namespace == OnvifSoap.Ptz;
      bool imaging = request.Namespace == OnvifSoap.Imaging;
      bool Match(string name) => action == name;
      if (device && Match("GetSystemDateAndTime")) return clock.Get();
      else if (device && Match("SetSystemDateAndTime"))
      {
        string result = clock.Set(request);
        if (result != null) { ctx.Response.StatusCode = 400; return result; }
        return OnvifSoap.Envelope(new XElement((XNamespace)request.Namespace + "SetSystemDateAndTimeResponse"));
      }
      else if (device && Match("GetDeviceInformation")) return RespGetDeviceInformation(camera);
      else if (device && Match("GetServices")) return OnvifServices.GetServices(ctx, request.Parameter("IncludeCapability") == "true", camera?.snapshotManager.IsAvailable ?? true);
      else if (device && Match("GetScopes")) return RespGetScopes(CameraName.From(ctx));
      else if (device && Match("GetNetworkInterfaces")) return RespGetNetworkInterfaces(camera);
      else if (device && Match("GetDNS")) return RespGetDNS();
      else if (device && Match("GetNTP")) return RespGetNTP();
      else if (device && Match("GetHostname")) return RespGetHostname();
      else if (device && Match("GetCapabilities")) return OnvifServices.GetCapabilities(ctx);
      else if ((device || ptz || imaging) && Match("GetServiceCapabilities")) return RespServiceCapabilities(ctx, request.Namespace);
      else if (ptz && Match("GetPresets")) return RespGetPresets();
      else if (ptz && Match("GetNodes")) return RespGetNodes();
      else if (ptz && Match("GetNode"))
      {
        if (request.Parameter("NodeToken") != "PTZNode_1")
        { ctx.Response.StatusCode = 400; return OnvifSoap.Fault("NoEntity", "Unknown PTZ node token"); }
        return RespGetNodes().Replace("GetNodesResponse", "GetNodeResponse", StringComparison.Ordinal);
      }
      else if (ptz && Match("GetConfigurationOptions")) return RespGetConfigOptions();
      else if (ptz && Match("GetConfigurations")) return RespGetConfigurations();
      else if (ptz && Match("GetConfiguration")) return RespGetConfigurations().Replace("GetConfigurationsResponse", "GetConfigurationResponse", StringComparison.Ordinal);
      else if (ptz && Match("GetStatus")) return RespGetStatus();
      else if (ptz && Match("ContinuousMove")) return HandleContinuousMove(request, camera, ctx);
      else if (ptz && Match("Stop")) return HandleStop(camera, ctx);
      else if (imaging && Match("SetImagingSettings")) return HandleSetImaging(request, camera, ctx);
      else if (imaging && Match("GetImagingSettings")) return RespGetImagingSettings();
      else if (imaging && Match("GetMoveOptions")) return RespGetMoveOptions();
      else if (imaging && Match("GetOptions")) return RespGetImagingOptions();
      else if (device && Match("GetNetworkProtocols")) return RespGetGetNetworkProtocols(httpPort, rtspPort);
      else if (device && Match("GetNetworkDefaultGateway")) return RespGetNetworkDefaultGateway(camera);
      else if (device && Match("GetDiscoveryMode")) return RespGetDiscoveryMode();
      else
      {
        LogUtils.debug("[ONVIF] Unsupported operation");
        ctx.Response.StatusCode = 400;
        return SoapFault("ActionNotSupported", action);
      }
    }


    private static string CommandFailed(HttpContext ctx)
    {
      ctx.Response.StatusCode = 503;
      return OnvifSoap.Fault("Action", "Camera command could not be sent");
    }

    private static string InvalidArgument(HttpContext ctx, string reason)
    {
      ctx.Response.StatusCode = 400;
      return OnvifSoap.Fault("InvalidArgVal", reason);
    }

    private static string HandleContinuousMove(OnvifSoap request, V380Client camera, HttpContext ctx)
    {
      XNamespace ptz = OnvifSoap.Ptz, schema = OnvifSoap.Schema;
      var velocity = request.Operation.Element(ptz + "Velocity")?.Element(schema + "PanTilt");
      if (velocity == null ||
          !float.TryParse((string)velocity.Attribute("x"), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out float x) ||
          !float.TryParse((string)velocity.Attribute("y"), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out float y) ||
          !float.IsFinite(x) || !float.IsFinite(y) || Math.Abs(x) > 1 || Math.Abs(y) > 1)
        return InvalidArgument(ctx, "Invalid pan/tilt velocity");

      int durationMs = 1000;
      string duration = request.Parameter("Timeout");
      if (duration != null)
      {
        try
        {
          double milliseconds = System.Xml.XmlConvert.ToTimeSpan(duration).TotalMilliseconds;
          if (milliseconds < 0) return InvalidArgument(ctx, "Invalid PTZ timeout");
          durationMs = (int)Math.Clamp(milliseconds, 100, 5000);
        }
        catch (Exception ex) when (ex is FormatException or OverflowException)
        { return InvalidArgument(ctx, "Invalid PTZ timeout"); }
      }

      if (camera == null) return CommandFailed(ctx);
      lock (ptzLock)
      {
        ptzStopTimer?.Dispose();
        long generation = ++ptzGeneration;
        bool sent = x > 0.1f ? camera.PtzRight() : x < -0.1f ? camera.PtzLeft() :
            y > 0.1f ? camera.PtzUp() : y < -0.1f ? camera.PtzDown() : camera.PtzStop();
        if (!sent) return CommandFailed(ctx);
        ptzStopTimer = new Timer(_ =>
        {
          lock (ptzLock)
            if (generation == ptzGeneration) camera.PtzStop();
        }, null, durationMs, Timeout.Infinite);
      }
      return SoapOk("ContinuousMove");
    }

    private static string HandleStop(V380Client camera, HttpContext ctx)
    {
      if (camera == null) return CommandFailed(ctx);
      lock (ptzLock)
      {
        ++ptzGeneration;
        ptzStopTimer?.Dispose();
        if (!camera.PtzStop()) return CommandFailed(ctx);
      }
      return SoapOk("Stop");
    }

    private static string HandleSetImaging(OnvifSoap request, V380Client camera, HttpContext ctx)
    {
      XNamespace imaging = OnvifSoap.Imaging, schema = OnvifSoap.Schema;
      var settings = request.Operation.Element(imaging + "ImagingSettings");
      string ir = (string)settings?.Element(schema + "IrCutFilter");
      if (ir is not ("ON" or "OFF" or "AUTO") || settings.Elements().Count() != 1)
        return InvalidArgument(ctx, "Only IrCutFilter is supported");
      if (camera == null) return CommandFailed(ctx);
      bool sent = ir == "ON" ? camera.LightOn() : ir == "OFF" ? camera.LightOff() : camera.LightAuto();
      return sent ? OnvifSoap.Envelope(new XElement(imaging + "SetImagingSettingsResponse")) : CommandFailed(ctx);
    }

    private static string RespGetDeviceInformation(V380Client camera) => Envelope($@"
              <tds:GetDeviceInformationResponse>
                <tds:Manufacturer>V380</tds:Manufacturer>
                <tds:Model>V380 Pro</tds:Model>
                <tds:FirmwareVersion>1.0.0</tds:FirmwareVersion>
                <tds:SerialNumber>{camera?.GetDeviceId() ?? ""}</tds:SerialNumber>
                <tds:HardwareId>{camera?.GetDeviceVersion() ?? ""}</tds:HardwareId>
              </tds:GetDeviceInformationResponse>");

    private static string RespGetScopes(string name) => Envelope($@"
              <tds:GetScopesResponse>
                <tds:Scopes>
                  <tt:ScopeDef>Fixed</tt:ScopeDef>
                  <tt:ScopeItem>onvif://www.onvif.org/type/video_encoder</tt:ScopeItem>
                </tds:Scopes>
                <tds:Scopes>
                  <tt:ScopeDef>Fixed</tt:ScopeDef>
                  <tt:ScopeItem>onvif://www.onvif.org/type/ptz</tt:ScopeItem>
                </tds:Scopes>
                <tds:Scopes>
                  <tt:ScopeDef>Fixed</tt:ScopeDef>
                  <tt:ScopeItem>onvif://www.onvif.org/hardware/V380Pro</tt:ScopeItem>
                </tds:Scopes>
                <tds:Scopes>
                  <tt:ScopeDef>Configurable</tt:ScopeDef>
                  <tt:ScopeItem>{CameraName.NameScope(name)}</tt:ScopeItem>
                </tds:Scopes>
                <tds:Scopes>
                  <tt:ScopeDef>Configurable</tt:ScopeDef>
                  <tt:ScopeItem>onvif://www.onvif.org/location/</tt:ScopeItem>
                </tds:Scopes>
              </tds:GetScopesResponse>");

    private static string RespServiceCapabilities(HttpContext ctx, string serviceNamespace)
    {
      if (serviceNamespace == "http://www.onvif.org/ver20/imaging/wsdl")
        return OnvifSoap.Envelope(new XElement((XNamespace)serviceNamespace + "GetServiceCapabilitiesResponse", new XElement((XNamespace)serviceNamespace + "Capabilities")));
      

      if (serviceNamespace == OnvifSoap.Ptz)
        return RespPtzServiceCapabilities();
      else if (serviceNamespace == OnvifSoap.Media1)
        return RespMediaServiceCapabilities();
      else
        return OnvifSoap.Envelope(new XElement((XNamespace)"http://www.onvif.org/ver10/device/wsdl" + "GetServiceCapabilitiesResponse", OnvifServices.DeviceCapabilities()));
    }

    private static string RespMediaServiceCapabilities() => Envelope(@"
              <trt:GetServiceCapabilitiesResponse>
                <trt:Capabilities SnapshotUri=""true"" Rotation=""false""
                  VideoSourceMode=""false"" OSD=""false""/>
              </trt:GetServiceCapabilitiesResponse>");

    private static string RespPtzServiceCapabilities() => Envelope(@"
              <tptz:GetServiceCapabilitiesResponse>
                <tptz:Capabilities EFlip=""false"" Reverse=""false""
                  GetCompatibleConfigurations=""false"" MoveStatus=""false""/>
              </tptz:GetServiceCapabilitiesResponse>");

    private static string RespGetNodes() => Envelope(@"
              <tptz:GetNodesResponse>
                <tptz:PTZNode token=""PTZNode_1"" FixedHomePosition=""false"">
                  <tt:Name>V380 PTZ</tt:Name>
                  <tt:SupportedPTZSpaces>
                    <tt:ContinuousPanTiltVelocitySpace>
                      <tt:URI>http://www.onvif.org/ver10/tptz/PanTiltSpaces/VelocityGenericSpace</tt:URI>
                      <tt:XRange><tt:Min>-1</tt:Min><tt:Max>1</tt:Max></tt:XRange>
                      <tt:YRange><tt:Min>-1</tt:Min><tt:Max>1</tt:Max></tt:YRange>
                    </tt:ContinuousPanTiltVelocitySpace>
                  </tt:SupportedPTZSpaces>
                  <tt:MaximumNumberOfPresets>0</tt:MaximumNumberOfPresets>
                  <tt:HomeSupported>false</tt:HomeSupported>
                </tptz:PTZNode>
              </tptz:GetNodesResponse>");

    private static string RespGetConfigurations() => Envelope($@"
              <tptz:GetConfigurationsResponse>
                <tptz:PTZConfiguration token=""PTZConfig_1"">
                  <tt:Name>PTZ</tt:Name>
                  <tt:UseCount>{OnvifMedia.ProfileCount}</tt:UseCount>
                  <tt:NodeToken>PTZNode_1</tt:NodeToken>
                </tptz:PTZConfiguration>
              </tptz:GetConfigurationsResponse>");

    private static string RespGetConfigOptions() => Envelope(@"
              <tptz:GetConfigurationOptionsResponse>
                <tptz:PTZConfigurationOptions>
                  <tt:Spaces>
                    <tt:ContinuousPanTiltVelocitySpace>
                      <tt:URI>http://www.onvif.org/ver10/tptz/PanTiltSpaces/VelocityGenericSpace</tt:URI>
                      <tt:XRange><tt:Min>-1</tt:Min><tt:Max>1</tt:Max></tt:XRange>
                      <tt:YRange><tt:Min>-1</tt:Min><tt:Max>1</tt:Max></tt:YRange>
                    </tt:ContinuousPanTiltVelocitySpace>
                  </tt:Spaces>
                  <tt:PTZTimeout><tt:Min>PT0S</tt:Min><tt:Max>PT10S</tt:Max></tt:PTZTimeout>
                </tptz:PTZConfigurationOptions>
              </tptz:GetConfigurationOptionsResponse>");

    private static string RespGetImagingSettings() => Envelope(@"
              <timg:GetImagingSettingsResponse>
                <timg:ImagingSettings>
                  <tt:Brightness>50</tt:Brightness>
                  <tt:ColorSaturation>50</tt:ColorSaturation>
                  <tt:Contrast>50</tt:Contrast>
                  <tt:Sharpness>50</tt:Sharpness>
                  <tt:IrCutFilter>AUTO</tt:IrCutFilter>
                  <tt:Exposure>
                    <tt:Mode>AUTO</tt:Mode>
                  </tt:Exposure>
                  <tt:Focus>
                    <tt:AutoFocusMode>AUTO</tt:AutoFocusMode>
                  </tt:Focus>
                  <tt:WideDynamicRange>
                    <tt:Mode>OFF</tt:Mode>
                  </tt:WideDynamicRange>
                  <tt:WhiteBalance>
                    <tt:Mode>AUTO</tt:Mode>
                  </tt:WhiteBalance>
                </timg:ImagingSettings>
              </timg:GetImagingSettingsResponse>");

    private static string RespGetNetworkInterfaces(V380Client camera)
    {
      DeviceInfo info = camera?.GetDeviceInfo();
      string mac = info?.Mac ?? "00:00:00:00:00:00";
      string ip = info?.Ip ?? NetworkHelper.GetLocalIPAddress();
      int prefixLength = !string.IsNullOrEmpty(info?.Subnet) ? NetworkHelper.SubnetToPrefixLength(info.Subnet) : 24;

      return Envelope($@"
              <tds:GetNetworkInterfacesResponse>
                <tds:NetworkInterfaces token=""eth0"">
                  <tt:Enabled>true</tt:Enabled>
                  <tt:Info>
                    <tt:Name>eth0</tt:Name>
                    <tt:HwAddress>{System.Security.SecurityElement.Escape(mac)}</tt:HwAddress>
                    <tt:MTU>1500</tt:MTU>
                  </tt:Info>
                  <tt:IPv4>
                    <tt:Enabled>true</tt:Enabled>
                    <tt:Config>
                      <tt:Manual>
                        <tt:Address>{System.Security.SecurityElement.Escape(ip)}</tt:Address>
                        <tt:PrefixLength>{prefixLength}</tt:PrefixLength>
                      </tt:Manual>
                      <tt:DHCP>false</tt:DHCP>
                    </tt:Config>
                  </tt:IPv4>
                </tds:NetworkInterfaces>
              </tds:GetNetworkInterfacesResponse>");
    }

    private static string RespGetDNS() => Envelope(@"
              <tds:GetDNSResponse>
                <tds:DNSInformation>
                  <tt:FromDHCP>true</tt:FromDHCP>
                </tds:DNSInformation>
              </tds:GetDNSResponse>");

    private static string RespGetNTP() => Envelope(@"
              <tds:GetNTPResponse>
                <tds:NTPInformation>
                  <tt:FromDHCP>false</tt:FromDHCP>
                </tds:NTPInformation>
              </tds:GetNTPResponse>");

    private static string RespGetHostname() => Envelope(@"
              <tds:GetHostnameResponse>
                <tds:HostnameInformation>
                  <tt:FromDHCP>false</tt:FromDHCP>
                  <tt:Name>V380Pro</tt:Name>
                </tds:HostnameInformation>
              </tds:GetHostnameResponse>");

    private static string RespGetStatus() => Envelope($@"
              <tptz:GetStatusResponse>
                <tptz:PTZStatus>
                  <tt:Position>
                    <tt:PanTilt x=""0"" y=""0""
                      space=""http://www.onvif.org/ver10/tptz/PanTiltSpaces/PositionGenericSpace""/>
                    <tt:Zoom x=""0""
                      space=""http://www.onvif.org/ver10/tptz/ZoomSpaces/PositionGenericSpace""/>
                  </tt:Position>
                  <tt:MoveStatus>
                    <tt:PanTilt>IDLE</tt:PanTilt>
                    <tt:Zoom>IDLE</tt:Zoom>
                  </tt:MoveStatus>
                  <tt:UtcTime>{DateTime.UtcNow:yyyy-MM-ddTHH:mm:ssZ}</tt:UtcTime>
                </tptz:PTZStatus>
              </tptz:GetStatusResponse>");

    private static string RespGetPresets() => Envelope(@"
              <tptz:GetPresetsResponse>
              </tptz:GetPresetsResponse>");

    private static string RespGetMoveOptions() => Envelope(@"
              <timg:GetMoveOptionsResponse>
                <timg:MoveOptions>
                  <tt:Focus>
                    <tt:Continuous><tt:Speed><tt:Min>-1</tt:Min><tt:Max>1</tt:Max></tt:Speed></tt:Continuous>
                  </tt:Focus>
                </timg:MoveOptions>
              </timg:GetMoveOptionsResponse>");

    private static string RespGetImagingOptions() => Envelope(@"
              <timg:GetOptionsResponse>
                <timg:ImagingOptions>
                  <tt:Brightness><tt:Min>0</tt:Min><tt:Max>100</tt:Max></tt:Brightness>
                  <tt:ColorSaturation><tt:Min>0</tt:Min><tt:Max>100</tt:Max></tt:ColorSaturation>
                  <tt:Contrast><tt:Min>0</tt:Min><tt:Max>100</tt:Max></tt:Contrast>
                  <tt:Sharpness><tt:Min>0</tt:Min><tt:Max>100</tt:Max></tt:Sharpness>
                  <tt:IrCutFilterModes>ON</tt:IrCutFilterModes>
                  <tt:IrCutFilterModes>OFF</tt:IrCutFilterModes>
                  <tt:IrCutFilterModes>AUTO</tt:IrCutFilterModes>
                  <tt:WhiteBalanceModes>AUTO</tt:WhiteBalanceModes>
                  <tt:WhiteBalanceModes>AUTO</tt:WhiteBalanceModes>
                  <tt:IrCutFilterModes>AUTO</tt:IrCutFilterModes>
                </timg:ImagingOptions>
              </timg:GetOptionsResponse>");

    private static string RespGetGetNetworkProtocols(int httpPort, int rtspPort) => Envelope($@"
            <tds:GetNetworkProtocolsResponse>
              <tds:NetworkProtocols>
                <tt:Name>HTTP</tt:Name>
                <tt:Enabled>true</tt:Enabled>
                <tt:Port>{httpPort}</tt:Port>
              </tds:NetworkProtocols>
              <tds:NetworkProtocols>
                <tt:Name>RTSP</tt:Name>
                <tt:Enabled>true</tt:Enabled>
                <tt:Port>{rtspPort}</tt:Port>
              </tds:NetworkProtocols>

            </tds:GetNetworkProtocolsResponse>");
    private static string RespGetNetworkDefaultGateway(V380Client camera)
    {
      DeviceInfo info = camera?.GetDeviceInfo();
      string gateway = info?.Gateway ?? "0.0.0.0";
      return Envelope($@"
            <tds:GetNetworkDefaultGatewayResponse>
              <tds:NetworkGateway>
              <tt:IPv4Address>{System.Security.SecurityElement.Escape(gateway)}</tt:IPv4Address>
              </tds:NetworkGateway>
            </tds:GetNetworkDefaultGatewayResponse>");
    }

    private static string RespGetDiscoveryMode() => Envelope($@"
            <tds:GetDiscoveryModeResponse>
              <tds:DiscoveryMode>Discoverable</tds:DiscoveryMode>
            </tds:GetDiscoveryModeResponse>");
    private static string SoapOk(string action)
    {
      string ns = (action.Contains("Move") || action.Contains("Stop") || action.Contains("Home") || action.Contains("Preset")) ? "tptz" : "trt";
      return Envelope($"<{ns}:{action}Response/>");
    }

    private static string SoapFault(string code, string detail) => OnvifSoap.Fault(code, detail);

    private static string Envelope(string body) =>
        $@"<?xml version=""1.0"" encoding=""UTF-8""?>
            <s:Envelope xmlns:s=""http://www.w3.org/2003/05/soap-envelope""
                        xmlns:tt=""http://www.onvif.org/ver10/schema""
                        xmlns:tds=""http://www.onvif.org/ver10/device/wsdl""
                        xmlns:trt=""http://www.onvif.org/ver10/media/wsdl""
                        xmlns:tptz=""http://www.onvif.org/ver20/ptz/wsdl""
                        xmlns:timg=""http://www.onvif.org/ver20/imaging/wsdl"">
            <s:Body>{body}
            </s:Body>
            </s:Envelope>";

  }
}

