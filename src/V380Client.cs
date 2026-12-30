using System.Diagnostics;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;

namespace V380Decoder.src
{
    public class V380Client : IDisposable
    {
        public SnapshotManager snapshotManager { get; private set; }
        private readonly CameraMonitoring monitoring = new();

        internal CameraMetricsSnapshot GetMetrics(string cameraName, RtspServer rtsp, int httpPort, int rtspPort) =>
            monitoring.Snapshot(deviceId.ToString(), cameraName, ip, port,
                source == SourceStream.Cloud ? "cloud" : "lan", StreamInfo, Volatile.Read(ref deviceInfo),
                rtsp, httpPort, rtspPort);
        private TcpClient authClient, streamClient;
        private NetworkStream authStream, streamStream;
        private readonly object streamSendLock = new();
        private bool streamLoginAccepted;
        private bool streamReady;
        private StreamFlowControl flowControl;
        private volatile string ip;
        private readonly RelayRefreshPolicy relayRefresh;
        private readonly int port;
        private readonly uint deviceId;
        private readonly string username, password;
        private readonly SourceStream source;
        private readonly OutputMode mode;
        private uint authTicket, sessionId;
        private ushort deviceVersion, communicationVersion;
        private readonly object qualityLock = new();
        private CameraQuality requestedQuality;
        private CameraQuality? connectedQuality;
        private CancellationTokenSource qualityAttempt;

        internal CameraQuality RequestedQuality { get { lock (qualityLock) return requestedQuality; } }

        internal QualityResponse GetQualityState()
        {
            lock (qualityLock)
                return new(CameraQualityOption.Name(requestedQuality),
                    connectedQuality.HasValue ? CameraQualityOption.Name(connectedQuality.Value) : null);
        }

        internal bool RequestQuality(CameraQuality quality)
        {
            _ = CameraQualityOption.Name(quality);
            lock (qualityLock)
            {
                if (quality == requestedQuality) return false;
                requestedQuality = quality;
                connectedQuality = null;
                qualityAttempt?.Cancel();
                return true;
            }
        }

