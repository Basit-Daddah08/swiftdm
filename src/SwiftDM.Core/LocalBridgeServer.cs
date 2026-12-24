using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace SwiftDM.Core;

/// <summary>
/// Loopback-only authenticated HTTP bridge so the Chrome/Edge extension can send
/// captured downloads & media streams securely to the running desktop app.
/// Rejects arbitrary website origins and requires a per-install secret token.
/// </summary>
public sealed class LocalBridgeServer : IAsyncDisposable
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true
    };

    private readonly DownloadEngine _engine;
    private readonly HttpListener _listener = new();
    private readonly CancellationTokenSource _cts = new();
    private Task? _acceptTask;

    public event Action<BrowserCapturePayload>? CaptureRequested;

    public bool IsRunning { get; private set; }
    public int Port { get; private set; }

    public LocalBridgeServer(DownloadEngine engine)
    {
        _engine = engine;
    }

    public bool Start()
    {
        var settings = _engine.GetSettings();
        Port = settings.BridgePort;

        try
        {
            _listener.Prefixes.Add($"http://127.0.0.1:{Port}/");
            _listener.Start();
            IsRunning = true;
            _acceptTask = Task.Run(AcceptLoopAsync);
            return true;
        }
        catch
        {
            IsRunning = false;
            return false;
        }
    }

    private async Task AcceptLoopAsync()
    {
        while (!_cts.IsCancellationRequested && _listener.IsListening)
        {
            try
            {
                var ctx = await _listener.GetContextAsync().ConfigureAwait(false);
                _ = Task.Run(() => HandleContextAsync(ctx));
            }
            catch (HttpListenerException) { break; }
            catch (ObjectDisposedException) { break; }
            catch { }
        }
    }

    private async Task HandleContextAsync(HttpListenerContext ctx)
    {
        var req = ctx.Request;
        var res = ctx.Response;

        try
        {
            var origin = req.Headers["Origin"];
            bool originAllowed = IsAllowedExtensionOrigin(origin);
            if (!originAllowed)
            {
                res.StatusCode = 403;
                await WriteJsonAsync(res, new { ok = false, error = "Origin not permitted." }).ConfigureAwait(false);
                return;
            }

            if (!string.IsNullOrEmpty(origin))
            {
                res.Headers["Access-Control-Allow-Origin"] = origin;
                res.Headers["Access-Control-Allow-Headers"] = "Content-Type, X-SwiftDM-Token";
                res.Headers["Access-Control-Allow-Methods"] = "GET, POST, OPTIONS";
                res.Headers["Vary"] = "Origin";
            }

            if (string.Equals(req.HttpMethod, "OPTIONS", StringComparison.OrdinalIgnoreCase))
            {
                res.StatusCode = 204;
                res.Close();
                return;
            }

            var path = req.Url?.AbsolutePath ?? "/";

            // Unauthenticated health probe (no sensitive data returned)
            if (path == "/api/ping" && string.Equals(req.HttpMethod, "GET", StringComparison.OrdinalIgnoreCase))
            {
                await WriteJsonAsync(res, new { ok = true, app = "SwiftDM", version = "1.0.0" }).ConfigureAwait(false);
                return;
            }

            // All other endpoints require constant-time verified X-SwiftDM-Token
            var settings = _engine.GetSettings();
            var provided = req.Headers["X-SwiftDM-Token"] ?? string.Empty;
            if (!FixedTimeEquals(provided, settings.BridgeToken))
            {
                res.StatusCode = 401;
                await WriteJsonAsync(res, new { ok = false, error = "Invalid or missing X-SwiftDM-Token." }).ConfigureAwait(false);
                return;
            }

            if (path == "/api/status" && string.Equals(req.HttpMethod, "GET", StringComparison.OrdinalIgnoreCase))
            {
                var snap = _engine.GetSnapshot();
                await WriteJsonAsync(res, new
                {
                    ok = true,
                    activeCount = snap.Downloads.Count(d => d.Status == DownloadStatus.Active),
                    totalSpeedBytesPerSec = snap.TotalSpeedBytesPerSec,
                    dailyBytesDownloaded = snap.DailyUsage.BytesDownloaded,
                    dailyBudgetBytes = snap.Settings.DailyDataBudgetBytes
                }).ConfigureAwait(false);
                return;
            }

            if (path == "/api/capture" && string.Equals(req.HttpMethod, "POST", StringComparison.OrdinalIgnoreCase))
            {
                var payload = await ReadJsonBodyAsync<BrowserCapturePayload>(req).ConfigureAwait(false);
                string? urlErr = null;
                if (payload is null || !SecurityAndPaths.TryValidateHttpUrl(payload.Url, out _, out urlErr))
                {
                    res.StatusCode = 400;
                    await WriteJsonAsync(res, new { ok = false, error = urlErr ?? "Invalid payload." }).ConfigureAwait(false);
                    return;
                }

                if (payload.AutoStart)
                {
                    var headers = BuildBrowserHeaders(payload);
                    var added = await _engine.AddDownloadAsync(new AddDownloadRequest
                    {
                        Url = payload.Url,
                        FileName = payload.FileName,
                        Headers = headers,
                        Connections = settings.DefaultConnections,
                        StartMode = StartMode.Now
                    }).ConfigureAwait(false);
                    await WriteJsonAsync(res, new { ok = true, id = added.Id }).ConfigureAwait(false);
                }
                else
                {
                    CaptureRequested?.Invoke(payload);
                    await WriteJsonAsync(res, new { ok = true, openedDialog = true }).ConfigureAwait(false);
                }
                return;
            }

            res.StatusCode = 404;
            await WriteJsonAsync(res, new { ok = false, error = "Not found." }).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            try
            {
                res.StatusCode = 500;
                await WriteJsonAsync(res, new { ok = false, error = ex.Message }).ConfigureAwait(false);
            }
            catch { }
        }
    }

    public static Dictionary<string, string> BuildBrowserHeaders(BrowserCapturePayload payload)
    {
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (!string.IsNullOrWhiteSpace(payload.Referer))
            headers["Referer"] = payload.Referer;
        if (!string.IsNullOrWhiteSpace(payload.UserAgent))
            headers["User-Agent"] = payload.UserAgent;
        if (!string.IsNullOrWhiteSpace(payload.Cookies))
            headers["Cookie"] = payload.Cookies;
        return headers;
    }

    private static bool IsAllowedExtensionOrigin(string? origin)
    {
        if (string.IsNullOrEmpty(origin)) return true; // Non-browser local client
        return origin.StartsWith("chrome-extension://", StringComparison.OrdinalIgnoreCase) ||
               origin.StartsWith("extension://", StringComparison.OrdinalIgnoreCase) ||
               origin.StartsWith("moz-extension://", StringComparison.OrdinalIgnoreCase);
    }

    private static bool FixedTimeEquals(string a, string b)
    {
        var ba = Encoding.UTF8.GetBytes(a);
        var bb = Encoding.UTF8.GetBytes(b);
        return ba.Length == bb.Length && CryptographicOperations.FixedTimeEquals(ba, bb);
    }

    private static async Task<T?> ReadJsonBodyAsync<T>(HttpListenerRequest req)
    {
        if (req.ContentLength64 > 256 * 1024)
            throw new InvalidOperationException("Request body too large.");

        using var reader = new StreamReader(req.InputStream, req.ContentEncoding ?? Encoding.UTF8);
        var body = await reader.ReadToEndAsync().ConfigureAwait(false);
        return JsonSerializer.Deserialize<T>(body, JsonOptions);
    }

    private static async Task WriteJsonAsync(HttpListenerResponse res, object payload)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(payload, JsonOptions);
        res.ContentType = "application/json; charset=utf-8";
        res.ContentLength64 = bytes.Length;
        await res.OutputStream.WriteAsync(bytes).ConfigureAwait(false);
        res.Close();
    }

    public async ValueTask DisposeAsync()
    {
        _cts.Cancel();
        try { _listener.Stop(); } catch { }
        try { _listener.Close(); } catch { }
        if (_acceptTask is not null)
        {
            try { await _acceptTask.ConfigureAwait(false); } catch { }
        }
        _cts.Dispose();
    }
}
