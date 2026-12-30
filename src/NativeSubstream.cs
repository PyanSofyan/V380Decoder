namespace V380Decoder.src;

// Each generation owns its own camera connection and RTSP media engine.
// Demand is shared by RTSP sessions, ONVIF probing and snapshot requests.
internal sealed class NativeSubstream : IDisposable
{
    private readonly object gate = new();
    private readonly RtspServer main;
    private readonly Func<V380Client> createClient;
    private readonly TimeSpan probeTimeout;
    private Generation current;
    private Task previous = Task.CompletedTask;
    private VideoStreamInfo cached;
    private long retryAfter;
    private bool disposed;

    private sealed class Generation(RtspServer server)
    {
        internal readonly RtspServer Server = server;
        internal readonly CancellationTokenSource Stop = new();
        internal Task Worker;
        internal V380Client Client;
        internal int Demand;
    }

    internal NativeSubstream(RtspServer main, Func<V380Client> createClient, TimeSpan? probeTimeout = null)
    {
        this.main = main;
        this.createClient = createClient;
        this.probeTimeout = probeTimeout ?? TimeSpan.FromSeconds(8);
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

    internal Lease Acquire()
    {
        lock (gate)
        {
            if (disposed) throw new IOException("Native SD source is closed");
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
            var info = g.Server.LastConfirmedVideoInfo;
            if (Allowed(info)) cached = info;
            else if (info != null) cached = null;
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
                // Never advertise a stale resolution after a different format
                // was observed on the current connection.
                var info = current?.Server.LastConfirmedVideoInfo ?? cached;
                return Allowed(info) ? info : null;
            }
        }
    }

    internal async Task<VideoStreamInfo> ProbeAsync(CancellationToken cancellation)
    {
        var known = CachedInfo;
        if (known != null) return known;
        lock (gate)
            if (disposed || Environment.TickCount64 < retryAfter) return null;
        using var lease = Acquire();
        long start = Environment.TickCount64;
        try
        {
            while (Environment.TickCount64 - start < probeTimeout.TotalMilliseconds)
            {
                var info = lease.Server.ConfirmedVideoInfo;
                if (info != null) return Allowed(info) ? info : null;
                await Task.Delay(50, cancellation);
            }
            return null;
        }
        finally
        {
            if (lease.Server.ConfirmedVideoInfo is not { } info || !Allowed(info))
                lock (gate) retryAfter = Environment.TickCount64 + 15000;
        }
    }

    internal async Task<byte[]> SnapshotAsync(CancellationToken cancellation)
    {
        using var lease = Acquire();
        long start = Environment.TickCount64;
        while (Environment.TickCount64 - start < probeTimeout.TotalMilliseconds)
        {
            V380Client client;
            lock (gate) client = current?.Client;
            var info = lease.Server.ConfirmedVideoInfo;
            if (info != null)
            {
                if (!Allowed(info)) return null;
                if (client != null) return await client.snapshotManager.GetSnapshotAsync(cancellation: cancellation);
            }
            await Task.Delay(50, cancellation);
        }
        return null;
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
