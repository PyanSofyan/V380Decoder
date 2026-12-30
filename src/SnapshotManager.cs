using System.Diagnostics;
using System.Globalization;
using System.Threading.Channels;

namespace V380Decoder.src;

public sealed class SnapshotManager : IDisposable
{
    internal const int MaximumJpegBytes = 16 * 1024 * 1024;
    private readonly FFmpegInstallation ffmpeg;
    private readonly object state = new();
    private readonly List<Action<byte[]>> subscribers = new();
    private readonly CancellationTokenSource stop = new();
    private readonly TimeProvider timeProvider;
    private readonly TimeSpan idleTimeout;
    private ITimer idleTimer;
    private long idleVersion;
    private CancellationTokenSource generationStop = new();
    private TaskCompletionSource firstLiveFrame = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly SemaphoreSlim snapshotGate = new(1, 1);
    private readonly Channel<DecodeFrame> queue = Channel.CreateBounded<DecodeFrame>(
        new BoundedChannelOptions(30) { FullMode = BoundedChannelFullMode.Wait, SingleReader = true });
    private readonly Task worker;
    private byte[] cachedJpeg, keyframe, vps, sps, pps;
    private VideoCodec codec;
    private bool codecKnown, mjpegActive, awaitingKeyframe = true;
    private long generation;
    private int disposed;

    private sealed record DecodeFrame(byte[] Data, VideoCodec Codec, bool Keyframe, bool Restart, long Generation);
    private sealed record Pipe(Process Process, Task Output, Task Errors, long Generation);
    private Pipe activePipe;
    private int mjpegProcessId;

    internal bool IsMjpegActive { get { lock (state) return mjpegActive; } }
    internal int MjpegProcessId => Volatile.Read(ref mjpegProcessId);
    internal int MjpegSubscriberCount { get { lock (state) return subscribers.Count; } }

    public SnapshotManager() : this(FFmpegResolver.Current) { }
    internal SnapshotManager(FFmpegInstallation installation, TimeSpan? idleTimeout = null, TimeProvider timeProvider = null)
    {
        ffmpeg = installation;
        this.idleTimeout = idleTimeout ?? ParseMjpegIdleTimeout(Environment.GetEnvironmentVariable("V380_MJPEG_IDLE_TIMEOUT_SECONDS"));
        this.timeProvider = timeProvider ?? TimeProvider.System;
        worker = ffmpeg?.Snapshots == true ? Task.Run(DecodeLoop) : Task.CompletedTask;
    }

