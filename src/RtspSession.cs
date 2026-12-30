using System.Net.Sockets;
using System.Net;
using System.Text;

namespace V380Decoder.src
{
    public class RtspSession
    {
        private readonly int id;
        private readonly TcpClient tcp;
        private readonly NetworkStream ns;
        private readonly RtspServer listenerServer;
        private volatile RtspServer server;
        internal RtspServer MediaSource => server;
        private readonly object sourceGate = new();
        private NativeSubstream.Lease sourceLease;
        private bool sourcePinned, subRequested;
        private readonly bool secure;
        private bool authenticated;
        private Thread readThread, mediaThread;
        private const int SendTimeoutMs = 3000;
        private readonly RtspMediaQueue mediaQueue = new();
        // Only the session's reader/writer may take this lock; camera and
        // compatibility encoder producers must never acquire it.
        private readonly object mediaState = new();
        private volatile bool playing;
        private volatile bool alive = true;
        private volatile bool videoSetup, audioSetup;
        private int closed;
        private readonly DigestAuthentication digest = new();
        private volatile UdpTransport videoUdp, audioUdp;
        private volatile RtspVideoRoute route;
        private volatile RtspVideoSelection videoSelection;
        private volatile bool videoRequested;
        private bool routePinned, videoNegotiated;
        internal bool HasNegotiatedVideo => alive && videoRequested;
        internal bool WantsConversion => alive && videoRequested && videoSelection == RtspVideoSelection.ConvertedH264;
        internal bool WantsNativeJpeg => alive && videoRequested && videoSelection == RtspVideoSelection.Jpeg;

        // interleaved channels negotiated in SETUP
        private byte videoCh = 0, audioCh = 2;

        // RTP state
        private ushort videoSeq, audioSeq;
        private readonly uint videoSsrc = (uint)Random.Shared.NextInt64(0, 1L << 32);
        private readonly uint audioSsrc;
        private readonly RtcpSenderReport videoReport = new(), audioReport = new();
        private readonly RtcpReceiverFeedback videoFeedback = new(), audioFeedback = new();
        private readonly string rtcpCname = Guid.NewGuid().ToString("N") + "@v380decoder";
        internal int InitialRtcpDelayMs { get; init; } = Random.Shared.Next(2000, 3001);
        internal int RtcpIntervalMs { get; init; } = 5000;

        public event Action OnClose;

        internal (bool Playing, bool Compatibility, bool Video, bool Audio, bool Udp) SubscriberMetrics()
        {
            bool active = alive && playing && !mediaQueue.Stopped;
            bool video = active && videoSetup && !videoFeedback.Ended, audio = active && audioSetup && !audioFeedback.Ended;
            return (active, active && route == RtspVideoRoute.H264, video, audio,
                (video && videoUdp != null) || (audio && audioUdp != null));
        }

        internal RtcpFeedbackMetrics FeedbackMetrics(long now)
        {
            var result = RtcpFeedbackMetrics.Empty;
            if (!alive || !playing) return result;
            if (videoSetup) result = result.Add(videoFeedback.Recent(now), RtspMediaClock.VideoRate);
            if (audioSetup) result = result.Add(audioFeedback.Recent(now), RtspMediaClock.AudioRate);
            return result;
        }

        public RtspSession(int id, TcpClient tcp, RtspServer server, bool secure = false)
        {
            this.id = id; this.tcp = tcp; this.listenerServer = this.server = server;
            this.secure = secure;
            do { audioSsrc = (uint)Random.Shared.NextInt64(0, 1L << 32); } while (audioSsrc == videoSsrc);
            this.authenticated = !secure; // if not secure, auto-authenticate
            tcp.SendTimeout = SendTimeoutMs;
            ns = tcp.GetStream();
        }

        public void Start()
        {
            readThread = new Thread(ReadLoop) { IsBackground = true, Name = $"rtsp-{id}" };
            readThread.Start();
        }

        // A producer can invalidate a negotiated format without waiting for
        // a slow network write or taking mediaState. Close() is idempotent.
        internal void InvalidateVideo()
        {
            if (!alive) return;
            alive = false;
            playing = false;
            mediaQueue.Stop();
            ThreadPool.QueueUserWorkItem(_ => Close());
        }

