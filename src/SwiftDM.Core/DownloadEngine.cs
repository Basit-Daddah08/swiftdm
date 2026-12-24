using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using Microsoft.Win32.SafeHandles;

namespace SwiftDM.Core;

public sealed class DownloadEngine : IAsyncDisposable
{
    private const long MinSegmentSizeBytes = 256 * 1024; // 256 KB minimum chunk for splitting
    private const long MinDynamicSplitRemainingBytes = 512 * 1024; // 512 KB minimum remaining to split dynamically
    private const int BufferSize = 64 * 1024; // 64 KB async IO buffer
    private const int MaxRetriesPerSegment = 5;

    private readonly StateStore _store;
    private readonly PersistedState _state;
    private readonly HttpClient _http;
    private readonly TokenBucketRateLimiter _rateLimiter = new();
    private readonly object _stateLock = new();
    private readonly ConcurrentDictionary<string, RunningJob> _runningJobs = new();
    private readonly CancellationTokenSource _engineCts = new();
    private readonly Task _schedulerLoopTask;
    private readonly Task _telemetryLoopTask;
    private volatile bool _stateDirty;

    public event Action<EngineSnapshot>? SnapshotUpdated;

    public DownloadEngine(string? dataDirectory = null, HttpMessageHandler? customHandler = null)
    {
        _store = new StateStore(dataDirectory);
        _state = _store.Load();
        _rateLimiter.Configure(_state.Settings.SpeedLimitEnabled, _state.Settings.SpeedLimitBytesPerSec);

        var handler = customHandler ?? new SocketsHttpHandler
        {
            AllowAutoRedirect = true,
            MaxAutomaticRedirections = 10,
            AutomaticDecompression = DecompressionMethods.None,
            MaxConnectionsPerServer = 64,
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            ConnectTimeout = TimeSpan.FromSeconds(20),
            EnableMultipleHttp2Connections = true,
            UseCookies = false // We explicitly manage Cookie headers per download!
        };

        _http = new HttpClient(handler, disposeHandler: customHandler is null)
        {
            Timeout = Timeout.InfiniteTimeSpan
        };
        _http.DefaultRequestVersion = HttpVersion.Version20;
        _http.DefaultVersionPolicy = HttpVersionPolicy.RequestVersionOrLower;
        _http.DefaultRequestHeaders.UserAgent.ParseAdd(
            "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/134.0.0.0 Safari/537.36 SwiftDM/1.0");

        _schedulerLoopTask = Task.Run(SchedulerLoopAsync);
        _telemetryLoopTask = Task.Run(TelemetryLoopAsync);
    }

    public AppSettings GetSettings()
    {
        lock (_stateLock)
        {
            return CloneSettings(_state.Settings);
        }
    }

    public EngineSnapshot GetSnapshot()
    {
        lock (_stateLock)
        {
            RollDailyUsageIfNeededLocked();
            var views = _state.Downloads
                .OrderByDescending(d => d.CreatedAtUtc)
                .Select(d => d.ToView())
                .ToList();

            var totalSpeed = views
                .Where(d => d.Status == DownloadStatus.Active)
                .Sum(d => d.SpeedBytesPerSec);

            return new EngineSnapshot
            {
                Downloads = views,
                Settings = CloneSettings(_state.Settings),
                DailyUsage = new DailyUsage
                {
                    Date = _state.DailyUsage.Date,
                    BytesDownloaded = _state.DailyUsage.BytesDownloaded
                },
                TotalSpeedBytesPerSec = totalSpeed,
                IsNightWindowActive = IsWithinNightWindow(_state.Settings, DateTime.Now),
                YtDlpAvailable = MediaToolHelper.IsYtDlpAvailable,
                FfmpegAvailable = MediaToolHelper.IsFfmpegAvailable
            };
        }
    }

    public async Task<ProbeResult> ProbeAsync(
        string url,
        Dictionary<string, string>? headers = null,
        CancellationToken ct = default)
    {
        if (!SecurityAndPaths.TryValidateHttpUrl(url, out var uri, out var err) || uri is null)
        {
            return new ProbeResult { Ok = false, Url = url, Error = err ?? "Invalid URL." };
        }

        // Check if this is a video hosting / HLS / DASH page when yt-dlp is available
        if (SecurityAndPaths.IsKnownMediaSite(uri) && MediaToolHelper.IsYtDlpAvailable)
        {
            var media = await MediaToolHelper.ProbeMediaPageAsync(uri.AbsoluteUri, ct).ConfigureAwait(false);
            if (media is not null)
            {
                var firstFmt = media.Value.Formats.FirstOrDefault();
                var ext = firstFmt?.Extension ?? "mp4";
                var safeName = SecurityAndPaths.SanitizeFileName($"{media.Value.Title}.{ext}", $"video.{ext}");
                return new ProbeResult
                {
                    Ok = true,
                    Url = uri.AbsoluteUri,
                    FinalUrl = uri.AbsoluteUri,
                    FileName = safeName,
                    Extension = ext.ToUpperInvariant(),
                    Host = uri.Host,
                    Category = ext is "m4a" or "mp3" or "opus" ? "Music" : "Video",
                    CategoryDescription = "Streaming media (via yt-dlp)",
                    TotalBytes = firstFmt?.FileSizeBytes ?? -1,
                    SupportsResume = true,
                    IsMediaPage = true,
                    MediaTitle = media.Value.Title,
                    MediaFormats = media.Value.Formats
                };
            }
        }

        try
        {
            using var probeCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            probeCts.CancelAfter(TimeSpan.FromSeconds(15));

            // Try HEAD first
            using var headReq = CreateRequest(HttpMethod.Head, uri, headers);
            using var headResp = await _http.SendAsync(headReq, HttpCompletionOption.ResponseHeadersRead, probeCts.Token)
                .ConfigureAwait(false);

            bool needRangeProbe = !headResp.IsSuccessStatusCode ||
                                  headResp.Content.Headers.ContentLength is null ||
                                  !SupportsAcceptRanges(headResp);

            if (!needRangeProbe)
            {
                return BuildProbeResult(uri, headResp, supportsResumeOverride: true);
            }

            // Fallback: GET bytes=0-0 (exact IDM technique to verify Range/206 support and handle servers rejecting HEAD)
            using var rangeReq = CreateRequest(HttpMethod.Get, uri, headers);
            rangeReq.Headers.Range = new RangeHeaderValue(0, 0);

            using var rangeResp = await _http.SendAsync(rangeReq, HttpCompletionOption.ResponseHeadersRead, probeCts.Token)
                .ConfigureAwait(false);

            if (rangeResp.StatusCode == HttpStatusCode.PartialContent)
            {
                return BuildProbeResult(uri, rangeResp, supportsResumeOverride: true);
            }

            if (rangeResp.IsSuccessStatusCode)
            {
                return BuildProbeResult(uri, rangeResp, supportsResumeOverride: SupportsAcceptRanges(rangeResp));
            }

            if (headResp.IsSuccessStatusCode)
            {
                return BuildProbeResult(uri, headResp, supportsResumeOverride: SupportsAcceptRanges(headResp));
            }

            return new ProbeResult
            {
                Ok = false,
                Url = uri.AbsoluteUri,
                Host = uri.Host,
                Error = $"Server responded with HTTP {(int)rangeResp.StatusCode} ({rangeResp.ReasonPhrase})."
            };
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return new ProbeResult
            {
                Ok = false,
                Url = uri.AbsoluteUri,
                Host = uri.Host,
                Error = ex.Message
            };
        }
    }