    // Zero disables the grace period. Invalid or excessive values fall back to five seconds.
    internal static TimeSpan ParseMjpegIdleTimeout(string value) =>
        TimeSpan.FromSeconds(int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int seconds)
            && seconds >= 0 && seconds <= 3600 ? seconds : 5);

    public bool IsAvailable
    {
        get { lock (state) return codecKnown ? Supports(codec) : ffmpeg?.Snapshots == true; }
    }

    private bool Supports(VideoCodec value) => value switch
    {
        VideoCodec.Mjpeg => true,
        VideoCodec.H265 => ffmpeg?.HevcSnapshots == true,
        _ => ffmpeg?.H264Snapshots == true
    };

    // Called with state held. The wake-up also stops a decoder when no new
    // camera frames arrive (for example during an outage). If the queue is
    // full, queued frames already wake the worker and are generation-checked.
    private void AdvanceGeneration()
    {
        generation++;
        firstLiveFrame.TrySetResult();
        firstLiveFrame = new(TaskCreationOptions.RunContinuationsAsynchronously);
        generationStop.Cancel();
        generationStop.Dispose();
        generationStop = new();
        queue.Writer.TryWrite(new(Array.Empty<byte>(), codec, false, true, generation));
    }

    private void SetMjpegActive(bool active)
    {
        active = active && (codecKnown ? Supports(codec) : ffmpeg?.Snapshots == true);
        if (mjpegActive == active) return;
        mjpegActive = active;
        awaitingKeyframe = true;
        if (!codecKnown || codec != VideoCodec.Mjpeg) cachedJpeg = null;
        AdvanceGeneration();
    }

    private void CancelIdleTimer()
    {
        idleVersion++;
        idleTimer?.Dispose();
        idleTimer = null;
    }

    private void Unsubscribe(Action<byte[]> callback)
    {
        lock (state)
        {
            if (disposed != 0 || !subscribers.Remove(callback) || subscribers.Count != 0 || !mjpegActive) return;
            CancelIdleTimer();
            if (idleTimeout == TimeSpan.Zero)
            {
                SetMjpegActive(false);
                return;
            }

            long version = idleVersion;
            idleTimer = timeProvider.CreateTimer(_ =>
            {
                lock (state)
                {
                    if (disposed != 0 || version != idleVersion || subscribers.Count != 0) return;
                    CancelIdleTimer();
                    SetMjpegActive(false);
                }
            }, null, idleTimeout, Timeout.InfiniteTimeSpan);
        }
    }

    internal void ResetStream()
    {
        lock (state)
        {
            if (disposed != 0) return;
            codecKnown = false;
            if (ffmpeg?.Snapshots != true) mjpegActive = false;
            vps = sps = pps = keyframe = cachedJpeg = null;
            awaitingKeyframe = true;
            AdvanceGeneration();
        }
    }

    public void UpdateFrame(byte[] frame, int width, int height, bool isIFrame, VideoCodec value)
    {
        if (Volatile.Read(ref disposed) != 0) return;
        if (value == VideoCodec.Mjpeg)
        {
            UpdateNativeJpeg(frame);
            return;
        }
        lock (state)
        {
            if (disposed != 0) return;
            if (!codecKnown || codec != value)
            {
                codecKnown = true;
                codec = value;
                vps = sps = pps = keyframe = cachedJpeg = null;
                awaitingKeyframe = true;
                AdvanceGeneration();
                if (subscribers.Count > 0) SetMjpegActive(true);
                if (!Supports(codec)) SetMjpegActive(false);
            }
            if (!Supports(codec)) return;
            AnnexB.Parse(frame, codec, (type, nal) =>
            {
                if (codec == VideoCodec.H264)
                {
                    if (type == 7) sps = nal;
                    if (type == 8) pps = nal;
                }
                else
                {
                    if (type == 32) vps = nal;
                    if (type == 33) sps = nal;
                    if (type == 34) pps = nal;
                }
            });
            if (isIFrame) keyframe = (byte[])frame.Clone();
            if (!mjpegActive || (awaitingKeyframe && !isIFrame)) return;
            if (isIFrame && !HasParameterSets()) { awaitingKeyframe = true; return; }
            byte[] data = isIFrame ? Prepend(frame) : (byte[])frame.Clone();
            awaitingKeyframe = !queue.Writer.TryWrite(new(data, codec, isIFrame, awaitingKeyframe, generation));
        }
    }

    private void UpdateNativeJpeg(byte[] frame)
    {
        if (frame == null || !JpegPayloadDecoder.TryValidate(frame, out _, out _)) return;
        Action<byte[]>[] callbacks;
        lock (state)
        {
            if (disposed != 0) return;
            if (!codecKnown || codec != VideoCodec.Mjpeg)
            {
                codecKnown = true;
                codec = VideoCodec.Mjpeg;
                vps = sps = pps = keyframe = cachedJpeg = null;
                AdvanceGeneration(); // stop any old FFmpeg preview
                if (subscribers.Count > 0) SetMjpegActive(true);
            }
            cachedJpeg = frame;
            firstLiveFrame.TrySetResult();
            callbacks = subscribers.ToArray();
        }
        foreach (var callback in callbacks) { try { callback(frame); } catch { } }
    }

    private bool HasParameterSets() => sps != null && pps != null && (codec != VideoCodec.H265 || vps != null);
    private byte[] Prepend(byte[] frame)
    {
        using var stream = new MemoryStream();
        foreach (byte[] nal in new[] { vps, sps, pps })
            if (nal != null) { stream.Write(new byte[] { 0, 0, 0, 1 }); stream.Write(nal); }
        stream.Write(frame);
        return stream.ToArray();
    }

    public byte[] GetSnapshot() { lock (state) return cachedJpeg; }

    public async Task<byte[]> GetSnapshotAsync(int timeoutMs = 5000, CancellationToken cancellation = default)
    {
        if (!IsAvailable || Volatile.Read(ref disposed) != 0) return null;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stop.Token, cancellation);
        timeout.CancelAfter(Math.Max(1, timeoutMs));
        bool entered = false;
        try
        {
            lock (state) { if ((mjpegActive || codecKnown && codec == VideoCodec.Mjpeg) && cachedJpeg != null) return cachedJpeg; }
            await snapshotGate.WaitAsync(timeout.Token);
            entered = true;
            byte[] input;
            VideoCodec selected;
            long version;
            while (true)
            {
                Task pending;
                lock (state)
                {
                    if (codecKnown && codec == VideoCodec.Mjpeg) return cachedJpeg;
                    if (!mjpegActive)
                    {
                        if (keyframe == null || !HasParameterSets()) return cachedJpeg;
                        input = Prepend(keyframe);
                        selected = codec;
                        version = generation;
                        break;
                    }
                    if (cachedJpeg != null) return cachedJpeg;
                    // During on-demand startup, share the live decoder instead
                    // of returning 503 immediately or opening a second process.
                    pending = firstLiveFrame.Task;
                }
                await pending.WaitAsync(timeout.Token);
            }
            byte[] jpeg = await DecodeOneFrame(input, selected, timeout.Token);
            lock (state)
            {
                if (version == generation && jpeg != null) cachedJpeg = jpeg;
                return cachedJpeg;
            }
        }
        catch (OperationCanceledException) { return cancellation.IsCancellationRequested || stop.IsCancellationRequested ? null : GetSnapshot(); }
        finally { if (entered) snapshotGate.Release(); }
    }

    private Process Start(VideoCodec value, bool single)
    {
        string[] probe = single ? [] : ["-probesize", "32", "-analyzeduration", "0"];
        string[] input = ["-hide_banner", "-loglevel", "error", ..probe, "-threads", "1", "-f",
            value == VideoCodec.H265 ? "hevc" : "h264", "-i", "pipe:0", "-an"];
        string[] output = single
            ? ["-frames:v", "1", "-q:v", "2"] : ["-q:v", "4"];
        return Process.Start(FFmpegResolver.StartInfo(ffmpeg.Path,
            [..input, ..output, "-threads", "1", "-f", "image2pipe", "-vcodec", "mjpeg", "pipe:1"]))
            ?? throw new IOException("Unable to start FFmpeg snapshot decoder");
    }

    private async Task<byte[]> DecodeOneFrame(byte[] input, VideoCodec value, CancellationToken ct)
    {
        try
        {
            using var process = Start(value, true);
            try
            {
                Task errors = process.StandardError.BaseStream.CopyToAsync(Stream.Null, ct);
                Task write = WriteAndClose(process, input, ct);
                using var buffer = new MemoryStream();
                Task read = ReadBounded(process.StandardOutput.BaseStream, buffer, ct);
                await Task.WhenAll(errors, write, read, process.WaitForExitAsync(ct)).WaitAsync(ct);
                byte[] jpeg = buffer.ToArray();
                return process.ExitCode == 0 && IsJpeg(jpeg) ? jpeg : null;
            }
            finally { FFmpegResolver.Kill(process); }
        }
        catch (Exception ex) when (ex is IOException or System.ComponentModel.Win32Exception or InvalidOperationException or OperationCanceledException)
        { if (!ct.IsCancellationRequested) LogUtils.debug("[SNAP] FFmpeg snapshot failed: " + ex.Message); return null; }
    }

    private static async Task WriteAndClose(Process process, byte[] input, CancellationToken ct)
    {
        try { await process.StandardInput.BaseStream.WriteAsync(input, ct); }
        finally { process.StandardInput.Close(); }
    }

    internal static async Task ReadBounded(Stream source, Stream destination, CancellationToken ct)
    {
        byte[] buffer = new byte[8192];
        int count;
        while ((count = await source.ReadAsync(buffer, ct)) != 0)
        {
            if (destination.Length + count > MaximumJpegBytes) throw new IOException("FFmpeg JPEG exceeds the size limit");
            await destination.WriteAsync(buffer.AsMemory(0, count), ct);
        }
    }

    internal static bool IsJpeg(byte[] data) => data.Length >= 4 &&
        data[0] == 0xff && data[1] == 0xd8 && data[^2] == 0xff && data[^1] == 0xd9;

    private async Task DecodeLoop()
    {
        try
        {
            await foreach (DecodeFrame frame in queue.Reader.ReadAllAsync(stop.Token))
            {
                long currentGeneration;
                CancellationTokenSource frameTimeout;
                lock (state)
                {
                    currentGeneration = generation;
                    frameTimeout = frame.Generation == generation && mjpegActive && frame.Data.Length != 0
                        ? CancellationTokenSource.CreateLinkedTokenSource(stop.Token, generationStop.Token) : null;
                }
                using var timeout = frameTimeout;
                if (activePipe != null && activePipe.Generation != currentGeneration) await StopPipe();
                if (timeout == null) continue;
                try
                {
                    timeout.Token.ThrowIfCancellationRequested();
                    if (activePipe == null || activePipe.Generation != frame.Generation || activePipe.Process.HasExited || activePipe.Output.IsCompleted || frame.Restart)
                    {
                        await StopPipe();
                        if (!frame.Keyframe) continue;
                        timeout.Token.ThrowIfCancellationRequested();
                        Process process = Start(frame.Codec, false);
                        activePipe = new(process, ReadMjpeg(process.StandardOutput.BaseStream, frame.Generation, stop.Token),
                            process.StandardError.BaseStream.CopyToAsync(Stream.Null, stop.Token), frame.Generation);
                        Volatile.Write(ref mjpegProcessId, process.Id);
                    }
                    timeout.CancelAfter(TimeSpan.FromSeconds(5));
                    await activePipe.Process.StandardInput.BaseStream.WriteAsync(frame.Data, timeout.Token);
                    await activePipe.Process.StandardInput.BaseStream.FlushAsync(timeout.Token);
                }
                catch (Exception ex) when (ex is IOException or System.ComponentModel.Win32Exception or InvalidOperationException or OperationCanceledException)
                {
                    await StopPipe();
                    bool relevant;
                    lock (state)
                    {
                        relevant = frame.Generation == generation;
                        if (relevant) awaitingKeyframe = true;
                    }
                    if (relevant && !stop.IsCancellationRequested) LogUtils.debug("[SNAP] FFmpeg MJPEG failed: " + ex.Message);
                }
            }
        }
        catch (OperationCanceledException) { }
        finally { await StopPipe(); }
    }

    internal static async Task ReadJpegs(Stream output, Action<byte[]> publish, CancellationToken ct)
    {
        byte[] buffer = new byte[8192];
        using var jpeg = new MemoryStream();
        bool inside = false;
        int previous = -1, count;
        while ((count = await output.ReadAsync(buffer, ct)) > 0)
        {
            for (int i = 0; i < count; i++)
            {
                byte current = buffer[i];
                if (!inside)
                {
                    if (previous == 0xff && current == 0xd8)
                    { jpeg.SetLength(0); jpeg.WriteByte(0xff); jpeg.WriteByte(current); inside = true; }
                }
                else
                {
                    jpeg.WriteByte(current);
                    if (jpeg.Length > MaximumJpegBytes) throw new IOException("FFmpeg MJPEG frame exceeds the size limit");
                    if (previous == 0xff && current == 0xd9)
                    { publish(jpeg.ToArray()); inside = false; jpeg.SetLength(0); }
                }
                previous = current;
            }
        }
    }

    private Task ReadMjpeg(Stream output, long version, CancellationToken ct) => ReadJpegs(output, jpeg =>
    {
        Action<byte[]>[] callbacks;
        lock (state)
        {
            if (version != generation || !mjpegActive || stop.IsCancellationRequested) return;
            cachedJpeg = jpeg;
            firstLiveFrame.TrySetResult();
            callbacks = subscribers.ToArray();
        }
        foreach (var callback in callbacks) { try { callback(jpeg); } catch { } }
    }, ct);

    private async Task StopPipe()
    {
        Pipe pipe = activePipe;
        activePipe = null;
        if (pipe == null) return;
        FFmpegResolver.Kill(pipe.Process);
        try { await Task.WhenAll(pipe.Output, pipe.Errors).WaitAsync(TimeSpan.FromSeconds(2)); }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or OperationCanceledException or TimeoutException) { }
        finally
        {
            pipe.Process.Dispose();
            Volatile.Write(ref mjpegProcessId, 0);
        }
    }

    public IDisposable Subscribe(Action<byte[]> callback)
    {
        ArgumentNullException.ThrowIfNull(callback);
        lock (state)
        {
            ObjectDisposedException.ThrowIf(disposed != 0, this);
            CancelIdleTimer();
            subscribers.Add(callback);
            SetMjpegActive(true);
        }
        return new Subscription(() => Unsubscribe(callback));
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0) return;
        lock (state)
        {
            CancelIdleTimer();
            subscribers.Clear();
            SetMjpegActive(false);
        }
        stop.Cancel();
        queue.Writer.TryComplete();
        worker.GetAwaiter().GetResult();
        generationStop.Dispose();
    }

    private sealed class Subscription(Action dispose) : IDisposable
    {
        private Action release = dispose;
        public void Dispose() => Interlocked.Exchange(ref release, null)?.Invoke();
    }
}
