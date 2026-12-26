namespace V380Decoder.src
{
    internal sealed class ReconnectBackoff
    {
        // Preserve the conservative threshold and retry schedule from PR #21.
        internal const int HealthyFrameCount = 100;
        private int failures;

        internal int NextDelayMilliseconds(int validMediaFrames)
        {
            if (validMediaFrames >= HealthyFrameCount)
            {
                failures = 0;
                return 1000;
            }

            // 2, 4, 8, 16, 30, 30... seconds. Saturate the counter as well.
            failures = Math.Min(5, failures + 1);
            return Math.Min(30000, 1000 << failures);
        }
    }
}
