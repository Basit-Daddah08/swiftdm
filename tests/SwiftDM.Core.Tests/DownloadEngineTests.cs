using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using SwiftDM.Core;
using Xunit;

namespace SwiftDM.Core.Tests;

public sealed class DownloadEngineTests
{
    [Fact]
    public void SecurityAndPaths_ValidatesUrlsAndSanitizesNames()
    {
        Assert.True(SecurityAndPaths.TryValidateHttpUrl("https://example.org/file.zip", out _, out _));
        Assert.True(SecurityAndPaths.TryValidateHttpUrl("http://127.0.0.1:8080/a.bin", out _, out _));
        Assert.False(SecurityAndPaths.TryValidateHttpUrl("file:///C:/Windows/win.ini", out _, out _));
        Assert.False(SecurityAndPaths.TryValidateHttpUrl("javascript:alert(1)", out _, out _));
        Assert.False(SecurityAndPaths.TryValidateHttpUrl("ftp://example.org/file.zip", out _, out _));

        Assert.Equal("evil.exe", SecurityAndPaths.SanitizeFileName("../../evil.exe"));
        Assert.Equal("evil.exe", SecurityAndPaths.SanitizeFileName(@"C:\Windows\System32\evil.exe"));
        Assert.Equal("_CON.txt", SecurityAndPaths.SanitizeFileName("CON.txt"));
        Assert.Equal("_NUL", SecurityAndPaths.SanitizeFileName("NUL"));
        Assert.Equal("file_name.zip", SecurityAndPaths.SanitizeFileName("file_name?.zip"));

        var (cat, _, badge) = SecurityAndPaths.ClassifyFile("ubuntu-24.04.iso");
        Assert.Equal("Programs", cat);
        Assert.Equal("ISO", badge);
    }

    [Fact]
    public async Task MultiSegmentDownload_ProducesExactByteForByteMatch()
    {
        var payload = CreateDeterministicPayload(6 * 1024 * 1024); // 6 MB
        var expectedHash = SHA256.HashData(payload);

        await using var server = new LocalRangeTestServer(payload, supportsRanges: true);
        using var tempDir = new TempTestDir();

        await using var engine = new DownloadEngine(tempDir.StateDir);
        var added = await engine.AddDownloadAsync(new AddDownloadRequest
        {
            Url = server.Url("/archive.zip"),
            SaveDirectory = tempDir.DownloadsDir,
            Connections = 8,
            StartMode = StartMode.Now
        });

        var done = await WaitForStatusAsync(engine, added.Id, DownloadStatus.Done, TimeSpan.FromSeconds(20));
        Assert.Equal(DownloadStatus.Done, done.Status);
        Assert.True(done.Segments.Count >= 8);
        Assert.True(File.Exists(done.FullPath));
        Assert.False(File.Exists(done.FullPath + ".swiftdm.part"));

        var actualHash = SHA256.HashData(await File.ReadAllBytesAsync(done.FullPath));
        Assert.Equal(expectedHash, actualHash);

        var snap = engine.GetSnapshot();
        Assert.Equal(payload.Length, snap.DailyUsage.BytesDownloaded);
    }

