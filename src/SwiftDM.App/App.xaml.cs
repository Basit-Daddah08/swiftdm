using System.Threading;
using System.Windows;
using SwiftDM.Core;

namespace SwiftDM.App;

public partial class App : System.Windows.Application
{
    private const string MutexName = "Local\\SwiftDM_SingleInstance_v1";
    private const string ShowEventName = "Local\\SwiftDM_ShowWindow_v1";

    private Mutex? _instanceMutex;
    private EventWaitHandle? _showWindowEvent;
    private CancellationTokenSource? _signalCts;
    private DownloadEngine? _engine;
    private LocalBridgeServer? _bridge;
    private MainWindow? _mainWindow;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        _instanceMutex = new Mutex(true, MutexName, out bool createdNew);
        if (!createdNew)
        {
            // Signal the already-running instance to pop open immediately instead of showing an alert
            try
            {
                using var existingEvent = EventWaitHandle.OpenExisting(ShowEventName);
                existingEvent.Set();
            }
            catch { }

            Shutdown();
            return;
        }

        _showWindowEvent = new EventWaitHandle(false, EventResetMode.AutoReset, ShowEventName);
        _signalCts = new CancellationTokenSource();

        _engine = new DownloadEngine();
        _bridge = new LocalBridgeServer(_engine);
        _bridge.Start();

        _mainWindow = new MainWindow(_engine, _bridge);
        MainWindow = _mainWindow;
        _mainWindow.Show();

        // Listen for second-instance launch signals so clicking SwiftDM.exe restores the tray window instantly
        var ct = _signalCts.Token;
        _ = Task.Run(() =>
        {
            var handles = new WaitHandle[] { _showWindowEvent, ct.WaitHandle };
            while (!ct.IsCancellationRequested)
            {
                int idx = WaitHandle.WaitAny(handles);
                if (idx == 0)
                {
                    Dispatcher.InvokeAsync(() => _mainWindow?.RestoreAndFocus());
                }
                else
                {
                    break;
                }
            }
        });
    }

    public async Task ShutdownCleanlyAsync()
    {
        _signalCts?.Cancel();
        _showWindowEvent?.Dispose();
        _showWindowEvent = null;
        _signalCts?.Dispose();
        _signalCts = null;

        if (_bridge is not null)
        {
            await _bridge.DisposeAsync();
            _bridge = null;
        }

        if (_engine is not null)
        {
            await _engine.DisposeAsync();
            _engine = null;
        }

        _instanceMutex?.ReleaseMutex();
        _instanceMutex?.Dispose();
        _instanceMutex = null;

        Shutdown();
    }
}
