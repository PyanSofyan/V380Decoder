using System.Buffers.Binary;
using System.Security.Cryptography;

namespace V380Decoder.src
{
    internal enum AudioDecodeStatus
    {
        AwaitingConfirmation, Decoded, Duplicate, InvalidLength, InvalidBlock, Ambiguous
    }

    internal sealed class AudioPayloadDecoder(byte[] aesKey)
    {
        // Allow generous headroom for camera-specific packet sizes while bounding
        // audio allocations separately from large video frames.
        internal const int MaxMediaBytes = 256 * 1024;
        internal const int MaxFrameBytes = MaxMediaBytes + 20;
        internal const int BlockBytes = 256;
        internal const int BlockSamples = 505;

        private (int header, bool decrypt)? pending;
        private (int header, bool decrypt)? selected;
        private const int IdentityWindow = 64;
        private readonly HashSet<(uint id, ulong timestamp)> recentFrames = new();
        private readonly Queue<(uint id, ulong timestamp)> frameOrder = new();
        public int HeaderSize => selected?.header ?? pending?.header ?? 0;
        public bool Decrypts => selected?.decrypt ?? pending?.decrypt ?? false;
        public bool Confirmed => selected.HasValue;
        public AudioDecodeStatus Status { get; private set; } = AudioDecodeStatus.AwaitingConfirmation;

        public void Reset()
        {
            pending = null;
            selected = null;
            recentFrames.Clear();
            frameOrder.Clear();
            Status = AudioDecodeStatus.AwaitingConfirmation;
        }

        public bool TryDecodeIma(byte[] frame, bool encrypted, out byte[] output, out bool changed,
            AudioOutputFormat format = AudioOutputFormat.Pcma)
        {
            output = Array.Empty<byte>();
            changed = false;

            if (frame == null || frame.Length < 16 || frame.Length > MaxFrameBytes)
                return Reject(AudioDecodeStatus.InvalidLength);

            int header = frame.Length % BlockBytes;
            if (header is not (16 or 18 or 20) || frame.Length <= header)
                return Reject(AudioDecodeStatus.InvalidLength);

            // IDs need not be consecutive (video may share the numbering), and
            // timestamps can repeat. The same identity is not new confirmation.
            var identity = (BinaryPrimitives.ReadUInt32LittleEndian(frame),
                            BinaryPrimitives.ReadUInt64LittleEndian(frame.AsSpan(8)));
            if (!recentFrames.Add(identity))
            {
                Status = AudioDecodeStatus.Duplicate;
                return false;
            }
            frameOrder.Enqueue(identity);
            if (frameOrder.Count > IdentityWindow) recentFrames.Remove(frameOrder.Dequeue());

            ReadOnlySpan<byte> original = frame.AsSpan(header);
            bool plaintextValid = ValidBlocks(original);
            byte[] decrypted = null;
            bool decryptedValid = false;
            if (encrypted)
            {
                using var aes = Aes.Create();
                aes.Key = aesKey;
                decrypted = aes.DecryptEcb(original, PaddingMode.None);
                decryptedValid = ValidBlocks(decrypted);
            }

            // Do not guess if both interpretations happen to have valid headers.
            // Reconfirm on unambiguous frames, even after a layout was selected.
            if (plaintextValid && decryptedValid)
                return Reject(AudioDecodeStatus.Ambiguous);
            if (!plaintextValid && !decryptedValid)
                return Reject(AudioDecodeStatus.InvalidBlock);

            var candidate = (header, decrypt: decryptedValid);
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

            ReadOnlySpan<byte> media = decryptedValid ? decrypted : original;
            output = DecodeBlocks(media, format);
            Status = AudioDecodeStatus.Decoded;
            return true;
        }

        // Legacy PCMA used the fixed 16-byte header and decrypts complete AES
        // blocks only. Keep the existing tail semantics for both v20 and v21.
        internal bool TryDecodeLegacy(byte[] frame, bool encrypted, AudioOutputFormat format, out byte[] output)
        {
            Reset();
            output = Array.Empty<byte>();
            if (frame == null || frame.Length <= 16 || frame.Length > MaxMediaBytes + 16)
                return Reject(AudioDecodeStatus.InvalidLength);
            var media = frame[16..];
            int aligned = media.Length / 16 * 16;
            if (encrypted && aligned > 0)
            {
                using var aes = Aes.Create();
                aes.Key = aesKey;
                aes.DecryptEcb(media.AsSpan(0, aligned), PaddingMode.None).CopyTo(media, 0);
            }
            output = format switch
            {
                AudioOutputFormat.Pcm => ImaAdpcm.DecodeAlawToPcm(media),
                AudioOutputFormat.L16 => ImaAdpcm.DecodeAlawToPcm(media, bigEndian: true),
                AudioOutputFormat.Pcmu => ImaAdpcm.DecodeAlawToMulaw(media),
                _ => media
            };
            Status = AudioDecodeStatus.Decoded;
            return true;
        }

        private bool Reject(AudioDecodeStatus status)
        {
            pending = null;
            selected = null;
            Status = status;
            return false;
        }

        private static bool ValidBlocks(ReadOnlySpan<byte> data)
        {
            if (data.Length == 0 || data.Length % BlockBytes != 0) return false;
            for (int i = 0; i < data.Length; i += BlockBytes)
                if (!ImaAdpcm.HasValidHeader(data.Slice(i, BlockBytes))) return false;
            return true;
        }

        private static byte[] DecodeBlocks(ReadOnlySpan<byte> data, AudioOutputFormat format)
        {
            if (format == AudioOutputFormat.Native) return data.ToArray();
            int bytesPerBlock = BlockSamples * (format is AudioOutputFormat.Pcm or AudioOutputFormat.L16 ? 2 : 1);
            var output = new byte[data.Length / BlockBytes * bytesPerBlock];
            for (int i = 0, offset = 0; i < data.Length; i += BlockBytes, offset += bytesPerBlock)
            {
                var block = data.Slice(i, BlockBytes);
                var decoded = format switch
                {
                    AudioOutputFormat.Pcm => ImaAdpcm.DecodeToPcm(block),
                    AudioOutputFormat.L16 => ImaAdpcm.DecodeToPcm(block, bigEndian: true),
                    AudioOutputFormat.Pcmu => ImaAdpcm.DecodeToMulaw(block),
                    _ => ImaAdpcm.DecodeToAlaw(block)
                };
                decoded.CopyTo(output, offset);
            }
            return output;
        }
    }
}