    [Fact]
    public async Task PausePersistRestartAndResume_ProducesExactByteForByteMatch()
    {
        var payload = CreateDeterministicPayload(4 * 1024 * 1024); // 4 MB
        var expectedHash = SHA256.HashData(payload);

        // Slow each 64KB chunk slightly so we reliably catch mid-download pause
        await using var server = new LocalRangeTestServer(payload, supportsRanges: true, perChunkDelayMs: 35);
        using var tempDir = new TempTestDir();

        string downloadId;
        {
            await using var engine1 = new DownloadEngine(tempDir.StateDir);
            var added = await engine1.AddDownloadAsync(new AddDownloadRequest
            {
                Url = server.Url("/linux-image.iso"),
                SaveDirectory = tempDir.DownloadsDir,
                Connections = 8,
                StartMode = StartMode.Now
            });
            downloadId = added.Id;

            // Wait until at least 256 KB downloaded
            var sw = Stopwatch.StartNew();
            while (sw.Elapsed < TimeSpan.FromSeconds(10))
            {
                var cur = engine1.GetDownload(downloadId)!;
                if (cur.DownloadedBytes >= 256 * 1024 && cur.Status == DownloadStatus.Active)
                    break;
                await Task.Delay(40);
            }

            await engine1.PauseAsync(downloadId);
            var paused = engine1.GetDownload(downloadId)!;
            Assert.Equal(DownloadStatus.Paused, paused.Status);
            Assert.True(paused.DownloadedBytes > 0);
            Assert.True(paused.DownloadedBytes < payload.Length);
        }

        // Simulate full application restart with a fresh DownloadEngine instance
        server.PerChunkDelayMs = 0;
        {
            await using var engine2 = new DownloadEngine(tempDir.StateDir);
            var restored = engine2.GetDownload(downloadId);
            Assert.NotNull(restored);
            Assert.Equal(DownloadStatus.Paused, restored!.Status);
            Assert.True(restored.DownloadedBytes > 0);

            await engine2.StartOrResumeAsync(downloadId);
            var done = await WaitForStatusAsync(engine2, downloadId, DownloadStatus.Done, TimeSpan.FromSeconds(20));
            Assert.Equal(DownloadStatus.Done, done.Status);

            var actualHash = SHA256.HashData(await File.ReadAllBytesAsync(done.FullPath));
            Assert.Equal(expectedHash, actualHash);
        }
    }

    [Fact]
    public async Task ExpiredLink_CanBeRefreshedAndResumedCleanly()
    {
        var payload = CreateDeterministicPayload(3 * 1024 * 1024); // 3 MB
        var expectedHash = SHA256.HashData(payload);

        await using var server = new LocalRangeTestServer(payload, supportsRanges: true, perChunkDelayMs: 30);
        using var tempDir = new TempTestDir();

        await using var engine = new DownloadEngine(tempDir.StateDir);
        var added = await engine.AddDownloadAsync(new AddDownloadRequest
        {
            Url = server.Url("/expiring.rar"),
            SaveDirectory = tempDir.DownloadsDir,
            Connections = 4,
            StartMode = StartMode.Now
        });

        await Task.Delay(200);
        server.ExpirePath("/expiring.rar"); // Future requests to /expiring.rar return 403

        // Pause and resume against the expired path to trigger deterministic 403 LinkExpired
        await engine.PauseAsync(added.Id);
        await engine.StartOrResumeAsync(added.Id);

        var failed = await WaitForStatusAsync(engine, added.Id, DownloadStatus.Failed, TimeSpan.FromSeconds(10));
        Assert.Equal(DownloadStatus.Failed, failed.Status);
        Assert.True(failed.IsLinkExpired);

        // Now refresh link to /fresh.rar and finish without losing bytes
        server.PerChunkDelayMs = 0;
        await engine.RefreshLinkAsync(added.Id, server.Url("/fresh.rar"));

        var done = await WaitForStatusAsync(engine, added.Id, DownloadStatus.Done, TimeSpan.FromSeconds(15));
        Assert.Equal(DownloadStatus.Done, done.Status);

        var actualHash = SHA256.HashData(await File.ReadAllBytesAsync(done.FullPath));
        Assert.Equal(expectedHash, actualHash);
    }

