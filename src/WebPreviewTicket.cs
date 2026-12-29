using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace V380Decoder.src;

// Short-lived proof that a client requested the control panel. This is not
// authentication: the normal HTTP auth filter still protects every request.
internal sealed class WebPreviewTicket(TimeProvider timeProvider = null)
{
    private readonly byte[] key = RandomNumberGenerator.GetBytes(32);
    private readonly TimeProvider clock = timeProvider ?? TimeProvider.System;
    private static readonly TimeSpan Validity = TimeSpan.FromMinutes(2);

    internal string Issue()
    {
        string expires = (clock.GetUtcNow() + Validity).ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);
        return expires + "." + Convert.ToHexString(Sign(expires));
    }

    internal bool Validate(string ticket)
    {
        if (string.IsNullOrEmpty(ticket) || ticket.Length > 85) return false;
        int separator = ticket.IndexOf('.');
        if (separator <= 0 || ticket.Length - separator - 1 != 64) return false;
        string expires = ticket[..separator];
        if (!long.TryParse(expires, NumberStyles.None, CultureInfo.InvariantCulture, out long expiry)
            || expiry <= clock.GetUtcNow().ToUnixTimeSeconds()) return false;
        try
        {
            return CryptographicOperations.FixedTimeEquals(Sign(expires), Convert.FromHexString(ticket[(separator + 1)..]));
        }
        catch (FormatException) { return false; }
    }

    private byte[] Sign(string expires) => HMACSHA256.HashData(key, Encoding.ASCII.GetBytes(expires));
}