        public void Close()
        {
            if (Interlocked.Exchange(ref closed, 1) != 0) return;
            alive = false;
            playing = false;
            mediaQueue.Stop();
            // Interrupt any in-flight TCP write before waiting for mediaState.
            try { tcp.Close(); } catch { }
            lock (mediaState)
            {
                videoUdp?.Dispose();
                audioUdp?.Dispose();
                videoUdp = audioUdp = null;
            }
            OnClose?.Invoke();
            lock (sourceGate) { sourceLease?.Dispose(); sourceLease = null; }
        }

        // Consume complete RTSP messages and client RTCP interleaved frames.
        void ReadLoop()
        {
            var pending = new List<byte>(8192);
            var buffer = new byte[4096];
            try
            {
                while (alive)
                {
                    int count = ns.Read(buffer, 0, buffer.Length);
                    if (count == 0) break;
                    pending.AddRange(buffer.AsSpan(0, count));
                    while (pending.Count > 0)
                    {
                        if (pending[0] == 0x24)
                        {
                            if (pending.Count < 4) break;
                            int size = 4 + (pending[2] << 8) + pending[3];
                            if (pending.Count < size) break;
                            byte channel = pending[1];
                            lock (mediaState)
                            {
                                if (alive && authenticated)
                                {
                                    if (videoSetup && videoUdp == null && channel == videoCh + 1)
                                        videoFeedback.Receive(System.Runtime.InteropServices.CollectionsMarshal.AsSpan(pending).Slice(4, size - 4), videoSsrc, Environment.TickCount64);
                                    else if (audioSetup && audioUdp == null && channel == audioCh + 1)
                                        audioFeedback.Receive(System.Runtime.InteropServices.CollectionsMarshal.AsSpan(pending).Slice(4, size - 4), audioSsrc, Environment.TickCount64);
                                }
                            }
                            pending.RemoveRange(0, size);
                            continue;
                        }
                        int end = -1;
                        for (int i = 0; i + 3 < pending.Count; i++)
                            if (pending[i] == 13 && pending[i + 1] == 10 && pending[i + 2] == 13 && pending[i + 3] == 10) { end = i + 4; break; }
                        const int maxMessagePart = 64 * 1024;
                        if (end < 0)
                        {
                            if (pending.Count > maxMessagePart) throw new IOException("RTSP header too large");
                            break;
                        }
                        if (end > maxMessagePart) throw new IOException("RTSP header too large");
                        string header = Encoding.ASCII.GetString(pending.GetRange(0, end).ToArray());
                        var contentLengths = header.Split("\r\n").Skip(1)
                            .Where(l => l.Split(':', 2)[0].Trim().Equals("Content-Length", StringComparison.OrdinalIgnoreCase)).ToArray();
                        int bodyLength = 0;
                        if (contentLengths.Length > 1 || (contentLengths.Length == 1 &&
                            (!int.TryParse(contentLengths[0].Split(':', 2).ElementAtOrDefault(1)?.Trim(),
                                System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out bodyLength) ||
                                bodyLength < 0 || bodyLength > maxMessagePart)))
                            throw new IOException("Invalid RTSP body length");
                        if (pending.Count < end + bodyLength) break;
                        pending.RemoveRange(0, end + bodyLength);
                        HandleRequest(header);
                    }
                }
            }
            catch { }
            finally { Close(); }
        }

        private bool CheckAuth(string header, string method, string target)
        {
            string value = header.Split(':', 2).ElementAtOrDefault(1)?.Trim() ?? "";
            return DigestAuthentication.VerifyBasic(value, server.Username, server.Password) ||
                digest.Verify(value, method, target, server.Username, server.Password);
        }

