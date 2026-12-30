using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Threading.Channels;

namespace V380Decoder.src;

// One bounded, streaming decoder per uninterrupted AAC layout. No process or
// pipe I/O runs on the network receive loop. An overflow ends this generation
// instead of letting stale audio accumulate indefinitely.
internal sealed class AacPcmDecoder
{
    internal const int PcmFrameBytes = 1024 * 2;
    private const int MaxPendingUnits = 16;
    private int pendingUnits;
    private readonly record struct Batch(byte[] Data, int Units, long ReceivedAt);
    private readonly ConcurrentQueue<long> pendingTimes = new();
    private readonly Channel<Batch> queue = Channel.CreateBounded<Batch>(new BoundedChannelOptions(MaxPendingUnits)
    {
        SingleReader = true, SingleWriter = true, FullMode = BoundedChannelFullMode.Wait
    });
    private readonly CancellationTokenSource stop = new();
    private readonly object lifecycle = new();
    private bool finished;
    internal Task Completion { get; }

    internal AacPcmDecoder(Action<byte[]> publish, string path = null)
        : this((pcm, _) => publish(pcm), path) { }

    internal AacPcmDecoder(Action<byte[], long> publish, string path = null)
    {
        Completion = Task.Run(() => RunAsync(publish, path));
    }

    internal bool TryWrite(byte[] data, long? receivedAt = null)
    {
        if (Completion.IsCompleted) return false;
        int units = AacPayloadDecoder.CountAdts(data);
        if (units == 0) return false;
        // Bound both the channel and all access units already in OS/FFmpeg
        // buffers; at 8 kHz the maximum outstanding audio is ~2 seconds.
        if (Interlocked.Add(ref pendingUnits, units) <= MaxPendingUnits && queue.Writer.TryWrite(new Batch(data, units, receivedAt ?? Stopwatch.GetTimestamp())))
            return true;
        Interlocked.Add(ref pendingUnits, -units);
        return false;
    }

    internal void Stop()
    {
        lock (lifecycle)
        {
            if (finished) return;
            queue.Writer.TryComplete();
            stop.Cancel();
        }
    }

    internal static string[] Arguments =>
    [
        "-hide_banner", "-loglevel", "error", "-xerror", "-probesize", "32",
        "-analyzeduration", "0", "-f", "aac", "-i", "pipe:0",
        "-map", "0:a:0", "-vn", "-sn", "-dn", "-ac", "1", "-ar", "8000",
        "-c:a", "pcm_s16le", "-flush_packets", "1", "-f", "s16le", "pipe:1"
    ];

    private async Task RunAsync(Action<byte[], long> publish, string path)
    {
        Process process = null;
        Task[] tasks = [];
        CancellationToken ct = stop.Token;
        try
        {
            if (path == null)
            {
                var installation = FFmpegResolver.Current;
                if (installation?.AacAudio != true) return;
                path = installation.Path;
            }
            ct.ThrowIfCancellationRequested();
            process = Process.Start(FFmpegResolver.StartInfo(path, Arguments));
            if (process == null) return;
            tasks = [
                WriteAsync(process.StandardInput.BaseStream, ct),
                ReadAsync(process.StandardOutput.BaseStream, publish, ct),
                process.StandardError.BaseStream.CopyToAsync(Stream.Null, ct),
                process.WaitForExitAsync(ct)
            ];
            await Task.WhenAny(tasks).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or
            System.ComponentModel.Win32Exception or OperationCanceledException or UnauthorizedAccessException)
        { }
        finally
        {
            queue.Writer.TryComplete();
            lock (lifecycle) stop.Cancel();
            if (process != null)
            {
                FFmpegResolver.Kill(process);
                try { await Task.WhenAll(tasks).ConfigureAwait(false); }
                catch (Exception ex) when (ex is IOException or InvalidOperationException or OperationCanceledException)
                { }
                process.Dispose();
            }
            lock (lifecycle)
            {
                finished = true;
                stop.Dispose();
            }
        }
    }

    private async Task WriteAsync(Stream stream, CancellationToken ct)
    {
        await foreach (Batch batch in queue.Reader.ReadAllAsync(ct))
        {
            // Enqueue one end-of-AU time before FFmpeg can produce its PCM.
            // The AAC-LC decoder emits 1024 samples per validated ADTS AU.
            for (int i = 0; i < batch.Units; i++)
                pendingTimes.Enqueue(batch.ReceivedAt - (batch.Units - i - 1L) * 1024 * Stopwatch.Frequency / 8000);
            await stream.WriteAsync(batch.Data, ct).ConfigureAwait(false);
            await stream.FlushAsync(ct).ConfigureAwait(false);
        }
    }

    private async Task ReadAsync(Stream stream, Action<byte[], long> publish, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            byte[] pcm = new byte[PcmFrameBytes];
            await stream.ReadExactlyAsync(pcm, ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            if (!pendingTimes.TryDequeue(out long receivedAt)) throw new IOException("Unexpected AAC decoder output");
            publish(pcm, receivedAt);
            Interlocked.Decrement(ref pendingUnits);
        }
    }

    internal static byte[] ConvertPcm(byte[] pcm, AudioOutputFormat format)
    {
        if ((pcm.Length & 1) != 0) throw new ArgumentException("Incomplete PCM sample.");
        if (format == AudioOutputFormat.Pcm) return pcm;
        if (format is AudioOutputFormat.Native or AudioOutputFormat.Aac) throw new ArgumentException("Native AAC is ADTS, not PCM.");
        var result = new byte[format == AudioOutputFormat.L16 ? pcm.Length : pcm.Length / 2];
        for (int i = 0; i < pcm.Length / 2; i++)
        {
            short sample = BinaryPrimitives.ReadInt16LittleEndian(pcm.AsSpan(i * 2));
            if (format == AudioOutputFormat.L16)
                BinaryPrimitives.WriteInt16BigEndian(result.AsSpan(i * 2), sample);
            else result[i] = format == AudioOutputFormat.Pcmu
                ? ImaAdpcm.EncodeMulaw(sample) : ImaAdpcm.EncodeAlaw(sample);
        }
        return result;
    }
}
