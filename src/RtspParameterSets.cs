namespace V380Decoder.src;

// Validate the parameter-set prefix needed for a coherent SDP, not the
// complete video bitstream. Never cache arbitrary/truncated NAL headers.
internal static class RtspParameterSets
{
    internal const int MaximumBytes = 64 * 1024;

    internal static byte[] Normalize(byte[] nal)
    {
        if (nal == null || nal.Length > MaximumBytes) return null;
        int n = nal.Length;
        while (n > 0 && nal[n - 1] == 0) n--;
        return n == nal.Length ? nal : nal[..n];
    }

    private static bool Header(byte[] nal, int type, bool hevc) =>
        nal != null && nal.Length > (hevc ? 2 : 1) && nal.Length <= MaximumBytes &&
        (nal[0] & 0x80) == 0 &&
        (hevc ? (nal[0] >> 1 & 63) == type && (nal[1] & 7) != 0 : (nal[0] & 31) == type && (nal[0] & 0x60) != 0);

    internal static bool TrySps(VideoCodec codec, byte[] nal, out int id, out int vpsId, out int width, out int height)
    {
        id = vpsId = width = height = 0;
        if (codec == VideoCodec.H265)
            return Header(nal, 33, true) &&
                HevcSpsParser.TryGetDimensions(nal, out width, out height, out id, out vpsId);
        if (!Header(nal, 7, false)) return false;

        var bits = new Rbsp(nal, 1);
        if (!bits.Read(8, out uint profile) || profile == 0 ||
            !bits.Read(8, out uint constraints) || (constraints & 3) != 0 ||
            !bits.Read(8, out uint level) || level == 0 ||
            !bits.Ue(out uint spsId) || spsId > 31) return false;
        uint chroma = 1, separate = 0;
        if (profile is 44 or 83 or 86 or 100 or 110 or 118 or 122 or 128 or 134 or 135 or 138 or 139 or 144 or 244)
        {
            if (!bits.Ue(out chroma) || chroma > 3 ||
                (chroma == 3 && !bits.Read(1, out separate)) ||
                !bits.Ue(out uint lumaDepth) || lumaDepth > 6 ||
                !bits.Ue(out uint chromaDepth) || chromaDepth > 6 ||
                !bits.Read(1, out _) || !bits.Read(1, out uint scaling)) return false;
            if (scaling != 0)
                for (int i = 0; i < (chroma == 3 ? 12 : 8); i++)
                {
                    if (!bits.Read(1, out uint present)) return false;
                    if (present == 0) continue;
                    int last = 8, next = 8;
                    for (int j = 0; j < (i < 6 ? 16 : 64); j++)
                    {
                        if (next != 0)
                        {
                            if (!bits.Se(out int delta)) return false;
                            next = (int)(((long)last + delta) % 256 + 256) % 256;
                        }
                        if (next != 0) last = next;
                    }
                }
        }
        if (!bits.Ue(out uint logFrame) || logFrame > 12 ||
            !bits.Ue(out uint poc) || poc > 2) return false;
        if (poc == 0 && (!bits.Ue(out uint logPoc) || logPoc > 12)) return false;
        if (poc == 1)
        {
            if (!bits.Read(1, out _) || !bits.Se(out _) || !bits.Se(out _) ||
                !bits.Ue(out uint cycle) || cycle > 255) return false;
            for (int i = 0; i < cycle; i++) if (!bits.Se(out _)) return false;
        }
        if (!bits.Ue(out _) || !bits.Read(1, out _) ||
            !bits.Ue(out uint mbWidth) || mbWidth > 2047 ||
            !bits.Ue(out uint mapHeight) || mapHeight > 2047 ||
            !bits.Read(1, out uint frameOnly) ||
            (frameOnly == 0 && !bits.Read(1, out _)) ||
            !bits.Read(1, out _) || !bits.Read(1, out uint cropped)) return false;
        uint left = 0, right = 0, top = 0, bottom = 0;
        if (cropped != 0 && (!bits.Ue(out left) || !bits.Ue(out right) ||
            !bits.Ue(out top) || !bits.Ue(out bottom))) return false;
        if (!bits.Read(1, out _)) return false; // vui_parameters_present_flag
        uint arrayType = separate != 0 ? 0 : chroma;
        int cropX = arrayType is 1 or 2 ? 2 : 1;
        int cropY = (arrayType == 1 ? 2 : 1) * (2 - (int)frameOnly);
        long w = ((long)mbWidth + 1) * 16 - ((long)left + right) * cropX;
        long h = ((long)mapHeight + 1) * 16 * (2 - frameOnly) - ((long)top + bottom) * cropY;
        if (w is < 16 or > 32768 || h is < 16 or > 32768) return false;
        id = (int)spsId; width = (int)w; height = (int)h;
        return true;
    }

    internal static bool TryPps(VideoCodec codec, byte[] nal, out int spsId)
    {
        spsId = 0;
        bool hevc = codec == VideoCodec.H265;
        if (!Header(nal, hevc ? 34 : 8, hevc)) return false;
        var bits = new Rbsp(nal, hevc ? 2 : 1);
        if (!bits.Ue(out uint pps) || pps > (hevc ? 63u : 255u) ||
            !bits.Ue(out uint sps) || sps > (hevc ? 15u : 31u) ||
            !bits.Read(2, out _)) return false; // following mandatory flags
        spsId = (int)sps;
        return true;
    }

    internal static bool TryVps(byte[] nal, out int id)
    {
        id = 0;
        if (!Header(nal, 32, true) || nal.Length < 6) return false;
        id = nal[2] >> 4;
        return true;
    }

    private sealed class Rbsp
    {
        private readonly byte[] data;
        private int offset, length;
        internal Rbsp(byte[] nal, int start)
        {
            data = new byte[nal.Length - start];
            int zeros = 0;
            for (int i = start; i < nal.Length; i++)
            {
                byte b = nal[i];
                if (zeros >= 2 && b == 3 && i + 1 < nal.Length && nal[i + 1] <= 3)
                { zeros = 0; continue; }
                data[length++] = b;
                zeros = b == 0 ? zeros + 1 : 0;
            }
        }
        internal bool Read(int count, out uint value)
        {
            value = 0;
            if (count < 0 || count > 32 || offset + count > length * 8) return false;
            for (int i = 0; i < count; i++, offset++)
                value = (value << 1) | (uint)(data[offset / 8] >> (7 - offset % 8) & 1);
            return true;
        }
        internal bool Ue(out uint value)
        {
            value = 0;
            int zeros = 0;
            uint b;
            while (true)
            {
                if (!Read(1, out b)) return false;
                if (b != 0) break;
                if (++zeros > 30) return false;
            }
            if (!Read(zeros, out uint suffix)) return false;
            value = ((1u << zeros) - 1) + suffix;
            return true;
        }
        internal bool Se(out int value)
        {
            value = 0;
            if (!Ue(out uint ue)) return false;
            value = (ue & 1) != 0 ? (int)((ue + 1) / 2) : -(int)(ue / 2);
            return true;
        }
    }
}
