namespace V380Decoder.src
{
    // PCM uses little-endian samples on stdout; the RTP equivalent is L16.
    public enum AudioOutputFormat { Pcma, Pcm, Native, Pcmu, L16 }

    internal static class AudioOutput
    {
        public static AudioOutputFormat Parse(string value) => value?.ToLowerInvariant() switch
        {
            "pcma" => AudioOutputFormat.Pcma,
            "pcmu" => AudioOutputFormat.Pcmu,
            "pcm" => AudioOutputFormat.Pcm,
            "native" => AudioOutputFormat.Native,
            _ => throw new ArgumentException("--audio-format must be pcma, pcmu, pcm, or native.")
        };

        public static string Describe(AudioOutputFormat format, byte rawType) =>
            format == AudioOutputFormat.Native && rawType == 0x18
                ? "AAC-LC/8000/1 (ADTS)" : Describe(format, rawType == 0x16);

        public static string Describe(AudioOutputFormat format, bool ima) => format switch
        {
            AudioOutputFormat.Pcm => "PCM16LE/8000/1",
            AudioOutputFormat.Pcmu => "PCMU/8000/1",
            AudioOutputFormat.L16 => "L16/8000/1",
            AudioOutputFormat.Native when ima => "IMA-ADPCM/8000/1 (256-byte blocks)",
            _ => "PCMA/8000/1"
        };
    }
}

namespace V380Decoder.src
{
    public enum RtspAudioCodec { Pcma, Pcmu, L16 }

    internal static class RtspAudio
    {
        public static RtspAudioCodec FromOutputFormat(AudioOutputFormat format) => format switch
        {
            AudioOutputFormat.Pcma => RtspAudioCodec.Pcma,
            AudioOutputFormat.Pcmu => RtspAudioCodec.Pcmu,
            AudioOutputFormat.Pcm => RtspAudioCodec.L16,
            _ => throw new ArgumentException("--audio-format native is supported only with --output audio.")
        };

        // RFC 3551: static PT 0 and 8; mono L16 at 8 kHz needs a dynamic PT.
        public static byte PayloadType(RtspAudioCodec codec) => codec switch
        {
            RtspAudioCodec.Pcma => 8,
            RtspAudioCodec.Pcmu => 0,
            RtspAudioCodec.L16 => 98,
            _ => throw new ArgumentOutOfRangeException(nameof(codec))
        };
        public static string EncodingName(RtspAudioCodec codec) => codec switch
        {
            RtspAudioCodec.Pcma => "PCMA",
            RtspAudioCodec.Pcmu => "PCMU",
            RtspAudioCodec.L16 => "L16",
            _ => throw new ArgumentOutOfRangeException(nameof(codec))
        };
        public static int BytesPerSample(RtspAudioCodec codec) => codec == RtspAudioCodec.L16 ? 2 : 1;
        public static AudioOutputFormat OutputFormat(RtspAudioCodec codec) => codec switch
        {
            RtspAudioCodec.Pcma => AudioOutputFormat.Pcma,
            RtspAudioCodec.Pcmu => AudioOutputFormat.Pcmu,
            RtspAudioCodec.L16 => AudioOutputFormat.L16,
            _ => throw new ArgumentOutOfRangeException(nameof(codec))
        };
        public static void ValidateOnvif(RtspAudioCodec codec, bool onvif)
        {
            if (onvif && codec == RtspAudioCodec.L16)
                throw new ArgumentException("L16 is supported for standalone RTSP, not ONVIF; select pcma or pcmu.");
        }
    }
}
