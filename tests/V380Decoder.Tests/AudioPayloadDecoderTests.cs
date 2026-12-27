using System.Security.Cryptography;
using System.Buffers.Binary;
using V380Decoder.src;
using Xunit;

namespace V380Decoder.Tests;

public class AudioPayloadDecoderTests
{
    // FFmpeg-generated 440 Hz mono IMA WAV, 8 kHz, two 256-byte blocks.
    // The expected SHA-256 is from FFmpeg decoding and encoding as pcm_alaw.
    internal static readonly byte[] Blocks = Convert.FromBase64String("AAAAAHd3d6esqwoxRTMikLy+uokwRTMTkdu8rIogRCQTgcrMupkgYzMUgbrcupogUzQjAcrMu5oYRDQjArrNrKoAQ0QiAqm9vKoYUlMyAajMy6oIMjYzA6jNy6oJMkUzEpjMvKuJMjY0EqDbvKsKMTY0EpDavLuZMTY0IpDa27qJIERDIpG6vruLIEVDIoG6zbuaEEQ0IwG6vryaKFM0I4K5vryaGFI0MxG5vryqCFNTMgGozMuqCDI2MwOozcuqCTJFMxKYzLyriTI2NBKg27yrCjE2NBKQ2ry7mTE2NCKQ2tu6iSBEQyKRur67iyBFQyKBus27mhBENCMBur68mjPwNQAxVDIimNvbqgowRCQikNrLq4ohNSUTkcq8rIongICAgICAgACIAIgAiACIgACIAIiAgICAAAgICAgIiIiIiIiIiIiIiIiIiIiIiIiIiIiIiIiIiIiIiIiIiIiIiIiIiIiIiIiIiIiIiIiIiIiIiIiIiIiIiIiIiIiIiIiIiIiIiIiIiIiIiIiIiIiIiIiIiIiIiIiIiIiIiIiIiIiIiIiIiIiIiIiIiIiIiIiIiIiIiIiIiIiIiIiIiIiIiIiIiIiIiIiIiIiIiIiIiIiIiIiIiIiIiIiIiIiIiIiIiIiIiIiIiIiIiIiIiIiIiIiIiIiIiIiIiIiIiIiIiIg=");

    [Fact]
    public void MatchesIndependentFfmpegImaAndAlawReference()
    {
        byte[] samples = [..ImaAdpcm.DecodeToAlaw(Blocks.AsSpan(0, 256)),
                          ..ImaAdpcm.DecodeToAlaw(Blocks.AsSpan(256, 256))];
        Assert.Equal(1010, samples.Length);
        Assert.Equal("768E8F8717FCBE8A03A6ADF2F65027F03107DD38E3D7E2FA115A57878278AE31", Convert.ToHexString(SHA256.HashData(samples)));
    }

    [Fact]
    public void AlawMatchesFfmpegForEverySigned16BitSample()
    {
        var encoded = Enumerable.Range(short.MinValue, 65536).Select(ImaAdpcm.EncodeAlaw).ToArray();
        Assert.Equal("DE19FF5B8D6A1950AA98385B61C7F7740A2CA88926FA86AFD5986341F343A82C", Convert.ToHexString(SHA256.HashData(encoded)));
    }

    [Fact]
    public void MulawAndNetworkOrderPcmMatchIndependentFfmpegReferences()
    {
        var encoded = Enumerable.Range(short.MinValue, 65536).Select(ImaAdpcm.EncodeMulaw).ToArray();
        Assert.Equal("E0BE5288DC67592C7281F521CAFB4D38CDEE27E7D1ACED826A99B07B0A557B78", Convert.ToHexString(SHA256.HashData(encoded)));
        var alaw = Enumerable.Range(0, 256).Select(i => (byte)i).ToArray();
        Assert.Equal("81FEA0B91BEBB980A8205BEF84247580F6C297D9DF7EF70E8B6F4645F4DFFBD5", Convert.ToHexString(SHA256.HashData(ImaAdpcm.DecodeAlawToMulaw(alaw))));
        Assert.Equal("FE39F4F3AA953077A8D65B535C6232CE76CEB6EBA8CD20360148F5B2D43A9520", Convert.ToHexString(SHA256.HashData(ImaAdpcm.DecodeAlawToPcm(alaw, bigEndian: true))));
        var le = ImaAdpcm.DecodeToPcm(Blocks.AsSpan(0, 256));
        var be = ImaAdpcm.DecodeToPcm(Blocks.AsSpan(0, 256), bigEndian: true);
        for (int i = 0; i < le.Length; i += 2)
            Assert.Equal(BinaryPrimitives.ReadInt16LittleEndian(le.AsSpan(i)), BinaryPrimitives.ReadInt16BigEndian(be.AsSpan(i)));
    }

