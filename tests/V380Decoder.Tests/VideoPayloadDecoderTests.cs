using System.Security.Cryptography;
using V380Decoder.src;
using Xunit;

namespace V380Decoder.Tests;

public class VideoPayloadDecoderTests
{
    [Theory]
    [InlineData((int)VideoDecryptMode.Selective64Of80, 16)]
    [InlineData((int)VideoDecryptMode.FullBlocks, 16)]
    [InlineData((int)VideoDecryptMode.Selective64Of80, 20)]
    [InlineData((int)VideoDecryptMode.FullBlocks, 20)]
    public void AutoDetectsHevcEncryptionAndHeader(
        int encryptionModeValue,
        int headerSize)
    {
        var encryptionMode = (VideoDecryptMode)encryptionModeValue;
        byte[] key = Enumerable.Range(1, 16).Select(i => (byte)i).ToArray();
        byte[] original = BuildHevcAccessUnit();
        byte[] encrypted = Encrypt(original, key, encryptionMode);
        byte[] frame = new byte[headerSize + encrypted.Length];
        Array.Copy(encrypted, 0, frame, headerSize, encrypted.Length);

        var decoder = new VideoPayloadDecoder(key);
        decoder.Reset(communicationVersion: 0);

        bool success = decoder.TryDecode(
            frame,
            VideoCodec.H265,
            encrypted: true,
            out byte[] decoded,
            out _);

        Assert.True(success);
        Assert.Equal(original, decoded);
        Assert.Equal(encryptionMode, decoder.SelectedMode);
        Assert.Equal(headerSize, decoder.SelectedHeaderSize);
    }

    [Fact]
    public void CommunicationVersion21UsesFullBlockDecryption()
    {
        byte[] key = Enumerable.Range(17, 16).Select(i => (byte)i).ToArray();
        byte[] original = BuildHevcAccessUnit();
        byte[] encrypted = Encrypt(original, key, VideoDecryptMode.FullBlocks);
        byte[] frame = new byte[16 + encrypted.Length];
        Array.Copy(encrypted, 0, frame, 16, encrypted.Length);

        var decoder = new VideoPayloadDecoder(key);
        decoder.Reset(communicationVersion: 21);

        Assert.True(decoder.TryDecode(
            frame,
            VideoCodec.H265,
            encrypted: true,
            out byte[] decoded,
            out _));
        Assert.Equal(original, decoded);
        Assert.Equal(VideoDecryptMode.FullBlocks, decoder.SelectedMode);
    }

    [Theory]
    [InlineData(16, 3, 0)]
    [InlineData(16, 4, 8)]
    [InlineData(20, 3, 0)]
    public void PreservesLegacyH264WithPaddingAndBothStartCodes(int headerSize, int startCodeSize, int padding)
    {
        byte[] nal = [0x65, 0x88, 0x84, 0x55];
        var frame = new byte[headerSize + padding + startCodeSize + nal.Length];
        frame[headerSize + padding + startCodeSize - 1] = 1;
        Array.Copy(nal, 0, frame, frame.Length - nal.Length, nal.Length);
        var decoder = new VideoPayloadDecoder(new byte[16]);
        decoder.Reset(0);
        Assert.True(decoder.TryDecode(frame, VideoCodec.H264, false, out var payload, out _));
        Assert.Equal(new byte[] { 0, 0, 0, 1, 0x65, 0x88, 0x84, 0x55 }, payload);
        Assert.Equal(VideoDecryptMode.None, decoder.SelectedMode);
    }

    [Theory]
    [InlineData((int)VideoDecryptMode.None, 16, 3, 8)]
    [InlineData((int)VideoDecryptMode.None, 20, 4, 8)]
    [InlineData((int)VideoDecryptMode.None, 16, 4, 1)]
    [InlineData((int)VideoDecryptMode.Selective64Of80, 16, 4, 8)]
    [InlineData((int)VideoDecryptMode.Selective64Of80, 20, 3, 8)]
    [InlineData((int)VideoDecryptMode.FullBlocks, 16, 4, 8)]
    public void PreservesPaddedH264InterFramesDuringDetectionAndAfterSelection(
        int encryptionModeValue, int headerSize, int startCodeSize, int padding)
    {
        var encryptionMode = (VideoDecryptMode)encryptionModeValue;
        byte[] key = Enumerable.Range(1, 16).Select(i => (byte)i).ToArray();
        byte[] nal = Enumerable.Repeat((byte)0x55, 96).ToArray();
        nal[0] = 0x41; // H.264 non-IDR slice (NAL type 1).
        byte[] expected = [0, 0, 0, 1, ..nal];

        byte[] padded = new byte[padding + startCodeSize + nal.Length];
        padded[padding + startCodeSize - 1] = 1;
        Array.Copy(nal, 0, padded, padded.Length - nal.Length, nal.Length);
        bool encrypted = encryptionMode != VideoDecryptMode.None;
        byte[] media = encrypted ? Encrypt(padded, key, encryptionMode) : padded;
        byte[] frame = new byte[headerSize + media.Length];
        Array.Copy(media, 0, frame, headerSize, media.Length);

        var decoder = new VideoPayloadDecoder(key);
        decoder.Reset(encryptionMode switch
        {
            VideoDecryptMode.Selective64Of80 => (ushort)20,
            VideoDecryptMode.FullBlocks => (ushort)21,
            _ => (ushort)0
        });

        Assert.True(decoder.TryDecode(frame, VideoCodec.H264, encrypted,
            out var first, out _));
        Assert.Equal(expected, first);
        Assert.Equal(encryptionMode, decoder.SelectedMode);

        // A subsequent frame travels through the cached-candidate fast path.
        Assert.True(decoder.TryDecode(frame, VideoCodec.H264, encrypted,
            out var second, out bool selectionChanged));
        Assert.Equal(expected, second);
        Assert.False(selectionChanged);
    }

