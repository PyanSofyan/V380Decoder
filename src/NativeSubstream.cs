namespace V380Decoder.src;

// Each generation owns its own camera connection and RTSP media engine.
// Demand is shared by RTSP sessions, ONVIF probing and snapshot requests.
internal sealed class NativeSubstream : IDisposable
{
    private readonly object gate = new();
    private readonly RtspServer main;
    private readonly Func<V380Client> createClient;
    private readonly TimeSpan probeTimeout, retryDelay;
    private readonly Func<bool> shouldProbe;
    private Generation current;
    private Task previous = Task.CompletedTask;
    private VideoStreamInfo cached;
    private long retryAfter, cachedUntil;
    private bool disposed;

    private sealed class Generation(RtspServer server)
    {
        internal readonly RtspServer Server = server;
        internal readonly CancellationTokenSource Stop = new();
        internal Task Worker;
        internal V380Client Client;
        internal int Demand;
    }

    internal NativeSubstream(RtspServer main, Func<V380Client> createClient, Func<bool> shouldProbe = null,
        TimeSpan? probeTimeout = null, TimeSpan? retryDelay = null)
    {
        this.main = main;
        this.createClient = createClient;
        this.probeTimeout = probeTimeout ?? TimeSpan.FromSeconds(8);
        this.retryDelay = retryDelay ?? TimeSpan.FromSeconds(15);
        this.shouldProbe = shouldProbe ?? (() => true);
    }

    internal static bool IsLowerResolution(VideoStreamInfo hd, VideoStreamInfo sd) =>
        hd?.Known == true && sd?.Known == true && sd.Width > 0 && sd.Height > 0 &&
        sd.Width <= hd.Width && sd.Height <= hd.Height &&
        (long)sd.Width * sd.Height < (long)hd.Width * hd.Height;

    private bool Allowed(VideoStreamInfo info) => IsLowerResolution(main.LastConfirmedVideoInfo, info);

    internal sealed class Lease : IDisposable
    {
        private Action release;
        internal RtspServer Server { get; }
        internal Lease(RtspServer server, Action release) { Server = server; this.release = release; }
        public void Dispose() => Interlocked.Exchange(ref release, null)?.Invoke();
    }

    private Lease Acquire()
    {
        lock (gate)
        {
            if (disposed || !shouldProbe() || Environment.TickCount64 < retryAfter) return null;
            if (current == null)
            {
                var generation = new Generation(main.CreateSubMediaServer(Allowed, probeTimeout));
                current = generation;
                Task before = previous;
                generation.Worker = Task.Run(async () =>
                {
                    // Cancellation of a prior generation must finish before
                    // another authentication attempt starts.
                    await before.ConfigureAwait(false);
                    try
                    {
                        if (generation.Stop.IsCancellationRequested) return;
                        using var client = createClient();
                        lock (gate) generation.Client = client;
                        client.RunConnectionLoop(generation.Server, generation.Stop.Token);
                    }
                    catch (OperationCanceledException) when (generation.Stop.IsCancellationRequested) { }
                    catch (Exception ex) { Console.Error.WriteLine($"[SD] Connection ended: {ex.GetType().Name}"); }
                    finally
                    {
                        lock (gate) generation.Client = null;
                        generation.Server.Dispose();
                    }
                });
            }
            var g = current;
            g.Demand++;
            return new Lease(g.Server, () => Release(g));
        }
    }

    private void Release(Generation g)
    {
        lock (gate)
        {
            if (--g.Demand != 0 || !ReferenceEquals(current, g)) return;

            current = null;
            g.Stop.Cancel();
            previous = g.Worker.ContinueWith(_ => g.Stop.Dispose(), TaskScheduler.Default);
        }
    }

    internal VideoStreamInfo CachedInfo
    {
        get
        {
            lock (gate)
            {
                long now = Environment.TickCount64;
                if (disposed || !shouldProbe() || now < retryAfter) return null;
                // Prefer current, confirmed media over a bounded observation cache.
                var info = current != null ? current.Server.ConfirmedVideoInfo :
                    now < cachedUntil ? cached : null;
                return Allowed(info) ? info : null;
            }
        }
    }

    // All consumers use the same source decision. Never hand a native lease
    // to a client before the camera has provided independently verified SD.
    internal async Task<Lease> AcquireNativeAsync(CancellationToken cancellation = default)
    {
        cancellation.ThrowIfCancellationRequested();
        var lease = Acquire();
        if (lease == null) return null;
        bool retained = false;
        try
        {
            long start = Environment.TickCount64;
            while (true)
            {
                cancellation.ThrowIfCancellationRequested();
                if (!shouldProbe()) return null;
                var info = lease.Server.ConfirmedVideoInfo;
                if (Allowed(info))
                {
                    lock (gate)
                    {
                        if (disposed) return null;
                        cached = info;
                        cachedUntil = Environment.TickCount64 + 60000;
                        retryAfter = 0;
                    }
                    retained = true;
                    return lease;
                }
                // Once both formats are known, an ignored SD request is a
                // definitive failure; no need to wait out the probe timeout.
                if ((info?.Known == true && main.LastConfirmedVideoInfo?.Known == true) ||
                    Environment.TickCount64 - start >= probeTimeout.TotalMilliseconds) break;
                await Task.Delay(50, cancellation).ConfigureAwait(false);
            }
            lock (gate)
            {
                cached = null;
                retryAfter = Environment.TickCount64 + (long)retryDelay.TotalMilliseconds;
            }
            return null;
        }
        finally
        {
            if (!retained) lease.Dispose();
        }
    }

    internal async Task<VideoStreamInfo> ProbeAsync(CancellationToken cancellation)
    {
        var known = CachedInfo;
        if (known != null) return known;
        using var lease = await AcquireNativeAsync(cancellation).ConfigureAwait(false);
        return lease?.Server.ConfirmedVideoInfo;
    }

    internal async Task<(bool HasNative, byte[] Jpeg)> SnapshotAsync(CancellationToken cancellation)
    {
        using var lease = await AcquireNativeAsync(cancellation).ConfigureAwait(false);
        if (lease == null) return (false, null);
        V380Client client;
        lock (gate) client = current?.Server == lease.Server ? current.Client : null;
        // A decoding failure is not evidence that the native stream is absent.
        return (true, client == null ? null : await client.snapshotManager.GetSnapshotAsync(cancellation: cancellation));
    }

    public void Dispose()
    {
        Task stopped;
        lock (gate)
        {
            if (disposed) return;
            disposed = true;
            if (current is { } g)
            {
                current = null;
                g.Stop.Cancel();
                previous = g.Worker.ContinueWith(_ => g.Stop.Dispose(), TaskScheduler.Default);
            }
            stopped = previous;
        }
        stopped.GetAwaiter().GetResult();
    }
}
