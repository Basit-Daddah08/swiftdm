using System.Net.Http.Headers;
using System.Text.RegularExpressions;

namespace SwiftDM.Core;

public static class SecurityAndPaths
{
    private static readonly HashSet<string> ReservedWindowsNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9"
    };

    private static readonly Dictionary<string, (string Category, string Description)> ExtensionMap =
        new(StringComparer.OrdinalIgnoreCase)
        {
            // Video
            [".mp4"] = ("Video", "MP4 video"),
            [".mkv"] = ("Video", "Matroska video"),
            [".webm"] = ("Video", "WebM video"),
            [".mov"] = ("Video", "QuickTime video"),
            [".avi"] = ("Video", "AVI video"),
            [".flv"] = ("Video", "Flash video"),
            [".wmv"] = ("Video", "Windows Media video"),
            [".m4v"] = ("Video", "M4V video"),
            [".ts"] = ("Video", "MPEG transport stream"),
            [".m3u8"] = ("Video", "HLS video stream"),
            [".mpd"] = ("Video", "DASH video stream"),

            // Music
            [".mp3"] = ("Music", "MP3 audio"),
            [".flac"] = ("Music", "FLAC lossless audio"),
            [".wav"] = ("Music", "WAV audio"),
            [".aac"] = ("Music", "AAC audio"),
            [".m4a"] = ("Music", "M4A audio"),
            [".ogg"] = ("Music", "OGG audio"),
            [".opus"] = ("Music", "Opus audio"),
            [".wma"] = ("Music", "Windows Media audio"),

            // Documents
            [".pdf"] = ("Documents", "PDF document"),
            [".doc"] = ("Documents", "Word document"),
            [".docx"] = ("Documents", "Word document"),
            [".xls"] = ("Documents", "Excel spreadsheet"),
            [".xlsx"] = ("Documents", "Excel spreadsheet"),
            [".ppt"] = ("Documents", "PowerPoint presentation"),
            [".pptx"] = ("Documents", "PowerPoint presentation"),
            [".txt"] = ("Documents", "Text file"),
            [".md"] = ("Documents", "Markdown document"),
            [".csv"] = ("Documents", "CSV data file"),
            [".json"] = ("Documents", "JSON data file"),
            [".epub"] = ("Documents", "EPUB e-book"),

            // Compressed
            [".zip"] = ("Compressed", "Compressed archive"),
            [".rar"] = ("Compressed", "RAR archive"),
            [".7z"] = ("Compressed", "7-Zip archive"),
            [".tar"] = ("Compressed", "TAR archive"),
            [".gz"] = ("Compressed", "Gzip archive"),
            [".tgz"] = ("Compressed", "Compressed TAR archive"),
            [".bz2"] = ("Compressed", "Bzip2 archive"),
            [".xz"] = ("Compressed", "XZ archive"),
            [".zst"] = ("Compressed", "Zstandard archive"),

            // Programs
            [".exe"] = ("Programs", "Windows application"),
            [".msi"] = ("Programs", "Windows installer"),
            [".msix"] = ("Programs", "Windows app package"),
            [".iso"] = ("Programs", "Disk image"),
            [".img"] = ("Programs", "Disk image"),
            [".dmg"] = ("Programs", "macOS disk image"),
            [".deb"] = ("Programs", "Debian package"),
            [".rpm"] = ("Programs", "RPM package"),
            [".apk"] = ("Programs", "Android package"),
            [".appimage"] = ("Programs", "AppImage executable")
        };

    public static bool TryValidateHttpUrl(string? rawUrl, out Uri? uri, out string? error)
    {
        uri = null;
        error = null;

        if (string.IsNullOrWhiteSpace(rawUrl))
        {
            error = "URL is empty.";
            return false;
        }

        var trimmed = rawUrl.Trim();
        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var parsed))
        {
            error = "Invalid URL format.";
            return false;
        }

        if (!string.Equals(parsed.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(parsed.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            error = $"Unsupported URL scheme '{parsed.Scheme}'. Only http and https are allowed.";
            return false;
        }

        if (string.IsNullOrWhiteSpace(parsed.Host))
        {
            error = "URL must include a valid host.";
            return false;
        }

        uri = parsed;
        return true;
    }

    public static string SanitizeFileName(string? rawName, string fallback = "download.bin")
    {
        if (string.IsNullOrWhiteSpace(rawName))
            return fallback;

        // Strip any path traversal components by taking only the final segment after / or \
        var cleaned = rawName.Trim();
        var slashIdx = Math.Max(cleaned.LastIndexOf('/'), cleaned.LastIndexOf('\\'));
        if (slashIdx >= 0 && slashIdx < cleaned.Length - 1)
            cleaned = cleaned[(slashIdx + 1)..];
        else if (slashIdx == cleaned.Length - 1)
            cleaned = string.Empty;

        // Remove control chars and invalid filename chars
        var invalid = Path.GetInvalidFileNameChars();
        var chars = cleaned
            .Where(c => c >= 32 && !invalid.Contains(c) && c != ':' && c != '*' && c != '?' && c != '"' && c != '<' && c != '>' && c != '|')
            .ToArray();

        cleaned = new string(chars).Trim().Trim('.');

        // Collapse accidental ".." sequences
        while (cleaned.Contains("..", StringComparison.Ordinal))
            cleaned = cleaned.Replace("..", ".", StringComparison.Ordinal);

        if (string.IsNullOrWhiteSpace(cleaned))
            return fallback;

        // Protect against Windows reserved device names (CON, PRN, NUL, COM1, etc.)
        var baseName = Path.GetFileNameWithoutExtension(cleaned);
        var ext = Path.GetExtension(cleaned);
        if (ReservedWindowsNames.Contains(baseName))
            cleaned = "_" + baseName + ext;

        // Enforce safe filename length
        if (cleaned.Length > 180)
        {
            var maxBase = Math.Max(1, 180 - ext.Length);
            cleaned = baseName[..Math.Min(baseName.Length, maxBase)] + ext;
        }

        return cleaned;
    }

    public static string ExtractFileNameFromHeadersOrUrl(
        ContentDispositionHeaderValue? contentDisposition,
        Uri uri,
        string? contentType)
    {
        string? raw = null;

        if (contentDisposition is not null)
        {
            raw = contentDisposition.FileNameStar ?? contentDisposition.FileName;
            if (!string.IsNullOrWhiteSpace(raw))
                raw = raw.Trim('"', '\'', ' ');
        }

        if (string.IsNullOrWhiteSpace(raw))
        {
            var pathSegment = Uri.UnescapeDataString(uri.AbsolutePath);
            var candidate = Path.GetFileName(pathSegment);
            if (!string.IsNullOrWhiteSpace(candidate) && candidate != "/")
                raw = candidate;
        }

        if (string.IsNullOrWhiteSpace(raw))
        {
            var ext = GuessExtensionFromMime(contentType);
            raw = $"{uri.Host.Replace('.', '_')}_download{ext}";
        }
        else if (string.IsNullOrEmpty(Path.GetExtension(raw)))
        {
            var ext = GuessExtensionFromMime(contentType);
            if (!string.IsNullOrEmpty(ext))
                raw += ext;
        }

        return SanitizeFileName(raw);
    }

    public static string GuessExtensionFromMime(string? contentType)
    {
        if (string.IsNullOrWhiteSpace(contentType)) return ".bin";
        var mime = contentType.Split(';')[0].Trim().ToLowerInvariant();
        return mime switch
        {
            "application/zip" or "application/x-zip-compressed" => ".zip",
            "application/x-rar-compressed" or "application/vnd.rar" => ".rar",
            "application/x-7z-compressed" => ".7z",
            "application/gzip" => ".gz",
            "application/pdf" => ".pdf",
            "video/mp4" => ".mp4",
            "video/webm" => ".webm",
            "video/x-matroska" => ".mkv",
            "audio/mpeg" => ".mp3",
            "audio/mp4" => ".m4a",
            "audio/flac" => ".flac",
            "audio/ogg" => ".ogg",
            "application/x-msdownload" => ".exe",
            "application/x-msi" => ".msi",
            "application/x-iso9660-image" => ".iso",
            "application/vnd.apple.mpegurl" or "application/x-mpegurl" => ".m3u8",
            "application/dash+xml" => ".mpd",
            "text/plain" => ".txt",
            "application/json" => ".json",
            _ => ".bin"
        };
    }

    public static (string Category, string Description, string ExtBadge) ClassifyFile(string fileName, string? contentType = null)
    {
        var ext = Path.GetExtension(fileName);
        if (!string.IsNullOrWhiteSpace(ext) && ExtensionMap.TryGetValue(ext, out var mapped))
        {
            return (mapped.Category, mapped.Description, FormatExtBadge(ext));
        }

        var mime = contentType?.Split(';')[0].Trim().ToLowerInvariant() ?? string.Empty;
        if (mime.StartsWith("video/", StringComparison.Ordinal))
            return ("Video", "Video file", FormatExtBadge(ext, "VID"));
        if (mime.StartsWith("audio/", StringComparison.Ordinal))
            return ("Music", "Audio file", FormatExtBadge(ext, "AUD"));
        if (mime.Contains("zip") || mime.Contains("compressed") || mime.Contains("tar") || mime.Contains("rar"))
            return ("Compressed", "Compressed archive", FormatExtBadge(ext, "ARC"));
        if (mime.Contains("msdownload") || mime.Contains("installer") || mime.Contains("executable"))
            return ("Programs", "Application", FormatExtBadge(ext, "APP"));

        return ("Documents", "File", FormatExtBadge(ext, "FILE"));
    }

    private static string FormatExtBadge(string? ext, string fallback = "FILE")
    {
        if (string.IsNullOrWhiteSpace(ext)) return fallback;
        var trimmed = ext.TrimStart('.').ToUpperInvariant();
        if (trimmed.Length == 0) return fallback;
        return trimmed.Length <= 4 ? trimmed : trimmed[..4];
    }

    public static string ResolveCategoryDirectory(string baseDir, string category)
    {
        var safeCategory = SanitizeFileName(category, "Downloads");
        return Path.Combine(baseDir, safeCategory);
    }

    public static string EnsureUniqueFilePath(string directory, string fileName, IEnumerable<string>? reservedPaths = null)
    {
        Directory.CreateDirectory(directory);
        var safeName = SanitizeFileName(fileName);
        var reserved = new HashSet<string>(reservedPaths ?? [], StringComparer.OrdinalIgnoreCase);

        var candidate = Path.Combine(directory, safeName);
        if (!File.Exists(candidate) && !File.Exists(candidate + ".swiftdm.part") && !reserved.Contains(candidate))
            return candidate;

        var stem = Path.GetFileNameWithoutExtension(safeName);
        var ext = Path.GetExtension(safeName);

        for (int i = 1; i < 10_000; i++)
        {
            var next = Path.Combine(directory, $"{stem} ({i}){ext}");
            if (!File.Exists(next) && !File.Exists(next + ".swiftdm.part") && !reserved.Contains(next))
                return next;
        }

        return Path.Combine(directory, $"{stem}_{Guid.NewGuid():N}{ext}");
    }

    public static bool IsKnownMediaSite(Uri uri)
    {
        var host = uri.Host.ToLowerInvariant();
        var path = uri.AbsolutePath.ToLowerInvariant();
        if (path.EndsWith(".m3u8") || path.EndsWith(".mpd"))
            return true;

        return host.Contains("youtube.com") ||
               host == "youtu.be" ||
               host.Contains("vimeo.com") ||
               host.Contains("twitch.tv") ||
               host.Contains("dailymotion.com") ||
               host.Contains("soundcloud.com") ||
               host.Contains("tiktok.com") ||
               host.Contains("twitter.com") ||
               host.Contains("x.com") ||
               host.Contains("instagram.com") ||
               host.Contains("reddit.com");
    }

    public static bool IsSafeHeaderName(string name) =>
        !string.IsNullOrWhiteSpace(name) && Regex.IsMatch(name, @"^[A-Za-z0-9\-]+$");
}
