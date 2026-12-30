using System.Buffers.Binary;
using System.Text;

namespace V380Decoder.src;

// RFC 3550 compound sender report + SDES CNAME (one source, no RR blocks).
// All tracks in a client's session share a CNAME, with independent SSRCs.
internal sealed class RtcpSenderReport
{
    private uint packets, octets;
    internal bool HasSent { get; private set; }

    internal void Record(int payloadBytes)
    {
        packets = unchecked(packets + 1);
        octets = unchecked(octets + (uint)payloadBytes);
        HasSent = true;
    }

    internal byte[] Build(uint ssrc, ulong ntp, uint rtp, string cname)
    {
        byte[] name = Encoding.UTF8.GetBytes(cname);
        if (name.Length is < 1 or > 255) throw new ArgumentException("Invalid RTCP CNAME", nameof(cname));
        int sdesLength = (4 + 4 + 2 + name.Length + 1 + 3) & ~3;
        byte[] packet = new byte[28 + sdesLength];
        packet[0] = 0x80; // version 2, no report blocks
        packet[1] = 200; // SR
        BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(2), 6);
        BinaryPrimitives.WriteUInt32BigEndian(packet.AsSpan(4), ssrc);
        BinaryPrimitives.WriteUInt64BigEndian(packet.AsSpan(8), ntp);
        BinaryPrimitives.WriteUInt32BigEndian(packet.AsSpan(16), rtp);
        BinaryPrimitives.WriteUInt32BigEndian(packet.AsSpan(20), packets);
        BinaryPrimitives.WriteUInt32BigEndian(packet.AsSpan(24), octets);

        packet[28] = 0x81; // version 2, one SDES chunk
        packet[29] = 202; // SDES
        BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(30), (ushort)(sdesLength / 4 - 1));
        BinaryPrimitives.WriteUInt32BigEndian(packet.AsSpan(32), ssrc);
        packet[36] = 1; // CNAME
        packet[37] = (byte)name.Length;
        name.CopyTo(packet, 38); // END and 32-bit alignment are already zero
        return packet;
    }
}
