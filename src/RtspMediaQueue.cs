namespace V380Decoder.src;

// A single-consumer FIFO of complete access units/audio frames. Producers never
// wait for the consumer or perform network I/O. Payloads are shared by reference
// between subscribers: callers must not modify a frame after publishing it.
internal sealed class RtspMediaQueue
{
    internal const int MaxFrames = 64;
    internal const int MaxBytes = 32 * 1024 * 1024;

    internal readonly record struct Item(FrameData Frame, bool Video, uint Timestamp);

    private readonly object gate = new();
    private readonly Queue<Item> pending = new();
    private int bytes;
    private volatile bool stopped;
    private long droppedVideo, droppedAudio;

    internal bool Stopped => stopped;

    internal (long Video, long Audio) DropCounts
    {
        get { lock (gate) return (droppedVideo, droppedAudio); }
    }

    internal bool TryEnqueue(FrameData frame, bool video, uint timestamp)
    {
        if (frame?.Payload == null || frame.Payload.Length == 0) return false;
        lock (gate)
        {
            if (stopped) return false;

            // An unqueueable frame must not evict otherwise usable media.
            if (frame.Payload.Length > MaxBytes)
            {
                CountDrop(video);
                return false;
            }

            // Prefer current footage to a growing delay. Drop oldest complete
            // queued units, never the item currently being packetized. Resume
            // immediately with the remaining media, even predictive frames.
            while (pending.Count >= MaxFrames || frame.Payload.Length > MaxBytes - bytes)
            {
                var old = pending.Dequeue();
                bytes -= old.Frame.Payload.Length;
                CountDrop(old.Video);
            }

            pending.Enqueue(new Item(frame, video, timestamp));
            bytes += frame.Payload.Length;
            Monitor.Pulse(gate);
            return true;
        }
    }

    // Source timestamps are assigned before fan-out, including skipped frames.
    internal void SkipVideo()
    {
        lock (gate)
        {
            if (!stopped) droppedVideo++;
        }
    }

    internal bool TryTake(out Item item) => TryTake(out item, Timeout.Infinite);

    // Timeouts let the existing isolated sender service RTCP even during a
    // media gap. No new socket-writing threads and no producer-side I/O.
    internal bool TryTake(out Item item, int timeoutMs)
    {
        lock (gate)
        {
            while (!stopped && pending.Count == 0)
            {
                if (!Monitor.Wait(gate, timeoutMs))
                {
                    item = default;
                    return false;
                }
            }
            if (stopped)
            {
                item = default;
                return false;
            }
            item = pending.Dequeue();
            bytes -= item.Frame.Payload.Length;
            return true;
        }
    }

    private void CountDrop(bool video)
    {
        if (video) droppedVideo++;
        else droppedAudio++;
    }

    internal void Stop()
    {
        lock (gate)
        {
            stopped = true;
            pending.Clear();
            bytes = 0;
            Monitor.PulseAll(gate);
        }
    }
}
