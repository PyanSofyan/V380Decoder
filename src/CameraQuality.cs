namespace V380Decoder.src;

public enum CameraQuality { Sd = 0, Hd = 1 }

internal static class CameraQualityOption
{
    internal static CameraQuality Parse(string value) => value?.ToLowerInvariant() switch
    {
        "0" or "sd" => CameraQuality.Sd,
        "1" or "hd" => CameraQuality.Hd,
        _ => throw new ArgumentException("--quality must be sd (0) or hd (1).")
    };

    internal static string Name(CameraQuality quality) => quality switch
    {
        CameraQuality.Sd => "sd",
        CameraQuality.Hd => "hd",
        _ => throw new ArgumentOutOfRangeException(nameof(quality))
    };
}

// Reports the request accepted by the current connection, not measured resolution.
internal sealed record QualityResponse(string RequestedQuality, string ConnectedQuality);