    [Theory]
    [InlineData(16, true)]
    [InlineData(18, true)]
    [InlineData(20, true)]
    [InlineData(16, false)]
    [InlineData(18, false)]
    [InlineData(20, false)]
    public void DetectsMediaBoundaryBeforeDecryptionAndProducesPcma(int headerSize, bool encrypted)
    {
        byte[] key = Enumerable.Range(1, 16).Select(i => (byte)i).ToArray();
        var decoder = new AudioPayloadDecoder(key);
        byte[] frame = Frame(headerSize, encrypted, key);
        Assert.False(decoder.TryDecodeIma(frame, encrypted, out _, out _));
        Assert.True(decoder.TryDecodeIma(WithId(frame, 2), encrypted, out var samples, out bool changed));
        Assert.True(changed);
        Assert.Equal(headerSize, decoder.HeaderSize);
        Assert.Equal(encrypted, decoder.Decrypts);
        Assert.Equal("768E8F8717FCBE8A03A6ADF2F65027F03107DD38E3D7E2FA115A57878278AE31", Convert.ToHexString(SHA256.HashData(samples)));
        Assert.True(decoder.TryDecodeIma(WithId(frame, 3), encrypted, out _, out changed));
        Assert.False(changed);
        decoder.Reset();
        Assert.False(decoder.TryDecodeIma(frame, encrypted, out _, out _));
    }

    [Fact]
    public void WrongKeyMalformedAndTruncatedFramesRemainMuted()
    {
        byte[] key = Enumerable.Range(1, 16).Select(i => (byte)i).ToArray();
        var decoder = new AudioPayloadDecoder(new byte[16]);
        byte[] frame = Frame(16, true, key);
        for (int i = 0; i < 3; i++) Assert.False(decoder.TryDecodeIma(WithId(frame, (uint)i + 1), true, out _, out _));
        Assert.False(decoder.TryDecodeIma(frame[..^1], true, out _, out _));
        Assert.False(decoder.TryDecodeIma(new byte[8], true, out _, out _));
        var invalid = Frame(16, false, key);
        invalid[18] = 89;
        Assert.False(decoder.TryDecodeIma(invalid, false, out _, out _));
        invalid[18] = 0;
        invalid[19] = 1;
        Assert.False(decoder.TryDecodeIma(WithId(invalid, 4), false, out _, out _));
    }

    [Fact]
    public void InvalidFrameBreaksLayoutConfirmation()
    {
        var key = new byte[16];
        var decoder = new AudioPayloadDecoder(key);
        byte[] frame = Frame(16, true, key);
        Assert.False(decoder.TryDecodeIma(frame, true, out _, out _));
        Assert.False(decoder.TryDecodeIma(new byte[4], true, out _, out _));
        Assert.False(decoder.TryDecodeIma(WithId(frame, 2), true, out _, out _));
        Assert.True(decoder.TryDecodeIma(WithId(frame, 3), true, out _, out _));
    }

    [Fact]
    public void PcmAndAlawExpansionMatchIndependentFfmpegReferences()
    {
        byte[] pcm = [..ImaAdpcm.DecodeToPcm(Blocks.AsSpan(0, 256)), ..ImaAdpcm.DecodeToPcm(Blocks.AsSpan(256, 256))];
        Assert.Equal(2020, pcm.Length);
        Assert.Equal("7E4053873BE3DF18975E3EA6DD8EAE9E0C62741B599D9178B185A9BA653F2640", Convert.ToHexString(SHA256.HashData(pcm)));
        byte[] expanded = ImaAdpcm.DecodeAlawToPcm(Enumerable.Range(0, 256).Select(i => (byte)i).ToArray());
        Assert.Equal("E04788D110E58FF8C70C93B8480190D973E3B67876B6119ABBAEC766CC75C174", Convert.ToHexString(SHA256.HashData(expanded)));
    }