        private void ResetQualityMedia(RtspServer rtsp)
        {
            frameWidth = 1280;
            frameheight = 720;
            Volatile.Write(ref videoReady, new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
            Volatile.Write(ref streamInfo, new VideoStreamInfo(VideoCodec.H264, 1280, 720, 12, false));
            snapshotManager.ResetStream();
            rtsp?.ResetForQualityChange();
        }
        private int frameWidth = 1280;
        private int frameheight = 720;
        private byte[] aesKey = new byte[16];
        private volatile bool needReconnect = false;
        private int sessionMediaFrames; // validated frames for the requested output
        private DeviceInfo deviceInfo;
        private readonly VideoPayloadDecoder videoPayloadDecoder;
        private readonly AudioPayloadDecoder audioPayloadDecoder;
        private readonly AacPayloadDecoder aacPayloadDecoder;
        private readonly object audioGate = new();
        private AacPcmDecoder aacWorker;
        private byte? lastAudioType;
        private long nextAacStart;
        private bool audioDisposed;
        private readonly AudioOutputFormat audioFormat;
        internal RtspAudioCodec StreamAudioCodec { get; }
        private int aacBitrateKbps; // measured compressed AU bitrate; 0 until confirmed
        internal int AacBitrateKbps => Volatile.Read(ref aacBitrateKbps);
        private byte? nativeOutputType;
        private VideoCodec? nativeVideoOutputCodec;
        private bool nativeVideoChangeLogged;
        private long nextAudioDiagnostic;
        private VideoStreamInfo streamInfo = new(VideoCodec.H264, 1280, 720, 12, false);
        private TaskCompletionSource videoReady = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal VideoStreamInfo StreamInfo => Volatile.Read(ref streamInfo);
        internal Task VideoReady => Volatile.Read(ref videoReady).Task;

        internal void UpdateVideoInfo(byte[] payload, VideoCodec codec, int rate, bool keyframe)
        {
            var previous = StreamInfo;
            if (codec == VideoCodec.H265 && (keyframe || !previous.Known))
                AnnexB.Parse(payload, codec, (type, nal) =>
                {
                    if (type == 33 && HevcSpsParser.TryGetDimensions(nal, out int width, out int height))
                    { frameWidth = width; frameheight = height; }
                });
            int fps = codec == VideoCodec.Mjpeg && previous.Known && previous.Codec == codec &&
                previous.Width == frameWidth && previous.Height == frameheight
                ? previous.FrameRate : rate is > 0 and <= 120 ? rate : 12;
            var next = new VideoStreamInfo(codec, frameWidth, frameheight, fps);
            if (next != previous) Volatile.Write(ref streamInfo, next);
            Volatile.Read(ref videoReady).TrySetResult();
        }


        public V380Client(string ip, int port, uint deviceId, string username, string password, SourceStream source, OutputMode mode, bool enableMjpeg, AudioOutputFormat audioFormat = AudioOutputFormat.Pcma, RtspAudioCodec rtspAudioCodec = RtspAudioCodec.Pcma, CameraQuality quality = CameraQuality.Hd, int relayRefreshMinutes = ArgParser.DefaultRelayRefreshMinutes)
            : this(ip, port, deviceId, username, password, source, mode, enableMjpeg,
                new RelayRefreshPolicy(source, relayRefreshMinutes), audioFormat, rtspAudioCodec, quality)
        {
        }

        internal V380Client(string ip, int port, uint deviceId, string username, string password,
            SourceStream source, OutputMode mode, bool enableMjpeg, RelayRefreshPolicy relayRefresh,
            AudioOutputFormat audioFormat = AudioOutputFormat.Pcma, RtspAudioCodec rtspAudioCodec = RtspAudioCodec.Pcma,
            CameraQuality quality = CameraQuality.Hd)
        {
            _ = CameraQualityOption.Name(quality);
            requestedQuality = quality;
            this.ip = ip;
            this.relayRefresh = relayRefresh;
            this.port = port;
            this.deviceId = deviceId;
            this.username = username;
            this.password = password;
            this.source = source;
            this.mode = mode;
            this.audioFormat = audioFormat;
            StreamAudioCodec = rtspAudioCodec;
            videoPayloadDecoder = new VideoPayloadDecoder(aesKey);
            audioPayloadDecoder = new AudioPayloadDecoder(aesKey);
            aacPayloadDecoder = new AacPayloadDecoder(aesKey);
            // The MJPEG flag controls the HTTP endpoint, not continuous decoding.
            snapshotManager = new SnapshotManager();
        }

        public void Run(RtspServer rtsp, CancellationToken ct)
        {
            SetDeviceInfo();
            RunConnectionLoop(rtsp, ct);
        }

        // Every stream attempt obtains its own auth ticket. Keep retry and
        // cleanup in one loop so no failure can spin on stale credentials.
        internal void RunConnectionLoop(RtspServer rtsp, CancellationToken ct,
            int initialMediaTimeoutMilliseconds = CameraStreamProtocol.MediaReadTimeoutMilliseconds)
        {
            if (initialMediaTimeoutMilliseconds <= 0)
                throw new ArgumentOutOfRangeException(nameof(initialMediaTimeoutMilliseconds));
            var backoff = new ReconnectBackoff();
            var compatibility = new StreamLoginCompatibility();
            CameraQuality? previousQuality = null;
            while (!ct.IsCancellationRequested)
            {
                using var attempt = CancellationTokenSource.CreateLinkedTokenSource(ct);
                CameraQuality quality;
                lock (qualityLock)
                {
                    qualityAttempt = attempt;
                    quality = requestedQuality;
                }

                bool permanentFailure = false;
                bool attemptedStream = false;
                sessionMediaFrames = 0;
                bool streaming = false;
                bool authStarted = false;
                try
                {
                    if (previousQuality.HasValue && previousQuality != quality)
                        ResetQualityMedia(rtsp);
                    previousQuality = quality;
                    string relay = relayRefresh.RefreshIfDue(ip, (int)deviceId, port, attempt.Token);
                    attempt.Token.ThrowIfCancellationRequested();
                    if (relay != ip)
                    {
                        ip = relay;
                        // Protocol negotiation and retry delays may differ on the new relay.
                        compatibility = new StreamLoginCompatibility();
                        backoff = new ReconnectBackoff();
                    }
                    monitoring.BeginConnection();
                    authStarted = true;
                    long authStart = Stopwatch.GetTimestamp();
                    int auth = GetAuthTicket(attempt.Token);
                    monitoring.SetAuthDuration((long)Stopwatch.GetElapsedTime(authStart).TotalMilliseconds);
                    if (auth == -1) permanentFailure = true;
                    if (!attempt.IsCancellationRequested)
                    {
                        if (auth == 1) monitoring.Authenticated(deviceVersion);
                        else monitoring.AuthenticationFailed(permanentFailure);
                    }

                    if (auth == 1 && !attempt.IsCancellationRequested)
                    {
                        attemptedStream = true;
                        long loginStart = Stopwatch.GetTimestamp();
                        bool loggedIn = StreamLogin(attempt.Token, quality, compatibility.UseExtendedFlags);
                        monitoring.SetStreamLoginDuration((long)Stopwatch.GetElapsedTime(loginStart).TotalMilliseconds);
                        if (loggedIn)
                        {
                            attempt.Token.ThrowIfCancellationRequested();
                            monitoring.SetCommunicationVersion(communicationVersion);
                            if (StartStream())
                            {
                                streaming = true;
                                relayRefresh.SessionStarted();
                                monitoring.Streaming();
                                lock (qualityLock)
                                    if (!attempt.IsCancellationRequested) connectedQuality = quality;
                                ReceiveFrames(mode, rtsp, attempt.Token, initialMediaTimeoutMilliseconds);
                            }
                            else if (!attempt.IsCancellationRequested) monitoring.StreamLoginFailed();
                        }
                        else if (!attempt.IsCancellationRequested) monitoring.StreamLoginFailed();
                    }
                }
                catch (OperationCanceledException) when (attempt.IsCancellationRequested) { }
                catch (Exception ex)
                {
                    if (!attempt.IsCancellationRequested)
                    {
                        if (streaming) monitoring.ReceiveError();
                        else if (attemptedStream) monitoring.StreamLoginFailed();
                        else if (authStarted) monitoring.AuthenticationFailed(false);
                    }
                    Console.Error.WriteLine($"[ERROR] Connection attempt failed: {ex.Message}");
                }
                finally
                {
                    relayRefresh.SessionEnded(attempt.IsCancellationRequested);
                    monitoring.Disconnected();
                    if (streaming) rtsp?.ResetForStreamDisconnect();
                    CloseStream();
                    lock (qualityLock) connectedQuality = null;
                }

                try
                {
                    if (ct.IsCancellationRequested || (permanentFailure && !attempt.IsCancellationRequested)) break;
                    compatibility.ObserveAttempt(attemptedStream, Volatile.Read(ref sessionMediaFrames) > 0, attempt.IsCancellationRequested);
                    int delay = backoff.NextDelayMilliseconds(Volatile.Read(ref sessionMediaFrames));
                    if (!attempt.IsCancellationRequested)
                    {
                        Console.Error.WriteLine($"[STREAM] Reconnecting with fresh authentication in {delay / 1000}s");
                        attempt.Token.WaitHandle.WaitOne(delay);
                    }
                    if (attempt.IsCancellationRequested && !ct.IsCancellationRequested)
                    {
                        // An API change must close the old stream before authenticating again.
                        ResetQualityMedia(rtsp);
                        previousQuality = null;
                        if (ct.WaitHandle.WaitOne(1000)) break;
                    }
                }
                finally
                {
                    lock (qualityLock) qualityAttempt = null;
                }
            }
            monitoring.Stopped();
        }

        public int GetAuthTicket() => GetAuthTicket(CancellationToken.None);

        internal int GetAuthTicket(CancellationToken ct)
        {
            // An unsuccessful attempt must not leave the previous ticket/session available.
            authTicket = 0;
            sessionId = 0;
            deviceVersion = 0;
            ct.ThrowIfCancellationRequested();
            try
            {
                authClient = new TcpClient { SendTimeout = CameraStreamProtocol.ReplyTimeoutMilliseconds };
                if (!CameraStreamProtocol.TryConnect(authClient, ip, port, ct))
                {
                    Console.Error.WriteLine("[AUTH] failed connecting to socket. retrying...");
                    return 0;
                }
                authStream = authClient.GetStream();

                var encryptedPassword = GeneratePassword(password);
                var userBytes = Encoding.ASCII.GetBytes(username);
                var cmd1167 = new byte[520];
                WriteUInt32LE(cmd1167, 0, 1167); // command
                if (source == SourceStream.Lan)
                {
                    WriteUInt32LE(cmd1167, 4, 120); // unknown1
                    cmd1167[8] = 31; // unknown2 (version?)
                    WriteUInt32LE(cmd1167, 9, 1); // unknown3            
                    WriteUInt32LE(cmd1167, 13, deviceId); // deviceId
                    Array.Copy(userBytes, 0, cmd1167, 49, Math.Min(userBytes.Length, 32)); //username
                    Array.Copy(encryptedPassword, 0, cmd1167, 81, Math.Min(encryptedPassword.Length, 64)); //password
                }
                else
                {
                    WriteUInt32LE(cmd1167, 4, 1022); // unknown1
                    cmd1167[8] = 31; // unknown2 (version?)
                    WriteUInt32LE(cmd1167, 9, 1); // unknown3 
                    WriteUInt32LE(cmd1167, 13, deviceId); // deviceId
                    var hostnameBytes = Encoding.ASCII.GetBytes($"{deviceId}.nvdvr.net");
                    Array.Copy(hostnameBytes, 0, cmd1167, 17, Math.Min(hostnameBytes.Length, 50)); //hostname
                    WriteUInt32LE(cmd1167, 67, (uint)port); //port
                    Array.Copy(userBytes, 0, cmd1167, 71, Math.Min(userBytes.Length, 32)); //username
                    Array.Copy(encryptedPassword, 0, cmd1167, 103, Math.Min(encryptedPassword.Length, 64)); //password
                }
                ct.ThrowIfCancellationRequested();
                if (!SendData(authStream, cmd1167))
                {
                    Console.Error.WriteLine("[AUTH] failed send request. retrying...");
                    return 0;
                }

                var resp = CameraStreamProtocol.ReadReply(authStream,
                    CameraStreamProtocol.AuthReplySize, CameraStreamProtocol.AuthReplySize,
                    cancellationToken: ct);
                if (resp == null || resp.Length < 256)
                {
                    Console.Error.WriteLine("[AUTH] failed receive response. retrying...");
                    return 0;
                }

                uint respCmd = ReadUInt32LE(resp, 0);
                if (respCmd != 1168)
                {
                    Console.Error.WriteLine($"[AUTH] invalid response cmd: {respCmd} (expected 1168). retrying...");
                    return 0;
                }
                uint loginResult = ReadUInt32LE(resp, 4);
                // 1002 was observed after a restart while the old session was
                // still active (PR #21). Do not use any ticket from this response.
                if (loginResult == 1002)
                {
                    Console.Error.WriteLine("[AUTH] login rejected with result 1002. retrying...");
                    return 0;
                }
                if (loginResult != 1001)
                {
                    if (loginResult == 1011)
                        Console.Error.WriteLine($"[AUTH] invalid username. exiting...");
                    else if (loginResult == 1012)
                        Console.Error.WriteLine($"[AUTH] invalid password. exiting...");
                    else if (loginResult == 1018)
                        Console.Error.WriteLine($"[AUTH] invalid device id. exiting...");
                    else
                        Console.Error.WriteLine($"[AUTH] login failed result: {loginResult} (expected 1001). exiting...");

                    return -1;
                }

                uint resultValue = ReadUInt32LE(resp, 8);
                byte version = resp[12];
                uint ticket = ReadUInt32LE(resp, 13);
                uint session = ReadUInt32LE(resp, 17);
                byte deviceType = resp[21];
                byte camType = resp[22];
                uint vendorId = ReadUInt16LE(resp, 23);
                uint isDomainExists = resp[25];
                byte[] domainBytes = new byte[32];
                Array.Copy(resp, 26, domainBytes, 0, 32);
                string domain = Encoding.ASCII.GetString(domainBytes).TrimEnd('\0');

                LogUtils.debug($"[AUTH] response success");
                LogUtils.debug($"[AUTH] cmd: {respCmd}");
                LogUtils.debug($"[AUTH] result: {loginResult}");

                LogUtils.debug($"[AUTH] resultValue: {resultValue}");
                LogUtils.debug($"[AUTH] version: {version}");

                LogUtils.debug($"[AUTH] deviceType: {deviceType}");
                LogUtils.debug($"[AUTH] camType: {camType}");
                LogUtils.debug($"[AUTH] vendorId: {vendorId}");
                LogUtils.debug($"[AUTH] isDomainExists: {isDomainExists}");
                LogUtils.debug($"[AUTH] domain: {domain}");

                deviceVersion = version;
                monitoring.SetDeviceIdentity(deviceType, camType, (int)vendorId);
                sessionId = session;
                authTicket = ticket;

                Console.Error.WriteLine($"[AUTH] success deviceVersion={deviceVersion}");
                return 1;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"[AUTH] Error: {ex.Message}");
                return 0;
            }
            finally
            {
                authStream?.Close(); authClient?.Close();
                authStream = null; authClient = null;
            }
        }


