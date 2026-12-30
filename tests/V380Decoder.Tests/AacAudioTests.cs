using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Security.Cryptography;
using V380Decoder.src;
using Xunit;

namespace V380Decoder.Tests;

public class AacAudioTests
{
    // Generated synthetic 8 kHz mono sine; no device data.
    internal static readonly byte[] Adts = Convert.FromBase64String(
        "//FsQC2f/N4CAExhdmM2MS4xOS4xMDEAAjSnWunI5qr9Zfb9P14XKq9pJHJESRcDMWYcxZhzFmH1r131r13176j3V2r3V2r3V2r+" +
        "2/a/rv2v8b+rTVM01bNNWzFp5mKeaapnMWadja12NzbFp5mKnbKxHL2YeLuqfsUyjjrdmdx9H419+U2uDVumqdsr3HrXberdF2rX" +
        "cqxuOsNyynXspx2NsVxsVxsVxsVZrVZrUa/Rr8+vz6qUqlKpSqUrlL8pVKVSlUSUSUSUSUSUSUSUSUSUSUSUSUSUSUSUSUSUSUSU" +
        "SUSUSUSUSUSUSUSUSUSUSUSU4KcFOHMsssssssssssssssssssssssssssssssssssssssssssssssssssssssssssssssssssss" +
        "ssssssssssssssssssssssssssssssssssssssspkyZAwMDAwMDAwMDAwMDAwMDAwMDAwMDAwMDAwMDAwMDA+P/xbEAnv/wA9J7Z" +
        "sWF1wiHVmRMZZjJCj+M//b/29r1xxctK9/z/6f+f3svUuTf2+3/4f+v6h1Wrj9v2/7f+f6xJpetJl0Yo8DLoxJxy6MUeHh7UFNJf" +
        "TiNA0UGoo3UUUUbqI8Fl+Qucn68F2CBwi+sK5xnXC4w3XB8JN8fT8np9Hl6y5kWMxa4StqJ9gvWKyGZj5Ye0YGasDJlnllr2zZ2X" +
        "vs2Rb2zZsI76RcI2iXF/2nsI7NmyPa/I33i2RuuhpXxV3cs55lyn1JPUJumS1Iegd4B3gtPL05+nOkxHsSBGybxg4C2wXfZvv3a7" +
        "rCO28jrpc5555551CdSlTzzz7J1G+jfRRS/OpetKH/T0cbXYN8TtUsrRC9Tn9x/VUdMGy8d7JS2N1Ra+jAwMSJXiQMqciQg+z5bO" +
        "PGtyaeXg//FsQCBf/ADa861wNImh3y/+OKn2/t/7W03d3JcuJLJeOeGDpkiEpFCiK1kVGIgC+cO+3Z2CSCIkEGzoc3d+/bf8v/j9" +
        "95pcG/srAGGGGLAVKlYVlKKYiaoNGU9T06kc29uu2ncR419Z/AnWxLhUABxr2r2r2To3FfZxTJVWVjVU4o62ampqWSTK11/ytFLG" +
        "gppxQUUcaCmnFBR14QU08QUFPaCgqogoKcaCmnFc0CnhBQV4goKTWgoK9gUFPaCgr2BQUtwUFUUCgpdsIK7hXIluNBcXCgp+16L0" +
        "U++qDg+A6V0qXdy8pP7qxCAaYewDTCwZIhET+0DAANEPPAzh3gQO//FsQB2f/ADeM6BWFiWOiqsyOk88/MX4//q//++qXzrNfbzz" +
        "+PX1+hV8fb71IqAIgih84YgiCJKmyL1MKxV01010kBGRkbtXyuprprpYXM5Y6kmlnLAo5pawZ0AZ0tncrGAFwTy9PLLC16henl6Y" +
        "pkqZiaFGFGFGFGFfBRhRhRrpq6urq6v+OKurq6vndXV1dKAF+oAaBdXXbm6uhXd4yLq6cLq6uifaASCcAiEA90PcAXkAa/vgBYA1" +
        "9gBfPIDHtABIA1NoCujEA36gBPbQAr02gAYc8gI+5ABrgCgBukA3cEAvkADw9gBvgHA=");

    internal static byte[] Frame(uint id, byte[] media, int header = 16, bool encrypted = false)
    {
        byte[] frame = new byte[header + media.Length];
        BinaryPrimitives.WriteUInt32LittleEndian(frame, id);
        media.CopyTo(frame, header);
        int aligned = media.Length / 16 * 16;
        if (encrypted && aligned > 0)
        {
            using var aes = Aes.Create();
            aes.Key = new byte[16];
            aes.EncryptEcb(media.AsSpan(0, aligned), PaddingMode.None).CopyTo(frame, header);
        }
        return frame;
    }

