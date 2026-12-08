using System.Security.Cryptography;
using System.Text.RegularExpressions;
namespace Monoshare;

public enum FileKind { Video, Image, Audio, Other }

internal static partial class SharePolicy
{
    // A link ends after IdleLifetime without any request or running download, and after MaxLifetime in any case.
    // Sharing the same file again stops it earlier.
    public static readonly TimeSpan IdleLifetime = TimeSpan.FromMinutes(20), MaxLifetime = TimeSpan.FromHours(24);
    public static bool Expired(TimeSpan sinceStart, TimeSpan sinceActivity, bool downloading) => sinceStart >= MaxLifetime || (!downloading && sinceActivity >= IdleLifetime);
    // A browser or Discord's proxy opens one or two connections per viewer.
    public const int MaxConnections = 6;
    // Discord shows a player only if the whole video has arrived about 10 s after it fetched the page,
    // whatever the size (done after 8-9 s worked for 20 and 40 MB; after 11-14 s failed for 20, 29 and 50 MB).
    // Discord itself sometimes waits up to 5 s before it starts the video download. So the embed video gets
    // as many bytes as this PC's upload sends in EmbedSeconds; 10 MB until the upload has been measured,
    // never more than the largest size tested.
    public const double EmbedSeconds = 4;
    public const long DefaultEmbedBytes = 10L << 20, MinEmbedBytes = 4L << 20, MaxEmbedBytes = 40L << 20;
    const int MinEmbedBitrate = 500_000, AudioOverhead = 200_000;
    public static long EmbedBudget(double uploadBytesPerSecond) => uploadBytesPerSecond <= 0 ? DefaultEmbedBytes : Math.Clamp((long)(uploadBytesPerSecond * EmbedSeconds), MinEmbedBytes, MaxEmbedBytes);
    // Video bitrate for the embed copy: the budget spread over the clip, minus audio and container overhead.
    public static int EmbedVideoBitrate(TimeSpan duration, long budget) => (int)Math.Clamp(budget * 8 / Math.Max(1, duration.TotalSeconds) - AudioOverhead, MinEmbedBitrate, 12_000_000);
    // Past this length even the lowest bitrate overshoots the budget: Discord would not play the copy, so none is made.
    public static bool FitsEmbed(TimeSpan duration, long budget) => duration > TimeSpan.Zero && duration.TotalSeconds * (MinEmbedBitrate + AudioOverhead) / 8 <= budget;
    // Audio shares embed as a still picture with the sound (Discord plays og:video only, never og:audio).
    // A still frame costs almost nothing, so the budget goes to 128 kbps AAC plus a margin for the picture and container.
    public const int StillVideoBitrate = 64_000, StillAudioBytesPerSecond = 16_000;
    public static bool FitsStill(TimeSpan duration, long budget) => duration > TimeSpan.Zero && duration.TotalSeconds * (StillVideoBitrate / 8 + StillAudioBytesPerSecond) <= budget;
    // Highest resolution that still looks clean at that bitrate (30 fps).
    public static int EmbedHeight(int bitrate) => bitrate >= 6_000_000 ? 1080 : bitrate >= 2_000_000 ? 720 : 540;
    // Upload speed from a finished transfer: short ones mostly measure latency and are ignored. The estimate
    // follows new measurements halfway, so one slow transfer (another viewer at the same time) does not halve it.
    public const long MinMeasureBytes = 4L << 20;
    public static double UpdateUploadEstimate(double previous, long bytes, TimeSpan elapsed)
    {
        if (bytes < MinMeasureBytes || elapsed <= TimeSpan.Zero) return previous;
        double measured = bytes / elapsed.TotalSeconds;
        return previous <= 0 ? measured : (previous + measured) / 2;
    }

