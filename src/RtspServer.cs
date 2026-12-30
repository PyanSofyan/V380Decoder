using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;

namespace V380Decoder.src
{
    public class RtspServer
    {
        private readonly int port;
        private readonly bool secure;
        private readonly string username;
        private readonly string password;
        private readonly string cameraName;
        private TcpListener listener;
        private Thread acceptThread;
        private volatile bool running;

        // concurrent set of active sessions
        private readonly ConcurrentDictionary<int, RtspSession> sessions = new();
        private int nextId;

        // Codec parameter sets used in SDP.
        private byte[] cachedVps, cachedSps, cachedPps;
        private VideoCodec cachedCodec = VideoCodec.H264;
        private bool codecKnown;
        private bool waitingForQualityVideo;
        private readonly object sdpLock = new();
        private readonly object compatibilityLock = new();
        private H264CompatibilityStream compatibility;
        private RtspServer compatibilitySdp;
        private FrameData lastKeyframe;
        private VideoStreamInfo videoInfo = new(VideoCodec.H264, 1280, 720, 12, false);
        internal bool QualityVideoPending { get { lock (sdpLock) return waitingForQualityVideo; } }
        private bool jpegRtpAvailable;
        private int incompatibleJpegFrames;
        internal bool CompatibilityEncoderActive { get { lock (compatibilityLock) return compatibility != null && !compatibility.Completion.IsCompleted; } }

        // Called with sdpLock held. Explicit MJPEG never silently changes codec.
        private RtspVideoSelection SelectVideo(RtspVideoRoute route)
        {
            if (waitingForQualityVideo) throw new IOException("Camera quality change is pending");
            if (route == RtspVideoRoute.Mjpeg)
            {
                if (!codecKnown || cachedCodec != VideoCodec.Mjpeg || !jpegRtpAvailable)
                    throw new IOException("Native RFC 2435 JPEG is unavailable");
                return RtspVideoSelection.Jpeg;
            }
            if (codecKnown && cachedCodec == VideoCodec.Mjpeg)
                return route == RtspVideoRoute.Auto && jpegRtpAvailable
                    ? RtspVideoSelection.Jpeg : RtspVideoSelection.ConvertedH264;
            if (route == RtspVideoRoute.H264)
            {
                if (!codecKnown) throw new IOException("Camera video is not ready");
                if (cachedCodec == VideoCodec.H265) return RtspVideoSelection.ConvertedH264;
            }
            return !codecKnown ? RtspVideoSelection.AnnexB :
                cachedCodec == VideoCodec.H265 ? RtspVideoSelection.H265 : RtspVideoSelection.H264;
        }

        internal int BoundPort => ((IPEndPoint)listener.LocalEndpoint).Port;

        public RtspAudioCodec AudioCodec { get; }

        public RtspServer(int port, bool secure, string username, string password, RtspAudioCodec audioCodec = RtspAudioCodec.Pcma, string cameraName = null)
        {
            this.port = port;
            this.username = username;
            this.password = password;
            this.secure = secure;
            this.cameraName = CameraName.Validate(cameraName);
            _ = RtspAudio.PayloadType(audioCodec);
            AudioCodec = audioCodec;
        }

        internal (int Total, int Playing, int Compatibility, int Video, int Audio, int Udp) GetSubscriberMetrics()
        {
            var active = sessions.Values;
            int playing = 0, compatibility = 0, video = 0, audio = 0, udp = 0;
            foreach (var session in active)
            {
                var state = session.SubscriberMetrics();
                if (state.Playing) playing++;
                if (state.Compatibility) compatibility++;
                if (state.Video) video++;
                if (state.Audio) audio++;
                if (state.Udp) udp++;
            }
            return (active.Count, playing, compatibility, video, audio, udp);
        }

        public bool IsSecure => secure;
        public string Username => username;
        public string Password => password;

        public void Start()
        {
            listener = new TcpListener(IPAddress.Any, port);
            listener.Start(10);
            running = true;
            acceptThread = new Thread(AcceptLoop) { IsBackground = true, Name = "rtsp-accept" };
            acceptThread.Start();
            Console.Error.WriteLine($"[RTSP] rtsp://{NetworkHelper.GetLocalIPAddress()}:{port}/live");
        }