    [Theory]
    [InlineData(VideoCodec.H264, 0x60, 0x55)] // Invalid H.264 NAL type 0.
    [InlineData(VideoCodec.H265, 0x26, 0x00)] // Invalid HEVC temporal_id_plus1.
    public void RejectsPaddedInvalidNalUnitsDuringDetectionAndAfterSelection(
        VideoCodec codec, int nalHeader0, int nalHeader1)
    {
        var decoder = new VideoPayloadDecoder(new byte[16]);
        decoder.Reset(0);
        // Both candidate header sizes leave padding before the invalid NAL.
        byte[] invalid = new byte[16 + 8 + 4 + 4];
        invalid[16 + 8 + 3] = 1;
        invalid[16 + 8 + 4] = (byte)nalHeader0;
        invalid[16 + 8 + 5] = (byte)nalHeader1;
        invalid[^2] = 0x55;
        invalid[^1] = 0x55;

        Assert.False(decoder.TryDecode(invalid, codec, false, out var first, out _));
        Assert.Empty(first);
        Assert.Equal(int.MinValue, decoder.LastScore);

        byte[] valid = codec == VideoCodec.H264
            ? [0, 0, 0, 1, 0x65, 0x88, 0x84, 0x55]
            : BuildHevcAccessUnit();
        byte[] frame = new byte[16 + valid.Length];
        Array.Copy(valid, 0, frame, 16, valid.Length);
        Assert.True(decoder.TryDecode(frame, codec, false, out _, out _));

        Assert.False(decoder.TryDecode(invalid, codec, false, out var second, out _));
        Assert.Empty(second);
        Assert.Equal(int.MinValue, decoder.LastScore);
    }

    [Theory]
    [InlineData(VideoCodec.H264, 24, 0x41, 0x55)]
    [InlineData(VideoCodec.H265, 8, 0x02, 0x01)]
    public void KeepsExistingConfidenceRequirementOutsideLegacyH264PaddingWindow(
        VideoCodec codec, int padding, int nalHeader0, int nalHeader1)
    {
        var decoder = new VideoPayloadDecoder(new byte[16]);
        decoder.Reset(0);
        byte[] frame = new byte[16 + padding + 4 + 4];
        frame[16 + padding + 3] = 1;
        frame[16 + padding + 4] = (byte)nalHeader0;
        frame[16 + padding + 5] = (byte)nalHeader1;
        frame[^2] = 0x55;
        frame[^1] = 0x55;

        Assert.False(decoder.TryDecode(frame, codec, false, out var payload, out _));
        Assert.Empty(payload);
    }

    [Fact]
    public void RejectsPayloadWithoutAnnexBUnits()
    {
        byte[] key = new byte[16];
        var decoder = new VideoPayloadDecoder(key);
        decoder.Reset(communicationVersion: 0);

        Assert.False(decoder.TryDecode(
            Enumerable.Repeat((byte)0xAA, 512).ToArray(),
            VideoCodec.H265,
            encrypted: true,
            out _,
            out _));
    }

    [Fact]
    public void ParsesDimensionsFromRealHevcSps()
    {
        byte[] sps = null;
        AnnexB.Parse(
            BuildHevcAccessUnit(),
            VideoCodec.H265,
            (type, nal) =>
            {
                if (type == 33) sps = nal;
            });

        Assert.NotNull(sps);
        Assert.True(HevcSpsParser.TryGetDimensions(sps, out int width, out int height));
        Assert.Equal(64, width);
        Assert.Equal(64, height);
    }

    internal static byte[] BuildHevcAccessUnit()
    {
        // One real 64x64 x265 keyframe with VPS/SPS/PPS and no metadata SEI.
        return Convert.FromBase64String(
            "AAAAAUABDAH//wFgAAADAJAAAAMAAAMAHpWYCQAAAAFCAQEBYAAAAwCQ" +
            "AAADAAADAB6gIIEFllZpJMrwFoCAAAADAIAAAAMAhAAAAAFEAcFytCJ" +
            "AAAABKAGvE4DmaOP//RfPx/bP");
    }

    private static byte[] Encrypt(
        byte[] plaintext,
        byte[] key,
        VideoDecryptMode mode)
    {
        byte[] encrypted = (byte[])plaintext.Clone();
        using var aes = Aes.Create();
        aes.Key = key;
        aes.Mode = CipherMode.ECB;
        aes.Padding = PaddingMode.None;
        using var encryptor = aes.CreateEncryptor();

        if (mode == VideoDecryptMode.FullBlocks)
        {
            int length = encrypted.Length / 16 * 16;
            encryptor.TransformBlock(encrypted, 0, length, encrypted, 0);
            return encrypted;
        }

        for (int offset = 0; offset + 64 <= encrypted.Length; offset += 80)
        {
            for (int block = 0; block < 4; block++)
            {
                int blockOffset = offset + block * 16;
                encryptor.TransformBlock(
                    encrypted, blockOffset, 16, encrypted, blockOffset);
            }
        }

        return encrypted;
    }
}