    public async Task<DownloadItemView> AddDownloadAsync(AddDownloadRequest req, CancellationToken ct = default)
    {
        if (!SecurityAndPaths.TryValidateHttpUrl(req.Url, out var uri, out var err) || uri is null)
            throw new ArgumentException(err ?? "Invalid URL.");

        ProbeResult? probe = null;
        if (!req.IsMediaStream)
        {
            probe = await ProbeAsync(uri.AbsoluteUri, req.Headers, ct).ConfigureAwait(false);
        }

        var finalUrl = probe?.Ok == true && !string.IsNullOrWhiteSpace(probe.FinalUrl) ? probe.FinalUrl : uri.AbsoluteUri;
        var finalUri = Uri.TryCreate(finalUrl, UriKind.Absolute, out var fUri) ? fUri : uri;

        var rawFileName = !string.IsNullOrWhiteSpace(req.FileName)
            ? req.FileName
            : (probe?.Ok == true && !string.IsNullOrWhiteSpace(probe.FileName)
                ? probe.FileName
                : SecurityAndPaths.ExtractFileNameFromHeadersOrUrl(null, finalUri, probe?.MimeType));

        var sanitizedName = SecurityAndPaths.SanitizeFileName(rawFileName);
        var (autoCategory, _, extBadge) = SecurityAndPaths.ClassifyFile(sanitizedName, probe?.MimeType);
        var category = !string.IsNullOrWhiteSpace(req.Category) ? req.Category : autoCategory;

        AppSettings settingsSnapshot;
        List<string> existingPaths;
        lock (_stateLock)
        {
            settingsSnapshot = CloneSettings(_state.Settings);
            existingPaths = _state.Downloads.Select(d => d.FullPath).ToList();
        }

        var saveDir = !string.IsNullOrWhiteSpace(req.SaveDirectory)
            ? req.SaveDirectory
            : SecurityAndPaths.ResolveCategoryDirectory(settingsSnapshot.BaseDownloadDirectory, category);

        var fullPath = SecurityAndPaths.EnsureUniqueFilePath(saveDir, sanitizedName, existingPaths);
        var actualFileName = Path.GetFileName(fullPath);

        var item = new DownloadItem
        {
            Id = Guid.NewGuid().ToString("N")[..12],
            Url = uri.AbsoluteUri,
            FinalUrl = finalUri.AbsoluteUri,
            FileName = actualFileName,
            Extension = extBadge,
            Host = finalUri.Host,
            Category = category,
            SaveDirectory = Path.GetDirectoryName(fullPath) ?? saveDir,
            FullPath = fullPath,
            TempPath = fullPath + ".swiftdm.part",
            TotalBytes = probe?.Ok == true ? probe.TotalBytes : -1,
            DownloadedBytes = 0,
            SupportsResume = probe?.Ok == true && probe.SupportsResume,
            ETag = probe?.ETag,
            LastModified = probe?.LastModified,
            MimeType = probe?.MimeType,
            RequestedConnections = Math.Clamp(req.Connections <= 0 ? settingsSnapshot.DefaultConnections : req.Connections, 1, 32),
            Priority = req.Priority,
            StartMode = req.StartMode,
            Status = req.StartMode switch
            {
                StartMode.Now => DownloadStatus.Queued,
                StartMode.Queue => DownloadStatus.Queued,
                StartMode.Tonight => DownloadStatus.NightQueued,
                _ => DownloadStatus.Queued
            },
            IsMediaStream = req.IsMediaStream || (probe?.IsMediaPage == true),
            MediaFormatId = req.MediaFormatId,
            CreatedAtUtc = DateTime.UtcNow
        };

        if (req.Headers is not null)
        {
            foreach (var kv in req.Headers)
            {
                if (SecurityAndPaths.IsSafeHeaderName(kv.Key) && !string.IsNullOrWhiteSpace(kv.Value))
                    item.RequestHeaders[kv.Key] = kv.Value;
            }
        }

        // Pre-initialize segments so the UI immediately visualizes the connection layout
        InitializeSegmentsLocked(item);

        lock (_stateLock)
        {
            _state.Downloads.Add(item);
            _stateDirty = true;
        }

        await PersistNowAsync().ConfigureAwait(false);
        NotifySnapshot();

        if (req.StartMode == StartMode.Now)
        {
            await StartOrResumeAsync(item.Id).ConfigureAwait(false);
        }
        else if (req.StartMode == StartMode.Queue)
        {
            TryStartQueuedDownloads();
        }
        else if (req.StartMode == StartMode.Tonight && IsWithinNightWindow(settingsSnapshot, DateTime.Now))
        {
            TryStartQueuedDownloads();
        }

        lock (_stateLock)
        {
            return item.ToView();
        }
    }

    public Task StartOrResumeAsync(string id)
    {
        DownloadItem? item;
        lock (_stateLock)
        {
            item = _state.Downloads.FirstOrDefault(d => d.Id == id);
            if (item is null || item.Status == DownloadStatus.Done)
                return Task.CompletedTask;

            if (_runningJobs.ContainsKey(id))
                return Task.CompletedTask;

            item.Status = DownloadStatus.Active;
            item.ErrorMessage = null;
            item.IsLinkExpired = false;
            item.SpeedBytesPerSec = 0;
            item.EtaSeconds = null;
            _stateDirty = true;
        }

        var job = new RunningJob(item.Id, _engineCts.Token);
        if (!_runningJobs.TryAdd(item.Id, job))
        {
            job.Dispose();
            return Task.CompletedTask;
        }

        NotifySnapshot();
        job.WorkerTask = Task.Run(() => ExecuteDownloadJobAsync(item, job));
        return Task.CompletedTask;
    }

