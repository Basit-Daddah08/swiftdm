using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Web.WebView2.Core;
using SwiftDM.Core;
using WinForms = System.Windows.Forms;

namespace SwiftDM.App;

public partial class MainWindow : Window
{
    private const int DWMWA_USE_IMMERSIVE_DARK_MODE = 20;

    [DllImport("dwmapi.dll", PreserveSig = true)]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

    private const int SW_SHOW = 5;
    private const int SW_RESTORE = 9;
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true
    };

    private static readonly string[] AutoClipboardExtensions =
    [
        ".zip", ".rar", ".7z", ".tar", ".gz", ".xz",
        ".iso", ".exe", ".msi", ".msix",
        ".mp4", ".mkv", ".webm", ".mp3", ".flac", ".m4a", ".pdf"
    ];

    private readonly DownloadEngine _engine;
    private readonly LocalBridgeServer _bridge;
    private readonly WinForms.NotifyIcon _trayIcon;
    private readonly DispatcherTimer _clipboardTimer;
    private bool _webViewReady;
    private bool _isExiting;
    private string _lastClipboardUrl = string.Empty;

    public MainWindow(DownloadEngine engine, LocalBridgeServer bridge)
    {
        InitializeComponent();
        _engine = engine;
        _bridge = bridge;

        var winIcon = EmbeddedAssets.LoadWindowIcon();
        if (winIcon is not null)
            Icon = winIcon;

        _trayIcon = CreateTrayIcon();
        _clipboardTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1200) };
        _clipboardTimer.Tick += ClipboardTimer_Tick;
        _clipboardTimer.Start();

        _engine.SnapshotUpdated += OnEngineSnapshotUpdated;
        _bridge.CaptureRequested += OnBrowserCaptureRequested;

        Loaded += MainWindow_Loaded;
        SourceInitialized += (_, _) => ApplyWindowTheme(_engine.GetSettings().Theme);
        Closing += MainWindow_Closing;
    }

    private void ApplyWindowTheme(string? theme)
    {
        bool isDark = string.Equals(theme, "dark", StringComparison.OrdinalIgnoreCase);
        Dispatcher.InvokeAsync(() =>
        {
            try
            {
                var hwnd = new WindowInteropHelper(this).Handle;
                if (hwnd != IntPtr.Zero)
                {
                    int useDark = isDark ? 1 : 0;
                    _ = DwmSetWindowAttribute(hwnd, DWMWA_USE_IMMERSIVE_DARK_MODE, ref useDark, sizeof(int));
                }
                Background = new SolidColorBrush(isDark
                    ? System.Windows.Media.Color.FromRgb(17, 22, 29)
                    : System.Windows.Media.Colors.White);
                WebView.DefaultBackgroundColor = isDark
                    ? System.Drawing.Color.FromArgb(255, 17, 22, 29)
                    : System.Drawing.Color.White;
            }
            catch { }
        });
    }

    private async void MainWindow_Loaded(object sender, RoutedEventArgs e)
    {
        try
        {
            var userDataFolder = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "SwiftDM",
                "WebView2");
            Directory.CreateDirectory(userDataFolder);

            var env = await CoreWebView2Environment.CreateAsync(null, userDataFolder);
            await WebView.EnsureCoreWebView2Async(env);

            var core = WebView.CoreWebView2;
            core.Settings.AreDefaultContextMenusEnabled = false;
            core.Settings.AreDevToolsEnabled = true;
            core.Settings.IsStatusBarEnabled = false;
            core.WebMessageReceived += Core_WebMessageReceived;

            var devUrl = Environment.GetEnvironmentVariable("SWIFTDM_DEV_URL");
            if (!string.IsNullOrWhiteSpace(devUrl))
            {
                core.Navigate(devUrl);
            }
            else
            {
                var wwwroot = ResolveWwwRoot();
                core.SetVirtualHostNameToFolderMapping(
                    "app.swiftdm.local",
                    wwwroot,
                    CoreWebView2HostResourceAccessKind.Allow);
                core.Navigate("https://app.swiftdm.local/index.html");
            }

            _webViewReady = true;
        }
        catch (Exception ex)
        {
            System.Windows.MessageBox.Show(
                $"Failed to initialize WebView2 interface: {ex.Message}",
                "SwiftDM Startup Error",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
        }
    }

    private async void Core_WebMessageReceived(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        string? requestId = null;
        try
        {
            using var doc = JsonDocument.Parse(e.WebMessageAsJson);
            var root = doc.RootElement;
            requestId = root.TryGetProperty("id", out var idEl) ? idEl.GetString() : null;
            var action = root.TryGetProperty("action", out var actEl) ? actEl.GetString() : null;
            var payload = root.TryGetProperty("payload", out var payEl) ? payEl : default;

            if (string.IsNullOrWhiteSpace(action))
                return;

            object? result = action switch
            {
                "getSnapshot" => _engine.GetSnapshot(),
                "probeUrl" => await HandleProbeUrlAsync(payload),
                "addDownload" => await HandleAddDownloadAsync(payload),
                "startDownload" => await HandleIdActionAsync(payload, id => _engine.StartOrResumeAsync(id)),
                "pauseDownload" => await HandleIdActionAsync(payload, id => _engine.PauseAsync(id)),
                "pauseAll" => await RunAndOkAsync(() => _engine.PauseAllAsync()),
                "resumeAll" => await RunAndOkAsync(() => _engine.ResumeAllAsync()),
                "refreshLink" => await HandleRefreshLinkAsync(payload),
                "removeDownload" => await HandleRemoveDownloadAsync(payload),
                "removeDownloads" => await HandleRemoveDownloadsAsync(payload),
                "setPriority" => await HandleSetPriorityAsync(payload),
                "updateSettings" => await HandleUpdateSettingsAsync(payload),
                "pickFolder" => HandlePickFolder(payload),
                "openFile" => HandleOpenFile(payload),
                "openFolder" => HandleOpenFolder(payload),
                "getBridgeInfo" => HandleGetBridgeInfo(),
                "openExtensionFolder" => HandleOpenExtensionFolder(),
                "copyText" => HandleCopyText(payload),
                "getClipboardUrl" => HandleGetClipboardUrl(),
                "openExternalUrl" => HandleOpenExternalUrl(payload),
                _ => throw new InvalidOperationException($"Unknown action '{action}'.")
            };

            if (requestId is not null)
            {
                SendToUi(new { type = "response", id = requestId, ok = true, data = result });
            }
        }
        catch (Exception ex)
        {
            if (requestId is not null)
            {
                SendToUi(new { type = "response", id = requestId, ok = false, error = ex.Message });
            }
        }
    }

    private async Task<object> HandleProbeUrlAsync(JsonElement payload)
    {
        var url = payload.GetProperty("url").GetString() ?? string.Empty;
        Dictionary<string, string>? headers = null;
        if (payload.TryGetProperty("headers", out var hEl) && hEl.ValueKind == JsonValueKind.Object)
        {
            headers = JsonSerializer.Deserialize<Dictionary<string, string>>(hEl.GetRawText(), JsonOptions);
        }
        return await _engine.ProbeAsync(url, headers);
    }

    private async Task<object> HandleAddDownloadAsync(JsonElement payload)
    {
        var req = JsonSerializer.Deserialize<AddDownloadRequest>(payload.GetRawText(), JsonOptions)
            ?? throw new ArgumentException("Invalid download request.");
        return await _engine.AddDownloadAsync(req);
    }

    private async Task<object> HandleIdActionAsync(JsonElement payload, Func<string, Task> action)
    {
        var id = payload.GetProperty("id").GetString() ?? throw new ArgumentException("Missing download id.");
        await action(id);
        return new { ok = true };
    }

    private static async Task<object> RunAndOkAsync(Func<Task> action)
    {
        await action();
        return new { ok = true };
    }

    private async Task<object> HandleRefreshLinkAsync(JsonElement payload)
    {
        var id = payload.GetProperty("id").GetString() ?? throw new ArgumentException("Missing download id.");
        var url = payload.GetProperty("url").GetString() ?? throw new ArgumentException("Missing new URL.");
        await _engine.RefreshLinkAsync(id, url);
        return new { ok = true };
    }

    private async Task<object> HandleRemoveDownloadAsync(JsonElement payload)
    {
        var id = payload.GetProperty("id").GetString() ?? throw new ArgumentException("Missing download id.");
        var deleteFile = payload.TryGetProperty("deleteFile", out var delEl) && delEl.ValueKind == JsonValueKind.True;
        await _engine.RemoveAsync(id, deleteFile);
        return new { ok = true };
    }

    private async Task<object> HandleSetPriorityAsync(JsonElement payload)
    {
        var id = payload.GetProperty("id").GetString() ?? throw new ArgumentException("Missing download id.");
        var pStr = payload.GetProperty("priority").GetString() ?? "Normal";
        if (!Enum.TryParse<DownloadPriority>(pStr, ignoreCase: true, out var priority))
            throw new ArgumentException($"Invalid priority '{pStr}'.");
        await _engine.SetPriorityAsync(id, priority);
        return new { ok = true };
    }

    private async Task<object> HandleRemoveDownloadsAsync(JsonElement payload)
    {
        var deleteFile = payload.TryGetProperty("deleteFile", out var delEl) && delEl.ValueKind == JsonValueKind.True;
        if (payload.TryGetProperty("ids", out var idsEl) && idsEl.ValueKind == JsonValueKind.Array)
        {
            var ids = idsEl.EnumerateArray()
                .Where(e => e.ValueKind == JsonValueKind.String)
                .Select(e => e.GetString()!)
                .Where(s => !string.IsNullOrWhiteSpace(s))
                .ToList();

            foreach (var id in ids)
            {
                await _engine.RemoveAsync(id, deleteFile);
            }
        }
        return new { ok = true };
    }

    private async Task<object> HandleUpdateSettingsAsync(JsonElement payload)
    {
        return await _engine.UpdateSettingsAsync(s =>
        {
            if (payload.TryGetProperty("baseDownloadDirectory", out var bd) && bd.ValueKind == JsonValueKind.String)
            {
                var v = bd.GetString();
                if (!string.IsNullOrWhiteSpace(v)) s.BaseDownloadDirectory = v;
            }
            if (payload.TryGetProperty("dailyDataBudgetBytes", out var db) && db.ValueKind == JsonValueKind.Number)
                s.DailyDataBudgetBytes = db.GetInt64();
            if (payload.TryGetProperty("speedLimitEnabled", out var sle) && sle.ValueKind is JsonValueKind.True or JsonValueKind.False)
                s.SpeedLimitEnabled = sle.GetBoolean();
            if (payload.TryGetProperty("speedLimitBytesPerSec", out var slr) && slr.ValueKind == JsonValueKind.Number)
                s.SpeedLimitBytesPerSec = slr.GetInt64();
            if (payload.TryGetProperty("nightWindowStartHour", out var ns) && ns.ValueKind == JsonValueKind.Number)
                s.NightWindowStartHour = ns.GetInt32();
            if (payload.TryGetProperty("nightWindowEndHour", out var ne) && ne.ValueKind == JsonValueKind.Number)
                s.NightWindowEndHour = ne.GetInt32();
            if (payload.TryGetProperty("maxConcurrentDownloads", out var mc) && mc.ValueKind == JsonValueKind.Number)
                s.MaxConcurrentDownloads = mc.GetInt32();
            if (payload.TryGetProperty("defaultConnections", out var dc) && dc.ValueKind == JsonValueKind.Number)
                s.DefaultConnections = dc.GetInt32();
            if (payload.TryGetProperty("theme", out var th) && th.ValueKind == JsonValueKind.String)
            {
                var v = th.GetString();
                if (!string.IsNullOrWhiteSpace(v) &&
                    (string.Equals(v, "dark", StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(v, "light", StringComparison.OrdinalIgnoreCase)))
                {
                    s.Theme = v.ToLowerInvariant();
                    ApplyWindowTheme(s.Theme);
                }
            }
            if (payload.TryGetProperty("clipboardMonitorEnabled", out var cm) && cm.ValueKind is JsonValueKind.True or JsonValueKind.False)
                s.ClipboardMonitorEnabled = cm.GetBoolean();
        });
    }

    private object HandlePickFolder(JsonElement payload)
    {
        string? initialDir = null;
        if (payload.ValueKind == JsonValueKind.Object &&
            payload.TryGetProperty("initialDirectory", out var initEl) &&
            initEl.ValueKind == JsonValueKind.String)
        {
            initialDir = initEl.GetString();
        }

        var dlg = new Microsoft.Win32.OpenFolderDialog
        {
            Title = "Choose download folder",
            Multiselect = false
        };
        if (!string.IsNullOrWhiteSpace(initialDir) && Directory.Exists(initialDir))
            dlg.InitialDirectory = initialDir;

        var selected = dlg.ShowDialog(this) == true ? dlg.FolderName : null;
        return new { path = selected };
    }

    private object HandleOpenFile(JsonElement payload)
    {
        var id = payload.GetProperty("id").GetString() ?? throw new ArgumentException("Missing download id.");
        var item = _engine.GetDownload(id) ?? throw new KeyNotFoundException("Download not found.");
        if (!File.Exists(item.FullPath))
            throw new FileNotFoundException("Downloaded file no longer exists on disk.", item.FullPath);

        Process.Start(new ProcessStartInfo(item.FullPath) { UseShellExecute = true });
        return new { ok = true };
    }

    private object HandleOpenFolder(JsonElement payload)
    {
        var id = payload.GetProperty("id").GetString() ?? throw new ArgumentException("Missing download id.");
        var item = _engine.GetDownload(id) ?? throw new KeyNotFoundException("Download not found.");

        if (File.Exists(item.FullPath))
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = "explorer.exe",
                Arguments = $"/select,\"{item.FullPath}\"",
                UseShellExecute = true
            });
        }
        else if (Directory.Exists(item.SaveDirectory))
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = "explorer.exe",
                Arguments = $"\"{item.SaveDirectory}\"",
                UseShellExecute = true
            });
        }
        return new { ok = true };
    }

    private object HandleGetBridgeInfo()
    {
        var settings = _engine.GetSettings();
        return new
        {
            port = settings.BridgePort,
            token = settings.BridgeToken,
            running = _bridge.IsRunning,
            extensionPath = FindExtensionFolderPath()
        };
    }

    private object HandleOpenExtensionFolder()
    {
        var path = FindExtensionFolderPath();
        if (!string.IsNullOrWhiteSpace(path) && Directory.Exists(path))
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = "explorer.exe",
                Arguments = $"\"{path}\"",
                UseShellExecute = true
            });
            return new { ok = true, path };
        }
        return new { ok = false, error = "Extension folder not found." };
    }

    private static object HandleCopyText(JsonElement payload)
    {
        var text = payload.GetProperty("text").GetString() ?? string.Empty;
        System.Windows.Clipboard.SetText(text);
        return new { ok = true };
    }

    private static object HandleOpenExternalUrl(JsonElement payload)
    {
        var url = payload.GetProperty("url").GetString();
        if (!SecurityAndPaths.TryValidateHttpUrl(url, out var uri, out var err) || uri is null)
            throw new ArgumentException(err ?? "Invalid URL.");

        Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true });
        return new { ok = true };
    }

    private static object HandleGetClipboardUrl()
    {
        try
        {
            if (System.Windows.Clipboard.ContainsText())
            {
                var text = System.Windows.Clipboard.GetText().Trim();
                if (text.Length is >= 8 and <= 4096 &&
                    SecurityAndPaths.TryValidateHttpUrl(text, out var uri, out _) &&
                    uri is not null)
                {
                    return new { url = uri.AbsoluteUri };
                }
            }
        }
        catch { }

        return new { url = (string?)null };
    }

    private static string ResolveWwwRoot()
    {
        var adjacent = Path.Combine(AppContext.BaseDirectory, "wwwroot");
        if (File.Exists(Path.Combine(adjacent, "index.html")))
            return adjacent;

        var extractedDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "SwiftDM",
            "ui");
        return EmbeddedAssets.EnsureExtractedFolder("wwwroot/", extractedDir);
    }

    private static string FindExtensionFolderPath()
    {
        var candidates = new[]
        {
            Path.Combine(AppContext.BaseDirectory, "extension"),
            Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "extension")),
            Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "extension"))
        };
        var existing = candidates.FirstOrDefault(d => File.Exists(Path.Combine(d, "manifest.json")));
        if (existing is not null)
            return existing;

        var extractedExt = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "SwiftDM",
            "extension");
        return EmbeddedAssets.EnsureExtractedFolder("extension/", extractedExt);
    }

    private void OnEngineSnapshotUpdated(EngineSnapshot snapshot)
    {
        SendToUi(new { type = "snapshot", data = snapshot });
    }

    private void OnBrowserCaptureRequested(BrowserCapturePayload payload)
    {
        Dispatcher.InvokeAsync(() =>
        {
            BringWindowToFront();
            SendToUi(new { type = "browserCapture", data = payload });
        });
    }

    private void ClipboardTimer_Tick(object? sender, EventArgs e)
    {
        var settings = _engine.GetSettings();
        if (!settings.ClipboardMonitorEnabled) return;

        try
        {
            if (!System.Windows.Clipboard.ContainsText()) return;
            var text = System.Windows.Clipboard.GetText().Trim();
            if (text.Length is < 10 or > 2048 || text == _lastClipboardUrl) return;
            if (!SecurityAndPaths.TryValidateHttpUrl(text, out var uri, out _) || uri is null) return;

            var ext = Path.GetExtension(uri.AbsolutePath);
            if (!AutoClipboardExtensions.Contains(ext, StringComparer.OrdinalIgnoreCase)) return;

            _lastClipboardUrl = text;
            BringWindowToFront();
            SendToUi(new
            {
                type = "browserCapture",
                data = new BrowserCapturePayload { Url = uri.AbsoluteUri }
            });
        }
        catch { }
    }

    private void SendToUi(object message)
    {
        if (!_webViewReady) return;
        var json = JsonSerializer.Serialize(message, JsonOptions);
        Dispatcher.InvokeAsync(() =>
        {
            try
            {
                WebView.CoreWebView2?.PostWebMessageAsJson(json);
            }
            catch { }
        });
    }

    public void RestoreAndFocus() => BringWindowToFront();

    private void BringWindowToFront()
    {
        ShowInTaskbar = true;
        if (!IsVisible) Show();
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;

        try
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            if (hwnd != IntPtr.Zero)
            {
                ShowWindow(hwnd, WindowState == WindowState.Minimized ? SW_RESTORE : SW_SHOW);
                SetForegroundWindow(hwnd);
            }
        }
        catch { }

        Activate();
        Topmost = true;
        Topmost = false;
        Focus();
    }

    private WinForms.NotifyIcon CreateTrayIcon()
    {
        var menu = new WinForms.ContextMenuStrip();
        menu.Items.Add("Open Swift", null, (_, _) => Dispatcher.InvokeAsync(BringWindowToFront));
        menu.Items.Add("Resume all", null, (_, _) => _ = _engine.ResumeAllAsync());
        menu.Items.Add("Pause all", null, (_, _) => _ = _engine.PauseAllAsync());
        menu.Items.Add(new WinForms.ToolStripSeparator());
        menu.Items.Add("Exit Swift", null, async (_, _) => await ExitApplicationAsync());

        var notify = new WinForms.NotifyIcon
        {
            Icon = EmbeddedAssets.LoadTrayIcon() ?? BuildAppIcon(),
            Text = "Swift — Download Manager",
            Visible = true,
            ContextMenuStrip = menu
        };
        notify.MouseUp += (_, args) =>
        {
            if (args.Button == WinForms.MouseButtons.Left)
                Dispatcher.InvokeAsync(BringWindowToFront, DispatcherPriority.ApplicationIdle);
        };
        notify.DoubleClick += (_, _) => Dispatcher.InvokeAsync(BringWindowToFront);
        return notify;
    }

    private static System.Drawing.Icon BuildAppIcon()
    {
        using var bmp = new Bitmap(32, 32);
        using var g = Graphics.FromImage(bmp);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.Clear(System.Drawing.Color.Transparent);

        using var bgBrush = new System.Drawing.SolidBrush(System.Drawing.Color.FromArgb(30, 80, 216)); // #1E50D8
        using var path = new GraphicsPath();
        path.AddArc(1, 1, 10, 10, 180, 90);
        path.AddArc(21, 1, 10, 10, 270, 90);
        path.AddArc(21, 21, 10, 10, 0, 90);
        path.AddArc(1, 21, 10, 10, 90, 90);
        path.CloseFigure();
        g.FillPath(bgBrush, path);

        using var pen = new System.Drawing.Pen(System.Drawing.Color.White, 2.8f)
        {
            StartCap = LineCap.Round,
            EndCap = LineCap.Round,
            LineJoin = LineJoin.Round
        };
        g.DrawLine(pen, 16, 7, 16, 19);
        g.DrawLines(pen, [new PointF(10.5f, 14.5f), new PointF(16, 20), new PointF(21.5f, 14.5f)]);
        g.DrawLine(pen, 9, 24.5f, 23, 24.5f);

        return System.Drawing.Icon.FromHandle(bmp.GetHicon());
    }

    private async void MainWindow_Closing(object? sender, CancelEventArgs e)
    {
        if (_isExiting) return;

        var snap = _engine.GetSnapshot();
        bool hasActive = snap.Downloads.Any(d => d.Status == DownloadStatus.Active);
        if (hasActive)
        {
            e.Cancel = true;
            Hide();
            _trayIcon.ShowBalloonTip(
                2500,
                "SwiftDM is still downloading",
                "Downloads continue in the background. Right-click the tray icon to exit.",
                WinForms.ToolTipIcon.Info);
            return;
        }

        e.Cancel = true;
        await ExitApplicationAsync();
    }

    private async Task ExitApplicationAsync()
    {
        if (_isExiting) return;
        _isExiting = true;

        _clipboardTimer.Stop();
        _engine.SnapshotUpdated -= OnEngineSnapshotUpdated;
        _bridge.CaptureRequested -= OnBrowserCaptureRequested;
        _trayIcon.Visible = false;
        _trayIcon.Dispose();

        await ((App)System.Windows.Application.Current).ShutdownCleanlyAsync();
    }
}