        void AcceptLoop()
        {
            while (running)
            {
                try
                {
                    var tcp = listener.AcceptTcpClient();
                    tcp.NoDelay = true;
                    int id = Interlocked.Increment(ref nextId);
                    var s = new RtspSession(id, tcp, this, secure);
                    sessions[id] = s;
                    s.OnClose += () =>
                    {
                        sessions.TryRemove(id, out _);
                        lock (compatibilityLock)
                            if (!sessions.Values.Any(s => s.WantsConversion)) StopCompatibility();
                    };
                    s.Start();
                }
                catch { }
            }
        }

        internal void ResetForQualityChange()
        {
            lock (compatibilityLock)
            {
                lock (sdpLock)
                {
                    cachedVps = cachedSps = cachedPps = null;
                    lastKeyframe = null;
                    codecKnown = false;
                    cachedCodec = VideoCodec.H264;
                    jpegRtpAvailable = false;
                    incompatibleJpegFrames = 0;
                    waitingForQualityVideo = true;
                    videoInfo = new(VideoCodec.H264, 1280, 720, 12, false);
                }
                StopCompatibility();
            }
            // Existing clients must negotiate the new resolution and parameter sets.
            foreach (var session in sessions.Values) session.Close();
        }

        // Called from main receive loop for every complete video frame
        public void PushVideo(FrameData f)
        {
            if (f.Codec == VideoCodec.Mjpeg)
                RtpJpeg.TryParse(f.Payload, out f.JpegRtp);
            RtspSession[] renegotiate = null;
            bool pending;
            lock (compatibilityLock)
            {
                bool codecTransition;
                lock (sdpLock)
                    codecTransition = (cachedCodec != f.Codec &&
                        (codecKnown || f.Codec == VideoCodec.Mjpeg)) ||
                        (cachedCodec == VideoCodec.Mjpeg && f.Codec == VideoCodec.Mjpeg &&
                        (videoInfo.Width != f.Width || videoInfo.Height != f.Height));
                if (codecTransition)
                {
                    renegotiate = sessions.Values.ToArray();
                    foreach (var s in renegotiate) s.InvalidateVideo();
                    StopCompatibility();
                }

                CacheParameterSets(f);
                lock (sdpLock)
                {
                    pending = waitingForQualityVideo;
                    // Isolated unsupported JPEGs do not change an established
                    // session. If the camera persistently changes to an
                    // unrepresentable variant, only native JPEG clients must
                    // renegotiate. New /live clients then get H264 fallback.
                    if (f.Codec == VideoCodec.Mjpeg && incompatibleJpegFrames == 3)
                    {
                        foreach (var s in sessions.Values.Where(s => s.WantsNativeJpeg)) s.InvalidateVideo();
                    }
                }
                if (!pending)
                {
                    if (f.Codec == VideoCodec.Mjpeg) compatibility?.Push(f);
                    else if (f.Codec == VideoCodec.H265) compatibility?.Push(WithParameterSets(f));
                }
            }

            // Invalidate sessions before publishing any differently formatted
            // data; closing the socket/UDP cleanup happen off the camera loop.
            if (renegotiate != null) return;
            if (pending) return;
            foreach (var s in sessions.Values)
            {
                if (f.Codec == VideoCodec.Mjpeg)
                {
                    if (s.WantsNativeJpeg)
                    {
                        if (f.JpegRtp != null) s.PushVideo(f);
                        else s.SkipJpegFrame(f);
                    }
                }
                else if (!s.WantsConversion && !s.WantsNativeJpeg) s.PushVideo(f);
            }
        }

        // Called from main receive loop for every complete audio frame
        public void PushAudio(FrameData f)
        {
            lock (sdpLock) if (waitingForQualityVideo) return;
            foreach (var s in sessions.Values) s.PushAudio(f);
        }

