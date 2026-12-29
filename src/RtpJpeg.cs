using System.Buffers.Binary;
using System.Security.Cryptography;

namespace V380Decoder.src;

// Strict RFC 2435 types 0/1 and 64/65. An otherwise valid JPEG may not be
// representable in RTP/JPEG: do not advertise it unless every omitted header
// field can be reconstructed by a standards-compliant receiver.
internal sealed class RtpJpeg
{
    internal const byte PayloadType = 26;
    internal const int MaxPayload = 1400;
    internal int ScanOffset { get; }
    internal int ScanLength { get; }
    internal byte Type { get; }
    internal byte WidthBlocks { get; }
    internal byte HeightBlocks { get; }
    internal ushort RestartInterval { get; }
    private readonly byte[] quantization;

    // SHA-256 fingerprints of the four standard JPEG Annex K.3 Huffman
    // table definitions (class/id, 16 counts, symbols), generated from an
    // ordinary non-optimized baseline JPEG. These are normative table data,
    // not vendor-specific encoding tables. Custom tables cannot be carried
    // by the fixed RFC 2435 types.
    private static readonly byte[][] standardHuffman =
    [
        Convert.FromHexString("9fb04cb1a8076318f33f273ffef967a9ea7291ecf3adeca79f643dfd300de425"),
        Convert.FromHexString("af48d4f608dfb682fd19ee479c66dad5342dfbed5b1d1807b95393162a8715d1"),
        Convert.FromHexString("f27ce9b718f91cd426885e6ce4a37d0ba4900db219f719eef29ecc1f7f4fd5f0"),
        Convert.FromHexString("8cf60aa835f8474bb590e73332bee9c246bec9ce1e368aa725674c096f3efd2c")
    ];

    private RtpJpeg(int offset, int length, byte type, int width, int height, ushort restart, byte[] tables)
    {
        ScanOffset = offset;
        ScanLength = length;
        Type = type;
        WidthBlocks = (byte)(width / 8);
        HeightBlocks = (byte)(height / 8);
        RestartInterval = restart;
        quantization = tables;
    }

