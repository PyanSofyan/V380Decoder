using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;

namespace V380Decoder.src;

// Per-server cache, bounded in size and measured using a monotonic clock.
// Only successfully validated credentials may consume an entry.
internal sealed class AuthenticationReplayCache
{
    internal const int MaximumEntries = 8192;
    private readonly object gate = new();
    private readonly Dictionary<string, long> expires = new();
    private readonly Queue<(string Key, long Expires)> order = new();

    internal bool TryUse(string value, TimeSpan lifetime)
    {
        string key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
        lock (gate)
        {
            long now = Stopwatch.GetTimestamp();
            while (order.TryPeek(out var old) && old.Expires <= now)
            {
                order.Dequeue();
                expires.Remove(old.Key);
            }
            if (expires.ContainsKey(key) || expires.Count >= MaximumEntries) return false;
            long deadline = now + (long)(lifetime.TotalSeconds * Stopwatch.Frequency);
            expires.Add(key, deadline);
            order.Enqueue((key, deadline));
            return true;
        }
    }
}