        private sealed class UdpTransport : IDisposable
        {
            public readonly UdpClient Rtp, Rtcp;
            public readonly IPEndPoint Destination, RtcpDestination;
            public int RtpPort => ((IPEndPoint)Rtp.Client.LocalEndPoint).Port;
            public int RtcpPort => ((IPEndPoint)Rtcp.Client.LocalEndPoint).Port;
            public UdpTransport(IPAddress remote, int port, int rtcpPort)
            {
                Destination = new IPEndPoint(remote, port);
                RtcpDestination = new IPEndPoint(remote, rtcpPort);
                Rtp = new UdpClient(new IPEndPoint(remote.AddressFamily == AddressFamily.InterNetworkV6 ? IPAddress.IPv6Any : IPAddress.Any, 0));
                Rtp.Client.SendTimeout = SendTimeoutMs;
                try { Rtcp = new UdpClient(new IPEndPoint(remote.AddressFamily == AddressFamily.InterNetworkV6 ? IPAddress.IPv6Any : IPAddress.Any, 0)); Rtcp.Client.SendTimeout = SendTimeoutMs; Rtcp.Client.Blocking = false; }
                catch { Rtp.Dispose(); throw; }
            }
            public void PollFeedback(RtcpReceiverFeedback feedback, uint ssrc)
            {
                // Bounded work per iteration. Only accept the negotiated peer,
                // never block the sender because a datagram is absent.
                for (int i = 0; i < 8; i++)
                {
                    try
                    {
                        if (!Rtcp.Client.Poll(0, SelectMode.SelectRead)) break;
                        IPEndPoint source = new(RtcpDestination.AddressFamily == AddressFamily.InterNetworkV6
                            ? IPAddress.IPv6Any : IPAddress.Any, 0);
                        byte[] packet = Rtcp.Receive(ref source);
                        if (RtcpDestination.Equals(source))
                            feedback.Receive(packet, ssrc, Environment.TickCount64);
                    }
                    catch (SocketException) { break; }
                    catch (ObjectDisposedException) { break; }
                }
            }
            public void Dispose() { Rtp.Dispose(); Rtcp.Dispose(); }
        }

