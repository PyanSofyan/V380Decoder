using System.Buffers.Binary;

namespace V380Decoder.src;

// Type 0x09 has been observed with a plaintext JPEG following the 16-byte
// camera header. Do not guess encryption or search arbitrary bytes for SOI.
internal static class JpegPayloadDecoder
{
    internal const int MaximumBytes = 16 * 1024 * 1024;
    internal const int MaximumPixels = 16 * 1024 * 1024;

    internal static bool TryDecode(byte[] frame, out byte[] jpeg, out int width, out int height)
    {
        jpeg = Array.Empty<byte>();
        width = height = 0;
        if (frame == null || frame.Length <= 16 || frame.Length - 16 > MaximumBytes)
            return false;
        ReadOnlySpan<byte> data = frame.AsSpan(16);
        if (!TryValidate(data, out width, out height)) return false;
        jpeg = data.ToArray();
        return true;
    }

    // Structural validation, not a full entropy decoder. In particular,
    // marker-like bytes inside Exif/APP segments and stuffed scan bytes
    // are not treated as image boundaries.
    internal static bool TryValidate(ReadOnlySpan<byte> data, out int width, out int height)
    {
        width = height = 0;
        if (data.Length < 4 || data.Length > MaximumBytes ||
            data[0] != 0xff || data[1] != 0xd8) return false;
        int pos = 2, components = 0;
        bool scan = false, inScan = false, quant = false, huffman = false, entropy = false;
        while (pos < data.Length)
        {
            if (inScan && data[pos] != 0xff) { entropy = true; pos++; continue; }
            if (data[pos++] != 0xff) return false;
            while (pos < data.Length && data[pos] == 0xff) pos++;
            if (pos == data.Length) return false;
            byte marker = data[pos++];
            if (inScan && marker == 0) { entropy = true; continue; }
            if (inScan && marker is >= 0xd0 and <= 0xd7) continue;
            if (inScan && !entropy) return false;
            inScan = false;
            if (marker == 0xd9)
                return scan && width > 0 && height > 0 && quant && huffman && pos == data.Length;

            // Standalone markers other than EOI / in-scan restart are invalid here.
            if (marker < 0xc0 || marker is >= 0xd0 and <= 0xd9 || pos + 2 > data.Length)
                return false;
            int length = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(pos, 2));
            if (length < 2 || length > data.Length - pos) return false;
            ReadOnlySpan<byte> segment = data.Slice(pos + 2, length - 2);
            pos += length;
            switch (marker)
            {
                case 0xc0: // baseline
                case 0xc1: // extended sequential
                case 0xc2: // progressive
                    if (components != 0 || segment.Length < 6 || segment[0] != 8) return false;
                    int h = BinaryPrimitives.ReadUInt16BigEndian(segment.Slice(1, 2));
                    int w = BinaryPrimitives.ReadUInt16BigEndian(segment.Slice(3, 2));
                    components = segment[5];
                    if (components is not (1 or 3) || segment.Length != 6 + 3 * components ||
                        w == 0 || h == 0 || w > 8192 || h > 8192 || (long)w * h > MaximumPixels) return false;
                    width = w;
                    height = h;
                    break;
                case 0xdb:
                    if (!ValidQuantizationTables(segment)) return false;
                    quant = true;
                    break;
                case 0xc4:
                    if (!ValidHuffmanTables(segment)) return false;
                    huffman = true;
                    break;
                case 0xda:
                    if (components == 0 || !quant || !huffman || segment.Length < 4 ||
                        segment[0] == 0 || segment[0] > components || segment.Length != 4 + 2 * segment[0]) return false;
                    scan = inScan = true;
                    entropy = false;
                    break;
                case 0xdd:
                    if (segment.Length != 2) return false;
                    break;
                case >= 0xe0 and <= 0xef: // APP metadata (JFIF, Exif, etc.)
                case 0xfe: // comment
                    break;
                default:
                    return false; // unsupported JPEG coding modes/extensions
            }
        }
        return false;
    }

    private static bool ValidQuantizationTables(ReadOnlySpan<byte> tables)
    {
        if (tables.IsEmpty) return false;
        while (!tables.IsEmpty)
        {
            int precision = tables[0] >> 4;
            int id = tables[0] & 15;
            int size = 1 + 64 * (precision + 1);
            if (precision > 1 || id > 3 || size > tables.Length) return false;
            tables = tables[size..];
        }
        return true;
    }

    private static bool ValidHuffmanTables(ReadOnlySpan<byte> tables)
    {
        if (tables.IsEmpty) return false;
        while (!tables.IsEmpty)
        {
            if (tables.Length < 17 || (tables[0] >> 4) > 1 || (tables[0] & 15) > 3) return false;
            int symbols = 0, available = 1;
            foreach (byte count in tables.Slice(1, 16))
            {
                available = available * 2 - count;
                if (available < 0) return false; // oversubscribed tree
                symbols += count;
            }
            if (symbols == 0 || symbols > 256 || 17 + symbols > tables.Length) return false;
            tables = tables[(17 + symbols)..];
        }
        return true;
    }
}