    [Fact]
    public async Task SingleStreamFallback_DownloadsWhenServerLacksRangeSupport()
    {
        var payload = CreateDeterministicPayload(1024 * 1024); // 1 MB
        var expectedHash = SHA256.HashData(payload);

        await using var server = new LocalRangeTestServer(payload, supportsRanges: false);
        using var tempDir = new TempTestDir();

        await using var engine = new DownloadEngine(tempDir.StateDir);
        var added = await engine.AddDownloadAsync(new AddDownloadRequest
        {
            Url = server.Url("/no-ranges.pdf"),
            SaveDirectory = tempDir.DownloadsDir,
            Connections = 8,
            StartMode = StartMode.Now
        });

        var done = await WaitForStatusAsync(engine, added.Id, DownloadStatus.Done, TimeSpan.FromSeconds(15));
        Assert.Equal(DownloadStatus.Done, done.Status);
        Assert.False(done.SupportsResume);
        Assert.Single(done.Segments);

        var actualHash = SHA256.HashData(await File.ReadAllBytesAsync(done.FullPath));
        Assert.Equal(expectedHash, actualHash);
    }

    [Fact]
    public async Task SpeedLimiter_ThrottlesBandwidthAccurately()
    {
        var payload = CreateDeterministicPayload(1024 * 1024); // 1 MB
        var expectedHash = SHA256.HashData(payload);

        await using var server = new LocalRangeTestServer(payload, supportsRanges: true);
        using var tempDir = new TempTestDir();

        await using var engine = new DownloadEngine(tempDir.StateDir);
        await engine.UpdateSettingsAsync(s =>
        {
            s.SpeedLimitEnabled = true;
            s.SpeedLimitBytesPerSec = 512 * 1024; // 512 KB/s => ~2 seconds for 1 MB
        });

        var sw = Stopwatch.StartNew();
        var added = await engine.AddDownloadAsync(new AddDownloadRequest
        {
            Url = server.Url("/throttled.bin"),
            SaveDirectory = tempDir.DownloadsDir,
            Connections = 4,
            StartMode = StartMode.Now
        });

        var done = await WaitForStatusAsync(engine, added.Id, DownloadStatus.Done, TimeSpan.FromSeconds(15));
        sw.Stop();

        Assert.Equal(DownloadStatus.Done, done.Status);
        Assert.True(sw.ElapsedMilliseconds >= 1200, $"Expected throttled duration >= 1200ms, got {sw.ElapsedMilliseconds}ms");
        Assert.Equal(expectedHash, SHA256.HashData(await File.ReadAllBytesAsync(done.FullPath)));
    }

    [Fact]
    public async Task RemoveWithDeleteFile_DeletesCompletedAndPartialFilesCompletely()
    {
        var payload = CreateDeterministicPayload(4 * 1024 * 1024);
        await using var server = new LocalRangeTestServer(payload, supportsRanges: true, perChunkDelayMs: 60);
        using var tempDir = new TempTestDir();

        await using var engine = new DownloadEngine(tempDir.StateDir);

        // 1. Delete an active/paused partial download completely
        var partial = await engine.AddDownloadAsync(new AddDownloadRequest
        {
            Url = server.Url("/partial-delete.zip"),
            SaveDirectory = tempDir.DownloadsDir,
            Connections = 4,
            StartMode = StartMode.Now
        });
        var partPath = partial.FullPath + ".swiftdm.part";
        var sw = Stopwatch.StartNew();
        while (sw.Elapsed < TimeSpan.FromSeconds(5) && !File.Exists(partPath))
            await Task.Delay(20);
        Assert.True(File.Exists(partPath));

        await engine.RemoveAsync(partial.Id, deleteFile: true);
        Assert.Null(engine.GetDownload(partial.Id));
        Assert.False(File.Exists(partPath));
        Assert.False(File.Exists(partial.FullPath));

        // 2. Delete a completed download completely from disk
        server.PerChunkDelayMs = 0;
        var finished = await engine.AddDownloadAsync(new AddDownloadRequest
        {
            Url = server.Url("/done-delete.zip"),
            SaveDirectory = tempDir.DownloadsDir,
            Connections = 4,
            StartMode = StartMode.Now
        });
        var done = await WaitForStatusAsync(engine, finished.Id, DownloadStatus.Done, TimeSpan.FromSeconds(15));
        Assert.True(File.Exists(done.FullPath));

        await engine.RemoveAsync(done.Id, deleteFile: true);
        Assert.Null(engine.GetDownload(done.Id));
        Assert.False(File.Exists(done.FullPath));
    }