    [Theory]
    [InlineData(16, true)]
    [InlineData(18, true)]
    [InlineData(20, true)]
    [InlineData(16, false)]
    [InlineData(18, false)]
    [InlineData(20, false)]
    public void SingleBlockMatchesTheObservedCameraFrameSize(int header, bool encrypted)
    {
        var key = new byte[16];
        var decoder = new AudioPayloadDecoder(key);
        byte[] single = Frame(header, encrypted, key, 10, Blocks[..256]);
        Assert.Equal(header + 256, single.Length);
        Assert.False(decoder.TryDecodeIma(single, encrypted, out _, out _));
        Assert.True(decoder.TryDecodeIma(WithId(single, 11), encrypted, out var pcma, out _));
        Assert.Equal(ImaAdpcm.DecodeToAlaw(Blocks[..256]), pcma);
        Assert.Equal(505, pcma.Length);
    }

    [Fact]
    public void DuplicatesCannotConfirmOrEmitAudioTwice()
    {
        var key = new byte[16];
        var decoder = new AudioPayloadDecoder(key);
        byte[] frame = Frame(16, false, key, 10);
        Assert.False(decoder.TryDecodeIma(frame, false, out _, out _));
        Assert.False(decoder.TryDecodeIma(frame, false, out _, out _));
        Assert.Equal(AudioDecodeStatus.Duplicate, decoder.Status);
        Assert.False(decoder.Confirmed);
        Assert.True(decoder.TryDecodeIma(WithId(frame, 12), false, out _, out _)); // shared frame IDs may skip
        Assert.False(decoder.TryDecodeIma(WithId(frame, 12), false, out _, out _));
        Assert.True(decoder.Confirmed);
        Assert.False(decoder.TryDecodeIma(frame, false, out _, out _)); // delayed duplicate
        Assert.Equal(AudioDecodeStatus.Duplicate, decoder.Status);
    }

    [Fact]
    public void AmbiguousPlaintextAndCiphertextFailClosedEvenAfterConfirmation()
    {
        byte[] key = new byte[16];
        var decoder = new AudioPayloadDecoder(key);
        byte[] good = Frame(16, true, key, 1);
        Assert.False(decoder.TryDecodeIma(good, true, out _, out _));
        Assert.True(decoder.TryDecodeIma(WithId(good, 2), true, out _, out _));
        // Deterministic, synthetic block valid in both representations.
        byte[] block = new byte[256];
        BinaryPrimitives.WriteInt32LittleEndian(block.AsSpan(4), 2592);
        byte[] ambiguous = Frame(16, true, key, 3, block);
        Assert.True(ImaAdpcm.HasValidHeader(block));
        Assert.True(ImaAdpcm.HasValidHeader(ambiguous.AsSpan(16)));
        Assert.False(decoder.TryDecodeIma(ambiguous, true, out byte[] muted, out _));
        Assert.Empty(muted);
        Assert.Equal(AudioDecodeStatus.Ambiguous, decoder.Status);
        Assert.False(decoder.Confirmed);
        Assert.False(decoder.TryDecodeIma(WithId(good, 4), true, out _, out _));
        Assert.True(decoder.TryDecodeIma(WithId(good, 5), true, out _, out _));
    }

    [Fact]
    public void ChangesInMediaLayoutRequireFreshConfirmation()
    {
        var key = new byte[16];
        var decoder = new AudioPayloadDecoder(key);
        byte[] encrypted = Frame(16, true, key, 1);
        Assert.False(decoder.TryDecodeIma(encrypted, true, out _, out _));
        Assert.True(decoder.TryDecodeIma(WithId(encrypted, 2), true, out _, out _));
        byte[] plain = Frame(20, false, key, 3);
        Assert.False(decoder.TryDecodeIma(plain, true, out _, out _));
        Assert.True(decoder.TryDecodeIma(WithId(plain, 4), true, out byte[] output, out bool changed));
        Assert.True(changed);
        Assert.False(decoder.Decrypts);
        Assert.Equal(20, decoder.HeaderSize);
        Assert.Equal(1010, output.Length);
    }

