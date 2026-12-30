using System.Buffers.Binary;

namespace V380Decoder.src;

// One bounded feedback state per negotiated unicast RTP track. No client data
// is used to change the upstream camera, bitrate or the RTP media queue.
internal sealed class RtcpReceiverFeedback
{
    internal const int FreshnessMs = 30000;
    private const int MaxDatagramBytes = 65535;
    private readonly object gate = new();
    private readonly (uint Lsr, long SentAt)[] sentReports = new (uint, long)[8];
    private int nextReport, reportCount;
    private Snapshot? latest;
    private uint? receiverSsrc;
    private volatile bool ended;

    internal readonly record struct Snapshot(uint Sender, byte FractionLost, int CumulativeLost,
        uint HighestSequence, uint Jitter, uint LastSenderReport, uint DelaySinceReport,
        double RttMs, long ReceivedAt);

    internal bool Ended => ended;
    internal Snapshot? Recent(long now)
    {
        lock (gate)
            return latest is { } s && now >= s.ReceivedAt && now - s.ReceivedAt <= FreshnessMs ? s : null;
    }

    internal void Reset()
    {
        lock (gate)
        {
            latest = null;
            receiverSsrc = null;
            ended = false;
            nextReport = reportCount = 0;
            Array.Clear(sentReports);
        }
    }

    internal void SenderReportSent(ulong ntp, long now)
    {
        lock (gate)
        {
            sentReports[nextReport] = (unchecked((uint)(ntp >> 16)), now);
            nextReport = (nextReport + 1) % sentReports.Length;
            reportCount = Math.Min(reportCount + 1, sentReports.Length);
        }
    }

    private double Rtt(uint lsr, uint dlsr, long now)
    {
        if (lsr == 0) return -1;
        for (int i = 1; i <= reportCount; i++)
        {
            var sent = sentReports[(nextReport - i + sentReports.Length) % sentReports.Length];
            if (sent.Lsr != lsr) continue;
            double elapsed = now - sent.SentAt;
            double rtt = elapsed - dlsr * (1000.0 / 65536);
            return elapsed >= 0 && elapsed <= FreshnessMs && rtt >= 0 ? rtt : -1;
        }
        return -1;
    }

    private static uint U32(ReadOnlySpan<byte> p) => BinaryPrimitives.ReadUInt32BigEndian(p);

    // Check an entire compound packet before changing state. Allow stand-alone
    // RR/BYE for interoperability; ignore unknown RTCP types and other SSRCs.
    // No attacker-controlled arrays or unbounded receiver maps.
    internal bool Receive(ReadOnlySpan<byte> packet, uint localSsrc, long now)
    {
        if (packet.Length < 4 || packet.Length > MaxDatagramBytes || packet.Length % 4 != 0)
            return false;
        int offset = 0;
        while (offset < packet.Length)
        {
            var p = packet[offset..];
            if (p.Length < 4 || (p[0] >> 6) != 2 || p[1] is < 192 or > 223) return false;
            int length = (BinaryPrimitives.ReadUInt16BigEndian(p[2..]) + 1) * 4;
            if (length > p.Length) return false;
            int count = p[0] & 31, logical = length;
            if ((p[0] & 0x20) != 0)
            {
                if (length != p.Length || p[length - 1] == 0 || p[length - 1] > length - 4) return false;
                logical -= p[length - 1];
            }
            if (p[1] == 201 && logical < 8 + count * 24 ||
                p[1] == 200 && logical < 28 + count * 24 ||
                p[1] == 203 && (count == 0 || logical < 4 + count * 4)) return false;
            if (p[1] == 203 && logical > 4 + count * 4)
            {
                int reason = 4 + count * 4;
                if (p[reason] > logical - reason - 1) return false;
            }
            offset += length;
        }

        lock (gate)
        {
            if (ended) return true;
            offset = 0;
            while (offset < packet.Length)
            {
                var p = packet[offset..];
                int length = (BinaryPrimitives.ReadUInt16BigEndian(p[2..]) + 1) * 4;
                int count = p[0] & 31;
                if (p[1] is 200 or 201)
                {
                    uint sender = U32(p[4..]);
                    int start = p[1] == 201 ? 8 : 28;
                    if (sender != localSsrc)
                    {
                        for (int i = 0; i < count; i++)
                        {
                            var block = p[(start + i * 24)..];
                            if (U32(block) != localSsrc) continue;
                            int lost = (block[5] << 16) | (block[6] << 8) | block[7];
                            if ((lost & 0x800000) != 0) lost |= unchecked((int)0xff000000);
                            uint lsr = U32(block[16..]), dlsr = U32(block[20..]);
                            receiverSsrc = sender;
                            latest = new(sender, block[4], lost, U32(block[8..]), U32(block[12..]),
                                lsr, dlsr, Rtt(lsr, dlsr, now), now);
                            break;
                        }
                    }
                }
                else if (p[1] == 203 && receiverSsrc is uint receiver)
                {
                    for (int i = 0; i < count; i++)
                        if (U32(p[(4 + i * 4)..]) == receiver)
                        {
                            // Only a receiver that identified this track in a
                            // valid report can end it. RTSP can re-SETUP it.
                            latest = null;
                            ended = true;
                            return true;
                        }
                }
                offset += length;
            }
        }
        return true;
    }
}

internal readonly record struct RtcpFeedbackMetrics(int Tracks, double LossPercent, double JitterMs, double RttMs)
{
    internal static RtcpFeedbackMetrics Empty => new(0, -1, -1, -1);
    internal RtcpFeedbackMetrics Add(RtcpReceiverFeedback.Snapshot? report, int rate)
    {
        if (report is not { } r) return this;
        return new(Tracks + 1, Math.Max(LossPercent, r.FractionLost * 100.0 / 256),
            Math.Max(JitterMs, r.Jitter * 1000.0 / rate), Math.Max(RttMs, r.RttMs));
    }
    internal RtcpFeedbackMetrics Merge(RtcpFeedbackMetrics other) => new(Tracks + other.Tracks,
        Math.Max(LossPercent, other.LossPercent), Math.Max(JitterMs, other.JitterMs), Math.Max(RttMs, other.RttMs));
}