    [Fact]
    public async Task DefaultConnections_Is32AndRespectsSettingsOverride()
    {
        var payload = CreateDeterministicPayload(9 * 1024 * 1024); // 9 MB -> enough for 32 segments of >= 256 KB
        var expectedHash = SHA256.HashData(payload);

        await using var server = new LocalRangeTestServer(payload, supportsRanges: true);
        using var tempDir = new TempTestDir();

        await using var engine = new DownloadEngine(tempDir.StateDir);
        Assert.Equal(32, engine.GetSettings().DefaultConnections);

        var added = await engine.AddDownloadAsync(new AddDownloadRequest
        {
            Url = server.Url("/default32.bin"),
            SaveDirectory = tempDir.DownloadsDir,
            StartMode = StartMode.Now
        });

        var done = await WaitForStatusAsync(engine, added.Id, DownloadStatus.Done, TimeSpan.FromSeconds(15));
        Assert.Equal(DownloadStatus.Done, done.Status);
        Assert.True(done.Segments.Count >= 32);
        Assert.Equal(expectedHash, SHA256.HashData(await File.ReadAllBytesAsync(done.FullPath)));
    }

    [Fact]
    public async Task SetPriority_PersistsAndOrdersQueuedDownloads()
    {
        var payload = CreateDeterministicPayload(512 * 1024);
        await using var server = new LocalRangeTestServer(payload, supportsRanges: true, perChunkDelayMs: 25);
        using var tempDir = new TempTestDir();

        await using var engine = new DownloadEngine(tempDir.StateDir);
        await engine.UpdateSettingsAsync(s => s.MaxConcurrentDownloads = 1);

        var first = await engine.AddDownloadAsync(new AddDownloadRequest
        {
            Url = server.Url("/first.bin"),
            SaveDirectory = tempDir.DownloadsDir,
            StartMode = StartMode.Now
        });

        var lowItem = await engine.AddDownloadAsync(new AddDownloadRequest
        {
            Url = server.Url("/low.bin"),
            SaveDirectory = tempDir.DownloadsDir,
            Priority = DownloadPriority.Low,
            StartMode = StartMode.Queue
        });

        var highItem = await engine.AddDownloadAsync(new AddDownloadRequest
        {
            Url = server.Url("/high.bin"),
            SaveDirectory = tempDir.DownloadsDir,
            Priority = DownloadPriority.Normal,
            StartMode = StartMode.Queue
        });

        await engine.SetPriorityAsync(highItem.Id, DownloadPriority.High);
        Assert.Equal(DownloadPriority.High, engine.GetDownload(highItem.Id)!.Priority);

        // Wait for all three to complete cleanly
        await WaitForStatusAsync(engine, first.Id, DownloadStatus.Done, TimeSpan.FromSeconds(15));
        await WaitForStatusAsync(engine, highItem.Id, DownloadStatus.Done, TimeSpan.FromSeconds(15));
        await WaitForStatusAsync(engine, lowItem.Id, DownloadStatus.Done, TimeSpan.FromSeconds(15));

        var highDone = engine.GetDownload(highItem.Id)!;
        var lowDone = engine.GetDownload(lowItem.Id)!;
        Assert.True(highDone.CompletedAtUtc <= lowDone.CompletedAtUtc,
            "High-priority queued download should complete before Low-priority queued download.");
    }