        void HandleRequest(string req)
        {
            string[] lines = req.Split("\r\n", StringSplitOptions.None);
            if (lines.Length == 0) return;

            string method = lines[0].Split(' ')[0];
            string url = lines[0].Split(' ').ElementAtOrDefault(1) ?? "";
            string publicUrl = WithoutUserInfo(url);
            string cseq = lines.FirstOrDefault(l => l.StartsWith("CSeq:", StringComparison.OrdinalIgnoreCase))
                                  ?.Split(':', 2)[1].Trim() ?? "0";
            string transport = lines.FirstOrDefault(l => l.StartsWith("Transport:", StringComparison.OrdinalIgnoreCase)) ?? "";
            string authHeader = lines.FirstOrDefault(l => l.StartsWith("Authorization:", StringComparison.OrdinalIgnoreCase)) ?? "";
            // Check authentication for methods other than OPTIONS (if secure)
            if (secure && method != "OPTIONS" && !authenticated)
            {
                if (!CheckAuth(authHeader, method, url))
                {
                    Send($"RTSP/1.0 401 Unauthorized\r\nCSeq: {cseq}\r\n" +
                         $"WWW-Authenticate: {digest.Challenge()}\r\n" +
                         $"WWW-Authenticate: Basic realm=\"V380 Authentication\"\r\n\r\n");
                    return;
                }
                authenticated = true;
            }

            if (method is "DESCRIBE" or "SETUP")
            {
                string[] parts = Uri.TryCreate(url, UriKind.Absolute, out var target)
                    ? target.AbsolutePath.Split('/') : [];
                bool h264 = parts.Contains("h264"), jpeg = parts.Contains("mjpeg");
                if (h264 && jpeg)
                { Send($"RTSP/1.0 400 Bad Request\r\nCSeq: {cseq}\r\n\r\n"); return; }
                var requested = h264 ? RtspVideoRoute.H264 : jpeg ? RtspVideoRoute.Mjpeg : RtspVideoRoute.Auto;
                if (routePinned && route != requested)
                { Send($"RTSP/1.0 459 Aggregate Operation Not Allowed\r\nCSeq: {cseq}\r\n\r\n"); return; }
                route = requested;
                bool subSource = IsSubPath(url);
                if (listenerServer.NativeSubstream is { } nativeSub)
                {
                    if (sourcePinned && subRequested != subSource)
                    { Send($"RTSP/1.0 459 Aggregate Operation Not Allowed\r\nCSeq: {cseq}\r\n\r\n"); return; }
                    // Do not block Close while an independent camera login is pending.
                    var lease = !sourcePinned && subSource
                        ? nativeSub.AcquireNativeAsync().GetAwaiter().GetResult() : null;
                    lock (sourceGate)
                    {
                        if (!alive) { lease?.Dispose(); return; }
                        if (!sourcePinned && subSource)
                        {
                            sourceLease = lease;
                            server = lease?.Server ?? listenerServer;
                            tcp.ReceiveTimeout = 30000;
                        }
                        subRequested = subSource;
                        sourcePinned = true;
                    }
                }
            }

            switch (method)
            {
                case "OPTIONS":
                    Reply(cseq, "Public: OPTIONS,DESCRIBE,SETUP,PLAY,TEARDOWN,GET_PARAMETER,SET_PARAMETER");
                    break;

                case "DESCRIBE":
                    {
                        string sdp;
                        bool sub = IsSubPath(url);
                        try { sdp = NegotiateVideo(sub); }
                        catch (Exception ex) when (ex is IOException or TimeoutException or System.ComponentModel.Win32Exception)
                        {
                            Console.Error.WriteLine($"[RTSP#{id}] Video stream unavailable: {ex.Message}");
                            Send($"RTSP/1.0 503 Service Unavailable\r\nCSeq: {cseq}\r\nRetry-After: 3\r\n\r\n");
                            if (sourceLease != null) Close();
                            break;
                        }
                        byte[] body = Encoding.UTF8.GetBytes(sdp);
                        Send($"RTSP/1.0 200 OK\r\nCSeq: {cseq}\r\n" +
                             $"Content-Type: application/sdp\r\nContent-Base: {publicUrl.TrimEnd('/')}/\r\nContent-Length: {body.Length}\r\n\r\n", body);
                        break;
                    }

                case "SETUP":
                    if (listenerServer.NativeSubstream != null && subRequested && !videoNegotiated)
                    {
                        try { NegotiateVideo(true); }
                        catch (Exception ex) when (ex is IOException or TimeoutException or System.ComponentModel.Win32Exception)
                        { Send($"RTSP/1.0 503 Service Unavailable\r\nCSeq: {cseq}\r\nRetry-After: 3\r\n\r\n"); Close(); break; }
                    }
                    lock (mediaState)
                    {
                        if (!alive) return;
                        string track = Uri.TryCreate(url, UriKind.Absolute, out var trackUri) ? trackUri.AbsolutePath.Split('/').Last() : "";
                        if (track is not ("trackID=0" or "trackID=1"))
                        { Send($"RTSP/1.0 404 Not Found\r\nCSeq: {cseq}\r\n\r\n"); break; }
                        bool isAudio = track == "trackID=1";
                        string protocol = transport.Split(':', 2).ElementAtOrDefault(1)?.Trim().Split(';')[0].Trim().ToUpperInvariant();
                        bool tcpTransport = protocol == "RTP/AVP/TCP";
                        if (tcpTransport)
                        {
                            byte ch = (byte)(isAudio ? 2 : 0);
                            var match = System.Text.RegularExpressions.Regex.Match(transport, @"(?:^|;)\s*interleaved=(\d+)-(\d+)(?:;|$)", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
                            if (transport.Contains("multicast", StringComparison.OrdinalIgnoreCase) ||
                                (transport.Contains("interleaved=", StringComparison.OrdinalIgnoreCase) &&
                                    (!match.Success || !byte.TryParse(match.Groups[1].Value, out ch) || ch > 254 ||
                                        !byte.TryParse(match.Groups[2].Value, out byte controlCh) || controlCh != ch + 1)) ||
                                (isAudio ? videoSetup && videoUdp == null && Math.Abs(ch - videoCh) <= 1 :
                                    audioSetup && audioUdp == null && Math.Abs(ch - audioCh) <= 1))
                            { Send($"RTSP/1.0 461 Unsupported Transport\r\nCSeq: {cseq}\r\n\r\n"); break; }
                            if (isAudio) { audioUdp?.Dispose(); audioUdp = null; audioCh = ch; audioFeedback.Reset(); audioSetup = true; }
                            else { videoUdp?.Dispose(); videoUdp = null; videoCh = ch; videoFeedback.Reset(); videoSetup = true; }
                            routePinned = true;
                            Reply(cseq, $"Transport: RTP/AVP/TCP;unicast;interleaved={ch}-{ch + 1}", "Session: 1");
                        }
                        else
                        {
                            var match = System.Text.RegularExpressions.Regex.Match(transport, @"(?:^|;)\s*client_port=(\d+)-(\d+)(?:;|$)", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
                            if (!(protocol is "RTP/AVP" or "RTP/AVP/UDP") || transport.Contains("multicast", StringComparison.OrdinalIgnoreCase) ||
                                !match.Success || !int.TryParse(match.Groups[1].Value, out int port) || port is < 1 or > 65535 ||
                                !int.TryParse(match.Groups[2].Value, out int rtcpPort) || rtcpPort is < 1 or > 65535 || port == rtcpPort)
                            { Send($"RTSP/1.0 461 Unsupported Transport\r\nCSeq: {cseq}\r\n\r\n"); break; }
                            var udp = new UdpTransport(((IPEndPoint)tcp.Client.RemoteEndPoint).Address, port, rtcpPort);
                            if (isAudio) { audioUdp?.Dispose(); audioUdp = udp; audioFeedback.Reset(); audioSetup = true; }
                            else { videoUdp?.Dispose(); videoUdp = udp; videoFeedback.Reset(); videoSetup = true; }
                            routePinned = true;
                            Reply(cseq, $"Transport: RTP/AVP;unicast;client_port={port}-{rtcpPort};server_port={udp.RtpPort}-{udp.RtcpPort}", "Session: 1");
                        }
                        break;
                    }

                case "PLAY":
                    if (listenerServer.NativeSubstream != null && sourcePinned && subRequested != IsSubPath(url))
                    { Send($"RTSP/1.0 459 Aggregate Operation Not Allowed\r\nCSeq: {cseq}\r\n\r\n"); break; }
                    if (server.QualityVideoPending && !videoSetup)
                    { Send($"RTSP/1.0 503 Service Unavailable\r\nCSeq: {cseq}\r\nRetry-After: 3\r\n\r\n"); break; }
                    if (!audioSetup && !videoSetup)
                    { Send($"RTSP/1.0 455 Method Not Valid in This State\r\nCSeq: {cseq}\r\n\r\n"); break; }
                    if (videoSetup && (!videoNegotiated || WantsConversion))
                    {
                        try { NegotiateVideo(subRequested); }
                        catch (Exception ex) when (ex is IOException or TimeoutException or System.ComponentModel.Win32Exception)
                        { Send($"RTSP/1.0 503 Service Unavailable\r\nCSeq: {cseq}\r\nRetry-After: 3\r\n\r\n"); break; }
                    }
                    lock (mediaState)
                    {
                        if (!alive) return;
                        var trackInfo = new List<string>();
                        if (videoSetup) trackInfo.Add($"url={publicUrl.TrimEnd('/')}/trackID=0;seq={videoSeq}");
                        if (audioSetup) trackInfo.Add($"url={publicUrl.TrimEnd('/')}/trackID=1;seq={audioSeq}");
                        // Enable enqueueing before the reply, but hold mediaState
                        // so no RTP is sent before the PLAY response (or RTP-Info).
                        playing = true;
                        if (subRequested) tcp.ReceiveTimeout = 0;
                        Reply(cseq, "Session: 1", "RTP-Info: " + string.Join(",", trackInfo));
                        if (mediaThread == null)
                        {
                            mediaThread = new Thread(MediaLoop) { IsBackground = true, Name = $"rtsp-media-{id}" };
                            mediaThread.Start();
                        }
                    }
                    Console.Error.WriteLine($"[RTSP#{id}] playing");
                    break;

                case "GET_PARAMETER":
                case "SET_PARAMETER": // NVR keep-alive support from #25.
                    Reply(cseq, "Session: 1");
                    break;

                case "TEARDOWN":
                    Reply(cseq, "Session: 1");
                    Close();
                    break;

                default:
                    Send($"RTSP/1.0 501 Not Implemented\r\nCSeq: {cseq}\r\n\r\n");
                    break;
            }
        }

        private string NegotiateVideo(bool sub)
        {
            var previous = videoSelection;
            bool requested = videoRequested;
            try
            {
                string sdp = server.Describe(route, sub, videoNegotiated ? videoSelection : null, selected =>
                {
                    videoSelection = selected;
                    videoRequested = true;
                });
                videoNegotiated = routePinned = true;
                return sdp;
            }
            catch
            {
                videoSelection = previous;
                videoRequested = requested;
                server.ReleaseUnusedCompatibility();
                throw;
            }
        }

        internal static bool IsSubPath(string url)
        {
            if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return false;
            var parts = uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries).ToList();
            if (parts.Count > 0 && parts[^1].StartsWith("trackID=", StringComparison.Ordinal)) parts.RemoveAt(parts.Count - 1);
            if (parts.Count > 0 && parts[^1] is "h264" or "mjpeg") parts.RemoveAt(parts.Count - 1);
            return parts.Count > 0 && parts[^1] == "sub";
        }

        private static string WithoutUserInfo(string url)
        {
            if (Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.UserInfo.Length != 0)
                return new UriBuilder(uri) { UserName = "", Password = "" }.Uri.AbsoluteUri;
            return url;
        }

        void Reply(string cseq, params string[] headers)
        {
            var sb = new StringBuilder();
            sb.Append($"RTSP/1.0 200 OK\r\nCSeq: {cseq}\r\n");
            foreach (var h in headers) sb.Append(h + "\r\n");
            sb.Append("\r\n");
            Send(sb.ToString());
        }

        void Send(string s, byte[] body = null)
        {
            byte[] b = Encoding.ASCII.GetBytes(s);
            lock (ns)
            {
                ns.Write(b, 0, b.Length);
                if (body != null) ns.Write(body, 0, body.Length);
                ns.Flush();
            }
        }

        // Called by camera reception and by the shared compatibility encoder.
        // No socket writes, waits on session I/O locks, or synchronous Close().
        public void PushVideo(FrameData f)
        {
            if (!alive || !playing || !videoSetup || f == null) return;
            PushVideo(f, server.MediaClock.VideoTimestamp(server.MediaClock.Now, WantsConversion));
        }

        internal void PushVideo(FrameData f, uint timestamp)
        {
            if (!alive || !playing || !videoSetup || !videoRequested || f == null || videoFeedback.Ended) return;
            if (f.Codec == VideoCodec.Mjpeg)
            {
                if (!WantsNativeJpeg || f.JpegRtp == null) return;
            }
            else if (WantsNativeJpeg || (WantsConversion && f.Codec != VideoCodec.H264) ||
                (videoRequested && videoSelection == RtspVideoSelection.H264 && f.Codec != VideoCodec.H264) ||
                (videoRequested && videoSelection == RtspVideoSelection.H265 && f.Codec != VideoCodec.H265)) return;
            mediaQueue.TryEnqueue(f, video: true, timestamp: timestamp);
        }

        internal void SkipJpegFrame()
        {
            if (!alive || !playing || !videoSetup || !WantsNativeJpeg) return;
            mediaQueue.SkipVideo();
        }

        public void PushAudio(FrameData f)
        {
            if (!alive || !playing || !audioSetup || f?.Payload == null || f.Payload.Length == 0) return;
            if (server.AudioCodec == RtspAudioCodec.Aac
                ? !f.AacAccessUnit || f.Payload.Length > RtpAac.MaxAccessUnitBytes
                : f.AacAccessUnit || f.Payload.Length % RtspAudio.BytesPerSample(server.AudioCodec) != 0) return;
            uint samples = server.AudioCodec == RtspAudioCodec.Aac ? RtpAac.SamplesPerAccessUnit :
                (uint)(f.Payload.Length / RtspAudio.BytesPerSample(server.AudioCodec));
            PushAudio(f, server.MediaClock.AudioTimestamp(samples, server.MediaClock.Now));
        }

        internal void PushAudio(FrameData f, uint timestamp)
        {
            if (!alive || !playing || !audioSetup || f?.Payload == null || audioFeedback.Ended) return;
            if (server.AudioCodec == RtspAudioCodec.Aac)
            {
                if (!f.AacAccessUnit || f.Payload.Length is < 1 or > RtpAac.MaxAccessUnitBytes) return;
            }
            else if (f.AacAccessUnit || f.Payload.Length % RtspAudio.BytesPerSample(server.AudioCodec) != 0) return;
            mediaQueue.TryEnqueue(f, video: false, timestamp: timestamp);
        }

        private void SendReports()
        {
            var reference = server.MediaClock.GetReference(server.MediaClock.Now);
            if (videoSetup && !videoFeedback.Ended && videoReport.HasSent &&
                SendControl(videoCh, videoUdp, videoReport.Build(videoSsrc, reference.Ntp, reference.Video, rtcpCname)))
                videoFeedback.SenderReportSent(reference.Ntp, Environment.TickCount64);
            if (audioSetup && !audioFeedback.Ended && audioReport.HasSent &&
                SendControl(audioCh, audioUdp, audioReport.Build(audioSsrc, reference.Ntp, reference.Audio, rtcpCname)))
                audioFeedback.SenderReportSent(reference.Ntp, Environment.TickCount64);
        }

        private bool SendControl(byte rtpChannel, UdpTransport udp, byte[] packet)
        {
            if (udp != null)
            {
                try { udp.Rtcp.Send(packet.AsSpan(), udp.RtcpDestination); return true; }
                catch (SocketException) { return false; /* Missing feedback must not interrupt RTP. */ }
            }
            byte[] frame = new byte[4 + packet.Length];
            frame[0] = 0x24;
            frame[1] = (byte)(rtpChannel + 1);
            frame[2] = (byte)(packet.Length >> 8);
            frame[3] = (byte)packet.Length;
            packet.CopyTo(frame, 4);
            lock (ns) ns.Write(frame, 0, frame.Length);
            return true;
        }

        private void MediaLoop()
        {
            long nextDropLog = 0;
            long nextReport = Environment.TickCount64 + InitialRtcpDelayMs;
            (long Video, long Audio) lastReported = default;
            void ReportDrops()
            {
                var counts = mediaQueue.DropCounts;
                if (counts == lastReported) return;
                Console.Error.WriteLine($"[RTSP#{id}] media backlog: dropped video={counts.Video} audio={counts.Audio} (session totals)");
                lastReported = counts;
            }

            try
            {
                while (!mediaQueue.Stopped)
                {
                    int wait = (int)Math.Clamp(nextReport - Environment.TickCount64, 1, videoUdp != null || audioUdp != null ? 250 : int.MaxValue);
                    bool haveMedia = mediaQueue.TryTake(out var item, wait);
                    lock (mediaState)
                    {
                        if (!alive || mediaQueue.Stopped) break;
                        videoUdp?.PollFeedback(videoFeedback, videoSsrc);
                        audioUdp?.PollFeedback(audioFeedback, audioSsrc);
                        if (haveMedia)
                        {
                            if (item.Video && !videoFeedback.Ended) WriteVideo(item.Frame, item.Timestamp);
                            else if (!item.Video && !audioFeedback.Ended) WriteAudio(item.Frame, item.Timestamp);
                        }
                        if (Environment.TickCount64 >= nextReport)
                        {
                            SendReports();
                            nextReport = Environment.TickCount64 + RtcpIntervalMs + Random.Shared.Next(0, 1000);
                        }
                    }
                    // Report from the sender, not the camera/encoder producer.
                    if (Environment.TickCount64 >= nextDropLog)
                    {
                        ReportDrops();
                        nextDropLog = Environment.TickCount64 + 5000;
                    }
                }
            }
            catch (Exception ex)
            {
                if (alive && !mediaQueue.Stopped)
                    Console.Error.WriteLine($"[RTSP#{id}] media send failed ({ex.GetType().Name}); closing session");
            }
            finally
            {
                ReportDrops();
                Close();
            }
        }

        // ── RTP video (Annex-B H.264/H.265 → RTP) ──────────
        private void WriteVideo(FrameData f, uint rts)
        {
            if (f.Codec == VideoCodec.Mjpeg)
            {
                f.JpegRtp?.Packetize(f.Payload, (payload, last) =>
                    SendRtp(videoCh, RtpJpeg.PayloadType, videoSeq++, rts, videoSsrc,
                        payload, 0, payload.Length, marker: last));
                return;
            }
            var nals = new List<byte[]>();
            RtspServer.ParseNals(f.Payload, f.Codec, (_, nal) => nals.Add(nal));

            for (int index = 0; index < nals.Count; index++)
            {
                bool lastNal = index == nals.Count - 1;
                if (f.Codec == VideoCodec.H265)
                    PushH265Nal(nals[index], rts, lastNal);
                else
                    PushH264Nal(nals[index], rts, lastNal);
            }
        }

        private void PushH264Nal(byte[] nal, uint timestamp, bool lastNal)
        {
            const int MaxPayload = 1400;
            if (nal.Length <= MaxPayload)
            {
                SendRtp(
                    videoCh, 96, videoSeq++, timestamp, videoSsrc,
                    nal, 0, nal.Length, marker: lastNal);
                return;
            }

            byte nalHeader = nal[0];
            byte fuIndicator = (byte)((nalHeader & 0xE0) | 28);
            int offset = 1;
            bool first = true;

            while (offset < nal.Length)
            {
                int chunk = Math.Min(MaxPayload - 2, nal.Length - offset);
                bool lastFragment = offset + chunk >= nal.Length;
                byte fuHeader = (byte)(nalHeader & 0x1F);
                if (first) fuHeader |= 0x80;
                if (lastFragment) fuHeader |= 0x40;

                var fragment = new byte[2 + chunk];
                fragment[0] = fuIndicator;
                fragment[1] = fuHeader;
                Array.Copy(nal, offset, fragment, 2, chunk);

                SendRtp(
                    videoCh, 96, videoSeq++, timestamp, videoSsrc,
                    fragment, 0, fragment.Length,
                    marker: lastNal && lastFragment);

                offset += chunk;
                first = false;
            }
        }

        private void PushH265Nal(byte[] nal, uint timestamp, bool lastNal)
        {
            const int MaxPayload = 1400;
            if (nal.Length < 2) return;

            if (nal.Length <= MaxPayload)
            {
                SendRtp(
                    videoCh, 97, videoSeq++, timestamp, videoSsrc,
                    nal, 0, nal.Length, marker: lastNal);
                return;
            }

            int nalType = (nal[0] >> 1) & 0x3F;

            // RFC 7798 section 4.4.3:
            // two-byte PayloadHdr (type 49) + one-byte FU header.
            byte payloadHeader0 = (byte)((nal[0] & 0x81) | (49 << 1));
            byte payloadHeader1 = nal[1];
            int offset = 2;
            bool first = true;

            while (offset < nal.Length)
            {
                int chunk = Math.Min(MaxPayload - 3, nal.Length - offset);
                bool lastFragment = offset + chunk >= nal.Length;
                byte fuHeader = (byte)nalType;
                if (first) fuHeader |= 0x80;
                if (lastFragment) fuHeader |= 0x40;

                var fragment = new byte[3 + chunk];
                fragment[0] = payloadHeader0;
                fragment[1] = payloadHeader1;
                fragment[2] = fuHeader;
                Array.Copy(nal, offset, fragment, 3, chunk);

                SendRtp(
                    videoCh, 97, videoSeq++, timestamp, videoSsrc,
                    fragment, 0, fragment.Length,
                    marker: lastNal && lastFragment);

                offset += chunk;
                first = false;
            }
        }

        // ── RTP audio push (negotiated 8 kHz mono samples) ──────
        private void WriteAudio(FrameData f, uint timestamp)
        {
            if (server.AudioCodec == RtspAudioCodec.Aac)
            {
                foreach (var packet in RtpAac.Packetize(f.Payload))
                    SendRtp(audioCh, RtspAudio.PayloadType(server.AudioCodec), audioSeq++, timestamp, audioSsrc,
                        packet.Payload, 0, packet.Payload.Length, packet.Marker);
                return;
            }

            // 160 samples per chunk at 8 kHz = 20 ms of audio per RTP packet.
            int bytesPerSample = RtspAudio.BytesPerSample(server.AudioCodec);
            int CHUNK = 160 * bytesPerSample;
            for (int off = 0; off < f.Payload.Length; off += CHUNK)
            {
                int len = Math.Min(CHUNK, f.Payload.Length - off);
                SendRtp(audioCh, RtspAudio.PayloadType(server.AudioCodec), audioSeq++, timestamp, audioSsrc,
                        f.Payload, off, len, marker: false);
                timestamp = unchecked(timestamp + (uint)(len / bytesPerSample));
            }
        }

        void SendRtp(byte channel, byte pt, ushort seq, uint ts, uint ssrc,
                     byte[] payload, int offset, int length, bool marker)
        {
            if (!alive || mediaQueue.Stopped) throw new IOException("RTSP session is closing");
            int rtpLen = 12 + length;
            var frame = new byte[4 + rtpLen];

            frame[0] = 0x24; // '$'
            frame[1] = channel;
            frame[2] = (byte)(rtpLen >> 8);
            frame[3] = (byte)rtpLen;

            frame[4] = 0x80;
            frame[5] = (byte)((marker ? 0x80 : 0) | (pt & 0x7F));
            frame[6] = (byte)(seq >> 8);
            frame[7] = (byte)seq;
            frame[8] = (byte)(ts >> 24);
            frame[9] = (byte)(ts >> 16);
            frame[10] = (byte)(ts >> 8);
            frame[11] = (byte)ts;
            frame[12] = (byte)(ssrc >> 24);
            frame[13] = (byte)(ssrc >> 16);
            frame[14] = (byte)(ssrc >> 8);
            frame[15] = (byte)ssrc;

            Array.Copy(payload, offset, frame, 16, length);

            var udp = pt == RtspAudio.PayloadType(server.AudioCodec) ? audioUdp : videoUdp;
            if (udp != null) udp.Rtp.Send(frame.AsSpan(4), udp.Destination);
            else lock (ns) { ns.Write(frame, 0, frame.Length); }
            (pt == RtspAudio.PayloadType(server.AudioCodec) ? audioReport : videoReport).Record(length);
        }
    }
}

