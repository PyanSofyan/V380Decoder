using System.Collections.Concurrent;
using System.Diagnostics;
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
        private ConcurrentDictionary<int, RtspSession> sessions = new();
        private bool subMediaEngine;
        private Func<VideoStreamInfo, bool> sourceAllowed;
        private VideoStreamInfo lastConfirmedVideoInfo;
        internal NativeSubstream NativeSubstream { get; private set; }
        private IEnumerable<RtspSession> MediaSessions => sessions.Values.Where(s => ReferenceEquals(s.MediaSource, this));
        internal VideoStreamInfo LastConfirmedVideoInfo { get { lock (sdpLock) return lastConfirmedVideoInfo; } }
        internal VideoStreamInfo ConfirmedVideoInfo { get { lock (sdpLock) return SourceReady ? videoInfo : null; } }

        internal void EnableNativeSubstream(Func<V380Client> factory, Func<bool> shouldProbe = null,
            TimeSpan? probeTimeout = null, TimeSpan? retryDelay = null) =>
            NativeSubstream = new(this, factory, shouldProbe, probeTimeout, retryDelay);
        internal RtspServer CreateSubMediaServer(Func<VideoStreamInfo, bool> allowed, TimeSpan wait) =>
            new(0, secure, username, password, AudioCodec, cameraName)
            { sessions = this.sessions, subMediaEngine = true, sourceAllowed = allowed, SdpWaitTimeout = wait };
        private int nextId;
        internal RtspMediaClock MediaClock { get; init; } = new(
            useCameraClock: Environment.GetEnvironmentVariable("V380_RTSP_CAMERA_CLOCK") == "1");

        // Codec parameter sets used in SDP.
        private byte[] cachedVps, cachedSps, cachedPps;
        private VideoCodec cachedCodec = VideoCodec.H264;
        private bool codecKnown, disposed;
        private int cachedVpsId, cachedSpsVpsId, cachedSpsId, cachedPpsSpsId;
        internal TimeSpan SdpWaitTimeout { get; init; } = TimeSpan.FromSeconds(3);
        private bool HasParameterSets => cachedSps != null && cachedPps != null &&
            cachedSpsId == cachedPpsSpsId &&
            (cachedCodec != VideoCodec.H265 || cachedVps != null && cachedVpsId == cachedSpsVpsId);
        // All reads of this predicate take sdpLock.
        private bool SourceReady => !disposed && codecKnown && !waitingForQualityVideo &&
            (cachedCodec == VideoCodec.Mjpeg || HasParameterSets);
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
            if (!SourceReady) throw new IOException("Camera video is not ready");
            if (sourceAllowed != null && !sourceAllowed(videoInfo))
                throw new IOException("Camera did not provide a confirmed lower-resolution SD stream");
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
            return cachedCodec == VideoCodec.H265 ? RtspVideoSelection.H265 : RtspVideoSelection.H264;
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

        internal RtcpFeedbackMetrics GetFeedbackMetrics()
        {
            var result = RtcpFeedbackMetrics.Empty;
            long now = Environment.TickCount64;
            foreach (var session in sessions.Values)
                result = result.Merge(session.FeedbackMetrics(now));
            return result;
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
                        s.MediaSource.ReleaseUnusedCompatibility();
                    };
                    s.Start();
                }
                catch { }
            }
        }

        internal void ResetForQualityChange() => ResetVideo(true);
        internal void ResetForStreamDisconnect() => ResetVideo(false);

        private void ResetVideo(bool qualityChange)
        {
            lock (compatibilityLock)
            {
                if (qualityChange) MediaClock.ResetSourceTiming(CameraClockReason.QualityChange);
                else MediaClock.AudioDiscontinuity(CameraClockReason.StreamDisconnect);
                lock (sdpLock)
                {
                    cachedVps = cachedSps = cachedPps = null;
                    lastKeyframe = null;
                    codecKnown = false;
                    cachedCodec = VideoCodec.H264;
                    jpegRtpAvailable = false;
                    incompatibleJpegFrames = 0;
                    waitingForQualityVideo = qualityChange || waitingForQualityVideo;
                    if (qualityChange) lastConfirmedVideoInfo = null;
                    videoInfo = new(VideoCodec.H264, 1280, 720, 12, false);
                    Monitor.PulseAll(sdpLock);
                }
                // Pending DESCRIBEs can still negotiate the new stream.
                foreach (var session in MediaSessions)
                    if (session.HasNegotiatedVideo) session.InvalidateVideo();
                StopCompatibility();
            }
        }

        // Called from main receive loop for every complete video frame
        public void PushVideo(FrameData f) => PushVideo(f, MediaClock.Now);

        internal void PushVideo(FrameData f, long receivedAt)
        {
            uint timestamp;
            if (f.Codec == VideoCodec.Mjpeg)
                RtpJpeg.TryParse(f.Payload, out f.JpegRtp);
            bool changed, pending;
            lock (compatibilityLock)
            {
                changed = CacheParameterSets(f);
                if (changed)
                {
                    MediaClock.ResetSourceTiming(CameraClockReason.VideoFormatChange);
                    foreach (var session in MediaSessions)
                        if (session.HasNegotiatedVideo) session.InvalidateVideo();
                    StopCompatibility();
                }
                lock (sdpLock)
                {
                    pending = !SourceReady;
                    // Isolated unsupported JPEGs do not change an established
                    // session. If the camera persistently changes to an
                    // unrepresentable variant, only native JPEG clients must
                    // renegotiate. New /live clients then get H264 fallback.
                    if (f.Codec == VideoCodec.Mjpeg && incompatibleJpegFrames == 3)
                    {
                        foreach (var s in MediaSessions.Where(s => s.WantsNativeJpeg)) s.InvalidateVideo();
                    }
                }
                ulong? sourceMs = f.Codec switch
                {
                    VideoCodec.H264 when f.RawType is 0x00 or 0x01 => f.Timestamp,
                    VideoCodec.H265 when f.RawType is 0x28 or 0x29 => f.Timestamp,
                    _ => null
                };
                timestamp = MediaClock.VideoTimestamp(receivedAt, sourceMs: sourceMs);
                if (!pending)
                {
                    if (f.Codec == VideoCodec.Mjpeg) compatibility?.Push(f);
                    else if (f.Codec == VideoCodec.H265) compatibility?.Push(WithParameterSets(f));
                }
            }

            // Invalidate sessions before publishing any differently formatted
            // data; closing the socket/UDP cleanup happen off the camera loop.
            if (changed) return;
            if (pending) return;
            foreach (var s in MediaSessions)
            {
                if (f.Codec == VideoCodec.Mjpeg)
                {
                    if (s.WantsNativeJpeg)
                    {
                        if (f.JpegRtp != null) s.PushVideo(f, timestamp);
                        else s.SkipJpegFrame();
                    }
                }
                else if (!s.WantsConversion && !s.WantsNativeJpeg) s.PushVideo(f, timestamp);
            }
        }

        // Called from main receive loop for every complete audio frame
        public void PushAudio(FrameData f) => PushAudio(f, MediaClock.Now);

        internal void PushAudio(FrameData f, long receivedAt)
        {
            lock (sdpLock) if (waitingForQualityVideo) return;
            if (AudioCodec == RtspAudioCodec.Aac)
            {
                // Validate the entire batch before publishing any AU; each AU
                // is queued independently, with 1024 samples of clock advance.
                // Only structurally validated ADTS from camera type 0x18 may
                // reach the AAC track. Never label PCM/G.711 as MPEG4-GENERIC.
                if (f?.RawType != 0x18 || !RtpAac.TrySplitAdts(f.Payload, out var units)) return;
                uint timestamp = MediaClock.AudioTimestamp((uint)units.Length * RtpAac.SamplesPerAccessUnit, receivedAt);
                foreach (byte[] unit in units)
                {
                    var frame = new FrameData { RawType = 0x18, Payload = unit, AacAccessUnit = true };
                    foreach (var s in MediaSessions) s.PushAudio(frame, timestamp);
                    timestamp = unchecked(timestamp + RtpAac.SamplesPerAccessUnit);
                }
                return;
            }
            int bytesPerSample = RtspAudio.BytesPerSample(AudioCodec);
            if (f?.Payload == null || f.Payload.Length == 0 || f.Payload.Length % bytesPerSample != 0 || f.AacAccessUnit) return;
            uint audioTimestamp = MediaClock.AudioTimestamp((uint)(f.Payload.Length / bytesPerSample),
                receivedAt, sourceMs: f.RawType == 0x16 ? f.Timestamp : null);
            foreach (var s in MediaSessions) s.PushAudio(f, audioTimestamp);
        }

        // ── codec parameter set extraction ──────────────────────
        bool CacheParameterSets(FrameData frame)
        {
            lock (sdpLock)
            {
                if (disposed) return false;
                bool wasReady = SourceReady;
                bool changed = codecKnown && cachedCodec != frame.Codec;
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
                    changed |= wasReady && (videoInfo.Width != frame.Width || videoInfo.Height != frame.Height);
                    jpegRtpAvailable = frame.JpegRtp != null;
                    incompatibleJpegFrames = jpegRtpAvailable ? 0 : Math.Min(incompatibleJpegFrames + 1, 4);
                    videoInfo = new(frame.Codec, frame.Width, frame.Height,
                        frame.FrameRate is > 0 and <= 120 ? frame.FrameRate : 12);
                    lastKeyframe = frame;
                    waitingForQualityVideo = false;
                    lastConfirmedVideoInfo = videoInfo;
                    Monitor.PulseAll(sdpLock);
                    return changed;
                }

                int width = videoInfo.Width, height = videoInfo.Height;
                ParseNals(frame.Payload, frame.Codec, (nalType, raw) =>
                {
                    bool hevc = frame.Codec == VideoCodec.H265;
                    if (nalType != (hevc ? 33 : 7) && nalType != (hevc ? 34 : 8) &&
                        !(hevc && nalType == 32)) return;
                    byte[] nal = RtspParameterSets.Normalize(raw);
                    if (nalType == (hevc ? 33 : 7) &&
                        RtspParameterSets.TrySps(frame.Codec, nal, out int id, out int vpsId, out int w, out int h))
                    {
                        changed |= wasReady && !nal.AsSpan().SequenceEqual(cachedSps);
                        cachedSps = nal;
                        cachedSpsId = id;
                        cachedSpsVpsId = vpsId;
                        width = w;
                        height = h;
                    }
                    else if (nalType == (hevc ? 34 : 8) &&
                        RtspParameterSets.TryPps(frame.Codec, nal, out int referencedSps))
                    {
                        changed |= wasReady && !nal.AsSpan().SequenceEqual(cachedPps);
                        cachedPps = nal;
                        cachedPpsSpsId = referencedSps;
                    }
                    else if (hevc && nalType == 32 && RtspParameterSets.TryVps(nal, out int videoId))
                    {
                        changed |= wasReady && !nal.AsSpan().SequenceEqual(cachedVps);
                        cachedVps = nal;
                        cachedVpsId = videoId;
                    }
                });
                string profile = frame.Codec == VideoCodec.H264 && cachedSps?.Length > 1 ? cachedSps[1] switch
                {
                    66 => "Baseline", 77 => "Main", 88 => "Extended", _ => "High"
                } : "High";
                videoInfo = new(frame.Codec, width, height, frame.FrameRate is > 0 and <= 120 ? frame.FrameRate : 12,
                    H264Profile: profile);
                if (changed) lastKeyframe = null;
                if (frame.IsKeyframe && HasParameterSets)
                {
                    lastKeyframe = frame;
                    waitingForQualityVideo = false;
                }
                if (SourceReady) lastConfirmedVideoInfo = videoInfo;
                Monitor.PulseAll(sdpLock);
                return changed;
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
            long started = Stopwatch.GetTimestamp();
            while (true)
            {
                lock (sdpLock)
                {
                    while (!SourceReady)
                    {
                        TimeSpan remaining = SdpWaitTimeout - Stopwatch.GetElapsedTime(started);
                        if (disposed || remaining <= TimeSpan.Zero)
                            throw new IOException("Camera video is not ready");
                        Monitor.Wait(sdpLock, remaining);
                    }
                }
                lock (compatibilityLock)
                {
                    VideoStreamInfo info;
                    RtspVideoSelection selection;
                    lock (sdpLock)
                    {
                        if (!SourceReady) continue;
                        info = videoInfo;
                        selection = SelectVideo(route);
                        if (expected == RtspVideoSelection.ConvertedH264 && cachedCodec == VideoCodec.Mjpeg &&
                            route != RtspVideoRoute.Mjpeg) selection = RtspVideoSelection.ConvertedH264;
                        if (expected.HasValue && expected.Value != selection)
                            throw new IOException("Video format changed; a new RTSP session is required");
                        selected(selection);
                        if (selection != RtspVideoSelection.ConvertedH264) return BuildSdp(sub);
                    }

                    if (compatibility == null || compatibility.Completion.IsCompleted)
                    {
                        StopCompatibility();
                        var cache = new RtspServer(0, false, "", "", AudioCodec, cameraName);
                        Volatile.Write(ref compatibilitySdp, cache);
                        MediaClock.SetCompatibilityTiming(true);
                        compatibility = new H264CompatibilityStream(info, frame =>
                        {
                            if (!ReferenceEquals(Volatile.Read(ref compatibilitySdp), cache)) return;
                            cache.CacheParameterSets(frame);
                            uint timestamp = MediaClock.VideoTimestamp(MediaClock.Now, compatibility: true);
                            foreach (var session in MediaSessions)
                                if (session.WantsConversion) session.PushVideo(frame, timestamp);
                        });
                        FrameData key;
                        lock (sdpLock) key = lastKeyframe;
                        if (key != null) compatibility.Push(WithParameterSets(key));
                    }
                    encoder = compatibility;
                    description = compatibilitySdp;
                }
                break;
            }
            encoder.Ready.WaitAsync(TimeSpan.FromSeconds(8)).GetAwaiter().GetResult();
            lock (compatibilityLock)
            {
                if (!ReferenceEquals(compatibilitySdp, description))
                    throw new IOException("Video format changed during RTSP negotiation");
                return description.BuildSdp(sub);
            }
        }

        internal void ReleaseUnusedCompatibility()
        {
            lock (compatibilityLock)
                if (!MediaSessions.Any(s => s.WantsConversion)) StopCompatibility();
        }

        private void StopCompatibility()
        {
            Volatile.Write(ref compatibilitySdp, null);
            compatibility?.Dispose();
            compatibility = null;
            MediaClock.SetCompatibilityTiming(false);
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
                if (!SourceReady) throw new IOException("Camera video is not ready");
                if (cachedCodec == VideoCodec.Mjpeg)
                {
                    if (!jpegRtpAvailable) throw new IOException("Native RFC 2435 JPEG is unavailable");
                    videoDescription = "m=video 0 RTP/AVP 26\r\n" +
                        "a=rtpmap:26 JPEG/90000\r\n";
                }
                else if (cachedCodec == VideoCodec.H265)
                {
                    videoDescription =
                        "m=video 0 RTP/AVP 97\r\n" +
                        "a=rtpmap:97 H265/90000\r\n" +
                        "a=fmtp:97 " +
                        $"sprop-vps={Convert.ToBase64String(cachedVps)};" +
                        $"sprop-sps={Convert.ToBase64String(cachedSps)};" +
                        $"sprop-pps={Convert.ToBase64String(cachedPps)}\r\n";
                }
                else
                {
                    string profileLevelId = $"{cachedSps[1]:X2}{cachedSps[2]:X2}{cachedSps[3]:X2}";
                    videoDescription =
                        "m=video 0 RTP/AVP 96\r\n" +
                        "a=rtpmap:96 H264/90000\r\n" +
                        "a=fmtp:96 packetization-mode=1;" +
                        $"sprop-parameter-sets={Convert.ToBase64String(cachedSps)}," +
                        $"{Convert.ToBase64String(cachedPps)};" +
                        $"profile-level-id={profileLevelId}\r\n";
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
                RtspAudio.SdpFormatParameters(AudioCodec) +
                "a=control:trackID=1\r\n";
        }

        public void Dispose()
        {
            running = false;
            lock (sdpLock)
            {
                disposed = true;
                Monitor.PulseAll(sdpLock);
            }
            try { listener?.Stop(); } catch { }
            foreach (var s in (subMediaEngine ? MediaSessions : sessions.Values).ToArray()) s.Close();
            NativeSubstream?.Dispose();
            lock (compatibilityLock) StopCompatibility();
        }
    }
}