    [Fact]
    public async Task LocalBridgeServer_EnforcesOriginAndTokenAuthentication()
    {
        using var tempDir = new TempTestDir();
        await using var engine = new DownloadEngine(tempDir.StateDir);
        var port = GetFreePort();
        await engine.UpdateSettingsAsync(s => s.BridgePort = port);
        var token = engine.GetSettings().BridgeToken;

        await using var bridge = new LocalBridgeServer(engine);
        Assert.True(bridge.Start());

        BrowserCapturePayload? captured = null;
        bridge.CaptureRequested += p => captured = p;

        using var client = new HttpClient();
        var baseUrl = $"http://127.0.0.1:{port}";

        // 1. Ping works
        var ping = await client.GetAsync($"{baseUrl}/api/ping");
        Assert.Equal(HttpStatusCode.OK, ping.StatusCode);

        // 2. Missing token -> 401
        var noAuth = await client.PostAsync(
            $"{baseUrl}/api/capture",
            new StringContent("""{"url":"https://example.org/video.mp4"}""", Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.Unauthorized, noAuth.StatusCode);

        // 3. Untrusted website origin -> 403
        using var evilReq = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/api/capture");
        evilReq.Headers.Add("Origin", "https://evil.example.com");
        evilReq.Headers.Add("X-SwiftDM-Token", token);
        evilReq.Content = new StringContent("""{"url":"https://example.org/video.mp4"}""", Encoding.UTF8, "application/json");
        var evilResp = await client.SendAsync(evilReq);
        Assert.Equal(HttpStatusCode.Forbidden, evilResp.StatusCode);

        // 4. Trusted extension origin + valid token -> 200 and raises CaptureRequested
        using var goodReq = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/api/capture");
        goodReq.Headers.Add("Origin", "chrome-extension://testextensionid");
        goodReq.Headers.Add("X-SwiftDM-Token", token);
        goodReq.Content = new StringContent(
            JsonSerializer.Serialize(new { url = "https://videos.example.edu/lecture-07.mp4", fileName = "lecture-07.mp4" }),
            Encoding.UTF8,
            "application/json");
        var goodResp = await client.SendAsync(goodReq);
        Assert.Equal(HttpStatusCode.OK, goodResp.StatusCode);
        Assert.NotNull(captured);
        Assert.Equal("https://videos.example.edu/lecture-07.mp4", captured!.Url);
    }

    private static byte[] CreateDeterministicPayload(int size)
    {
        var data = new byte[size];
        new Random(42).NextBytes(data);
        return data;
    }

    private static async Task<DownloadItemView> WaitForStatusAsync(
        DownloadEngine engine,
        string id,
        DownloadStatus expected,
        TimeSpan timeout)
    {
        var sw = Stopwatch.StartNew();
        while (sw.Elapsed < timeout)
        {
            var cur = engine.GetDownload(id);
            if (cur is not null && cur.Status == expected)
                return cur;
            if (cur is not null && cur.Status == DownloadStatus.Failed && expected != DownloadStatus.Failed)
                throw new InvalidOperationException($"Download failed unexpectedly: {cur.ErrorMessage}");
            await Task.Delay(50);
        }

        var last = engine.GetDownload(id);
        throw new TimeoutException($"Timed out waiting for {expected}; last status was {last?.Status} ({last?.Percent}%).");
    }

    private static int GetFreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    private sealed class TempTestDir : IDisposable
    {
        public string Root { get; }
        public string StateDir { get; }
        public string DownloadsDir { get; }

        public TempTestDir()
        {
            Root = Path.Combine(Path.GetTempPath(), "SwiftDM_Tests_" + Guid.NewGuid().ToString("N")[..8]);
            StateDir = Path.Combine(Root, "state");
            DownloadsDir = Path.Combine(Root, "downloads");
            Directory.CreateDirectory(StateDir);
            Directory.CreateDirectory(DownloadsDir);
        }

        public void Dispose()
        {
            try { Directory.Delete(Root, recursive: true); } catch { }
        }
    }

    private sealed class LocalRangeTestServer : IAsyncDisposable
    {
        private readonly byte[] _payload;
        private readonly bool _supportsRanges;
        private readonly HttpListener _listener = new();
        private readonly CancellationTokenSource _cts = new();
        private readonly HashSet<string> _expiredPaths = new(StringComparer.OrdinalIgnoreCase);
        private readonly Task _loopTask;

        public int Port { get; }
        public int PerChunkDelayMs { get; set; }

        public LocalRangeTestServer(byte[] payload, bool supportsRanges, int perChunkDelayMs = 0)
        {
            _payload = payload;
            _supportsRanges = supportsRanges;
            PerChunkDelayMs = perChunkDelayMs;
            Port = GetFreePort();
            _listener.Prefixes.Add($"http://127.0.0.1:{Port}/");
            _listener.Start();
            _loopTask = Task.Run(ServeLoopAsync);
        }

        public string Url(string path) => $"http://127.0.0.1:{Port}{path}";

        public void ExpirePath(string path)
        {
            lock (_expiredPaths) _expiredPaths.Add(path);
        }

        private async Task ServeLoopAsync()
        {
            while (!_cts.IsCancellationRequested && _listener.IsListening)
            {
                try
                {
                    var ctx = await _listener.GetContextAsync().ConfigureAwait(false);
                    _ = Task.Run(() => HandleRequestAsync(ctx));
                }
                catch { break; }
            }
        }

        private async Task HandleRequestAsync(HttpListenerContext ctx)
        {
            var req = ctx.Request;
            var res = ctx.Response;
            try
            {
                var path = req.Url?.AbsolutePath ?? "/";
                bool expired;
                lock (_expiredPaths) expired = _expiredPaths.Contains(path);
                if (expired)
                {
                    res.StatusCode = 403;
                    res.Close();
                    return;
                }

                res.Headers["ETag"] = "\"swiftdm-test-etag-v1\"";
                res.ContentType = "application/octet-stream";

                if (_supportsRanges)
                    res.Headers["Accept-Ranges"] = "bytes";

                if (string.Equals(req.HttpMethod, "HEAD", StringComparison.OrdinalIgnoreCase))
                {
                    res.StatusCode = 200;
                    res.ContentLength64 = _payload.Length;
                    res.Close();
                    return;
                }

                long start = 0;
                long end = _payload.Length - 1;
                var rangeHeader = req.Headers["Range"];

                if (_supportsRanges && !string.IsNullOrWhiteSpace(rangeHeader) && rangeHeader.StartsWith("bytes=", StringComparison.OrdinalIgnoreCase))
                {
                    var parts = rangeHeader["bytes=".Length..].Split('-');
                    start = long.Parse(parts[0]);
                    if (parts.Length > 1 && !string.IsNullOrWhiteSpace(parts[1]))
                        end = Math.Min(_payload.Length - 1, long.Parse(parts[1]));

                    res.StatusCode = 206;
                    res.Headers["Content-Range"] = $"bytes {start}-{end}/{_payload.Length}";
                }
                else
                {
                    res.StatusCode = 200;
                }

                long len = end - start + 1;
                res.ContentLength64 = len;

                long pos = start;
                const int chunk = 64 * 1024;
                while (pos <= end && !_cts.IsCancellationRequested)
                {
                    int toSend = (int)Math.Min(chunk, end - pos + 1);
                    await res.OutputStream.WriteAsync(_payload.AsMemory((int)pos, toSend), _cts.Token);
                    pos += toSend;
                    if (PerChunkDelayMs > 0)
                        await Task.Delay(PerChunkDelayMs, _cts.Token);
                }
                res.Close();
            }
            catch
            {
                try { res.Abort(); } catch { }
            }
        }

        public async ValueTask DisposeAsync()
        {
            _cts.Cancel();
            try { _listener.Stop(); } catch { }
            try { _listener.Close(); } catch { }
            try { await _loopTask; } catch { }
            _cts.Dispose();
        }
    }
}
