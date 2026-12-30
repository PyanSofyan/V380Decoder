using System.Buffers.Binary;
using System.Security.Cryptography;

namespace V380Decoder.src;

// Experimental firmware-specific ADTS transport. Never infer raw AAC parameters
// from arbitrary bytes or silently choose between two plausible interpretations.
internal sealed class AacPayloadDecoder(byte[] aesKey)
{
    private (int header, bool decrypt)? pending, selected;
    private readonly HashSet<(uint, ulong)> recent = new();
    private readonly Queue<(uint, ulong)> order = new();
    internal AudioDecodeStatus Status { get; private set; }
    internal int HeaderSize => selected?.header ?? 0;
    internal bool Decrypts => selected?.decrypt ?? false;

    internal void Reset()
    {
        recent.Clear();
        order.Clear();
        Reject(AudioDecodeStatus.AwaitingConfirmation);
    }

    private bool Reject(AudioDecodeStatus status)
    {
        pending = selected = null;
        Status = status;
        return false;
    }

    internal bool TryExtract(byte[] frame, bool encrypted, out byte[] output, out bool changed)
    {
        output = [];
        changed = false;
        if (frame == null || frame.Length <= 16 || frame.Length > AudioPayloadDecoder.MaxFrameBytes)
            return Reject(AudioDecodeStatus.InvalidLength);
        var identity = (BinaryPrimitives.ReadUInt32LittleEndian(frame),
                        BinaryPrimitives.ReadUInt64LittleEndian(frame.AsSpan(8)));
        if (!recent.Add(identity))
        {
            Status = AudioDecodeStatus.Duplicate;
            return false;
        }
        order.Enqueue(identity);
        if (order.Count > 64) recent.Remove(order.Dequeue());

        (int header, bool decrypt)? candidate = null;
        byte[] media = null;
        foreach (int header in new[] { 16, 18, 20 })
        {
            if (frame.Length <= header || frame.Length - header > AudioPayloadDecoder.MaxMediaBytes) continue;
            var clear = frame.AsSpan(header);
            if (ValidAdts(clear))
            {
                if (candidate.HasValue) return Reject(AudioDecodeStatus.Ambiguous);
                candidate = (header, false);
                media = clear.ToArray();
            }

            int aligned = clear.Length / 16 * 16;
            if (!encrypted || aligned == 0) continue;
            byte[] decrypted = clear.ToArray();
            using var aes = Aes.Create();
            aes.Key = aesKey;
            aes.DecryptEcb(clear[..aligned], PaddingMode.None).CopyTo(decrypted, 0);
            if (!ValidAdts(decrypted)) continue;
            if (candidate.HasValue) return Reject(AudioDecodeStatus.Ambiguous);
            candidate = (header, true);
            media = decrypted;
        }

        if (!candidate.HasValue) return Reject(AudioDecodeStatus.InvalidBlock);
        if (selected != candidate)
        {
            selected = null;
            if (pending != candidate)
            {
                pending = candidate;
                Status = AudioDecodeStatus.AwaitingConfirmation;
                return false;
            }
            selected = candidate;
            changed = true;
        }

        output = media;
        Status = AudioDecodeStatus.Decoded;
        return true;
    }

    // Only the reported AAC-LC, 8 kHz, mono, one raw data block per ADTS AU.
    // Header/length validation is structural; FFmpeg validates coded content.
    internal static bool ValidAdts(ReadOnlySpan<byte> media) => CountAdts(media) > 0;

    internal static int CountAdts(ReadOnlySpan<byte> media) => CountAdts(media, out _);

    internal static int CountAdts(ReadOnlySpan<byte> media, out int rawBytes)
    {
        rawBytes = 0;
        if (media.IsEmpty || media.Length > AudioPayloadDecoder.MaxMediaBytes) return 0;
        int units = 0, bytes = 0;
        while (!media.IsEmpty)
        {
            if (++units > 16 || !TryReadAdtsHeader(media, out int header, out int size)) return 0;
            bytes += size - header;
            media = media[size..];
        }
        rawBytes = bytes;
        return units;
    }

    // Shared by validation and the RTP packetizer. A CRC-protected single
    // raw_data_block uses a nine-byte header; CRC is not part of the AAC AU.
    internal static bool TryReadAdtsHeader(ReadOnlySpan<byte> media, out int header, out int size)
    {
        header = size = 0;
        if (media.Length < 7 ||
            media[0] != 0xff || (media[1] & 0xf6) != 0xf0 ||
            (media[2] >> 6) != 1 || ((media[2] >> 2) & 15) != 11 ||
            (((media[2] & 1) << 2) | (media[3] >> 6)) != 1 ||
            (media[6] & 3) != 0) return false;
        header = (media[1] & 1) != 0 ? 7 : 9;
        size = ((media[3] & 3) << 11) | (media[4] << 3) | (media[5] >> 5);
        return size > header && size <= media.Length;
    }
}