    [Fact]
    public void NewMediaKeyAfterReconnectDoesNotReusePreviousSelection()
    {
        byte[] key = new byte[16];
        var decoder = new AudioPayloadDecoder(key);
        byte[] old = Frame(16, true, key, 1);
        Assert.False(decoder.TryDecodeIma(old, true, out _, out _));
        Assert.True(decoder.TryDecodeIma(WithId(old, 2), true, out _, out _));
        Array.Fill(key, (byte)0x42);
        decoder.Reset();
        Assert.False(decoder.TryDecodeIma(WithId(old, 3), true, out _, out _));
        byte[] next = Frame(16, true, key, 4);
        Assert.False(decoder.TryDecodeIma(next, true, out _, out _));
        Assert.True(decoder.TryDecodeIma(WithId(next, 5), true, out byte[] samples, out _));
        Assert.Equal(1010, samples.Length);
    }

    [Fact]
    public void OversizedAndUnsupportedPacketsAreRejectedBeforeConversion()
    {
        var key = new byte[16];
        var decoder = new AudioPayloadDecoder(key);
        Assert.False(decoder.TryDecodeIma(new byte[AudioPayloadDecoder.MaxFrameBytes + 1], true, out byte[] muted, out _));
        Assert.Empty(muted);
        Assert.Equal(AudioDecodeStatus.InvalidLength, decoder.Status);
        Assert.False(decoder.TryDecodeIma(Frame(17, false, key), false, out _, out _));
        Assert.False(decoder.TryDecodeIma(Frame(16, false, key, 2, new byte[128]), false, out _, out _));
        Assert.False(decoder.TryDecodeLegacy(new byte[AudioPayloadDecoder.MaxFrameBytes + 1], false, AudioOutputFormat.Pcma, out _));
    }

    [Fact]
    public void AudioMediaLimitAccepts256KiBAndRejectsLargerFrames()
    {
        const int mediaBytes = 256 * 1024;
        var key = new byte[16];
        var decoder = new AudioPayloadDecoder(key);
        Assert.Equal(mediaBytes, AudioPayloadDecoder.MaxMediaBytes);
        Assert.Equal(mediaBytes + 20, AudioPayloadDecoder.MaxFrameBytes);

        var blocks = new byte[mediaBytes]; // valid mono IMA headers
        byte[] frame = Frame(20, false, key, 1, blocks);
        Assert.False(decoder.TryDecodeIma(frame, false, out _, out _, AudioOutputFormat.Native));
        Assert.True(decoder.TryDecodeIma(WithId(frame, 2), false, out byte[] native, out _, AudioOutputFormat.Native));
        Assert.Equal(blocks, native);
        Assert.False(decoder.TryDecodeIma(Frame(20, false, key, 3, new byte[mediaBytes + 256]), false, out _, out _));
        Assert.Equal(AudioDecodeStatus.InvalidLength, decoder.Status);

        Assert.True(decoder.TryDecodeLegacy(new byte[mediaBytes + 16], false, AudioOutputFormat.Pcma, out byte[] legacy));
        Assert.Equal(mediaBytes, legacy.Length);
        Assert.False(decoder.TryDecodeLegacy(new byte[mediaBytes + 17], false, AudioOutputFormat.Pcma, out _));

        var assembler = new V380Client.FragmentAssembler("AUDIO", AudioPayloadDecoder.MaxFrameBytes, decoder.Reset);
        // Assemble at the exact limit in realistic <= 20,000-byte fragments.
        const int fragmentSize = 16000;
        ushort total = (ushort)((frame.Length + fragmentSize - 1) / fragmentSize);
        for (ushort index = 0; index < total; index++)
        {
            int offset = index * fragmentSize;
            byte[] fragment = frame[offset..Math.Min(offset + fragmentSize, frame.Length)];
            bool complete = assembler.TryAppend(0x16, total, index, fragment, fragment.Length, out byte[] assembled);
            Assert.Equal(index == total - 1, complete);
            if (complete) Assert.Equal(frame, assembled);
        }
    }

