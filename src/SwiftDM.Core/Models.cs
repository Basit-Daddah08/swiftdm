using System.Text.Json.Serialization;

namespace SwiftDM.Core;

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum DownloadStatus
{
    Active,
    Paused,
    Failed,
    Queued,
    NightQueued,
    Done
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum StartMode
{
    Now,
    Queue,
    Tonight
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum DownloadPriority
{
    Low = 0,
    Normal = 1,
    High = 2
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum SegmentStatus
{
    Pending,
    Active,
    Done,
    Error
}

public sealed class SegmentState
{
    public int Index { get; set; }
    public long StartByte { get; set; }
    public long EndByte { get; set; } // Inclusive; -1 if unknown total length
    public long DownloadedBytes { get; set; }
    public SegmentStatus Status { get; set; } = SegmentStatus.Pending;
    public double SpeedBytesPerSec { get; set; }

    [JsonIgnore]
    public long CurrentOffset => StartByte + DownloadedBytes;

    [JsonIgnore]
    public long TotalLength => EndByte >= StartByte ? (EndByte - StartByte + 1) : -1;

    [JsonIgnore]
    public long RemainingBytes => EndByte >= StartByte ? Math.Max(0, EndByte - CurrentOffset + 1) : -1;

    public int Percent
    {
        get
        {
            if (Status == SegmentStatus.Done) return 100;
            var total = TotalLength;
            if (total <= 0) return 0;
            return (int)Math.Clamp(Math.Round((double)DownloadedBytes / total * 100.0), 0, 100);
        }
    }

    public SegmentState Clone() => new()
    {
        Index = Index,
        StartByte = StartByte,
        EndByte = EndByte,
        DownloadedBytes = DownloadedBytes,
        Status = Status,
        SpeedBytesPerSec = SpeedBytesPerSec
    };
}

public sealed class DownloadItem
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N")[..12];
    public string Url { get; set; } = string.Empty;
    public string FinalUrl { get; set; } = string.Empty;
    public string FileName { get; set; } = string.Empty;
    public string Extension { get; set; } = "FILE";
    public string Host { get; set; } = string.Empty;
    public string Category { get; set; } = "Documents";
    public string SaveDirectory { get; set; } = string.Empty;
    public string FullPath { get; set; } = string.Empty;
    public string TempPath { get; set; } = string.Empty;
    public long TotalBytes { get; set; } = -1;
    public long DownloadedBytes { get; set; }
    public bool SupportsResume { get; set; }
    public string? ETag { get; set; }
    public string? LastModified { get; set; }
    public string? MimeType { get; set; }
    public int RequestedConnections { get; set; } = 32;
    public DownloadStatus Status { get; set; } = DownloadStatus.Queued;
    public DownloadPriority Priority { get; set; } = DownloadPriority.Normal;
    public StartMode StartMode { get; set; } = StartMode.Now;
    public string? ErrorMessage { get; set; }
    public bool IsLinkExpired { get; set; }
    public double SpeedBytesPerSec { get; set; }
    public double? EtaSeconds { get; set; }
    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;
    public DateTime? CompletedAtUtc { get; set; }
    public Dictionary<string, string> RequestHeaders { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public bool IsMediaStream { get; set; }
    public string? MediaFormatId { get; set; }
    public List<SegmentState> Segments { get; set; } = [];

    public int Percent
    {
        get
        {
            if (Status == DownloadStatus.Done) return 100;
            if (TotalBytes <= 0) return 0;
            return (int)Math.Clamp(Math.Round((double)DownloadedBytes / TotalBytes * 100.0), 0, 100);
        }
    }

    public DownloadItemView ToView()
    {
        return new DownloadItemView
        {
            Id = Id,
            Url = Url,
            FinalUrl = string.IsNullOrEmpty(FinalUrl) ? Url : FinalUrl,
            FileName = FileName,
            Extension = Extension,
            Host = Host,
            Category = Category,
            SaveDirectory = SaveDirectory,
            FullPath = FullPath,
            TotalBytes = TotalBytes,
            DownloadedBytes = DownloadedBytes,
            Percent = Percent,
            SupportsResume = SupportsResume,
            RequestedConnections = RequestedConnections,
            Status = Status,
            Priority = Priority,
            StartMode = StartMode,
            ErrorMessage = ErrorMessage,
            IsLinkExpired = IsLinkExpired,
            SpeedBytesPerSec = SpeedBytesPerSec,
            EtaSeconds = EtaSeconds,
            CreatedAtUtc = CreatedAtUtc,
            CompletedAtUtc = CompletedAtUtc,
            IsMediaStream = IsMediaStream,
            Segments = Segments.Select(s => s.Clone()).ToList()
        };
    }
}

public sealed class DownloadItemView
{
    public string Id { get; set; } = string.Empty;
    public string Url { get; set; } = string.Empty;
    public string FinalUrl { get; set; } = string.Empty;
    public string FileName { get; set; } = string.Empty;
    public string Extension { get; set; } = string.Empty;
    public string Host { get; set; } = string.Empty;
    public string Category { get; set; } = string.Empty;
    public string SaveDirectory { get; set; } = string.Empty;
    public string FullPath { get; set; } = string.Empty;
    public long TotalBytes { get; set; }
    public long DownloadedBytes { get; set; }
    public int Percent { get; set; }
    public bool SupportsResume { get; set; }
    public int RequestedConnections { get; set; }
    public DownloadStatus Status { get; set; }
    public DownloadPriority Priority { get; set; } = DownloadPriority.Normal;
    public StartMode StartMode { get; set; }
    public string? ErrorMessage { get; set; }
    public bool IsLinkExpired { get; set; }
    public double SpeedBytesPerSec { get; set; }
    public double? EtaSeconds { get; set; }
    public DateTime CreatedAtUtc { get; set; }
    public DateTime? CompletedAtUtc { get; set; }
    public bool IsMediaStream { get; set; }
    public List<SegmentState> Segments { get; set; } = [];
}

public sealed class MediaFormatOption
{
    public string FormatId { get; set; } = string.Empty;
    public string Label { get; set; } = string.Empty;
    public string Extension { get; set; } = "mp4";
    public long? FileSizeBytes { get; set; }
    public string? DirectUrl { get; set; }
}

public sealed class ProbeResult
{
    public bool Ok { get; set; }
    public string Url { get; set; } = string.Empty;
    public string FinalUrl { get; set; } = string.Empty;
    public string FileName { get; set; } = string.Empty;
    public string Extension { get; set; } = "FILE";
    public string Host { get; set; } = string.Empty;
    public string Category { get; set; } = "Documents";
    public string CategoryDescription { get; set; } = "File";
    public long TotalBytes { get; set; } = -1;
    public bool SupportsResume { get; set; }
    public string? MimeType { get; set; }
    public string? ETag { get; set; }
    public string? LastModified { get; set; }
    public bool IsMediaPage { get; set; }
    public string? MediaTitle { get; set; }
    public List<MediaFormatOption> MediaFormats { get; set; } = [];
    public string? Error { get; set; }
}

public sealed class AddDownloadRequest
{
    public string Url { get; set; } = string.Empty;
    public string? FileName { get; set; }
    public string? Category { get; set; }
    public string? SaveDirectory { get; set; }
    public int Connections { get; set; } = 32;
    public DownloadPriority Priority { get; set; } = DownloadPriority.Normal;
    public StartMode StartMode { get; set; } = StartMode.Now;
    public Dictionary<string, string>? Headers { get; set; }
    public bool IsMediaStream { get; set; }
    public string? MediaFormatId { get; set; }
}

public sealed class BrowserCapturePayload
{
    public string Url { get; set; } = string.Empty;
    public string? FileName { get; set; }
    public string? Referer { get; set; }
    public string? UserAgent { get; set; }
    public string? Cookies { get; set; }
    public string? PageTitle { get; set; }
    public bool AutoStart { get; set; }
}

public sealed class AppSettings
{
    public string BaseDownloadDirectory { get; set; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
    public long DailyDataBudgetBytes { get; set; } = 5L * 1024 * 1024 * 1024; // 5 GB
    public bool SpeedLimitEnabled { get; set; }
    public long SpeedLimitBytesPerSec { get; set; } = 1L * 1024 * 1024; // 1 MB/s
    public int NightWindowStartHour { get; set; } = 0; // 12:00 AM
    public int NightWindowEndHour { get; set; } = 5;   // 5:00 AM
    public int MaxConcurrentDownloads { get; set; } = 3;
    public int DefaultConnections { get; set; } = 32;
    public int SettingsVersion { get; set; } = 2;
    public string Theme { get; set; } = "light";
    public bool ClipboardMonitorEnabled { get; set; } = false;
    public int BridgePort { get; set; } = 45821;
    public string BridgeToken { get; set; } = string.Empty;
}

public sealed class DailyUsage
{
    public string Date { get; set; } = DateTime.Now.ToString("yyyy-MM-dd");
    public long BytesDownloaded { get; set; }
}

public sealed class PersistedState
{
    public List<DownloadItem> Downloads { get; set; } = [];
    public AppSettings Settings { get; set; } = new();
    public DailyUsage DailyUsage { get; set; } = new();
}

public sealed class EngineSnapshot
{
    public List<DownloadItemView> Downloads { get; set; } = [];
    public AppSettings Settings { get; set; } = new();
    public DailyUsage DailyUsage { get; set; } = new();
    public double TotalSpeedBytesPerSec { get; set; }
    public bool IsNightWindowActive { get; set; }
    public bool YtDlpAvailable { get; set; }
    public bool FfmpegAvailable { get; set; }
}
