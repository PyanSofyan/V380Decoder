namespace V380Decoder.src;

// Numeric timing observations only, owned by the experimental camera clock.
// No audio payloads, scheduling, resampling or additional playout delay.
internal sealed class RtspAudioCadenceWindow
{
    internal const int Capacity = 32;

    private readonly long[] errors = new long[Capacity];
    private readonly long maxSurplusTicks;
    private int next;
    private int count;

    // Signed decoded duration minus source elapsed time, in TimeSpan ticks.
    // A negative balance can compensate a later burst only until it ages out.
    internal long BalanceTicks { get; private set; }
    internal bool IsFull => count == Capacity;

    // A second balance retains small sustained errors that would otherwise
    // be hidden forever by a short window. Long gaps may supply only bounded
    // compensation, not unlimited credit across the lifetime of the clock.
    internal long SustainedBalanceTicks { get; private set; }

    internal RtspAudioCadenceWindow(long maxSurplusTicks) =>
        this.maxSurplusTicks = maxSurplusTicks;

    internal long Add(long duration, long sourceDelta)
    {
        if (IsFull)
            BalanceTicks -= errors[next];
        else
            count++;

        long error = duration - sourceDelta;
        errors[next] = error;
        BalanceTicks += error;
        SustainedBalanceTicks = Math.Max(-maxSurplusTicks, SustainedBalanceTicks + error);
        next = (next + 1) % Capacity;
        return BalanceTicks;
    }

    internal void Clear()
    {
        next = count = 0;
        BalanceTicks = SustainedBalanceTicks = 0;
    }
}
