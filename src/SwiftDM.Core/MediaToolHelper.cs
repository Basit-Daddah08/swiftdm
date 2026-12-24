using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace SwiftDM.Core;

public static partial class MediaToolHelper
{
    public static string? FindExecutable(string name)
    {
        var pathEnv = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
        var exts = OperatingSystem.IsWindows() ? new[] { ".exe", ".cmd", ".bat", "" } : new[] { "" };

        foreach (var dir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            foreach (var ext in exts)
            {
                var candidate = Path.Combine(dir.Trim(), name + ext);
                if (File.Exists(candidate))
                    return candidate;
            }
        }

        // Also check common local user tool locations on Windows
        if (OperatingSystem.IsWindows())
        {
            var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            var extras = new[]
            {
                Path.Combine(localAppData, "Programs", "Python", "Python313", "Scripts", name + ".exe"),
                Path.Combine(localAppData, "Programs", "Python", "Python312", "Scripts", name + ".exe"),
                Path.Combine(localAppData, "Microsoft", "WinGet", "Links", name + ".exe"),
                Path.Combine(userProfile, "scoop", "shims", name + ".exe"),
                Path.Combine("C:\\ffmpeg\\bin", name + ".exe")
            };
            foreach (var p in extras)
            {
                if (File.Exists(p))
                    return p;
            }
        }

        return null;
    }

    public static bool IsYtDlpAvailable => FindExecutable("yt-dlp") is not null;
    public static bool IsFfmpegAvailable => FindExecutable("ffmpeg") is not null;

    public static async Task<(string Title, List<MediaFormatOption> Formats)?> ProbeMediaPageAsync(
        string url,
        CancellationToken ct)
    {
        var ytDlp = FindExecutable("yt-dlp");
        if (ytDlp is null) return null;

        var psi = new ProcessStartInfo
        {
            FileName = ytDlp,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        psi.ArgumentList.Add("--dump-single-json");
        psi.ArgumentList.Add("--no-playlist");
        psi.ArgumentList.Add("--no-warnings");
        psi.ArgumentList.Add("--");
        psi.ArgumentList.Add(url);

        using var proc = Process.Start(psi);
        if (proc is null) return null;

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(20));

        var stdoutTask = proc.StandardOutput.ReadToEndAsync(timeoutCts.Token);
        var stderrTask = proc.StandardError.ReadToEndAsync(timeoutCts.Token);

        try
        {
            await proc.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            try { proc.Kill(entireProcessTree: true); } catch { }
            return null;
        }

        if (proc.ExitCode != 0)
            return null;

        var stdout = await stdoutTask.ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(stdout))
            return null;

        using var doc = JsonDocument.Parse(stdout);
        var root = doc.RootElement;
        var title = root.TryGetProperty("title", out var tProp) && tProp.ValueKind == JsonValueKind.String
            ? tProp.GetString() ?? "video"
            : "video";

        var formats = new List<MediaFormatOption>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (root.TryGetProperty("formats", out var fmtsProp) && fmtsProp.ValueKind == JsonValueKind.Array)
        {
            var candidates = new List<(int Height, string Id, string Label, string Ext, long? Size, string? DirectUrl, bool IsAudioOnly)>();
            foreach (var f in fmtsProp.EnumerateArray())
            {
                var fid = f.TryGetProperty("format_id", out var idP) ? idP.GetString() : null;
                if (string.IsNullOrWhiteSpace(fid)) continue;

                var ext = f.TryGetProperty("ext", out var extP) ? extP.GetString() ?? "mp4" : "mp4";
                var vcodec = f.TryGetProperty("vcodec", out var vcP) ? vcP.GetString() ?? "none" : "none";
                var acodec = f.TryGetProperty("acodec", out var acP) ? acP.GetString() ?? "none" : "none";
                var height = f.TryGetProperty("height", out var hP) && hP.ValueKind == JsonValueKind.Number ? hP.GetInt32() : 0;

                long? size = null;
                if (f.TryGetProperty("filesize", out var fsP) && fsP.ValueKind == JsonValueKind.Number)
                    size = fsP.GetInt64();
                else if (f.TryGetProperty("filesize_approx", out var fsaP) && fsaP.ValueKind == JsonValueKind.Number)
                    size = fsaP.GetInt64();

                var directUrl = f.TryGetProperty("url", out var uP) && uP.ValueKind == JsonValueKind.String ? uP.GetString() : null;

                if (vcodec != "none" && height >= 360)
                {
                    var label = $"{height}p {ext.ToUpperInvariant()}";
                    var selector = acodec == "none" && IsFfmpegAvailable
                        ? $"{fid}+bestaudio/best"
                        : fid;
                    candidates.Add((height, selector, label, ext, size, acodec != "none" ? directUrl : null, false));
                }
                else if (vcodec == "none" && acodec != "none" && (ext == "m4a" || ext == "mp3" || ext == "opus" || ext == "webm"))
                {
                    var label = $"Audio only {ext.ToUpperInvariant()}";
                    candidates.Add((0, fid, label, ext, size, directUrl, true));
                }
            }

            foreach (var c in candidates
                         .Where(x => !x.IsAudioOnly)
                         .OrderByDescending(x => x.Height)
                         .ThenByDescending(x => x.Size ?? 0))
            {
                if (seen.Add(c.Label))
                {
                    formats.Add(new MediaFormatOption
                    {
                        FormatId = c.Id,
                        Label = c.Label,
                        Extension = c.Ext,
                        FileSizeBytes = c.Size,
                        DirectUrl = c.DirectUrl
                    });
                }
                if (formats.Count >= 4) break;
            }

            var bestAudio = candidates
                .Where(x => x.IsAudioOnly)
                .OrderByDescending(x => x.Size ?? 0)
                .FirstOrDefault();

            if (!string.IsNullOrEmpty(bestAudio.Id))
            {
                formats.Add(new MediaFormatOption
                {
                    FormatId = bestAudio.Id,
                    Label = bestAudio.Label,
                    Extension = bestAudio.Ext,
                    FileSizeBytes = bestAudio.Size,
                    DirectUrl = bestAudio.DirectUrl
                });
            }
        }