        // ── codec parameter set extraction ──────────────────────
        void CacheParameterSets(FrameData frame)
        {
            lock (sdpLock)
            {
                if (!codecKnown || cachedCodec != frame.Codec)
                {
                    cachedCodec = frame.Codec;
                    codecKnown = true;
                    cachedVps = null;
                    cachedSps = null;
                    cachedPps = null;
                    lastKeyframe = null;
                    jpegRtpAvailable = false;
                    incompatibleJpegFrames = 0;
                    Console.Error.WriteLine($"[RTSP] video codec={cachedCodec}");
                }

                if (frame.Codec == VideoCodec.Mjpeg)
                {
                    jpegRtpAvailable = frame.JpegRtp != null;
                    incompatibleJpegFrames = jpegRtpAvailable ? 0 : Math.Min(incompatibleJpegFrames + 1, 4);
                    videoInfo = new(frame.Codec, frame.Width, frame.Height,
                        frame.FrameRate is > 0 and <= 120 ? frame.FrameRate : 12);
                    lastKeyframe = frame;
                    waitingForQualityVideo = false;
                    return;
                }

                ParseNals(frame.Payload, frame.Codec, (nalType, nal) =>
                {
                    if (frame.Codec == VideoCodec.H264)
                    {
                        if (nalType == 7) cachedSps = nal;
                        if (nalType == 8) cachedPps = nal;
                        return;
                    }

                    if (nalType == 32) cachedVps = nal;
                    if (nalType == 33) cachedSps = nal;
                    if (nalType == 34) cachedPps = nal;
                });
                int width = frame.Width > 0 ? frame.Width : videoInfo.Width;
                int height = frame.Height > 0 ? frame.Height : videoInfo.Height;
                if (frame.Codec == VideoCodec.H265 && HevcSpsParser.TryGetDimensions(cachedSps, out int w, out int h))
                { width = w; height = h; }
                videoInfo = new(frame.Codec, width, height, frame.FrameRate is > 0 and <= 120 ? frame.FrameRate : 12);
                if (frame.IsKeyframe) lastKeyframe = frame;
                if (frame.IsKeyframe && cachedSps != null && cachedPps != null &&
                    (cachedCodec != VideoCodec.H265 || cachedVps != null))
                    waitingForQualityVideo = false;
            }
        }

        private FrameData WithParameterSets(FrameData frame)
        {
            if (!frame.IsKeyframe || frame.Codec == VideoCodec.Mjpeg) return frame;
            lock (sdpLock)
            {
                using var payload = new MemoryStream();
                foreach (var nal in new[] { cachedVps, cachedSps, cachedPps })
                    if (nal != null) { payload.Write(new byte[] { 0, 0, 0, 1 }); payload.Write(nal); }
                payload.Write(frame.Payload);
                return new FrameData { Codec = frame.Codec, RawType = frame.RawType, FrameRate = frame.FrameRate, Payload = payload.ToArray() };
            }
        }

        internal string Describe(bool compatible, bool sub = false) =>
            Describe(compatible ? RtspVideoRoute.H264 : RtspVideoRoute.Auto, sub, null, _ => { });

        internal string Describe(RtspVideoRoute route, bool sub, RtspVideoSelection? expected,
            Action<RtspVideoSelection> selected)
        {
            H264CompatibilityStream encoder;
            RtspServer description;
            lock (compatibilityLock)
            {
                VideoStreamInfo info;
                RtspVideoSelection selection;
                lock (sdpLock)
                {
                    info = videoInfo;
                    selection = SelectVideo(route);
                    if (expected == RtspVideoSelection.ConvertedH264 && cachedCodec == VideoCodec.Mjpeg &&
                        route != RtspVideoRoute.Mjpeg) selection = RtspVideoSelection.ConvertedH264;
                    if (expected.HasValue && expected.Value != selection &&
                        !(expected == RtspVideoSelection.AnnexB && (selection is RtspVideoSelection.H264 or RtspVideoSelection.H265)))
                        throw new IOException("Video format changed; a new RTSP session is required");
                    selected(selection);
                    if (selection != RtspVideoSelection.ConvertedH264) return BuildSdp(sub);
                }

                if (compatibility == null || compatibility.Completion.IsCompleted)
                {
                    StopCompatibility();
                    var cache = new RtspServer(0, false, "", "", AudioCodec, cameraName);
                    Volatile.Write(ref compatibilitySdp, cache);
                    compatibility = new H264CompatibilityStream(info, frame =>
                    {
                        if (!ReferenceEquals(Volatile.Read(ref compatibilitySdp), cache)) return;
                        cache.CacheParameterSets(frame);
                        foreach (var session in sessions.Values)
                            if (session.WantsConversion) session.PushVideo(frame);
                    });
                    FrameData key;
                    lock (sdpLock) key = lastKeyframe;
                    if (key != null) compatibility.Push(WithParameterSets(key));
                }
                encoder = compatibility;
                description = compatibilitySdp;
            }
            encoder.Ready.WaitAsync(TimeSpan.FromSeconds(8)).GetAwaiter().GetResult();
            if (!ReferenceEquals(Volatile.Read(ref compatibilitySdp), description))
                throw new IOException("Video format changed during RTSP negotiation");
            return description.BuildSdp(sub);
        }