    internal static bool TryParse(byte[] jpeg, out RtpJpeg image)
    {
        image = null;
        if (jpeg == null || jpeg.Length < 4 || jpeg.Length > JpegPayloadDecoder.MaximumBytes ||
            jpeg[0] != 0xff || jpeg[1] != 0xd8) return false;

        int pos = 2, width = 0, height = 0, quantMask = 0, huffmanMask = 0;
        byte type = 0;
        int yTable = 0, uTable = 0, vTable = 0;
        ushort restart = 0;
        byte[] tables = new byte[256];
        while (pos < jpeg.Length)
        {
            if (jpeg[pos++] != 0xff) return false;
            while (pos < jpeg.Length && jpeg[pos] == 0xff) pos++;
            if (pos + 2 >= jpeg.Length) return false;
            byte marker = jpeg[pos++];
            int length = BinaryPrimitives.ReadUInt16BigEndian(jpeg.AsSpan(pos, 2));
            if (length < 2 || length > jpeg.Length - pos) return false;
            ReadOnlySpan<byte> segment = jpeg.AsSpan(pos + 2, length - 2);
            pos += length;
            switch (marker)
            {
                case 0xc0:
                    if (width != 0 || segment.Length != 15 || segment[0] != 8 || segment[5] != 3)
                        return false;
                    height = BinaryPrimitives.ReadUInt16BigEndian(segment[1..3]);
                    width = BinaryPrimitives.ReadUInt16BigEndian(segment[3..5]);
                    if (width is < 8 or > 2040 || height is < 8 or > 2040 ||
                        width % 8 != 0 || height % 8 != 0) return false;
                    if (segment[6] != 1 || segment[7] is not (0x21 or 0x22) || segment[8] > 3 ||
                        segment[9] != 2 || segment[10] != 0x11 || segment[11] > 3 ||
                        segment[12] != 3 || segment[13] != 0x11 || segment[14] > 3) return false;
                    type = segment[7] == 0x21 ? (byte)0 : (byte)1;
                    yTable = segment[8];
                    uTable = segment[11];
                    vTable = segment[14];
                    break;
                case 0xdb:
                    // Only 8-bit quantization. Source IDs may be remapped without
                    // changing the coefficients (including shared matrices).
                    while (!segment.IsEmpty)
                    {
                        if (segment.Length < 65 || segment[0] > 3) return false;
                        int id = segment[0];
                        if ((quantMask & (1 << id)) != 0 || segment.Slice(1, 64).Contains((byte)0)) return false;
                        segment.Slice(1, 64).CopyTo(tables.AsSpan(id * 64, 64));
                        quantMask |= 1 << id;
                        segment = segment[65..];
                    }
                    break;
                case 0xc4:
                    while (!segment.IsEmpty)
                    {
                        if (segment.Length < 17 || (segment[0] & 0xee) != 0) return false;
                        int id = (segment[0] >> 4) * 2 + (segment[0] & 1);
                        int size = 17;
                        foreach (byte count in segment.Slice(1, 16)) size += count;
                        if (size > segment.Length || (huffmanMask & (1 << id)) != 0 ||
                            !SHA256.HashData(segment[..size]).AsSpan().SequenceEqual(standardHuffman[id])) return false;
                        huffmanMask |= 1 << id;
                        segment = segment[size..];
                    }
                    break;
                case 0xdd:
                    if (segment.Length != 2 || restart != 0) return false;
                    restart = BinaryPrimitives.ReadUInt16BigEndian(segment);
                    if (restart == 0) return false;
                    break;
                case 0xda:
                    int neededTables = (1 << yTable) | (1 << uTable) | (1 << vTable);
                    if (width == 0 || (quantMask & neededTables) != neededTables || huffmanMask != 15 ||
                        !tables.AsSpan(uTable * 64, 64).SequenceEqual(tables.AsSpan(vTable * 64, 64)) ||
                        !segment.SequenceEqual(new byte[] { 3, 1, 0, 2, 0x11, 3, 0x11, 0, 63, 0 })) return false;
                    int start = pos, expectedRestart = 0, restartCount = 0;
                    int mcuHeight = type == 0 ? 8 : 16;
                    int mcus = ((width + 15) / 16) * ((height + mcuHeight - 1) / mcuHeight);
                    int requiredRestarts = restart == 0 ? 0 : (mcus - 1) / restart;
                    bool entropy = false;
                    while (pos < jpeg.Length)
                    {
                        if (jpeg[pos++] != 0xff) { entropy = true; continue; }
                        int boundary = pos - 1;
                        if (pos >= jpeg.Length) return false;
                        byte code = jpeg[pos++];
                        if (code == 0) { entropy = true; continue; }
                        if (code == 0xd9)
                        {
                            if (!entropy || pos != jpeg.Length || boundary - start > 0xffffff || restartCount != requiredRestarts) return false;
                            byte[] transmittedTables = new byte[128];
                            tables.AsSpan(yTable * 64, 64).CopyTo(transmittedTables);
                            tables.AsSpan(uTable * 64, 64).CopyTo(transmittedTables.AsSpan(64));
                            image = new(start, boundary - start,
                                restart == 0 ? type : (byte)(type + 64), width, height, restart, transmittedTables);
                            return true;
                        }
                        if (restart == 0 || code != 0xd0 + expectedRestart || !entropy) return false;
                        if (++restartCount > requiredRestarts) return false;
                        expectedRestart = (expectedRestart + 1) & 7;
                        entropy = false;
                    }
                    return false;
                case 0xee:
                    // Adobe RGB / YCCK transforms cannot be represented as the
                    // YCbCr planes implied by the fixed RTP types.
                    if (segment.StartsWith("Adobe"u8) &&
                        (segment.Length < 12 || segment[11] != 1)) return false;
                    break;
                case >= 0xe0 and <= 0xef:
                case 0xfe:
                    break; // APP/COM information is not transported by RFC 2435
                default:
                    return false;
            }
        }
        return false;
    }

    // One callback per bounded fragment. All data offsets refer only to
    // the entropy scan; the receiver reconstructs JPEG headers and EOI.
    // Q=255 sends the current quantization tables with every frame.
    internal void Packetize(byte[] jpeg, Action<byte[], bool> send, int maxPayload = MaxPayload)
    {
        if (maxPayload <= 8 + 4 + 4 + quantization.Length || maxPayload > MaxPayload)
            throw new ArgumentOutOfRangeException(nameof(maxPayload));

        for (int offset = 0; offset < ScanLength;)
        {
            int header = 8 + (RestartInterval == 0 ? 0 : 4) + (offset == 0 ? 4 + quantization.Length : 0);
            int count = Math.Min(ScanLength - offset, maxPayload - header);
            // Keep stuffed FF/00 and restart marker bytes in the same RTP
            // packet; the receiver can still reassemble by byte offset.
            if (offset + count < ScanLength && jpeg[ScanOffset + offset + count - 1] == 0xff)
                count--;
            byte[] packet = new byte[header + count];
            packet[1] = (byte)(offset >> 16);
            packet[2] = (byte)(offset >> 8);
            packet[3] = (byte)offset;
            packet[4] = Type;
            packet[5] = 255;
            packet[6] = WidthBlocks;
            packet[7] = HeightBlocks;
            int extra = 8;
            if (RestartInterval != 0)
            {
                BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(extra), RestartInterval);
                // RFC 2435 sections 3.1.7 and 4.4: F=L=1 and count=0x3fff
                // indicate that the complete frame must be reassembled.
                BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(extra + 2), 0xffff);
                extra += 4;
            }
            if (offset == 0)
            {
                BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(extra + 2), (ushort)quantization.Length);
                quantization.CopyTo(packet, extra + 4);
            }
            jpeg.AsSpan(ScanOffset + offset, count).CopyTo(packet.AsSpan(header));
            offset += count;
            send(packet, offset == ScanLength);
        }
    }
}