    public async Task PauseAsync(string id)
    {
        RunningJob? job = null;
        lock (_stateLock)
        {
            var item = _state.Downloads.FirstOrDefault(d => d.Id == id);
            if (item is null || item.Status == DownloadStatus.Done)
                return;

            _runningJobs.TryGetValue(id, out job);
            item.Status = DownloadStatus.Paused;
            item.SpeedBytesPerSec = 0;
            item.EtaSeconds = null;
            foreach (var s in item.Segments)
            {
                if (s.Status == SegmentStatus.Active)
                    s.Status = SegmentStatus.Pending;
                s.SpeedBytesPerSec = 0;
            }
            _stateDirty = true;
        }

        if (job is not null)
        {
            job.Cancel();
            try
            {
                if (job.WorkerTask is not null)
                    await job.WorkerTask.ConfigureAwait(false);
            }
            catch { }
        }

        await PersistNowAsync().ConfigureAwait(false);
        NotifySnapshot();
    }

    public async Task PauseAllAsync()
    {
        List<string> activeIds;
        lock (_stateLock)
        {
            activeIds = _state.Downloads
                .Where(d => d.Status == DownloadStatus.Active)
                .Select(d => d.Id)
                .ToList();
        }

        await Task.WhenAll(activeIds.Select(PauseAsync)).ConfigureAwait(false);
    }

    public async Task ResumeAllAsync()
    {
        List<string> pausedIds;
        lock (_stateLock)
        {
            pausedIds = _state.Downloads
                .Where(d => d.Status == DownloadStatus.Paused)
                .Select(d => d.Id)
                .ToList();
        }

        foreach (var id in pausedIds)
        {
            await StartOrResumeAsync(id).ConfigureAwait(false);
        }
    }

    public async Task RefreshLinkAsync(string id, string newUrl, Dictionary<string, string>? newHeaders = null)
    {
        if (!SecurityAndPaths.TryValidateHttpUrl(newUrl, out var uri, out var err) || uri is null)
            throw new ArgumentException(err ?? "Invalid URL.");

        await PauseAsync(id).ConfigureAwait(false);

        lock (_stateLock)
        {
            var item = _state.Downloads.FirstOrDefault(d => d.Id == id)
                ?? throw new KeyNotFoundException("Download not found.");

            item.Url = uri.AbsoluteUri;
            item.FinalUrl = uri.AbsoluteUri;
            item.Host = uri.Host;
            item.IsLinkExpired = false;
            item.ErrorMessage = null;
            if (newHeaders is not null)
            {
                foreach (var kv in newHeaders)
                {
                    if (SecurityAndPaths.IsSafeHeaderName(kv.Key) && !string.IsNullOrWhiteSpace(kv.Value))
                        item.RequestHeaders[kv.Key] = kv.Value;
                }
            }
            _stateDirty = true;
        }

        await PersistNowAsync().ConfigureAwait(false);
        await StartOrResumeAsync(id).ConfigureAwait(false);
    }

    public async Task RemoveAsync(string id, bool deleteFile = false)
    {
        await PauseAsync(id).ConfigureAwait(false);

        string? tempPath = null;
        string? fullPath = null;
        string? saveDir = null;
        bool wasDone = false;
        bool isMedia = false;

        lock (_stateLock)
        {
            var item = _state.Downloads.FirstOrDefault(d => d.Id == id);
            if (item is null) return;
            tempPath = item.TempPath;
            fullPath = item.FullPath;
            saveDir = item.SaveDirectory;
            wasDone = item.Status == DownloadStatus.Done;
            isMedia = item.IsMediaStream;
            _state.Downloads.Remove(item);
            _stateDirty = true;
        }

        // Always clean up incomplete .swiftdm.part file when removing an unfinished download or when deleting files
        if ((!wasDone || deleteFile) && !string.IsNullOrWhiteSpace(tempPath))
        {
            await DeleteFileWithRetryAsync(tempPath).ConfigureAwait(false);
        }

        if (deleteFile && !string.IsNullOrWhiteSpace(fullPath))
        {
            await DeleteFileWithRetryAsync(fullPath).ConfigureAwait(false);
            await DeleteFileWithRetryAsync(fullPath + ".part").ConfigureAwait(false);
            await DeleteFileWithRetryAsync(fullPath + ".ytdl").ConfigureAwait(false);

            if (isMedia && !string.IsNullOrWhiteSpace(saveDir) && Directory.Exists(saveDir))
            {
                var stem = Path.GetFileNameWithoutExtension(fullPath);
                if (!string.IsNullOrWhiteSpace(stem))
                {
                    try
                    {
                        foreach (var extra in Directory.EnumerateFiles(saveDir, stem + ".f*.*"))
                        {
                            await DeleteFileWithRetryAsync(extra).ConfigureAwait(false);
                        }
                    }
                    catch { }
                }
            }
        }

        await PersistNowAsync().ConfigureAwait(false);
        NotifySnapshot();
        TryStartQueuedDownloads();
    }

    private static async Task DeleteFileWithRetryAsync(string path)
    {
        for (int attempt = 0; attempt < 5; attempt++)
        {
            try
            {
                if (!File.Exists(path)) return;
                File.Delete(path);
                return;
            }
            catch (IOException) when (attempt < 4)
            {
                await Task.Delay(120).ConfigureAwait(false);
            }
            catch (UnauthorizedAccessException) when (attempt < 4)
            {
                await Task.Delay(120).ConfigureAwait(false);
            }
            catch
            {
                return;
            }
        }
    }

    public async Task SetPriorityAsync(string id, DownloadPriority priority)
    {
        lock (_stateLock)
        {
            var item = _state.Downloads.FirstOrDefault(d => d.Id == id)
                ?? throw new KeyNotFoundException("Download not found.");
            item.Priority = priority;
            _stateDirty = true;
        }

        await PersistNowAsync().ConfigureAwait(false);
        NotifySnapshot();
        TryStartQueuedDownloads();
    }

