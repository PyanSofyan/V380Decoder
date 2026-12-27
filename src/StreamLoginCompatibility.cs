namespace V380Decoder.src;

// One negotiation per outage and per V380Client connection loop. A healthy
// camera keeps the working format; two failed probes cannot cause oscillation.
internal sealed class StreamLoginCompatibility
{
    private enum State { Extended, ProbeLegacy, ExtendedExhausted, LegacyConfirmed }
    private State state;

    internal bool UseExtendedFlags => state is State.Extended or State.ExtendedExhausted;

    internal void ObserveAttempt(bool attemptedStream, bool receivedMedia, bool cancelled)
    {
        if (!attemptedStream) return; // unavailable camera / rejected authentication
        if (receivedMedia)
        {
            state = UseExtendedFlags ? State.Extended : State.LegacyConfirmed;
            return;
        }
        if (cancelled) return; // shutdown or deliberate quality change

        switch (state)
        {
            case State.Extended:
                state = State.ProbeLegacy;
                Console.Error.WriteLine("[STREAM] No usable media or failed login; trying legacy login flags on next connection");
                break;
            case State.ProbeLegacy:
                state = State.ExtendedExhausted;
                Console.Error.WriteLine("[STREAM] Legacy login flags did not help; resuming extended flags with reconnect backoff");
                break;
        }
    }
}