    [Fact]
    public void FragmentLossAndAbandonedFramesResetAudioConfirmation()
    {
        var key = new byte[16];
        var decoder = new AudioPayloadDecoder(key);
        var assembler = new V380Client.FragmentAssembler("AUDIO", AudioPayloadDecoder.MaxFrameBytes, decoder.Reset);
        byte[] frame = Frame(16, false, key, 1);
        Assert.False(decoder.TryDecodeIma(frame, false, out _, out _));
        Assert.False(assembler.TryAppend(0x16, 3, 0, frame, 100, out _));
        Assert.False(assembler.TryAppend(0x16, 3, 2, frame, 100, out _)); // missing fragment 1
        Assert.False(decoder.TryDecodeIma(WithId(frame, 2), false, out _, out _));
        Assert.False(assembler.TryAppend(0x16, 2, 0, frame, 100, out _));
        Assert.True(assembler.TryAppend(0x16, 1, 0, frame, frame.Length, out byte[] complete)); // abandoned partial frame
        Assert.False(decoder.TryDecodeIma(WithId(complete, 3), false, out _, out _));
        Assert.True(decoder.TryDecodeIma(WithId(complete, 4), false, out _, out _));
        Assert.False(assembler.TryAppend(0x16, 1, 0, new byte[AudioPayloadDecoder.MaxFrameBytes + 1], AudioPayloadDecoder.MaxFrameBytes + 1, out _));
        Assert.False(decoder.Confirmed);
    }

    [Theory]
    [InlineData(false, AudioOutputFormat.Pcma)]
    [InlineData(true, AudioOutputFormat.Pcma)]
    [InlineData(false, AudioOutputFormat.Native)]
    [InlineData(true, AudioOutputFormat.Native)]
    [InlineData(false, AudioOutputFormat.Pcm)]
    [InlineData(true, AudioOutputFormat.Pcm)]
    [InlineData(false, AudioOutputFormat.Pcmu)]
    [InlineData(true, AudioOutputFormat.Pcmu)]
    [InlineData(false, AudioOutputFormat.L16)]
    [InlineData(true, AudioOutputFormat.L16)]
    public void LegacyPcmaPreservesPayloadAndEncryptedTail(bool encrypted, AudioOutputFormat format)
    {
        byte[] key = Enumerable.Range(0, 16).Select(i => (byte)i).ToArray();
        byte[] original = Enumerable.Range(0, 37).Select(i => (byte)i).ToArray();
        byte[] media = (byte[])original.Clone();
        if (encrypted)
        {
            using var aes = Aes.Create();
            aes.Key = key;
            aes.EncryptEcb(media.AsSpan(0, 32), PaddingMode.None).CopyTo(media, 0);
        }
        byte[] frame = [..new byte[16], ..media];
        var decoder = new AudioPayloadDecoder(key);
        Assert.True(decoder.TryDecodeLegacy(frame, encrypted, format, out byte[] output));
        Assert.Equal(format switch
        {
            AudioOutputFormat.Pcm => ImaAdpcm.DecodeAlawToPcm(original),
            AudioOutputFormat.Pcmu => ImaAdpcm.DecodeAlawToMulaw(original),
            AudioOutputFormat.L16 => ImaAdpcm.DecodeAlawToPcm(original, bigEndian: true),
            _ => original
        }, output);
    }

    internal static byte[] WithId(byte[] frame, uint id)
    {
        byte[] copy = (byte[])frame.Clone();
        BinaryPrimitives.WriteUInt32LittleEndian(copy, id);
        return copy;
    }

    internal static byte[] Frame(int headerSize, bool encrypted, byte[] key, uint id = 1, byte[] blocks = null)
    {
        byte[] data = (byte[])(blocks ?? Blocks).Clone();
        if (encrypted)
        {
            using var aes = Aes.Create();
            aes.Key = key;
            data = aes.EncryptEcb(data, PaddingMode.None);
        }
        byte[] result = [..new byte[headerSize], ..data];
        BinaryPrimitives.WriteUInt32LittleEndian(result, id);
        return result;
    }
}