    public async Task<AppSettings> UpdateSettingsAsync(Action<AppSettings> mutate)
    {
        AppSettings updated;
        lock (_stateLock)
        {
            mutate(_state.Settings);
            _state.Settings.DailyDataBudgetBytes = Math.Max(100L * 1024 * 1024, _state.Settings.DailyDataBudgetBytes);
            _state.Settings.SpeedLimitBytesPerSec = Math.Max(32L * 1024, _state.Settings.SpeedLimitBytesPerSec);
            _state.Settings.MaxConcurrentDownloads = Math.Clamp(_state.Settings.MaxConcurrentDownloads, 1, 10);
            _state.Settings.DefaultConnections = Math.Clamp(_state.Settings.DefaultConnections, 1, 32);
            _state.Settings.NightWindowStartHour = Math.Clamp(_state.Settings.NightWindowStartHour, 0, 23);
            _state.Settings.NightWindowEndHour = Math.Clamp(_state.Settings.NightWindowEndHour, 0, 23);

            _rateLimiter.Configure(_state.Settings.SpeedLimitEnabled, _state.Settings.SpeedLimitBytesPerSec);
            updated = CloneSettings(_state.Settings);
            _stateDirty = true;
        }

        await PersistNowAsync().ConfigureAwait(false);
        NotifySnapshot();
        return updated;
    }

    public DownloadItemView? GetDownload(string id)
    {
        lock (_stateLock)
        {
            return _state.Downloads.FirstOrDefault(d => d.Id == id)?.ToView();
        }
    }