    static readonly string[] VideoExtensions = [".mp4", ".m4v", ".mov", ".mkv", ".webm", ".avi", ".wmv"];
    static readonly string[] ImageExtensions = [".jpg", ".jpeg", ".png", ".gif", ".webp", ".bmp", ".tif", ".tiff", ".heic"];
    static readonly string[] AudioExtensions = [".mp3", ".m4a", ".aac", ".wav", ".flac", ".ogg", ".opus", ".wma"];
    public static FileKind Kind(string path)
    {
        var ext = Path.GetExtension(path).ToLowerInvariant();
        return VideoExtensions.Contains(ext) ? FileKind.Video : ImageExtensions.Contains(ext) ? FileKind.Image : AudioExtensions.Contains(ext) ? FileKind.Audio : FileKind.Other;
    }
    // Only types every browser and Discord show are served inline. Everything else, including HTML and SVG,
    // is an attachment so a shared file can never run script on the link's origin.
    public static (string Type, bool Inline) Mime(string path) => Path.GetExtension(path).ToLowerInvariant() switch
    {
        ".mp4" or ".m4v" => ("video/mp4", true),
        ".webm" => ("video/webm", true),
        ".jpg" or ".jpeg" => ("image/jpeg", true),
        ".png" => ("image/png", true),
        ".gif" => ("image/gif", true),
        ".webp" => ("image/webp", true),
        ".mp3" => ("audio/mpeg", true),
        ".m4a" => ("audio/mp4", true),
        ".wav" => ("audio/wav", true),
        ".flac" => ("audio/flac", true),
        ".ogg" or ".opus" => ("audio/ogg", true),
        _ => ("application/octet-stream", false),
    };
    // Types a browser shows itself, served inline only for the page's View button (?view). The server sandboxes
    // everything but PDF into an opaque origin, so shared HTML or SVG still cannot run script on the link's origin.
    public static string? ViewType(string path) => Path.GetExtension(path).ToLowerInvariant() switch
    {
        ".pdf" => "application/pdf",
        ".html" or ".htm" => "text/html",
        ".svg" => "image/svg+xml",
        ".txt" or ".md" or ".log" or ".csv" or ".json" or ".xml" or ".ini" or ".yml" or ".yaml" => "text/plain; charset=utf-8",
        _ => null,
    };
    // Images Discord and browsers render directly as og:image (small enough for Discord's proxy to fetch quickly).
    public static bool DirectImage(string path, long size) => Mime(path) is (var type, true) && type.StartsWith("image/") && size <= 8L << 20;

    public static string NewToken() => Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
    // Unguessable path: the random tunnel host alone is not a secret once posted somewhere. The sub-paths are fixed
    // ASCII so the server compares raw bytes without percent-encoding questions; the real name goes in headers.
    public static string PagePath(string token) => $"/{token}";
    public static string FilePath(string token, string file) => $"/{token}/file{SafeExtension(file)}";
    public static string ImagePath(string token) => $"/{token}/preview.jpg";
    public static string EmbedPath(string token) => $"/{token}/embed.mp4";
    static string SafeExtension(string file) { var ext = Path.GetExtension(file).ToLowerInvariant(); return ext.Length is > 1 and <= 10 && ext.Skip(1).All(char.IsAsciiLetterOrDigit) ? ext : ""; }
    // RFC 6266/5987: ASCII fallback plus the exact UTF-8 name.
    public static string Disposition(string file, bool inline)
    {
        var name = Path.GetFileName(file);
        var ascii = new string(name.Select(c => c is >= ' ' and < (char)127 and not ('"' or '\\') ? c : '_').ToArray());
        return $"{(inline ? "inline" : "attachment")}; filename=\"{ascii}\"; filename*=UTF-8''{Uri.EscapeDataString(name)}";
    }
    public static string Size(long bytes) => bytes switch
    {
        < 1L << 10 => $"{bytes} B",
        < 1L << 20 => string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{bytes / 1024.0:0.#} KB"),
        < 1L << 30 => string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{bytes / (1024.0 * 1024):0.#} MB"),
        _ => string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{bytes / (1024.0 * 1024 * 1024):0.##} GB"),
    };

    [GeneratedRegex(@"https://(?!api\.)[a-z0-9-]+\.trycloudflare\.com", RegexOptions.IgnoreCase)] private static partial Regex QuickTunnelUrl();
    // cloudflared prints the assigned quick tunnel host in a log box; its API host is not a tunnel.
    public static string? FindQuickTunnelUrl(string logLine) { var m = QuickTunnelUrl().Match(logLine); return m.Success ? m.Value.ToLowerInvariant() : null; }
}
