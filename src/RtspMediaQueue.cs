namespace V380Decoder.src;

// A single-consumer FIFO of complete access units/audio frames. Producers never
// wait for the consumer or perform network I/O. Payloads are shared by reference
// between subscribers: callers must not modify a frame after publishing it.
internal sealed class RtspMediaQueue
{
    internal const int MaxFrames = 64;
    internal const int MaxBytes = 32 * 1024 * 1024;
    private readonly object gate = new();
    private readonly Queue<(FrameData Frame, bool Video)> pending = new();
    private int bytes;
    private volatile bool stopped;
    private volatile bool overflowed;

    internal bool Stopped => stopped;
    internal bool Overflowed => overflowed;

    internal bool TryEnqueue(FrameData frame, bool video)
    {
        if (frame?.Payload == null || frame.Payload.Length == 0) return false;
        lock (gate)
        {
            if (stopped) return false;
            if (pending.Count >= MaxFrames || frame.Payload.Length > MaxBytes - bytes)
            {
                // Dropping arbitrary predictive video would corrupt decoding;
                // terminate only this subscriber and let it reconnect instead.
                overflowed = true;
                StopLocked();
                return false;
            }
            pending.Enqueue((frame, video));
            bytes += frame.Payload.Length;
            Monitor.Pulse(gate);
            return true;
        }
    }

    internal bool TryTake(out (FrameData Frame, bool Video) item)
    {
        lock (gate)
        {
            while (!stopped && pending.Count == 0) Monitor.Wait(gate);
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

    internal void Stop()
    {
        lock (gate) StopLocked();
    }

    private void StopLocked()
    {
        stopped = true;
        pending.Clear();
        bytes = 0;
        Monitor.PulseAll(gate);
    }
}