    private async Task ExecuteDownloadJobAsync(DownloadItem item, RunningJob job)
    {
        var ct = job.Token;
        try
        {
            if (item.IsMediaStream)
            {
                await ExecuteMediaStreamDownloadAsync(item, ct).ConfigureAwait(false);
            }
            else
            {
                await ExecuteHttpSegmentedDownloadAsync(item, ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            HandleJobCancelledLocked(item);
        }
        catch (Exception) when (ct.IsCancellationRequested)
        {
            HandleJobCancelledLocked(item);
        }
        catch (LinkExpiredException lex)
        {
            lock (_stateLock)
            {
                item.Status = DownloadStatus.Failed;
                item.IsLinkExpired = true;
                item.ErrorMessage = lex.Message;
                item.SpeedBytesPerSec = 0;
                item.EtaSeconds = null;
                _stateDirty = true;
            }
        }
        catch (Exception ex)
        {
            lock (_stateLock)
            {
                item.Status = DownloadStatus.Failed;
                item.IsLinkExpired = false;
                item.ErrorMessage = ex.Message;
                item.SpeedBytesPerSec = 0;
                item.EtaSeconds = null;
                _stateDirty = true;
            }
        }
        finally
        {
            _runningJobs.TryRemove(item.Id, out _);
            job.Dispose();
            await PersistNowAsync().ConfigureAwait(false);
            NotifySnapshot();
            TryStartQueuedDownloads();
        }
    }

    private void HandleJobCancelledLocked(DownloadItem item)
    {
        lock (_stateLock)
        {
            if (item.Status == DownloadStatus.Active)
                item.Status = DownloadStatus.Paused;
            item.SpeedBytesPerSec = 0;
            item.EtaSeconds = null;
            foreach (var s in item.Segments)
            {
                if (s.Status == SegmentStatus.Active)
                    s.Status = SegmentStatus.Pending;
                s.SpeedBytesPerSec = 0;
            }
            _stateDirty = true;
        }
    }

    private async Task ExecuteMediaStreamDownloadAsync(DownloadItem item, CancellationToken ct)
    {
        long? speedLimit;
        lock (_stateLock)
        {
            speedLimit = _state.Settings.SpeedLimitEnabled ? _state.Settings.SpeedLimitBytesPerSec : null;
            if (item.Segments.Count == 0)
            {
                item.Segments.Add(new SegmentState { Index = 1, StartByte = 0, EndByte = -1, Status = SegmentStatus.Active });
            }
        }

        long prevDownloaded = item.DownloadedBytes;
        await MediaToolHelper.RunMediaDownloadAsync(item, speedLimit, (downloaded, total, speed) =>
        {
            lock (_stateLock)
            {
                var delta = Math.Max(0, downloaded - prevDownloaded);
                prevDownloaded = downloaded;
                RecordDailyBytesLocked(delta);

                item.TotalBytes = total > 0 ? total : item.TotalBytes;
                item.DownloadedBytes = downloaded;
                item.SpeedBytesPerSec = speed;
                item.EtaSeconds = (speed > 0 && item.TotalBytes > downloaded)
                    ? (item.TotalBytes - downloaded) / speed
                    : null;

                if (item.Segments.Count > 0)
                {
                    item.Segments[0].EndByte = item.TotalBytes > 0 ? item.TotalBytes - 1 : -1;
                    item.Segments[0].DownloadedBytes = downloaded;
                    item.Segments[0].SpeedBytesPerSec = speed;
                    item.Segments[0].Status = SegmentStatus.Active;
                }
                _stateDirty = true;
            }
        }, ct).ConfigureAwait(false);

        lock (_stateLock)
        {
            if (File.Exists(item.FullPath))
            {
                var len = new FileInfo(item.FullPath).Length;
                item.TotalBytes = len;
                item.DownloadedBytes = len;
            }
            item.Status = DownloadStatus.Done;
            item.SpeedBytesPerSec = 0;
            item.EtaSeconds = 0;
            item.CompletedAtUtc = DateTime.UtcNow;
            foreach (var s in item.Segments)
            {
                s.Status = SegmentStatus.Done;
                s.SpeedBytesPerSec = 0;
            }
            _stateDirty = true;
        }
    }

    private async Task ExecuteHttpSegmentedDownloadAsync(DownloadItem item, CancellationToken ct)
    {
        // Re-probe if we don't know total length yet or if resuming after link refresh
        bool needsProbe;
        lock (_stateLock)
        {
            needsProbe = item.TotalBytes <= 0 || item.Segments.Count == 0;
        }

        if (needsProbe)
        {
            var probe = await ProbeAsync(item.Url, item.RequestHeaders, ct).ConfigureAwait(false);
            if (!probe.Ok)
            {
                if (probe.Error?.Contains("401") == true || probe.Error?.Contains("403") == true || probe.Error?.Contains("410") == true)
                    throw new LinkExpiredException(probe.Error);
                throw new InvalidOperationException(probe.Error ?? "Unable to reach download server.");
            }

            lock (_stateLock)
            {
                var sizeChanged = item.TotalBytes > 0 && probe.TotalBytes > 0 && item.TotalBytes != probe.TotalBytes;
                item.FinalUrl = probe.FinalUrl;
                item.TotalBytes = probe.TotalBytes;
                item.SupportsResume = probe.SupportsResume;
                item.ETag ??= probe.ETag;
                item.LastModified ??= probe.LastModified;
                if (sizeChanged || item.Segments.Count == 0)
                {
                    item.DownloadedBytes = 0;
                    InitializeSegmentsLocked(item);
                }
                _stateDirty = true;
            }
        }

        Directory.CreateDirectory(item.SaveDirectory);

        bool canSegment;
        long totalBytes;
        int workerCount;
        lock (_stateLock)
        {
            totalBytes = item.TotalBytes;
            canSegment = item.SupportsResume && totalBytes >= MinSegmentSizeBytes * 2;
            if (!canSegment)
            {
                // Single-stream mode
                item.Segments =
                [
                    new SegmentState
                    {
                        Index = 1,
                        StartByte = 0,
                        EndByte = totalBytes > 0 ? totalBytes - 1 : -1,
                        DownloadedBytes = 0,
                        Status = SegmentStatus.Pending
                    }
                ];
                item.DownloadedBytes = 0;
                workerCount = 1;
            }
            else
            {
                if (item.Segments.Count == 0 || !File.Exists(item.TempPath))
                {
                    item.DownloadedBytes = 0;
                    InitializeSegmentsLocked(item);
                }
                int maxBySize = (int)Math.Max(1, totalBytes / MinSegmentSizeBytes);
                int desired = item.RequestedConnections <= 0 ? _state.Settings.DefaultConnections : item.RequestedConnections;
                workerCount = Math.Clamp(desired, 1, Math.Min(32, maxBySize));
            }
            _stateDirty = true;
        }

        // Open the single pre-allocated/random-access .swiftdm.part file handle
        using SafeFileHandle fileHandle = File.OpenHandle(
            item.TempPath,
            FileMode.OpenOrCreate,
            FileAccess.ReadWrite,
            FileShare.Read,
            FileOptions.Asynchronous | FileOptions.RandomAccess);

        if (canSegment && totalBytes > 0)
        {
            // Ensure length is set safely on first creation without clobbering existing resumed bytes
            if (RandomAccess.GetLength(fileHandle) < totalBytes)
            {
                RandomAccess.SetLength(fileHandle, totalBytes);
            }
        }

        using var jobErrorCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        Exception? fatalError = null;
        var errorLock = new object();
        int activeWorkers = workerCount;

        var workers = new List<Task>(workerCount);
        for (int w = 0; w < workerCount; w++)
        {
            workers.Add(Task.Run(async () =>
            {
                try
                {
                    await RunSegmentWorkerLoopAsync(item, fileHandle, canSegment, () => Volatile.Read(ref activeWorkers), jobErrorCts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (jobErrorCts.IsCancellationRequested)
                {
                    // Normal cancellation or sibling failure
                }
                catch (ServerConnectionLimitException)
                {
                    // Graceful backoff: this worker bows out so remaining workers finish cleanly
                }
                catch (Exception ex)
                {
                    lock (errorLock)
                    {
                        fatalError ??= ex;
                    }
                    jobErrorCts.Cancel();
                }
                finally
                {
                    Interlocked.Decrement(ref activeWorkers);
                }
            }, jobErrorCts.Token));
        }

        await Task.WhenAll(workers).ConfigureAwait(false);

        ct.ThrowIfCancellationRequested();

        if (fatalError is not null)
            throw fatalError;

        // Finalize: verify completion & atomically rename .swiftdm.part -> final destination
        fileHandle.Dispose();

        bool allDone;
        lock (_stateLock)
        {
            allDone = item.Segments.Count > 0 && item.Segments.All(s => s.Status == SegmentStatus.Done);
            if (allDone && item.TotalBytes > 0)
            {
                var sum = item.Segments.Sum(s => s.DownloadedBytes);
                if (sum != item.TotalBytes)
                {
                    throw new InvalidOperationException($"Integrity check failed: expected {item.TotalBytes} bytes, got {sum} bytes.");
                }
            }
        }

        if (!allDone)
        {
            throw new InvalidOperationException("Download stopped before all segments completed.");
        }

        // Atomic move to final destination
        if (File.Exists(item.FullPath))
        {
            item.FullPath = SecurityAndPaths.EnsureUniqueFilePath(item.SaveDirectory, item.FileName);
            item.FileName = Path.GetFileName(item.FullPath);
        }

        File.Move(item.TempPath, item.FullPath, overwrite: false);

        var finalLen = new FileInfo(item.FullPath).Length;
        lock (_stateLock)
        {
            item.TotalBytes = finalLen;
            item.DownloadedBytes = finalLen;
            item.Status = DownloadStatus.Done;
            item.SpeedBytesPerSec = 0;
            item.EtaSeconds = 0;
            item.CompletedAtUtc = DateTime.UtcNow;
            item.ErrorMessage = null;
            item.IsLinkExpired = false;
            _stateDirty = true;
        }
    }

    private async Task RunSegmentWorkerLoopAsync(
        DownloadItem item,
        SafeFileHandle fileHandle,
        bool canSegment,
        Func<int> getActiveWorkers,
        CancellationToken ct)
    {
        var buffer = new byte[BufferSize];

        while (!ct.IsCancellationRequested)
        {
            var seg = AcquireOrSplitSegment(item, canSegment);
            if (seg is null)
                return; // All work claimed and done!

            int attempt = 0;
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    await DownloadSingleSegmentAsync(item, seg, fileHandle, canSegment, buffer, ct).ConfigureAwait(false);
                    break; // Segment finished cleanly
                }
                catch (LinkExpiredException)
                {
                    lock (_stateLock)
                    {
                        seg.Status = SegmentStatus.Error;
                        seg.SpeedBytesPerSec = 0;
                    }
                    throw;
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    lock (_stateLock)
                    {
                        if (seg.Status == SegmentStatus.Active)
                            seg.Status = SegmentStatus.Pending;
                        seg.SpeedBytesPerSec = 0;
                    }
                    throw;
                }
                catch (ServerConnectionLimitException) when (getActiveWorkers() > 1 && !ct.IsCancellationRequested)
                {
                    // Server caps concurrent connections (e.g. HTTP 429/503): return segment to Pending and let sibling workers handle it
                    lock (_stateLock)
                    {
                        seg.Status = SegmentStatus.Pending;
                        seg.SpeedBytesPerSec = 0;
                    }
                    throw;
                }
                catch (Exception) when (attempt < MaxRetriesPerSegment && !ct.IsCancellationRequested)
                {
                    attempt++;
                    lock (_stateLock)
                    {
                        seg.SpeedBytesPerSec = 0;
                    }
                    var backoffMs = Math.Min(12_000, 1000 * (1 << (attempt - 1)));
                    await Task.Delay(backoffMs, ct).ConfigureAwait(false);
                }
                catch
                {
                    lock (_stateLock)
                    {
                        seg.Status = SegmentStatus.Error;
                        seg.SpeedBytesPerSec = 0;
                    }
                    throw;
                }
            }
        }
    }

    /// <summary>
    /// Claims the next pending segment, or if none are pending, dynamically splits the active
    /// segment with the largest remaining byte count in half (IDM's dynamic segmentation).
    /// </summary>
    private SegmentState? AcquireOrSplitSegment(DownloadItem item, bool canSegment)
    {
        lock (_stateLock)
        {
            // 1. Pick any Pending or Error segment that still has remaining bytes
            var pending = item.Segments.FirstOrDefault(s =>
                s.Status is SegmentStatus.Pending or SegmentStatus.Error &&
                (s.EndByte < 0 || s.CurrentOffset <= s.EndByte));

            if (pending is not null)
            {
                pending.Status = SegmentStatus.Active;
                return pending;
            }

            if (!canSegment)
                return null;

            // 2. Dynamic segment splitting: find active segment with the largest remaining bytes
            var maxActive = item.Segments
                .Where(s => s.Status == SegmentStatus.Active && s.EndByte >= s.StartByte)
                .OrderByDescending(s => s.RemainingBytes)
                .FirstOrDefault();

            if (maxActive is null || maxActive.RemainingBytes < MinDynamicSplitRemainingBytes * 2)
                return null;

            // Cap total historical/active segments at 64 so UI stays clean
            if (item.Segments.Count >= 64)
                return null;

            long splitRemaining = maxActive.RemainingBytes / 2;
            long newEndForExisting = maxActive.EndByte - splitRemaining;
            long newStart = newEndForExisting + 1;
            long oldEnd = maxActive.EndByte;

            if (newStart > oldEnd || newEndForExisting < maxActive.CurrentOffset)
                return null;

            maxActive.EndByte = newEndForExisting;

            var child = new SegmentState
            {
                Index = item.Segments.Count + 1,
                StartByte = newStart,
                EndByte = oldEnd,
                DownloadedBytes = 0,
                Status = SegmentStatus.Active
            };
            item.Segments.Add(child);
            _stateDirty = true;
            return child;
        }
    }

    private async Task DownloadSingleSegmentAsync(
        DownloadItem item,
        SegmentState seg,
        SafeFileHandle fileHandle,
        bool canSegment,
        byte[] buffer,
        CancellationToken ct)
    {
        long startOffset;
        long endOffset;
        string targetUrl;
        string? etag;
        Dictionary<string, string> headers;

        lock (_stateLock)
        {
            startOffset = seg.CurrentOffset;
            endOffset = seg.EndByte;
            targetUrl = string.IsNullOrWhiteSpace(item.FinalUrl) ? item.Url : item.FinalUrl;
            etag = item.ETag;
            headers = new Dictionary<string, string>(item.RequestHeaders, StringComparer.OrdinalIgnoreCase);

            if (canSegment && endOffset >= 0 && startOffset > endOffset)
            {
                seg.Status = SegmentStatus.Done;
                seg.SpeedBytesPerSec = 0;
                return;
            }
        }

        using var req = CreateRequest(HttpMethod.Get, new Uri(targetUrl), headers);
        if (canSegment && endOffset >= 0)
        {
            req.Headers.Range = new RangeHeaderValue(startOffset, endOffset);
            if (!string.IsNullOrWhiteSpace(etag))
            {
                req.Headers.TryAddWithoutValidation("If-Range", etag);
            }
        }

        using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);

        if (resp.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden or HttpStatusCode.Gone)
        {
            throw new LinkExpiredException($"Link expired (HTTP {(int)resp.StatusCode}). Use Refresh link to resume.");
        }

        if (resp.StatusCode is HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable)
        {
            throw new ServerConnectionLimitException($"Server throttled connection count (HTTP {(int)resp.StatusCode}).");
        }

        if ((int)resp.StatusCode >= 500)
        {
            throw new HttpRequestException($"Transient server error HTTP {(int)resp.StatusCode}.");
        }

        resp.EnsureSuccessStatusCode();

        // If we asked for a range > 0 and server ignored Range (sent 200 OK instead of 206), guard against corruption
        if (canSegment && startOffset > 0 && resp.StatusCode != HttpStatusCode.PartialContent)
        {
            throw new InvalidOperationException("Server no longer supports Range resume (returned 200 instead of 206).");
        }

        await using var stream = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);

        long windowBytes = 0;
        long lastTick = Stopwatch.GetTimestamp();

        while (!ct.IsCancellationRequested)
        {
            long maxBytesToRead = buffer.Length;
            if (canSegment)
            {
                lock (_stateLock)
                {
                    long remaining = seg.EndByte - seg.CurrentOffset + 1;
                    if (remaining <= 0)
                    {
                        seg.Status = SegmentStatus.Done;
                        seg.SpeedBytesPerSec = 0;
                        return;
                    }
                    if (remaining < maxBytesToRead)
                        maxBytesToRead = remaining;
                }
            }

            int read = await stream.ReadAsync(buffer.AsMemory(0, (int)maxBytesToRead), ct).ConfigureAwait(false);
            if (read == 0)
                break;

            await _rateLimiter.WaitForBytesAsync(read, ct).ConfigureAwait(false);

            // Priority-aware bandwidth yielding: when a higher-priority download is actively running
            // alongside this one, yield briefly so the higher-priority transfer gets the majority of bandwidth.
            int priorityYieldMs = GetPriorityYieldDelayMs(item);
            if (priorityYieldMs > 0)
            {
                await Task.Delay(priorityYieldMs, ct).ConfigureAwait(false);
            }

            long writeOffset;
            lock (_stateLock)
            {
                // Re-check in case another worker dynamically split our EndByte while we awaited ReadAsync
                if (canSegment && seg.EndByte >= 0)
                {
                    long remaining = seg.EndByte - seg.CurrentOffset + 1;
                    if (remaining <= 0)
                    {
                        seg.Status = SegmentStatus.Done;
                        seg.SpeedBytesPerSec = 0;
                        return;
                    }
                    if (read > remaining)
                        read = (int)remaining;
                }
                writeOffset = seg.CurrentOffset;
            }

            await RandomAccess.WriteAsync(fileHandle, buffer.AsMemory(0, read), writeOffset, ct).ConfigureAwait(false);

            windowBytes += read;
            var now = Stopwatch.GetTimestamp();
            var elapsedSec = (double)(now - lastTick) / Stopwatch.Frequency;

            lock (_stateLock)
            {
                seg.DownloadedBytes += read;
                item.DownloadedBytes += read;
                RecordDailyBytesLocked(read);
                _stateDirty = true;

                if (elapsedSec >= 0.25)
                {
                    var instantSpeed = windowBytes / elapsedSec;
                    seg.SpeedBytesPerSec = seg.SpeedBytesPerSec <= 0
                        ? instantSpeed
                        : (seg.SpeedBytesPerSec * 0.5 + instantSpeed * 0.5);
                    windowBytes = 0;
                    lastTick = now;
                }

                if (canSegment && seg.EndByte >= 0 && seg.CurrentOffset > seg.EndByte)
                {
                    seg.Status = SegmentStatus.Done;
                    seg.SpeedBytesPerSec = 0;
                    return;
                }
            }
        }

        // Stream hit EOF
        lock (_stateLock)
        {
            if (!canSegment || seg.EndByte < 0 || seg.CurrentOffset > seg.EndByte)
            {
                seg.Status = SegmentStatus.Done;
                seg.SpeedBytesPerSec = 0;
            }
            else
            {
                // Premature EOF before EndByte -> trigger retry from exact CurrentOffset
                throw new IOException($"Connection closed prematurely at byte {seg.CurrentOffset}/{seg.EndByte}.");
            }
        }
    }

