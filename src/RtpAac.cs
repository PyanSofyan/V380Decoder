using System.Buffers.Binary;

namespace V380Decoder.src;

// RFC 3640 AAC-hbr, without interleaving or AU aggregation in RTP.
// The input batches may contain multiple ADTS frames, but each raw AU starts
// its own timestamp and is fragmented only when required by the packet budget.
internal static class RtpAac
{
    internal const uint SamplesPerAccessUnit = 1024;
    internal const int MaxAccessUnitBytes = 8191;
    internal const int MaxPayloadBytes = 1200;
    private const int AuHeaderBytes = 4;
    internal readonly record struct Packet(byte[] Payload, bool Marker);

    internal static bool TrySplitAdts(ReadOnlySpan<byte> data, out byte[][] units)
    {
        units = [];
        int count = AacPayloadDecoder.CountAdts(data);
        if (count == 0) return false;
        var result = new byte[count][];
        for (int i = 0; i < count; i++)
        {
            if (!AacPayloadDecoder.TryReadAdtsHeader(data, out int header, out int size)) return false;
            result[i] = data.Slice(header, size - header).ToArray();
            data = data[size..];
        }
        units = result;
        return true;
    }

    internal static IEnumerable<Packet> Packetize(byte[] au)
    {
        if (au == null || au.Length is < 1 or > MaxAccessUnitBytes)
            throw new ArgumentException("Invalid AAC access unit size.");
        for (int offset = 0; offset < au.Length;)
        {
            int length = Math.Min(MaxPayloadBytes - AuHeaderBytes, au.Length - offset);
            var payload = new byte[AuHeaderBytes + length];
            // AU-headers-length is measured in bits. AU-size is the size of
            // the entire AU, including when only a fragment is in this packet.
            // AU-index=0 because there is no interleaving (RFC 3640 §3.2.1).
            BinaryPrimitives.WriteUInt16BigEndian(payload, 16);
            BinaryPrimitives.WriteUInt16BigEndian(payload.AsSpan(2), (ushort)(au.Length << 3));
            Buffer.BlockCopy(au, offset, payload, AuHeaderBytes, length);
            offset += length;
            yield return new Packet(payload, offset == au.Length);
        }
    }
}
