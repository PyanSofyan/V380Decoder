using System.Diagnostics;
using System.Text.RegularExpressions;

namespace V380Decoder.src;

internal sealed record FFmpegInstallation(string Path, bool H264Snapshots, bool HevcSnapshots, bool H264Compatibility, bool MjpegCompatibility = false, bool AacAudio = false)
{
    internal bool Snapshots => H264Snapshots || HevcSnapshots;
}

// Resolve once per application, without invoking a shell or searching the working directory.
internal static class FFmpegResolver
{
    private static Lazy<FFmpegInstallation> installation = new(() => Find(null));
    internal static FFmpegInstallation Current => installation.Value;

    internal static void Configure(string explicitPath)
    {
        installation = new(() => Find(explicitPath));
        if (!string.IsNullOrWhiteSpace(explicitPath) && Current == null)
            throw new ArgumentException("The configured --ffmpeg-path is not a usable FFmpeg executable.");
    }

    internal static IEnumerable<string> Candidates(string explicitPath, string appDirectory, string path)
    {
        string name = OperatingSystem.IsWindows() ? "ffmpeg.exe" : "ffmpeg";
        if (!string.IsNullOrWhiteSpace(explicitPath))
        {
            yield return System.IO.Path.GetFullPath(explicitPath);
            yield break; // an explicit override must not silently select another executable
        }
        yield return System.IO.Path.Combine(appDirectory, name);
        foreach (string entry in (path ?? "").Split(System.IO.Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
            if (System.IO.Path.IsPathFullyQualified(entry))
                yield return System.IO.Path.Combine(entry, name);
    }

    internal static FFmpegInstallation Resolve(IEnumerable<string> candidates, Func<string, FFmpegInstallation> probe)
    {
        foreach (string candidate in candidates.Distinct(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal))
        {
            var result = probe(candidate);
            if (result != null) return result;
        }
        return null;
    }

    private static FFmpegInstallation Find(string explicitPath) => Resolve(
        Candidates(explicitPath, AppContext.BaseDirectory, Environment.GetEnvironmentVariable("PATH")), Probe);

    private static FFmpegInstallation Probe(string path)
    {
        if (!File.Exists(path)) return null;
        try
        {
            string encoders = Query(path, "-encoders");
            string decoders = Query(path, "-decoders");
            if (encoders == null || decoders == null) return null;
            bool Has(string output, string codec, char kind = 'V') => Regex.IsMatch(output, @"(?m)^\s*" + kind + @"[.A-Z]{5}\s+" + codec + @"\s");
            bool h264 = Has(decoders, "h264"), hevc = Has(decoders, "hevc"), jpeg = Has(encoders, "mjpeg");
            bool x264 = Has(encoders, "libx264");
            return new(path, h264 && jpeg, hevc && jpeg, hevc && x264, Has(decoders, "mjpeg") && x264, Has(decoders, "aac", 'A') && Has(encoders, "pcm_s16le", 'A'));
        }
        catch (Exception ex) when (ex is IOException or System.ComponentModel.Win32Exception or InvalidOperationException or OperationCanceledException)
        { return null; }
    }

    private static string Query(string path, string option)
    {
        using var process = Process.Start(StartInfo(path, "-hide_banner", option));
        if (process == null) return null;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        try
        {
            Task<string> output = process.StandardOutput.ReadToEndAsync(timeout.Token);
            Task errors = process.StandardError.BaseStream.CopyToAsync(Stream.Null, timeout.Token);
            Task.WhenAll(output, errors, process.WaitForExitAsync(timeout.Token)).WaitAsync(timeout.Token).GetAwaiter().GetResult();
            return process.ExitCode == 0 ? output.Result : null;
        }
        finally { Kill(process); }
    }

    internal static ProcessStartInfo StartInfo(string path, params string[] arguments)
    {
        var info = new ProcessStartInfo(path)
        {
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true
        };
        foreach (string argument in arguments) info.ArgumentList.Add(argument);
        return info;
    }

    internal static void Kill(Process process)
    {
        try { if (!process.HasExited) { process.Kill(entireProcessTree: true); process.WaitForExit(1000); } }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException) { }
    }
}