        public bool StreamLogin() => StreamLogin(CancellationToken.None);

        internal bool StreamLogin(CancellationToken ct)
        {
            CameraQuality quality;
            lock (qualityLock) quality = requestedQuality;
            return StreamLogin(ct, quality, extendedFlags: true);
        }

        private bool StreamLogin(CancellationToken ct, CameraQuality quality, bool extendedFlags)
        {
            CloseStream();
            bool accepted = false;
            try
            {
                if (!TryStreamLogin(ct, quality, extendedFlags)) return false;
                lock (streamSendLock)
                {
                    ct.ThrowIfCancellationRequested();
                    if (streamStream == null) return false;
                    streamLoginAccepted = true;
                    accepted = true;
                    return true;
                }
            }
            finally
            {
                // A failed or cancelled login must not leave a usable media socket,
                // even when StreamLogin is called outside RunConnectionLoop.
                if (!accepted) CloseStream();
            }
        }

        private bool TryStreamLogin(CancellationToken ct, CameraQuality quality, bool extendedFlags)
        {
            communicationVersion = 0;
            streamClient = new TcpClient
            {
                NoDelay = true,
                ReceiveBufferSize = 0x20000,
                SendBufferSize = 0x10000,
                SendTimeout = CameraStreamProtocol.ReplyTimeoutMilliseconds
            };
            if (!CameraStreamProtocol.TryConnect(streamClient, ip, port, ct))
            {
                Console.Error.WriteLine("[STREAM] failed connecting to socket. retrying...");
                return false;
            }
            lock (streamSendLock)
                streamStream = streamClient.GetStream();

            var cmd301 = new byte[256];
            WriteUInt32LE(cmd301, 0, 301);
            if (source == SourceStream.Lan)
            {
                WriteUInt32LE(cmd301, 4, deviceId); //device id
                WriteUInt32LE(cmd301, 8, 0); //unknown1 
                WriteUInt16LE(cmd301, 12, 20); //unknown2 
                WriteUInt32LE(cmd301, 14, authTicket); //auth ticket
                WriteUInt32LE(cmd301, 22, CameraStreamProtocol.MediaSelector(mode)); // LAN audio selector
            }
            else
            {
                WriteUInt32LE(cmd301, 4, 1022); //unknown1 
                var hostnameBytes = Encoding.ASCII.GetBytes($"{deviceId}.nvdvr.net");
                Array.Copy(hostnameBytes, 0, cmd301, 8, Math.Min(hostnameBytes.Length, 50)); //hostname
                WriteUInt32LE(cmd301, 58, (uint)port); //port
                WriteUInt32LE(cmd301, 62, deviceId); //device id
                WriteUInt32LE(cmd301, 66, authTicket); // auth ticket
                WriteUInt32LE(cmd301, 70, sessionId); // session id
                cmd301[78] = 20; //unknown2 
                WriteUInt32LE(cmd301, 79, 1); //unknown23
            }

            CameraStreamProtocol.ApplyQuality(cmd301, source, quality, extendedFlags);
            ct.ThrowIfCancellationRequested();
            if (!SendData(streamStream, cmd301))
            {
                Console.Error.WriteLine("[STREAM] login failed send request");
                return false;
            }

            var resp401 = CameraStreamProtocol.ReadReply(streamStream,
                CameraStreamProtocol.StreamReplyMinimum, CameraStreamProtocol.StreamReplyMaximum,
                cancellationToken: ct);

            if (resp401 == null || resp401.Length < 8)
            {
                Console.Error.WriteLine("[STREAM] login failed receive response");
                return false;
            }
            var respCmd = ReadUInt32LE(resp401, 0);
            if (respCmd != 401)
            {
                Console.Error.WriteLine($"[STREAM] login invalid response cmd: {respCmd} (expected 401)");
                return false;
            }

            int result = (int)ReadUInt32LE(resp401, 4);
            // Firmware may report negative errors other than -11 and -12.
            if (result < 0)
            {
                Console.Error.WriteLine($"[STREAM] login failed result={result}");
                return false;
            }

            LogUtils.debug($"[STREAM] login response success");
            LogUtils.debug($"[STREAM] login cmd: {respCmd}");

            // The relay returns the same media protocol version field as a LAN
            // camera. This used to be parsed only for LAN, leaving cloud streams
            // at version 0 and selecting the wrong AES layout for version 21.
            if (resp401.Length >= 10)
            {
                ushort version = ReadUInt16LE(resp401, 8);
                LogUtils.debug($"[STREAM] login result: {result}");
                LogUtils.debug($"[STREAM] login version: {version}");

                if (version is 20 or 21)
                    communicationVersion = version;

                if (resp401.Length >= 25)
                {
                    uint width = ReadUInt32LE(resp401, 10);
                    uint height = ReadUInt32LE(resp401, 14);
                    uint maxPackSize = ReadUInt32LE(resp401, 18);
                    byte audioFreq = resp401[22];
                    byte audioBits = resp401[23];
                    byte audioChannels = resp401[24];

                    if (width is >= 160 and <= 16384 && height is >= 120 and <= 16384)
                    {
                        frameWidth = (int)width;
                        frameheight = (int)height;
                    }

                    LogUtils.debug($"[STREAM] login width: {width}");
                    LogUtils.debug($"[STREAM] login height: {height}");
                    LogUtils.debug($"[STREAM] login maxPackSize: {maxPackSize}");
                    LogUtils.debug($"[STREAM] login audioFreq: {audioFreq}");
                    LogUtils.debug($"[STREAM] login audioBits: {audioBits}");
                    LogUtils.debug($"[STREAM] login audioChannels: {audioChannels}");
                }
            }

            videoPayloadDecoder.Reset(communicationVersion);
            ResetAudioDecoder();

            if (deviceVersion > 30) GenerateMediaKey(authTicket);
            Console.Error.WriteLine($"[STREAM] login OK communicationVersion={communicationVersion} responseBytes={resp401.Length}");
            return true;
        }

