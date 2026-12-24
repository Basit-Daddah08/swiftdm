using System.Security.Cryptography;
using System.Text.Json;

namespace SwiftDM.Core;

public sealed class StateStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    private readonly string _stateFilePath;
    private readonly SemaphoreSlim _ioLock = new(1, 1);

    public StateStore(string? dataDirectory = null)
    {
        var dir = dataDirectory ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "SwiftDM");
        Directory.CreateDirectory(dir);
        _stateFilePath = Path.Combine(dir, "state.json");
    }

    public string StateFilePath => _stateFilePath;

    public PersistedState Load()
    {
        try
        {
            if (File.Exists(_stateFilePath))
            {
                var json = File.ReadAllText(_stateFilePath);
                var state = JsonSerializer.Deserialize<PersistedState>(json, JsonOptions);
                if (state is not null)
                {
                    EnsureDefaults(state);
                    return state;
                }
            }
        }
        catch
        {
            // If state file is corrupted, keep a backup and start clean
            try
            {
                if (File.Exists(_stateFilePath))
                    File.Copy(_stateFilePath, _stateFilePath + ".bak", overwrite: true);
            }
            catch { }
        }

        var fresh = new PersistedState();
        EnsureDefaults(fresh);
        SaveSync(fresh);
        return fresh;
    }

    private static void EnsureDefaults(PersistedState state)
    {
        state.Settings ??= new AppSettings();
        state.Downloads ??= [];
        state.DailyUsage ??= new DailyUsage();

        if (string.IsNullOrWhiteSpace(state.Settings.BaseDownloadDirectory))
        {
            state.Settings.BaseDownloadDirectory = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
        }

        if (state.Settings.DailyDataBudgetBytes <= 0)
            state.Settings.DailyDataBudgetBytes = 5L * 1024 * 1024 * 1024;

        if (state.Settings.SpeedLimitBytesPerSec <= 0)
            state.Settings.SpeedLimitBytesPerSec = 1L * 1024 * 1024;

        if (state.Settings.MaxConcurrentDownloads <= 0)
            state.Settings.MaxConcurrentDownloads = 3;

        if (state.Settings.DefaultConnections <= 0)
            state.Settings.DefaultConnections = 32;

        // Upgrade legacy v1 default (8) to new default (32) once
        if (state.Settings.SettingsVersion < 2)
        {
            if (state.Settings.DefaultConnections == 8)
                state.Settings.DefaultConnections = 32;
            state.Settings.SettingsVersion = 2;
        }

        if (state.Settings.BridgePort <= 0)
            state.Settings.BridgePort = 45821;

        if (string.IsNullOrWhiteSpace(state.Settings.BridgeToken))
            state.Settings.BridgeToken = RandomNumberGenerator.GetHexString(32, lowercase: true);

        var today = DateTime.Now.ToString("yyyy-MM-dd");
        if (state.DailyUsage.Date != today)
        {
            state.DailyUsage.Date = today;
            state.DailyUsage.BytesDownloaded = 0;
        }

        // On restart, any download that was previously Active transitions safely to Paused
        // so the user has full control and nothing resumes unexpectedly after a crash.
        foreach (var item in state.Downloads)
        {
            if (item.Status == DownloadStatus.Active)
            {
                item.Status = DownloadStatus.Paused;
                item.SpeedBytesPerSec = 0;
                item.EtaSeconds = null;
                foreach (var seg in item.Segments)
                {
                    if (seg.Status == SegmentStatus.Active)
                        seg.Status = SegmentStatus.Pending;
                    seg.SpeedBytesPerSec = 0;
                }
            }
        }
    }

    public void SaveSync(PersistedState state)
    {
        _ioLock.Wait();
        try
        {
            WriteAtomic(state);
        }
        finally
        {
            _ioLock.Release();
        }
    }

    public async Task SaveAsync(PersistedState state, CancellationToken ct = default)
    {
        await _ioLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            WriteAtomic(state);
        }
        finally
        {
            _ioLock.Release();
        }
    }

    private void WriteAtomic(PersistedState state)
    {
        var dir = Path.GetDirectoryName(_stateFilePath)!;
        Directory.CreateDirectory(dir);
        var tmp = _stateFilePath + ".tmp";
        var json = JsonSerializer.Serialize(state, JsonOptions);
        File.WriteAllText(tmp, json);
        File.Move(tmp, _stateFilePath, overwrite: true);
    }
}
