using System.Net.Sockets;
using System.Diagnostics;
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
                source == SourceStream.Cloud ? "cloud" : "lan", StreamInfo, deviceInfo,
                rtsp, httpPort, rtspPort);
        private TcpClient authClient, streamClient;
        private NetworkStream authStream, streamStream;
        private string ip;
        private readonly TimeSpan relayRefreshInterval;
        private long lastMediaPacket = Stopwatch.GetTimestamp();
        private long lastRelayLookup;
        private readonly int port;
        private readonly uint deviceId;
        private readonly string username, password;
        private readonly SourceStream source;
        private readonly OutputMode mode;
        private readonly bool enableMjpeg;
        private uint authTicket, sessionId;
        private ushort deviceVersion, communicationVersion;
        private int frameWidth = 1280;
        private int frameheight = 720;
        private byte[] aesKey = new byte[16];
        private volatile bool needReconnect;
        private readonly object streamSendLock = new();
        private bool streamReady;
        private DeviceInfo deviceInfo;
        private readonly VideoPayloadDecoder videoPayloadDecoder;
        private readonly AudioPayloadDecoder audioPayloadDecoder;
        private bool reportedExtendedAudio;
        private VideoStreamInfo streamInfo = new(VideoCodec.H264, 1280, 720, 12, false);
        private readonly TaskCompletionSource videoReady = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal VideoStreamInfo StreamInfo => Volatile.Read(ref streamInfo);
        internal Task VideoReady => videoReady.Task;

        internal void UpdateVideoInfo(byte[] payload, VideoCodec codec, int rate, bool keyframe)
        {
            var previous = StreamInfo;
            if (codec == VideoCodec.H265 && (keyframe || !previous.Known))
                AnnexB.Parse(payload, codec, (type, nal) =>
                {
                    if (type == 33 && HevcSpsParser.TryGetDimensions(nal, out int width, out int height))
                    { frameWidth = width; frameheight = height; }
                });
            int fps = rate is > 0 and <= 120 ? rate : 12;
            var next = new VideoStreamInfo(codec, frameWidth, frameheight, fps);
            if (next != previous) Volatile.Write(ref streamInfo, next);
            videoReady.TrySetResult();
        }



        public V380Client(string ip, int port, uint deviceId, string username, string password,
            SourceStream source, OutputMode mode, bool enableMjpeg,
            int relayRefreshMinutes = ArgParser.DefaultRelayRefreshMinutes)
        {
            ArgumentOutOfRangeException.ThrowIfNegative(relayRefreshMinutes);
            relayRefreshInterval = TimeSpan.FromMinutes(relayRefreshMinutes);
            this.ip = ip;
            this.port = port;
            this.deviceId = deviceId;
            this.username = username;
            this.password = password;
            this.source = source;
            this.mode = mode;
            this.enableMjpeg = enableMjpeg;
            videoPayloadDecoder = new VideoPayloadDecoder(aesKey);
            audioPayloadDecoder = new AudioPayloadDecoder(aesKey);
            snapshotManager = new SnapshotManager();
            snapshotManager.SetMjpegActive(enableMjpeg);
        }

        public void Run(RtspServer rtsp, CancellationToken ct)
        {
            SetDeviceInfo();
            RunConnectionLoop(rtsp, ct);
        }

        internal void RunConnectionLoop(RtspServer rtsp, CancellationToken ct)
        {
            int retryDelayMs = 1000;
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    RefreshRelayAfterMediaSilence(ct);
                    monitoring.BeginConnection();
                    var authWatch = Stopwatch.StartNew();
                    int auth = GetAuthTicket(ct);
                    monitoring.SetAuthDuration(authWatch.ElapsedMilliseconds);
                    if (auth != 1)
                    {
                        monitoring.AuthenticationFailed(auth == -1);
                        if (auth == -1) break;
                    }
                    else
                    {
                        monitoring.Authenticated(deviceVersion);
                        var streamLoginWatch = Stopwatch.StartNew();
                        bool streamLoggedIn = StreamLogin(ct);
                        monitoring.SetStreamLoginDuration(streamLoginWatch.ElapsedMilliseconds);
                        if (!streamLoggedIn)
                        {
                            monitoring.StreamLoginFailed();
                        }
                        else
                        {
                            monitoring.SetCommunicationVersion(communicationVersion);
                            if (!StartStream())
                            {
                                monitoring.StreamLoginFailed();
                            }
                            else
                            {
                                monitoring.Streaming();
                                var liveTime = Stopwatch.StartNew();
                                ReceiveFrames(mode, rtsp, ct);
                                if (liveTime.Elapsed >= TimeSpan.FromSeconds(30)) retryDelayMs = 1000;
                            }
                        }
                    }
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception ex)
                {
                    monitoring.ReceiveError();
                    Console.Error.WriteLine($"[STREAM] {ex.Message}");
                }
                finally
                {
                    monitoring.Disconnected();
                    CloseStreamConnection();
                }
                if (ct.IsCancellationRequested) break;
                monitoring.Reconnecting();
                Console.Error.WriteLine($"[STREAM] Reconnecting with fresh authentication in {retryDelayMs / 1000}s");
                if (ct.WaitHandle.WaitOne(retryDelayMs)) break;
                retryDelayMs = Math.Min(retryDelayMs * 2, 15000);
            }
            monitoring.Stopped();
        }

        private bool ShouldRefreshRelay() =>
            source == SourceStream.Cloud && relayRefreshInterval > TimeSpan.Zero &&
            Stopwatch.GetElapsedTime(lastMediaPacket) >= relayRefreshInterval &&
            (lastRelayLookup == 0 || Stopwatch.GetElapsedTime(lastRelayLookup) >= relayRefreshInterval);

        private void RefreshRelayAfterMediaSilence(CancellationToken ct)
        {
            if (!ShouldRefreshRelay()) return;

            lastRelayLookup = Stopwatch.GetTimestamp();
            try
            {
                using var lookup = CancellationTokenSource.CreateLinkedTokenSource(ct);
                lookup.CancelAfter(TimeSpan.FromSeconds(10));
                string relay = DispatchRelayServer.GetServerIPAsync((int)deviceId, lookup.Token)
                    .GetAwaiter().GetResult();
                if (string.IsNullOrEmpty(relay))
                {
                    Console.Error.WriteLine("[V380] No relay returned after media silence; retaining current relay");
                    return;
                }

                Console.Error.WriteLine($"[V380] Relay lookup after media silence: {ip} -> {relay}");
                ip = relay;
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                Console.Error.WriteLine($"[V380] Relay lookup failed; retaining current relay ({ex.GetType().Name})");
            }
        }

        public int GetAuthTicket(CancellationToken ct = default)
        {
            try
            {
                authClient = new TcpClient();
                var r = authClient.BeginConnect(ip, port, null, null);
                if (!r.AsyncWaitHandle.WaitOne(TimeSpan.FromSeconds(5)))
                {
                    Console.Error.WriteLine("[AUTH] failed connecting to socket. retrying...");
                    return 0;
                }
                authClient.EndConnect(r);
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
                if (!SendData(authStream, cmd1167))
                {
                    Console.Error.WriteLine("[AUTH] failed send request. retrying...");
                    return 0;
                }

                var resp = CameraResponseReader.Read(authClient, 256, 256, ct);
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
                if (loginResult is not (1001 or 1002))
                {
                    if (loginResult == 1011)
                        Console.Error.WriteLine($"[AUTH] invalid username. exiting...");
                    else if (loginResult == 1012)
                        Console.Error.WriteLine($"[AUTH] invalid password. exiting...");
                    else if (loginResult == 1018)
                        Console.Error.WriteLine($"[AUTH] invalid device id. exiting...");
                    else
                        Console.Error.WriteLine($"[AUTH] login failed result: {loginResult} (expected 1001 or 1002). exiting...");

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
                LogUtils.debug($"[AUTH] authTicket: {ticket} (0x{ticket:X})");
                LogUtils.debug($"[AUTH] resultValue: {resultValue}");
                LogUtils.debug($"[AUTH] version: {version}");
                LogUtils.debug($"[AUTH] session: {session}");
                LogUtils.debug($"[AUTH] deviceType: {deviceType}");
                LogUtils.debug($"[AUTH] camType: {camType}");
                LogUtils.debug($"[AUTH] vendorId: {vendorId}");
                LogUtils.debug($"[AUTH] isDomainExists: {isDomainExists}");
                LogUtils.debug($"[AUTH] domain: {domain}");

                deviceVersion = version;
                monitoring.SetDeviceIdentity(deviceType, camType, (int)vendorId);
                sessionId = session;
                authTicket = ticket;

                Console.Error.WriteLine($"[AUTH] success ticket={authTicket} deviceVersion={deviceVersion}");
                authStream.Close(); authClient.Close();
                return 1;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"[AUTH] Error: {ex.Message}");
                return 0;
            }
            finally
            {
                authStream?.Close(); authClient?.Close();
            }
        }


        public bool StreamLogin(CancellationToken ct = default)
        {
            CloseStreamConnection();
            needReconnect = false;
            communicationVersion = 0;
            streamClient = new TcpClient
            {
                NoDelay = true,
                ReceiveBufferSize = 0x20000,
                SendBufferSize = 0x10000,
                SendTimeout = 3000
            };
            var r = streamClient.BeginConnect(ip, port, null, null);
            if (!r.AsyncWaitHandle.WaitOne(TimeSpan.FromSeconds(5)))
            {
                Console.Error.WriteLine("[STREAM] failed connecting to socket. retrying...");
                return false;
            }
            streamClient.EndConnect(r);
            streamStream = streamClient.GetStream();

            var cmd301 = new byte[256];
            WriteUInt32LE(cmd301, 0, 301);
            if (source == SourceStream.Lan)
            {
                WriteUInt32LE(cmd301, 4, deviceId); //device id
                WriteUInt32LE(cmd301, 8, 0); //unknown1 
                WriteUInt16LE(cmd301, 12, 20); //unknown2 
                WriteUInt32LE(cmd301, 14, authTicket); //auth ticket
                WriteUInt32LE(cmd301, 22, 4097); //audio 4096=off, 4097=on
                WriteUInt32LE(cmd301, 26, 1);    //quality  0=SD, 1=HD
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
                WriteUInt32LE(cmd301, 74, 1); //quality 0=SD, 1=HD
                cmd301[78] = 20; //unknown2 
                WriteUInt32LE(cmd301, 79, 1); //unknown23
            }

            if (!SendData(streamStream, cmd301))
            {
                Console.Error.WriteLine("[STREAM] login failed send request");
                return false;
            }

            var resp401 = CameraResponseReader.Read(streamClient, 412, 8, ct);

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
            audioPayloadDecoder.Reset();
            reportedExtendedAudio = false;

            if (deviceVersion > 30) GenerateMediaKey(authTicket);
            Console.Error.WriteLine($"[STREAM] login OK communicationVersion={communicationVersion} responseBytes={resp401.Length}");
            return true;
        }

        public bool StartStream()
        {
            Console.Error.WriteLine($"[STREAM] starting stream...");
            var cmd303 = new byte[256];
            WriteUInt32LE(cmd303, 0, 303);
            WriteUInt16LE(cmd303, 4, 0x3001);
            lock (streamSendLock)
            {
                streamReady = streamStream != null && SendData(streamStream, cmd303);
                return streamReady;
            }
        }

        public void ReceiveFrames(OutputMode mode, RtspServer rtsp, CancellationToken ct)
        {
            bool needDecrypt = deviceVersion > 30;
            var videoAssembler = new FragmentAssembler("VIDEO");
            var audioAssembler = new FragmentAssembler("AUDIO");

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
                    if (needReconnect) break;

                    // 12-byte fragment header
                    CameraResponseReader.ReadExactly(streamClient, header12, 0, 12, ct);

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
                        Console.Error.WriteLine($"[SKIP] invalid header type=0x{type:X2} total={totalFrame} cur={curFrame} len={payLen}");
                        continue;
                    }

                    if (payloadBuf.Length < payLen) payloadBuf = new byte[payLen];
                    CameraResponseReader.ReadExactly(streamClient, payloadBuf, 0, payLen, ct);
                    monitoring.PacketReceived(payLen);
                    if (type is 0x00 or 0x01 or 0x28 or 0x29 or 0x16 or 0x1A)
                        lastMediaPacket = Stopwatch.GetTimestamp();
                    else if (ShouldRefreshRelay())
                        break;

                    if (type == 0x5B)
                    {
                        continue;
                    }

                    // Legacy cameras use 0x00/0x01 for H.264. Newer HEVC
                    // cameras use 0x28/0x29 for key/inter frames.
                    if (type is 0x00 or 0x01 or 0x28 or 0x29)
                    {
                        if (videoAssembler.TryAppend(
                                type, totalFrame, curFrame, payloadBuf, payLen, out byte[] full))
                            HandleVideoFrame(type, full, needDecrypt, mode, rtsp, stdout);
                        continue;
                    }

                    // 0x1A is legacy PCMA. Type 0x16 can carry IMA ADPCM;
                    // select its media offset before decrypting, not after.
                    if (type is 0x1A or 0x16)
                    {
                        if (audioAssembler.TryAppend(
                                type, totalFrame, curFrame, payloadBuf, payLen, out byte[] full))
                            HandleAudioFrame(type, full, needDecrypt, mode, rtsp, stdout);
                        continue;
                    }

                    monitoring.UnknownPacket();
                    Console.Error.WriteLine($"[FRAME] unknown type=0x{type:X2} len={payLen}");
                }
            }
            catch (OperationCanceledException)
            {
                Console.Error.WriteLine("[RECV] Operation cancelled");
            }
            catch (Exception ex)
            {
                monitoring.ReceiveError();
                Console.Error.WriteLine($"[RECV] {ex.Message}");
            }
        }

        private void HandleVideoFrame(
            byte rawType,
            byte[] full,
            bool needDecrypt,
            OutputMode outputMode,
            RtspServer rtsp,
            Stream stdout)
        {
            if (full.Length <= 16)
            {
                monitoring.VideoDecodeError();
                Console.Error.WriteLine($"[VIDEO] short frame type=0x{rawType:X2} len={full.Length}");
                return;
            }

            VideoCodec codec = rawType is 0x28 or 0x29
                ? VideoCodec.H265
                : VideoCodec.H264;

            if (!TryExtractVideoPayload(full, codec, needDecrypt, out byte[] payload))
            {
                monitoring.VideoDecodeError();
                Console.Error.WriteLine(
                    $"[VIDEO] no valid {codec} Annex-B payload type=0x{rawType:X2} len={full.Length}");
                return;
            }

            uint frameId = ReadUInt32LE(full, 0);
            ushort frameType = ReadUInt16LE(full, 4);
            ushort frameRate = ReadUInt16LE(full, 6);
            ulong timestamp = ReadUInt64LE(full, 8);
            bool isKeyframe = rawType is 0x00 or 0x28;

            UpdateVideoInfo(payload, codec, frameRate, isKeyframe);
            monitoring.VideoDecoded(payload.Length, isKeyframe,
                videoPayloadDecoder.SelectedMode?.ToString() ?? "unknown",
                videoPayloadDecoder.SelectedHeaderSize, videoPayloadDecoder.LastScore);
            snapshotManager.UpdateFrame(
                payload, frameWidth, frameheight, isKeyframe, codec);

            var frame = new FrameData
            {
                RawType = rawType,
                FrameId = frameId,
                FrameType = frameType,
                FrameRate = frameRate,
                Timestamp = timestamp,
                Codec = codec,
                Payload = payload
            };

            if (outputMode == OutputMode.Video)
            {
                stdout?.Write(payload, 0, payload.Length);
                stdout?.Flush();
            }
            else if (outputMode == OutputMode.Rtsp)
            {
                rtsp?.PushVideo(frame);
            }
        }

        private void HandleAudioFrame(
            byte rawType,
            byte[] full,
            bool needDecrypt,
            OutputMode outputMode,
            RtspServer rtsp,
            Stream stdout)
        {
            if (full.Length <= 16)
            {
                monitoring.AudioSkipped();
                return;
            }

            uint frameId = ReadUInt32LE(full, 0);
            ushort frameType = ReadUInt16LE(full, 4);
            ushort frameRate = ReadUInt16LE(full, 6);
            ulong timestamp = ReadUInt64LE(full, 8);

            byte[] payload;
            if (rawType == 0x16)
            {
                if (!audioPayloadDecoder.TryDecodeIma(full, needDecrypt, out payload, out bool changed))
                {
                    monitoring.AudioSkipped();
                    if (audioPayloadDecoder.HeaderSize == 0 && !reportedExtendedAudio)
                    {
                        Console.Error.WriteLine(
                            $"[AUDIO] unsupported 0x16 layout bytes={full.Length} " +
                            $"communicationVersion={communicationVersion}; expected mono IMA blocks");
                        reportedExtendedAudio = true;
                    }
                    return;
                }
                if (changed)
                {
                    Console.Error.WriteLine(
                        $"[AUDIO] type=0x16 codec=IMA-ADPCM header={audioPayloadDecoder.HeaderSize} " +
                        $"decrypt={audioPayloadDecoder.Decrypts} output=PCMA/8000/1");
                }
            }
            else
            {
                payload = full[16..];
                if (needDecrypt)
                {
                    if (communicationVersion == 21)
                        DecryptMediaPre2k(payload, payload.Length, 1);
                    else
                        DecryptAudioFrame(payload, payload.Length);
                }
            }

            monitoring.AudioDecoded(payload.Length,
                rawType == 0x16 ? "IMA_ADPCM_to_PCMA" : "G711_PCMA");

            if (outputMode == OutputMode.Audio)
            {
                stdout?.Write(payload, 0, payload.Length);
                stdout?.Flush();
                return;
            }

            if (outputMode != OutputMode.Rtsp) return;

            rtsp?.PushAudio(new FrameData
            {
                RawType = rawType,
                FrameId = frameId,
                FrameType = frameType,
                FrameRate = frameRate,
                Timestamp = timestamp,
                Payload = payload
            });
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

        private void DecryptAudioFrame(byte[] data, int length)
        {
            int alignedSize = (length / 16) * 16;
            if (alignedSize == 0) return;

            using var aes = Aes.Create();
            aes.Key = aesKey;
            aes.Mode = CipherMode.ECB;
            aes.Padding = PaddingMode.None;
            using var dec = aes.CreateDecryptor();
            for (int i = 0; i < alignedSize; i += 16)
                dec.TransformBlock(data, i, 16, data, i);
        }

        // Not tested
        private void DecryptMediaPre2k(byte[] data, int length, int mode)
        {
            int decryptLength;
            if (mode == 0 && length > 2048)
            {
                decryptLength = 2048;
            }
            else
            {
                decryptLength = (length / 16) * 16;
            }
            if (decryptLength > 0)
            {
                using var aes = Aes.Create();
                aes.Key = aesKey;
                aes.Mode = CipherMode.ECB;
                aes.Padding = PaddingMode.None;
                using var decryptor = aes.CreateDecryptor();
                decryptor.TransformBlock(data, 0, decryptLength, data, 0);
            }
        }

        private sealed class FragmentAssembler
        {
            private const int MaxFrameBytes = 32 * 1024 * 1024;
            private readonly string mediaName;
            private readonly List<byte> bytes = new();
            private bool active;
            private byte type;
            private ushort total;
            private ushort next;

            public FragmentAssembler(string mediaName)
            {
                this.mediaName = mediaName;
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

                if (fragmentIndex == 0)
                {
                    Reset();
                    active = true;
                    type = fragmentType;
                    total = fragmentTotal;
                }
                else if (!active ||
                         fragmentType != type ||
                         fragmentTotal != total ||
                         fragmentIndex != next)
                {
                    Console.Error.WriteLine(
                        $"[{mediaName}] fragment gap type=0x{fragmentType:X2} " +
                        $"expected={next} got={fragmentIndex} total={fragmentTotal}");
                    Reset();
                    return false;
                }

                if (!active || fragmentIndex != next)
                    return false;

                if (bytes.Count + length > MaxFrameBytes)
                {
                    Console.Error.WriteLine($"[{mediaName}] frame exceeds {MaxFrameBytes} bytes");
                    Reset();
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
            LogUtils.debug($"[KEY] {BitConverter.ToString(aesKey).Replace("-", "")}");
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

        bool SendData(NetworkStream stream, byte[] data)
        {
            lock (streamSendLock)
            {
                try
                {
                    stream.Write(data, 0, data.Length);
                    return true;
                }
                catch (Exception ex)
                {
                    if (ReferenceEquals(stream, streamStream))
                    {
                        streamReady = false;
                        needReconnect = true;
                        try { stream.Close(); } catch { }
                    }
                    string channel = ReferenceEquals(stream, authStream) ? "AUTH" : "STREAM";
                    uint command = data.Length >= 4 ? ReadUInt32LE(data, 0) : 0;
                    Console.Error.WriteLine($"[SEND] {channel} cmd={command}: {ex.Message}");
                    return false;
                }
            }
        }

        private void CloseStreamConnection()
        {
            lock (streamSendLock)
            {
                streamReady = false;
                try { streamStream?.Close(); } catch { }
                try { streamClient?.Close(); } catch { }
                streamStream = null;
                streamClient = null;
            }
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
                return SendData(streamStream, payload);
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
            return deviceInfo;
        }

        public void SetDeviceInfo()
        {
            var discovery = new DeviceDiscovery();
            var devices = discovery.Discover();
            foreach (var dev in devices)
            {
                if (dev.DevId == deviceId.ToString())
                {
                    deviceInfo = dev;
                    break;
                }
            }
        }

        public void Dispose()
        {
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
            CloseStreamConnection();
            snapshotManager?.Dispose();
        }
    }
}