    private void InitializeSegmentsLocked(DownloadItem item)
    {
        item.Segments.Clear();

        if (!item.SupportsResume || item.TotalBytes < MinSegmentSizeBytes * 2)
        {
            item.Segments.Add(new SegmentState
            {
                Index = 1,
                StartByte = 0,
                EndByte = item.TotalBytes > 0 ? item.TotalBytes - 1 : -1,
                DownloadedBytes = 0,
                Status = SegmentStatus.Pending
            });
            return;
        }

        int maxBySize = (int)Math.Max(1, item.TotalBytes / MinSegmentSizeBytes);
        int desired = item.RequestedConnections <= 0
            ? _state.Settings.DefaultConnections
            : item.RequestedConnections;
        int count = Math.Clamp(desired, 1, Math.Min(32, maxBySize));
        long chunkSize = item.TotalBytes / count;

        for (int i = 0; i < count; i++)
        {
            long start = i * chunkSize;
            long end = (i == count - 1) ? (item.TotalBytes - 1) : ((i + 1) * chunkSize - 1);
            item.Segments.Add(new SegmentState
            {
                Index = i + 1,
                StartByte = start,
                EndByte = end,
                DownloadedBytes = 0,
                Status = SegmentStatus.Pending
            });
        }
    }

    private void TryStartQueuedDownloads()
    {
        List<string> toStart = [];
        lock (_stateLock)
        {
            int activeCount = _state.Downloads.Count(d => d.Status == DownloadStatus.Active);
            int slots = _state.Settings.MaxConcurrentDownloads - activeCount;
            if (slots <= 0) return;

            bool nightActive = IsWithinNightWindow(_state.Settings, DateTime.Now);

            var candidates = _state.Downloads
                .Where(d => d.Status == DownloadStatus.Queued || (nightActive && d.Status == DownloadStatus.NightQueued))
                .OrderByDescending(d => (int)d.Priority)
                .ThenBy(d => d.CreatedAtUtc)
                .Take(slots)
                .Select(d => d.Id)
                .ToList();

            toStart.AddRange(candidates);
        }

        foreach (var id in toStart)
        {
            _ = StartOrResumeAsync(id);
        }
    }