        internal void ReleaseUnusedCompatibility()
        {
            lock (compatibilityLock)
                if (!sessions.Values.Any(s => s.WantsConversion)) StopCompatibility();
        }

        private void StopCompatibility()
        {
            Volatile.Write(ref compatibilitySdp, null);
            compatibility?.Dispose();
            compatibility = null;
        }

        // Walk Annex-B start codes, call cb(nalType, nalBytes) for each NAL.
        internal static void ParseNals(
            byte[] data,
            VideoCodec codec,
            Action<int, byte[]> callback)
        {
            AnnexB.Parse(data, codec, callback);
        }

        public string BuildSdp(bool sub = false)
        {
            string videoDescription;
            lock (sdpLock)
            {
                if (!codecKnown)
                {
                    videoDescription =
                        "m=video 0 RTP/AVP 96 97\r\n" +
                        "a=rtpmap:96 H264/90000\r\n" +
                        "a=rtpmap:97 H265/90000\r\n";
                }
                else if (cachedCodec == VideoCodec.Mjpeg)
                {
                    if (!jpegRtpAvailable) throw new IOException("Native RFC 2435 JPEG is unavailable");
                    videoDescription = "m=video 0 RTP/AVP 26\r\n" +
                        "a=rtpmap:26 JPEG/90000\r\n";
                }
                else if (cachedCodec == VideoCodec.H265)
                {
                    string fmtp = "";
                    if (cachedVps != null && cachedSps != null && cachedPps != null)
                    {
                        fmtp =
                            "a=fmtp:97 " +
                            $"sprop-vps={Convert.ToBase64String(cachedVps)};" +
                            $"sprop-sps={Convert.ToBase64String(cachedSps)};" +
                            $"sprop-pps={Convert.ToBase64String(cachedPps)}\r\n";
                    }

                    videoDescription =
                        "m=video 0 RTP/AVP 97\r\n" +
                        "a=rtpmap:97 H265/90000\r\n" +
                        fmtp;
                }
                else
                {
                    string fmtp = "";
                    if (cachedSps != null && cachedPps != null)
                    {
                        string profileLevelId = cachedSps.Length >= 4
                            ? $"{cachedSps[1]:X2}{cachedSps[2]:X2}{cachedSps[3]:X2}"
                            : "64001F";
                        fmtp =
                            "a=fmtp:96 packetization-mode=1;" +
                            $"sprop-parameter-sets={Convert.ToBase64String(cachedSps)}," +
                            $"{Convert.ToBase64String(cachedPps)};" +
                            $"profile-level-id={profileLevelId}\r\n";
                    }

                    videoDescription =
                        "m=video 0 RTP/AVP 96\r\n" +
                        "a=rtpmap:96 H264/90000\r\n" +
                        fmtp;
                }
            }

            return
                "v=0\r\n" +
                "o=- 1 1 IN IP4 0.0.0.0\r\n" +
                $"s={CameraName.ProfileName(cameraName, sub)}\r\n" +
                "t=0 0\r\n" +
                "a=recvonly\r\na=control:*\r\n" +
                videoDescription +
                "a=control:trackID=0\r\n" +
                $"m=audio 0 RTP/AVP {RtspAudio.PayloadType(AudioCodec)}\r\n" +
                $"a=rtpmap:{RtspAudio.PayloadType(AudioCodec)} {RtspAudio.EncodingName(AudioCodec)}/8000/1\r\n" +
                "a=control:trackID=1\r\n";
        }

        public void Dispose()
        {
            running = false;
            try { listener?.Stop(); } catch { }
            foreach (var s in sessions.Values) s.Close();
            lock (compatibilityLock) StopCompatibility();
        }
    }
}