        public bool StartStream()
        {
            Console.Error.WriteLine($"[STREAM] starting stream...");
            lock (streamSendLock)
            {
                if (!streamLoginAccepted || streamStream == null) return false;
                if (streamReady) return true;
                flowControl = null;
                bool acknowledgeFragments = CameraStreamProtocol.RequiresFlowControl(source, deviceVersion, communicationVersion);
                if (!CameraStreamProtocol.Start(payload => SendData(streamStream, payload), mode))
                {
                    needReconnect = true;
                    CloseStream();
                    return false;
                }
                flowControl = acknowledgeFragments ? new StreamFlowControl() : null;
                LogUtils.debug($"[STREAM] mediaStart=0x{CameraStreamProtocol.MediaSelector(mode):X4} flowControl={acknowledgeFragments}");
                streamReady = true;
                needReconnect = false;
                return true;
            }
        }

        public void ReceiveFrames(OutputMode mode, RtspServer rtsp, CancellationToken ct) =>
            ReceiveFrames(mode, rtsp, ct, CameraStreamProtocol.MediaReadTimeoutMilliseconds);

        private void ReceiveFrames(OutputMode mode, RtspServer rtsp, CancellationToken ct,
            int initialMediaTimeoutMilliseconds)
        {
            // A stream can keep sending control/invalid fragments without ever
            // yielding valid media. Bound the total startup wait, not just reads.
            using var initialMedia = CancellationTokenSource.CreateLinkedTokenSource(ct);
            initialMedia.CancelAfter(initialMediaTimeoutMilliseconds);
            bool initialMediaReceived = false;
            bool needDecrypt = deviceVersion > 30;
            var videoAssembler = new FragmentAssembler("VIDEO");
            var jpegAssembler = new FragmentAssembler("MJPEG", JpegPayloadDecoder.MaximumBytes + 16);
            var audioAssembler = new FragmentAssembler("AUDIO", AudioPayloadDecoder.MaxFrameBytes, ResetAudioDecoder);

            var header12 = new byte[12];
            var payloadBuf = new byte[65536];

            // stdout is used only for Video or Audio output modes
            Stream stdout = (mode == OutputMode.Video || mode == OutputMode.Audio)
                ? Console.OpenStandardOutput()
                : null;

            Console.Error.WriteLine($"[RECV] mode={mode} decrypt={needDecrypt} communicationVersion={communicationVersion}");

            try
            {
                while (!ct.IsCancellationRequested)
                {
                    if (needReconnect)
                    {
                        if (!ct.IsCancellationRequested) monitoring.ReceiveError();
                        Console.Error.WriteLine("[STREAM] lost; requesting fresh authentication.");
                        break;
                    }

                    // Even a connection carrying only control, corrupt video, or the
                    // wrong media type must not suppress a due cloud relay lookup.
                    if (relayRefresh.MediaSilenceDue())
                    {
                        if (!ct.IsCancellationRequested) monitoring.ReceiveError();
                        Console.Error.WriteLine("[STREAM] No usable media; requesting cloud relay rediscovery");
                        break;
                    }

                    if (!initialMediaReceived && Volatile.Read(ref sessionMediaFrames) > 0)
                    {
                        initialMediaReceived = true;
                        initialMedia.CancelAfter(Timeout.Infinite);
                    }
                    var readToken = initialMediaReceived ? ct : initialMedia.Token;
                    readToken.ThrowIfCancellationRequested();

                    // 12-byte fragment header
                    if (!ReadExact(streamStream, header12, 0, 12, readToken)) continue;

                    if (header12[0] != 0x7F)
                    {
                        monitoring.InvalidHeader();
                        continue;
                    }

                    byte type = header12[1];
                    ushort totalFrame = ReadUInt16LE(header12, 3);
                    ushort curFrame = ReadUInt16LE(header12, 5);
                    ushort payLen = ReadUInt16LE(header12, 7);

                    if (payLen == 0 || payLen > 20000 || totalFrame == 0 || curFrame >= totalFrame)
                    {
                        monitoring.InvalidHeader();
                        if (type is 0x1A or 0x16 or 0x18) audioAssembler.Discard();
                        if (type == 0x09) jpegAssembler.Discard();
                        Console.Error.WriteLine($"[SKIP] invalid header type=0x{type:X2} total={totalFrame} cur={curFrame} len={payLen}");
                        continue;
                    }

                    if (payloadBuf.Length < payLen) payloadBuf = new byte[payLen];
                    if (!ReadExact(streamStream, payloadBuf, 0, payLen, readToken)) continue;
                    monitoring.PacketReceived(payLen);

                    // Count complete, valid transport fragments regardless of the
                    // output mode, including audio and unknown media types.
                    var currentFlowControl = flowControl;
                    if (currentFlowControl != null && !currentFlowControl.FragmentReceived(SendControl))
                    {
                        needReconnect = true;
                        continue;
                    }

                    if (type == 0x5B)
                    {
                        continue;
                    }

                    // Legacy cameras use 0x00/0x01 for H.264. Newer HEVC
                    // cameras use 0x28/0x29 for key/inter frames.
                    if (type is 0x09 or 0x00 or 0x01 or 0x28 or 0x29)
                    {
                        var assembler = type == 0x09 ? jpegAssembler : videoAssembler;
                        // Media types may change only at a frame boundary.
                        if (type == 0x09) videoAssembler.Discard();
                        else jpegAssembler.Discard();
                        if (assembler.TryAppend(
                                type, totalFrame, curFrame, payloadBuf, payLen, out byte[] full))
                            HandleVideoFrame(type, full, needDecrypt, mode, rtsp, stdout);
                        continue;
                    }

                    // PCMA (0x1A), IMA ADPCM (0x16), or experimental ADTS AAC (0x18).
                    if (type is 0x1A or 0x16 or 0x18)
                    {
                        if (mode == OutputMode.Video) continue;
                        if (audioAssembler.TryAppend(
                                type, totalFrame, curFrame, payloadBuf, payLen, out byte[] full))
                            HandleAudioFrame(type, full, needDecrypt, mode, rtsp, stdout);
                        continue;
                    }

                    monitoring.UnknownPacket();
                    Console.Error.WriteLine($"[FRAME] unknown type=0x{type:X2} len={payLen}");
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                Console.Error.WriteLine("[RECV] Operation cancelled");
            }
            catch (OperationCanceledException) when (initialMedia.IsCancellationRequested)
            {
                if (!ct.IsCancellationRequested) monitoring.ReceiveError();
                Console.Error.WriteLine("[RECV] No usable media before startup deadline");
            }
            catch (Exception ex)
            {
                if (!ct.IsCancellationRequested) monitoring.ReceiveError();
                Console.Error.WriteLine($"[RECV] {ex.Message}");
            }
            finally
            {
                videoAssembler.Discard();
                jpegAssembler.Discard();
                audioAssembler.Discard();
                CloseStream();
            }
        }

        internal void HandleVideoFrame(
            byte rawType,
            byte[] full,
            bool needDecrypt,
            OutputMode outputMode,
            RtspServer rtsp,
            Stream stdout)
        {
            long receivedAt = Stopwatch.GetTimestamp();
            if (full.Length <= 16)
            {
                monitoring.VideoDecodeError();
                Console.Error.WriteLine($"[VIDEO] short frame type=0x{rawType:X2} len={full.Length}");
                return;
            }

            VideoCodec codec = rawType == 0x09 ? VideoCodec.Mjpeg : rawType is 0x28 or 0x29 ? VideoCodec.H265 : VideoCodec.H264;
            byte[] payload;
            bool decoded;
            VideoDecryptMode jpegDecryptMode = VideoDecryptMode.None;
            if (codec == VideoCodec.Mjpeg)
            {
                decoded = JpegPayloadDecoder.TryDecode(full, needDecrypt, communicationVersion, aesKey,
                    out payload, out int width, out int height, out jpegDecryptMode);
                if (decoded)
                {
                    frameWidth = width;
                    frameheight = height;
                    int padding = full.Length - 16 - payload.Length;
                    if (padding > 0) LogUtils.debug($"[JPEG] trimmed {padding} trailing padding bytes");
                }
            }
            else decoded = TryExtractVideoPayload(full, codec, needDecrypt, out payload);
            if (!decoded)
            {
                monitoring.VideoDecodeError();
                Console.Error.WriteLine(
                    $"[VIDEO] no valid {codec} payload type=0x{rawType:X2} len={full.Length}");
                return;
            }

            // The raw stdout format cannot renegotiate between JPEG and Annex-B.
            if (outputMode == OutputMode.Video && nativeVideoOutputCodec.HasValue &&
                nativeVideoOutputCodec != codec &&
                (codec == VideoCodec.Mjpeg || nativeVideoOutputCodec == VideoCodec.Mjpeg))
            {
                if (!nativeVideoChangeLogged)
                {
                    Console.Error.WriteLine("[VIDEO] native format changed; refusing mixed JPEG and Annex-B on stdout");
                    nativeVideoChangeLogged = true;
                }
                return;
            }

            if (outputMode != OutputMode.Audio)
                RecordSessionFrame();

            uint frameId = ReadUInt32LE(full, 0);
            ushort frameType = ReadUInt16LE(full, 4);
            ushort frameRate = ReadUInt16LE(full, 6);
            ulong timestamp = ReadUInt64LE(full, 8);
            bool isKeyframe = rawType is 0x00 or 0x28 or 0x09;

            UpdateVideoInfo(payload, codec, frameRate, isKeyframe);
            monitoring.VideoDecoded(payload.Length, isKeyframe,
                codec == VideoCodec.Mjpeg ? jpegDecryptMode.ToString() : videoPayloadDecoder.SelectedMode?.ToString() ?? "unknown",
                codec == VideoCodec.Mjpeg ? 16 : videoPayloadDecoder.SelectedHeaderSize,
                codec == VideoCodec.Mjpeg ? 0 : videoPayloadDecoder.LastScore);
            snapshotManager.UpdateFrame(
                payload, frameWidth, frameheight, isKeyframe, codec);

            var frame = new FrameData
            {
                RawType = rawType,
                FrameId = frameId,
                FrameType = frameType,
                FrameRate = codec == VideoCodec.Mjpeg ? (ushort)StreamInfo.FrameRate : frameRate,
                Timestamp = timestamp,
                Codec = codec,
                Width = frameWidth,
                Height = frameheight,
                Payload = payload
            };

            if (outputMode == OutputMode.Video)
            {
                nativeVideoOutputCodec = codec;
                stdout?.Write(payload, 0, payload.Length);
                stdout?.Flush();
            }
            else if (outputMode == OutputMode.Rtsp)
            {
                rtsp?.PushVideo(frame, receivedAt);
            }
        }

        internal void ResetAudioDecoder()
        {
            lock (audioGate)
            {
                audioPayloadDecoder.Reset();
                aacPayloadDecoder.Reset();
                Volatile.Write(ref aacBitrateKbps, 0);
                StopAacWorker();
                lastAudioType = null;
            }
        }

        // Called with audioGate held; never wait for the worker here.
        private void StopAacWorker()
        {
            var previous = aacWorker;
            aacWorker = null;
            previous?.Stop();
        }

        internal void HandleAudioFrame(
            byte rawType,
            byte[] full,
            bool needDecrypt,
            OutputMode outputMode,
            RtspServer rtsp,
            Stream stdout)
        {
            if (outputMode == OutputMode.Video) return;
            long receivedAt = Stopwatch.GetTimestamp();
            lock (audioGate)
            {
                if (audioDisposed) return;
                if (lastAudioType != rawType)
                {
                    ResetAudioDecoder(); // discard buffered AAC on a codec transition
                    lastAudioType = rawType;
                }
                AudioOutputFormat format = outputMode == OutputMode.Audio ? audioFormat :
                    RtspAudio.OutputFormat(rtsp?.AudioCodec ?? StreamAudioCodec);
                // Explicit AAC is a fixed output contract. Do not feed another
                // codec into a negotiated AAC stream or silently transcode it.
                if (format == AudioOutputFormat.Aac && rawType != 0x18)
                {
                    monitoring.AudioSkipped();
                    AudioDiagnostic("AAC output requires camera AAC-LC ADTS (0x18); audio muted, select pcma for other camera codecs");
                    return;
                }
                byte[] payload;
                bool changed = false;
                bool success = rawType switch
                {
                    0x16 => audioPayloadDecoder.TryDecodeIma(full, needDecrypt, out payload, out changed, format),
                    0x18 => aacPayloadDecoder.TryExtract(full, needDecrypt, out payload, out changed),
                    0x1A => audioPayloadDecoder.TryDecodeLegacy(full, needDecrypt, format, out payload),
                    _ => RejectUnknownAudio(out payload)
                };
                if (!success)
                {
                    monitoring.AudioSkipped();
                    var status = rawType == 0x18 ? aacPayloadDecoder.Status : audioPayloadDecoder.Status;
                    if (rawType == 0x18 && status != AudioDecodeStatus.Duplicate)
                    {
                        StopAacWorker();
                        Volatile.Write(ref aacBitrateKbps, 0);
                    }
                    if (status is not (AudioDecodeStatus.AwaitingConfirmation or AudioDecodeStatus.Duplicate))
                        AudioDiagnostic($"rejected type=0x{rawType:X2} reason={status} bytes={full?.Length ?? 0} " +
                            $"communicationVersion={communicationVersion}; supported: PCMA, mono IMA or AAC-LC ADTS at 8 kHz");
                    return;
                }

                // Raw stdout has no codec signaling. Never silently mix codecs.
                if (format == AudioOutputFormat.Native)
                {
                    if (nativeOutputType.HasValue && nativeOutputType.Value != rawType)
                    {
                        monitoring.AudioSkipped();
                        AudioDiagnostic("native format changed; refusing mixed codecs on stdout");
                        return;
                    }
                    if (!nativeOutputType.HasValue)
                        Console.Error.WriteLine($"[AUDIO] native output={AudioOutput.Describe(format, rawType)}");
                    nativeOutputType = rawType;
                }

                if (changed)
                {
                    int header = rawType == 0x18 ? aacPayloadDecoder.HeaderSize : audioPayloadDecoder.HeaderSize;
                    bool decrypt = rawType == 0x18 ? aacPayloadDecoder.Decrypts : audioPayloadDecoder.Decrypts;
                    string codec = rawType == 0x18 ? "AAC-LC ADTS" : "IMA-ADPCM";
                    Console.Error.WriteLine($"[AUDIO] type=0x{rawType:X2} codec={codec} header={header} " +
                        $"decrypt={decrypt} output={AudioOutput.Describe(format, rawType)}");
                }

                if (format == AudioOutputFormat.Aac)
                {
                    // Report the observed compressed bitrate to ONVIF, not
                    // a hardcoded G.711 bitrate or the decrypted ADTS overhead.
                    int count = AacPayloadDecoder.CountAdts(payload, out int rawBytes);
                    if (count == 0) { monitoring.AudioSkipped(); return; }
                    int measured = Math.Max(1, (rawBytes * 8 + count * 128 - 1) / (count * 128));
                    int prior = AacBitrateKbps;
                    Volatile.Write(ref aacBitrateKbps, prior == 0 ? measured : (prior * 7 + measured + 4) / 8);
                }

                if (rawType == 0x18 && format is not (AudioOutputFormat.Native or AudioOutputFormat.Aac))
                {
                    if (changed) StopAacWorker();
                    if (aacWorker == null && Environment.TickCount64 >= nextAacStart)
                    {
                        nextAacStart = Environment.TickCount64 + 5000;
                        AacPcmDecoder worker = null;
                        worker = new AacPcmDecoder((pcm, sourceTime) =>
                        {
                            lock (audioGate)
                            {
                                // A late sample from an old stream must not reach
                                // the new connection or a different audio codec.
                                if (audioDisposed || aacWorker != worker) return;
                                PublishAudio(0x18, null, AacPcmDecoder.ConvertPcm(pcm, format),
                                    format, outputMode, rtsp, stdout, sourceTime);
                            }
                        });
                        aacWorker = worker;
                    }
                    if (aacWorker == null)
                    {
                        monitoring.AudioSkipped();
                        return;
                    }
                    if (!aacWorker.TryWrite(payload, receivedAt))
                    {
                        monitoring.AudioSkipped();
                        AudioDiagnostic("AAC decoder unavailable, stopped or overloaded; audio muted until retry (FFmpeg AAC decoding required)");
                        nextAacStart = Environment.TickCount64 + 5000;
                        StopAacWorker();
                        aacPayloadDecoder.Reset();
                    }
                    return;
                }

                PublishAudio(rawType, full, payload, format, outputMode, rtsp, stdout, receivedAt);
            }
        }

        private void AudioDiagnostic(string message)
        {
            if (Environment.TickCount64 < nextAudioDiagnostic) return;
            Console.Error.WriteLine($"[AUDIO] {message}");
            nextAudioDiagnostic = Environment.TickCount64 + 15000;
        }

        private void PublishAudio(byte rawType, byte[] full, byte[] payload,
            AudioOutputFormat format, OutputMode outputMode, RtspServer rtsp, Stream stdout, long receivedAt)
        {
            monitoring.AudioDecoded(payload.Length, CameraMonitoring.AudioCodecName(rawType, format));

            if (outputMode == OutputMode.Audio)
            {
                RecordSessionFrame();
                stdout?.Write(payload, 0, payload.Length);
                stdout?.Flush();
                return;
            }

            // RTP uses sample counts (or AAC access units), not the
            // original transport frame identity.
            rtsp?.PushAudio(new FrameData
            {
                RawType = rawType,
                FrameId = full == null ? 0 : ReadUInt32LE(full, 0),
                FrameType = full == null ? (ushort)0 : ReadUInt16LE(full, 4),
                FrameRate = full == null ? (ushort)0 : ReadUInt16LE(full, 6),
                Timestamp = full == null ? 0 : ReadUInt64LE(full, 8),
                Payload = payload
            }, receivedAt);
        }

        private void RecordSessionFrame()
        {
            relayRefresh.MediaReceived();
            // The AAC worker may publish concurrently with the receive loop.
            int seen;
            do
            {
                seen = Volatile.Read(ref sessionMediaFrames);
                if (seen >= ReconnectBackoff.HealthyFrameCount) return;
            } while (Interlocked.CompareExchange(ref sessionMediaFrames, seen + 1, seen) != seen);
        }

        private bool RejectUnknownAudio(out byte[] payload)
        {
            audioPayloadDecoder.Reset();
            payload = Array.Empty<byte>();
            return false;
        }

        private bool TryExtractVideoPayload(
            byte[] full,
            VideoCodec codec,
            bool needDecrypt,
            out byte[] payload)
        {
            bool decoded = videoPayloadDecoder.TryDecode(
                full, codec, needDecrypt, out payload, out bool selectionChanged);

            if (decoded && selectionChanged)
            {
                Console.Error.WriteLine(
                    $"[VIDEO] codec={codec} decrypt={videoPayloadDecoder.SelectedMode} " +
                    $"header={videoPayloadDecoder.SelectedHeaderSize} score={videoPayloadDecoder.LastScore}");
            }

            return decoded;
        }

        internal sealed class FragmentAssembler
        {
            private readonly int maxFrameBytes;
            private readonly string mediaName;
            private readonly Action discontinuity;
            private readonly List<byte> bytes = new();
            private bool active;
            private byte type;
            private ushort total;
            private ushort next;

            internal FragmentAssembler(string mediaName, int maxFrameBytes = 32 * 1024 * 1024, Action discontinuity = null)
            {
                this.mediaName = mediaName;
                this.maxFrameBytes = maxFrameBytes;
                this.discontinuity = discontinuity;
            }

            public bool TryAppend(
                byte fragmentType,
                ushort fragmentTotal,
                ushort fragmentIndex,
                byte[] data,
                int length,
                out byte[] frame)
            {
                frame = Array.Empty<byte>();
                if (fragmentTotal == 0 || fragmentIndex >= fragmentTotal || data == null || length <= 0 || length > data.Length)
                {
                    Discard();
                    return false;
                }

                if (fragmentIndex == 0)
                {
                    if (active) Discard(); // a new frame interrupted an unfinished frame
                    else Reset();
                    active = true;
                    type = fragmentType;
                    total = fragmentTotal;
                }
                else if (!active ||
                         fragmentType != type ||
                         fragmentTotal != total ||
                         fragmentIndex != next)
                {
                    LogUtils.debug($"[{mediaName}] fragment gap type=0x{fragmentType:X2} expected={next} got={fragmentIndex} total={fragmentTotal}");
                    Discard();
                    return false;
                }

                if (!active || fragmentIndex != next)
                {
                    Discard();
                    return false;
                }

                if (length > maxFrameBytes - bytes.Count)
                {
                    LogUtils.debug($"[{mediaName}] frame exceeds {maxFrameBytes} bytes");
                    Discard();
                    return false;
                }

                bytes.AddRange(data.AsSpan(0, length));

                next = (ushort)(fragmentIndex + 1);
                if (fragmentIndex != fragmentTotal - 1)
                    return false;

                frame = bytes.ToArray();
                Reset();
                return true;
            }

            public void Discard()
            {
                Reset();
                discontinuity?.Invoke();
            }

            private void Reset()
            {
                bytes.Clear();
                active = false;
                type = 0;
                total = 0;
                next = 0;
            }
        }

        void GenerateMediaKey(uint ticket)
        {
            WriteUInt32LE(aesKey, 0, ticket);
            WriteUInt64LE(aesKey, 4, 0x618123462c14795c);
            WriteUInt32LE(aesKey, 12, 0x82800df0);

        }

        byte[] GeneratePassword(string pw)
        {
            byte[] sk = Encoding.ASCII.GetBytes("macrovideo+*#!^@");
            var rng = new Random();
            byte[] rk = new byte[16];
            const string chars = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789";
            for (int i = 0; i < 16; i++) rk[i] = (byte)chars[rng.Next(chars.Length)];

            var pb = Encoding.ASCII.GetBytes(pw);
            var pad = new byte[48];
            Array.Copy(pb, pad, Math.Min(pb.Length, 48));

            void Enc(byte[] key)
            {
                using var a = Aes.Create();
                a.Key = key; a.Mode = CipherMode.ECB; a.Padding = PaddingMode.None;
                using var e = a.CreateEncryptor();
                for (int i = 0; i < 48; i += 16) e.TransformBlock(pad, i, 16, pad, i);
            }
            Enc(sk); Enc(rk);

            var out_ = new byte[64];
            Array.Copy(rk, 0, out_, 0, 16);
            Array.Copy(pad, 0, out_, 16, 48);
            return out_;
        }

        bool SendData(NetworkStream s, byte[] d)
        {
            try { s.Write(d, 0, d.Length); s.Flush(); return true; }
            catch (Exception ex) { Console.Error.WriteLine($"[SEND] {ex.Message}"); return false; }
        }

        private void CloseStream()
        {
            lock (streamSendLock)
            {
                streamReady = false;
                streamLoginAccepted = false;
                flowControl = null;
                streamStream?.Close();
                streamClient?.Close();
                streamStream = null;
                streamClient = null;
            }
        }

        bool ReadExact(NetworkStream s, byte[] buf, int off, int cnt, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            if (s != null && CameraStreamProtocol.TryReadMediaExactly(s, buf, off, cnt, ct))
                return true;

            // The stream is no longer usable, even if some bytes were received.
            needReconnect = true;
            return false;
        }

        void WriteUInt32LE(byte[] b, int o, uint v) { b[o] = (byte)v; b[o + 1] = (byte)(v >> 8); b[o + 2] = (byte)(v >> 16); b[o + 3] = (byte)(v >> 24); }
        void WriteUInt16LE(byte[] b, int o, ushort v) { b[o] = (byte)v; b[o + 1] = (byte)(v >> 8); }
        void WriteUInt64LE(byte[] b, int o, ulong v) { for (int i = 0; i < 8; i++) b[o + i] = (byte)(v >> (i * 8)); }
        uint ReadUInt32LE(byte[] b, int o) => (uint)(b[o] | (b[o + 1] << 8) | (b[o + 2] << 16) | (b[o + 3] << 24));
        ushort ReadUInt16LE(byte[] b, int o) => (ushort)(b[o] | (b[o + 1] << 8));
        ulong ReadUInt64LE(byte[] b, int o) { ulong v = 0; for (int i = 0; i < 8; i++) v |= ((ulong)b[o + i]) << (i * 8); return v; }

        public bool PtzRight() => SendControl(V380Commands.PTZ_RIGHT);
        public bool PtzLeft() => SendControl(V380Commands.PTZ_LEFT);
        public bool PtzUp() => SendControl(V380Commands.PTZ_UP);
        public bool PtzDown() => SendControl(V380Commands.PTZ_DOWN);
        public bool PtzStop() => SendControl(V380Commands.PTZ_STOP);
        public bool LightOn() => SendControl(V380Commands.LIGHT_ON);
        public bool LightOff() => SendControl(V380Commands.LIGHT_OFF);
        public bool LightAuto() => SendControl(V380Commands.LIGHT_AUTO);

        private const int SirenRepeatMilliseconds = 500;
        // All siren writes and state changes happen under sirenLock. Every SirenOn/SirenOff/Dispose bumps
        // sirenGeneration, so a repeat worker from an older generation can never send another SIREN_ON.
        private readonly object sirenLock = new();
        private CancellationTokenSource sirenCancellation;
        private int sirenGeneration;

        /// <summary>Sounds the siren for the given time: the camera keeps it on only while SIREN_ON keeps arriving,
        /// so it is repeated every 500 ms (as the official app does) until SirenOff() or the time runs out.
        /// Returns false when the first SIREN_ON could not be sent.</summary>
        public bool SirenOn(int seconds)
        {
            CancellationTokenSource cancellation;
            int generation;
            lock (sirenLock)
            {
                StopSirenWorker();
                if (!SendControl(V380Commands.SIREN_ON)) return false;
                generation = sirenGeneration;
                cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(seconds));
                sirenCancellation = cancellation;
            }
            _ = Task.Run(() => RepeatSiren(cancellation, generation));
            return true;
        }