        if (formats.Count == 0)
        {
            formats.Add(new MediaFormatOption
            {
                FormatId = "best",
                Label = "Best available quality",
                Extension = "mp4"
            });
        }

        return (title, formats);
    }

    [GeneratedRegex(@"\[download\]\s+(?<pct>\d+(?:\.\d+)?)%\s+of\s+~?\s*(?<total>[\d\.]+)(?<unit>[KMGTP]i?B)(?:\s+at\s+(?<speed>[\d\.]+)(?<sunit>[KMGTP]i?B)/s)?", RegexOptions.IgnoreCase)]
    private static partial Regex ProgressLineRegex();

    public static async Task RunMediaDownloadAsync(
        DownloadItem item,
        long? speedLimitBytesPerSec,
        Action<long, long, double> onProgress,
        CancellationToken ct)
    {
        var ytDlp = FindExecutable("yt-dlp")
            ?? throw new InvalidOperationException("yt-dlp was not found on PATH. Install yt-dlp to download streaming media pages.");

        Directory.CreateDirectory(item.SaveDirectory);

        var psi = new ProcessStartInfo
        {
            FileName = ytDlp,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };

        psi.ArgumentList.Add("--newline");
        psi.ArgumentList.Add("--no-playlist");
        psi.ArgumentList.Add("--continue");
        psi.ArgumentList.Add("--concurrent-fragments");
        psi.ArgumentList.Add((item.RequestedConnections <= 0 ? 16 : Math.Clamp(item.RequestedConnections, 1, 16)).ToString(CultureInfo.InvariantCulture));

        if (!string.IsNullOrWhiteSpace(item.MediaFormatId))
        {
            psi.ArgumentList.Add("-f");
            psi.ArgumentList.Add(item.MediaFormatId);
        }

        if (speedLimitBytesPerSec is > 0)
        {
            psi.ArgumentList.Add("--limit-rate");
            psi.ArgumentList.Add(speedLimitBytesPerSec.Value.ToString(CultureInfo.InvariantCulture));
        }

        psi.ArgumentList.Add("-o");
        psi.ArgumentList.Add(item.FullPath);
        psi.ArgumentList.Add("--");
        psi.ArgumentList.Add(item.Url);

        using var proc = Process.Start(psi)
            ?? throw new InvalidOperationException("Failed to launch yt-dlp process.");

        var errorLines = new List<string>();
        var stderrTask = Task.Run(async () =>
        {
            while (await proc.StandardError.ReadLineAsync(ct).ConfigureAwait(false) is { } line)
            {
                if (!string.IsNullOrWhiteSpace(line) && errorLines.Count < 8)
                    errorLines.Add(line);
            }
        }, ct);

        using var reg = ct.Register(() =>
        {
            try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); } catch { }
        });

        while (await proc.StandardOutput.ReadLineAsync(ct).ConfigureAwait(false) is { } line)
        {
            if (string.IsNullOrWhiteSpace(line)) continue;

            var m = ProgressLineRegex().Match(line);
            if (m.Success)
            {
                var pct = double.Parse(m.Groups["pct"].Value, CultureInfo.InvariantCulture);
                var total = ParseSizeToBytes(m.Groups["total"].Value, m.Groups["unit"].Value);
                var downloaded = (long)(total * (pct / 100.0));
                double speed = 0;
                if (m.Groups["speed"].Success && m.Groups["sunit"].Success)
                    speed = ParseSizeToBytes(m.Groups["speed"].Value, m.Groups["sunit"].Value);

                onProgress(downloaded, total, speed);
            }
        }

        await proc.WaitForExitAsync(ct).ConfigureAwait(false);
        try { await stderrTask.ConfigureAwait(false); } catch { }

        if (proc.ExitCode != 0)
        {
            var msg = errorLines.LastOrDefault() ?? $"yt-dlp exited with code {proc.ExitCode}.";
            throw new InvalidOperationException(msg);
        }
    }

    private static long ParseSizeToBytes(string numStr, string unit)
    {
        if (!double.TryParse(numStr, CultureInfo.InvariantCulture, out var num))
            return 0;

        var mult = unit.ToUpperInvariant() switch
        {
            "KB" or "KIB" => 1024.0,
            "MB" or "MIB" => 1024.0 * 1024.0,
            "GB" or "GIB" => 1024.0 * 1024.0 * 1024.0,
            "TB" or "TIB" => 1024.0 * 1024.0 * 1024.0 * 1024.0,
            _ => 1.0
        };
        return (long)(num * mult);
    }
}