    private async Task SchedulerLoopAsync()
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
        try
        {
            while (await timer.WaitForNextTickAsync(_engineCts.Token).ConfigureAwait(false))
            {
                TryStartQueuedDownloads();

                if (_stateDirty)
                {
                    _stateDirty = false;
                    await PersistNowAsync().ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException) { }
    }

    private async Task TelemetryLoopAsync()
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(250));
        try
        {
            while (await timer.WaitForNextTickAsync(_engineCts.Token).ConfigureAwait(false))
            {
                bool hasActive = false;
                lock (_stateLock)
                {
                    foreach (var item in _state.Downloads)
                    {
                        if (item.Status != DownloadStatus.Active) continue;
                        hasActive = true;

                        if (!item.IsMediaStream)
                        {
                            var speed = item.Segments
                                .Where(s => s.Status == SegmentStatus.Active)
                                .Sum(s => s.SpeedBytesPerSec);
                            item.SpeedBytesPerSec = speed;
                            item.EtaSeconds = (speed > 1 && item.TotalBytes > item.DownloadedBytes)
                                ? (item.TotalBytes - item.DownloadedBytes) / speed
                                : null;
                        }
                    }
                }

                if (hasActive)
                {
                    NotifySnapshot();
                }
            }
        }
        catch (OperationCanceledException) { }
    }

    private void RecordDailyBytesLocked(long bytes)
    {
        if (bytes <= 0) return;
        RollDailyUsageIfNeededLocked();
        _state.DailyUsage.BytesDownloaded += bytes;
    }

    private void RollDailyUsageIfNeededLocked()
    {
        var today = DateTime.Now.ToString("yyyy-MM-dd");
        if (_state.DailyUsage.Date != today)
        {
            _state.DailyUsage.Date = today;
            _state.DailyUsage.BytesDownloaded = 0;
            _stateDirty = true;
        }
    }

    private async Task PersistNowAsync()
    {
        PersistedState copy;
        lock (_stateLock)
        {
            copy = new PersistedState
            {
                Settings = CloneSettings(_state.Settings),
                DailyUsage = new DailyUsage
                {
                    Date = _state.DailyUsage.Date,
                    BytesDownloaded = _state.DailyUsage.BytesDownloaded
                },
                Downloads = _state.Downloads.ToList()
            };
        }

        try
        {
            await _store.SaveAsync(copy).ConfigureAwait(false);
        }
        catch { }
    }

    private void NotifySnapshot()
    {
        var handler = SnapshotUpdated;
        if (handler is null) return;
        try
        {
            handler(GetSnapshot());
        }
        catch { }
    }

    private static HttpRequestMessage CreateRequest(HttpMethod method, Uri uri, Dictionary<string, string>? headers)
    {
        var req = new HttpRequestMessage(method, uri);
        if (headers is not null)
        {
            foreach (var kv in headers)
            {
                if (!SecurityAndPaths.IsSafeHeaderName(kv.Key)) continue;
                if (string.Equals(kv.Key, "Host", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(kv.Key, "Range", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(kv.Key, "Content-Length", StringComparison.OrdinalIgnoreCase))
                    continue;

                req.Headers.TryAddWithoutValidation(kv.Key, kv.Value);
            }
        }
        return req;
    }

    private static bool SupportsAcceptRanges(HttpResponseMessage resp)
    {
        return resp.Headers.AcceptRanges.Any(r =>
            string.Equals(r, "bytes", StringComparison.OrdinalIgnoreCase));
    }

    private static ProbeResult BuildProbeResult(Uri originalUri, HttpResponseMessage resp, bool supportsResumeOverride)
    {
        var finalUri = resp.RequestMessage?.RequestUri ?? originalUri;
        long totalBytes = -1;

        if (resp.StatusCode == HttpStatusCode.PartialContent && resp.Content.Headers.ContentRange?.Length is long crLen)
        {
            totalBytes = crLen;
        }
        else if (resp.Content.Headers.ContentLength is long cl)
        {
            totalBytes = cl;
        }

        var mime = resp.Content.Headers.ContentType?.MediaType;
        var fileName = SecurityAndPaths.ExtractFileNameFromHeadersOrUrl(
            resp.Content.Headers.ContentDisposition,
            finalUri,
            mime);

        var (category, desc, extBadge) = SecurityAndPaths.ClassifyFile(fileName, mime);

        return new ProbeResult
        {
            Ok = true,
            Url = originalUri.AbsoluteUri,
            FinalUrl = finalUri.AbsoluteUri,
            FileName = fileName,
            Extension = extBadge,
            Host = finalUri.Host,
            Category = category,
            CategoryDescription = desc,
            TotalBytes = totalBytes,
            SupportsResume = supportsResumeOverride && totalBytes > 0,
            MimeType = mime,
            ETag = resp.Headers.ETag?.ToString(),
            LastModified = resp.Content.Headers.LastModified?.ToString("R")
        };
    }

    private int GetPriorityYieldDelayMs(DownloadItem item)
    {
        lock (_stateLock)
        {
            var maxActivePriority = DownloadPriority.Low;
            int activeCount = 0;
            foreach (var d in _state.Downloads)
            {
                if (d.Status != DownloadStatus.Active) continue;
                activeCount++;
                if (d.Priority > maxActivePriority)
                    maxActivePriority = d.Priority;
            }

            if (activeCount <= 1 || item.Priority >= maxActivePriority)
                return 0;

            int diff = (int)maxActivePriority - (int)item.Priority;
            return diff >= 2 ? 35 : 12;
        }
    }

    public static (int Initial, int Max) ComputeAutoConnections(long totalBytes)
    {
        if (totalBytes < 2L * 1024 * 1024) return (1, 1);     // < 2 MB: single stream avoids extra TLS handshakes
        if (totalBytes < 8L * 1024 * 1024) return (4, 4);     // 2–8 MB
        if (totalBytes < 25L * 1024 * 1024) return (8, 12);   // 8–25 MB
        if (totalBytes < 150L * 1024 * 1024) return (12, 24); // 25–150 MB
        return (16, 32);                                      // 150 MB+: start fast at 16, auto-scale up to 32
    }

    public static bool IsWithinNightWindow(AppSettings settings, DateTime localTime)
    {
        int h = localTime.Hour;
        int start = settings.NightWindowStartHour;
        int end = settings.NightWindowEndHour;

        if (start == end) return false;
        if (start < end)
            return h >= start && h < end;
        return h >= start || h < end;
    }

    private static AppSettings CloneSettings(AppSettings s) => new()
    {
        BaseDownloadDirectory = s.BaseDownloadDirectory,
        DailyDataBudgetBytes = s.DailyDataBudgetBytes,
        SpeedLimitEnabled = s.SpeedLimitEnabled,
        SpeedLimitBytesPerSec = s.SpeedLimitBytesPerSec,
        NightWindowStartHour = s.NightWindowStartHour,
        NightWindowEndHour = s.NightWindowEndHour,
        MaxConcurrentDownloads = s.MaxConcurrentDownloads,
        DefaultConnections = s.DefaultConnections,
        SettingsVersion = s.SettingsVersion,
        Theme = string.Equals(s.Theme, "dark", StringComparison.OrdinalIgnoreCase) ? "dark" : "light",
        ClipboardMonitorEnabled = s.ClipboardMonitorEnabled,
        BridgePort = s.BridgePort,
        BridgeToken = s.BridgeToken
    };

    public async ValueTask DisposeAsync()
    {
        _engineCts.Cancel();
        foreach (var job in _runningJobs.Values)
            job.Cancel();

        try { await Task.WhenAll(_runningJobs.Values.Select(j => j.WorkerTask ?? Task.CompletedTask)).ConfigureAwait(false); } catch { }
        try { await _schedulerLoopTask.ConfigureAwait(false); } catch { }
        try { await _telemetryLoopTask.ConfigureAwait(false); } catch { }

        await PersistNowAsync().ConfigureAwait(false);
        _http.Dispose();
        _engineCts.Dispose();
    }

    private sealed class RunningJob : IDisposable
    {
        private readonly CancellationTokenSource _cts;
        public string Id { get; }
        public CancellationToken Token => _cts.Token;
        public Task? WorkerTask { get; set; }

        public RunningJob(string id, CancellationToken parentToken)
        {
            Id = id;
            _cts = CancellationTokenSource.CreateLinkedTokenSource(parentToken);
        }

        public void Cancel()
        {
            try { _cts.Cancel(); } catch { }
        }

        public void Dispose() => _cts.Dispose();
    }

    private sealed class LinkExpiredException(string message) : Exception(message);
    private sealed class ServerConnectionLimitException(string message) : Exception(message);
}