        public bool SirenOff()
        {
            lock (sirenLock)
            {
                StopSirenWorker();
                return SendControl(V380Commands.SIREN_OFF);
            }
        }

        private async Task RepeatSiren(CancellationTokenSource cancellation, int generation)
        {
            try
            {
                while (true)
                {
                    await Task.Delay(SirenRepeatMilliseconds, cancellation.Token);
                    lock (sirenLock)
                    {
                        if (generation != sirenGeneration) return;
                        SendControl(V380Commands.SIREN_ON);
                    }
                }
            }
            catch (OperationCanceledException)
            {
                // Time is up. Send OFF only if nobody else has taken over the siren meanwhile.
                lock (sirenLock)
                {
                    if (generation != sirenGeneration) return;
                    StopSirenWorker();
                    SendControl(V380Commands.SIREN_OFF);
                }
            }
            finally
            {
                cancellation.Dispose();
            }
        }

        // Caller holds sirenLock. The worker disposes its own CancellationTokenSource when it exits.
        private void StopSirenWorker()
        {
            sirenGeneration++;
            sirenCancellation?.Cancel();
            sirenCancellation = null;
        }
        public bool ImageColor() => SendControl(V380Commands.IMAGE_COLOR);
        public bool ImageBW() => SendControl(V380Commands.IMAGE_BW);
        public bool ImageAuto() => SendControl(V380Commands.IMAGE_AUTO);
        public bool ImageFlip() => SendControl(V380Commands.IMAGE_FLIP);
        private bool SendControl(byte[] payload)
        {
            lock (streamSendLock)
            {
                if (!streamReady || streamStream == null) return false;
                if (SendData(streamStream, payload)) return true;

                // A failed control/flow-control write invalidates this session and
                // unblocks an outstanding media read. Run will authenticate again.
                needReconnect = true;
                CloseStream();
                return false;
            }
        }

        public string GetDeviceId()
        {
            return deviceId.ToString();
        }

        public string GetDeviceVersion()
        {
            return deviceVersion.ToString();
        }

        public DeviceInfo GetDeviceInfo()
        {
            return Volatile.Read(ref deviceInfo);
        }

        public void SetDeviceInfo()
        {
            var discovery = new DeviceDiscovery();
            var devices = discovery.Discover();
            foreach (var dev in devices)
            {
                if (dev.DevId == deviceId.ToString())
                {
                    Volatile.Write(ref deviceInfo, dev);
                    break;
                }
            }
        }

        public void Dispose()
        {
            lock (audioGate)
            {
                audioDisposed = true;
                StopAacWorker();
            }
            lock (sirenLock)
            {
                // Best effort: stop an active siren while the stream is still open.
                if (sirenCancellation != null)
                {
                    StopSirenWorker();
                    SendControl(V380Commands.SIREN_OFF);
                }
            }
            authStream?.Close(); authClient?.Close();
            CloseStream();
            snapshotManager?.Dispose();
        }
    }
}
