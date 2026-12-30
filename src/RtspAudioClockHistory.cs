using System.Globalization;
using System.Text;

namespace V380Decoder.src;

// Fixed-size diagnostic ring, owned by the opt-in camera clock and used
// under the existing media clock lock. No media payloads, per-block heap
// allocations, timers or buffering of the actual RTSP stream.
internal sealed class RtspAudioClockHistory
{
    internal const int Capacity = 32;

    private readonly record struct Observation(uint Samples, long DurationTicks,
        long? SourceDeltaTicks, long? ReceiptDeltaTicks, long LeadBeforeTicks,
        long? LeadAfterTicks, bool WasActive, CameraClockReason Reason);

    private readonly Observation[] entries = new Observation[Capacity];
    private int next;
    private ulong? previousSourceMs;
    private long? previousReceipt;
    internal int Count { get; private set; }

    internal void Clear()
    {
        next = Count = 0;
        previousSourceMs = null;
        previousReceipt = null;
    }

    // Deltas describe adjacent observed audio blocks, independently of
    // validator resets. An unknown or out-of-range timestamp is not guessed.
    internal void Add(ulong? sourceMs, long receipt, uint samples, long duration,
        long leadBefore, long? leadAfter, bool wasActive, CameraClockReason reason)
    {
        if (sourceMs is 0) sourceMs = null;
        long? sourceDelta = null;
        if (sourceMs.HasValue && previousSourceMs.HasValue)
        {
            ulong current = sourceMs.Value, previous = previousSourceMs.Value;
            ulong magnitude = current >= previous ? current - previous : previous - current;
            if (magnitude <= RtspCameraClock.MaxRelativeMs)
            {
                long ticks = (long)magnitude * TimeSpan.TicksPerMillisecond;
                sourceDelta = current >= previous ? ticks : -ticks;
            }
        }

        long? receiptDelta = previousReceipt.HasValue ? receipt - previousReceipt.Value : null;
        previousSourceMs = sourceMs;
        previousReceipt = receipt;
        entries[next] = new(samples, duration, sourceDelta, receiptDelta,
            leadBefore, leadAfter, wasActive, reason);
        next = (next + 1) % Capacity;
        if (Count < Capacity) Count++;
    }

    private static string FormatMs(long? ticks) => ticks.HasValue
        ? ((double)ticks.Value / TimeSpan.TicksPerMillisecond).ToString("0.###", CultureInfo.InvariantCulture)
        : "na";

    // Format only when a validation-loss or rate-limited trial message is
    // actually emitted. The rows are chronological, oldest to newest.
    internal string Describe()
    {
        var text = new StringBuilder("count=");
        text.Append(Count.ToString(CultureInfo.InvariantCulture));
        text.Append(" columns=samples,duration_ms,source_delta_ms,receipt_delta_ms,lead_before_ms,lead_after_ms,mode_before,result history=");
        int start = (next + Capacity - Count) % Capacity;
        for (int i = 0; i < Count; i++)
        {
            if (i != 0) text.Append(';');
            var item = entries[(start + i) % Capacity];
            text.Append(item.Samples.ToString(CultureInfo.InvariantCulture)).Append(',')
                .Append(FormatMs(item.DurationTicks)).Append(',')
                .Append(FormatMs(item.SourceDeltaTicks)).Append(',')
                .Append(FormatMs(item.ReceiptDeltaTicks)).Append(',')
                .Append(FormatMs(item.LeadBeforeTicks)).Append(',')
                .Append(FormatMs(item.LeadAfterTicks)).Append(',')
                .Append(item.WasActive ? "camera" : "receipt").Append(',')
                .Append(item.Reason.ToString());
        }
        return text.ToString();
    }
}