    [Theory]
    [InlineData(16, false)]
    [InlineData(18, false)]
    [InlineData(20, false)]
    [InlineData(16, true)]
    [InlineData(18, true)]
    [InlineData(20, true)]
    public void ConfirmsUniqueFramesOnlyAndPreservesAdts(int header, bool encrypted)
    {
        var decoder = new AacPayloadDecoder(new byte[16]);
        byte[] first = Frame(1, Adts, header, encrypted);
        Assert.False(decoder.TryExtract(first, encrypted, out _, out _));
        Assert.False(decoder.TryExtract(first, encrypted, out _, out _));
        Assert.Equal(AudioDecodeStatus.Duplicate, decoder.Status);
        Assert.True(decoder.TryExtract(Frame(2, Adts, header, encrypted), encrypted, out var output, out var change));
        Assert.True(change);
        Assert.Equal(header, decoder.HeaderSize);
        Assert.Equal(encrypted, decoder.Decrypts);
        Assert.Equal(Adts, output);
        Assert.False(decoder.TryExtract(Frame(3, Adts[..^1], header, encrypted), encrypted, out _, out _));
        Assert.False(decoder.TryExtract(Frame(4, Adts, header, encrypted), encrypted, out _, out _));
        Assert.True(decoder.TryExtract(Frame(5, Adts, header, encrypted), encrypted, out _, out _));
        decoder.Reset();
        Assert.False(decoder.TryExtract(first, encrypted, out _, out _));
    }

    [Fact]
    public void RejectsUnknownAndIncompleteFormats()
    {
        Assert.True(AacPayloadDecoder.ValidAdts(Adts));
        Assert.False(AacPayloadDecoder.ValidAdts(Adts[..^1]));
        Assert.False(AacPayloadDecoder.ValidAdts([..Adts, 0]));
        Assert.False(AacPayloadDecoder.ValidAdts(new byte[AudioPayloadDecoder.MaxMediaBytes + 1]));
        foreach ((int offset, byte mask) in new (int, byte)[] { (0, 1), (1, 2), (2, 0x40), (2, 4), (3, 0xC0), (6, 1) })
        {
            var broken = Adts.ToArray();
            broken[offset] ^= mask;
            Assert.False(AacPayloadDecoder.ValidAdts(broken));
        }
    }

    [Fact]
    public void NativeOutputAndVideoOnlyKeepExistingContract()
    {
        using var client = new V380Client("127.0.0.1", 8800, 1, "test", "test",
            SourceStream.Lan, OutputMode.Audio, false, AudioOutputFormat.Native);
        using var stdout = new MemoryStream();
        client.HandleAudioFrame(0x18, Frame(1, Adts), false, OutputMode.Video, null, stdout);
        client.HandleAudioFrame(0x18, Frame(2, Adts), false, OutputMode.Audio, null, stdout);
        Assert.Empty(stdout.ToArray());
        client.HandleAudioFrame(0x18, Frame(3, Adts), false, OutputMode.Audio, null, stdout);
        Assert.Equal(Adts, stdout.ToArray());
        client.HandleAudioFrame(0x1A, Frame(4, [0xD5, 0x55]), false, OutputMode.Audio, null, stdout);
        Assert.Equal(Adts, stdout.ToArray());
        Assert.Equal("AAC_ADTS", CameraMonitoring.AudioCodecName(0x18, AudioOutputFormat.Native));
        Assert.Equal(Adts.Length, client.GetMetrics("Test", null, 8080, 8554).audio_bytes_total);
    }

    [Fact]
    public async Task PersistentDecoderProducesSamplesBeforeInputCloses()
    {
        Assert.True(FFmpegResolver.Current?.AacAudio == true, "FFmpeg AAC decoder required");
        var samples = new ConcurrentQueue<byte[]>();
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var worker = new AacPcmDecoder(pcm =>
        {
            samples.Enqueue(pcm);
            if (samples.Count >= 4) ready.TrySetResult();
        });
        try
        {
            Assert.True(worker.TryWrite(Adts));
            // No EOF: decoding live audio must not wait for stream closure.
            await ready.Task.WaitAsync(TimeSpan.FromSeconds(15));
            Assert.All(samples, pcm => Assert.Equal(2048, pcm.Length));
            Assert.Contains(samples.SelectMany(x => x), b => b != 0);
        }
        finally
        {
            worker.Stop();
            await worker.Completion.WaitAsync(TimeSpan.FromSeconds(10));
        }
        Assert.False(worker.TryWrite(Adts));
    }

    [Fact]
    public async Task MissingDecoderFailsWithoutPublishing()
    {
        var worker = new AacPcmDecoder(_ => throw new InvalidOperationException("Unexpected audio"),
            Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString(), "ffmpeg"));
        await worker.Completion.WaitAsync(TimeSpan.FromSeconds(10));
        worker.Stop();
        Assert.False(worker.TryWrite(Adts));
    }

    [Fact]
    public void NormalizesPcmToExistingWireFormats()
    {
        byte[] pcm = [0, 0, 0x34, 0x12, 0xDC, 0xFE];
        Assert.Equal(pcm, AacPcmDecoder.ConvertPcm(pcm, AudioOutputFormat.Pcm));
        Assert.Equal(new byte[] { 0, 0, 0x12, 0x34, 0xFE, 0xDC },
            AacPcmDecoder.ConvertPcm(pcm, AudioOutputFormat.L16));
        Assert.Equal(new byte[] { ImaAdpcm.EncodeAlaw(0), ImaAdpcm.EncodeAlaw(0x1234), ImaAdpcm.EncodeAlaw(-292) },
            AacPcmDecoder.ConvertPcm(pcm, AudioOutputFormat.Pcma));
        Assert.Equal(new byte[] { ImaAdpcm.EncodeMulaw(0), ImaAdpcm.EncodeMulaw(0x1234), ImaAdpcm.EncodeMulaw(-292) },
            AacPcmDecoder.ConvertPcm(pcm, AudioOutputFormat.Pcmu));
    }
}
