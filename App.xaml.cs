using System.Threading;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using OmniPortal.Core;
using OmniPortal.Core.Memory;
using OmniPortal.Core.Throttle;
using OmniPortal.UI;

namespace OmniPortal;

public partial class App : Application
{
    private const string SingleInstanceMutexName = "Local\\OmniPortal_SingleInstance_v1";
    private const string ShowEventName = "Local\\OmniPortal_ShowDashboard_v1";

    private Mutex? _mutex;
    private EventWaitHandle? _showEvent;
    private PortalEngine? _engine;
    private Win32TrayIcon? _trayIcon;
    private MainWindow? _mainWindow;
    private TrayFlyoutWindow? _flyoutWindow;
    private long _lastFlyoutDeactivatedTick;
    private bool _shownTrayHintOnce;
    private bool _isExiting;

    static App()
    {
        // SoftwareOnly BEFORE WPF initializes wpfgfx/D3D9 -> guaranteed 0.0 MB GPU VRAM!
        RenderOptions.ProcessRenderMode = RenderMode.SoftwareOnly;
    }

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        if (e.Args.Any(a => string.Equals(a, "--clean-only", StringComparison.OrdinalIgnoreCase)))
        {
            int okStages = NativeMemoryCleaner.ExecuteKernelPurgeInProcess();
            Environment.ExitCode = okStages > 0 ? 0 : 1;
            Shutdown(Environment.ExitCode);
            return;
        }

        if (e.Args.Any(a => string.Equals(a, "--probe-displays", StringComparison.OrdinalIgnoreCase)))
        {
            using var d = new Core.Display.DisplayControlService();
            var mons = d.GetMonitors(forceRefresh: true);
            foreach (var m in mons)
            {
                Console.WriteLine($"{m.DeviceName} | {m.FriendlyName} | Internal={m.IsInternal} | BriSupport={m.SupportsBrightness} | Bri={m.Brightness}% | HDR={m.SupportsHdr}/{m.HdrEnabled} | {m.SpecLabel} | Rates=[{string.Join(',', m.SupportedHz)}]");
                if (m.SupportsBrightness)
                    d.QueueSetBrightness(m.DeviceName, m.Brightness, linkAll: false);
            }
            Thread.Sleep(180);
            Shutdown(0);
            return;
        }

        if (e.Args.Any(a => string.Equals(a, "--probe-bs1", StringComparison.OrdinalIgnoreCase)))
        {
            var cfg = Core.AppConfig.Load();
            using var bs1 = new Core.Cooler.Bs1CoolerService(cfg);
            bs1.Start();
            for (int i = 0; i < 12; i++)
            {
                Thread.Sleep(500);
                var snap = bs1.GetSnapshot();
                if (snap.Connected)
                {
                    Console.WriteLine($"BS1 CONNECTED: Addr={snap.BluetoothAddress:X12} Rpm={snap.CurrentRpm}/{snap.TargetRpm} Mode={snap.Mode} AutoStart={snap.AutoStart} Rgb={snap.RgbOn}");
                    Shutdown(0);
                    return;
                }
            }
            var finalSnap = bs1.GetSnapshot();
            Console.WriteLine($"BS1 NOT CONNECTED: Addr={finalSnap.BluetoothAddress:X12} Status={finalSnap.StatusText}");
            Shutdown(0);
            return;
        }

        _mutex = new Mutex(false, SingleInstanceMutexName);
        bool hasMutex = false;
        try
        {
            hasMutex = _mutex.WaitOne(e.Args.Contains("--elevate-handoff") ? 3000 : 0);
        }
        catch (AbandonedMutexException)
        {
            hasMutex = true;
        }

        if (!hasMutex)
        {
            try
            {
                using var evt = EventWaitHandle.OpenExisting(ShowEventName);
                evt.Set();
            }
            catch { }
            Shutdown();
            return;
        }

        _showEvent = new EventWaitHandle(false, EventResetMode.AutoReset, ShowEventName);
        ThreadPool.RegisterWaitForSingleObject(_showEvent, (_, _) =>
        {
            Dispatcher.BeginInvoke(ShowMainWindow);
        }, null, -1, false);

        bool startInTray = e.Args.Any(a => string.Equals(a, "--tray", StringComparison.OrdinalIgnoreCase));

        _engine = new PortalEngine();
        ThemeManager.Apply(_engine.Config.Theme);
        _engine.TelemetryUpdated += OnEngineTelemetry;
        _engine.StatusNotification += OnEngineNotification;

        _trayIcon = new Win32TrayIcon();
        _trayIcon.FlyoutRequested += (x, y) => Dispatcher.BeginInvoke(() => ToggleFlyout(x, y));
        _trayIcon.OpenDashboardRequested += () => Dispatcher.BeginInvoke(ShowMainWindow);
        _trayIcon.ToggleModeRequested += () =>
        {
            if (_engine == null) return;
            Task.Run(() =>
            {
                if (_engine.InGameMode) _engine.ExitGameMode("托盘");
                else _engine.EnterGameMode("手动", allowCleanMem: true);
            });
        };
        _trayIcon.CleanMemoryRequested += () =>
        {
            if (_engine == null) return;
            Task.Run(() =>
            {
                var res = _engine.CleanMemoryOnce(allowElevate: true);
                Dispatcher.BeginInvoke(() => _trayIcon?.ShowBalloon("内核内存清理", res.Summary));
            });
        };
        _trayIcon.ExitRequested += () => Dispatcher.BeginInvoke(ExitCompletely);
        _trayIcon.Show();

        // Warm up display discovery in background so first tray click is instant
        Task.Run(() => { try { _engine.Display.GetMonitors(forceRefresh: true); } catch { } });

        if (!startInTray)
        {
            ShowMainWindow();
        }
        else
        {
            Task.Run(async () =>
            {
                await Task.Delay(1500);
                ProcessThrottler.TrimSelfWorkingSet();
            });
        }
    }

    public void ToggleFlyout(int clickPhysX, int clickPhysY)
    {
        if (_isExiting || _engine == null) return;

        if (_flyoutWindow != null)
        {
            var old = _flyoutWindow;
            _flyoutWindow = null;
            try { old.Close(); } catch { }
            return;
        }

        // Guard against click-on-tray deactivating open flyout right before WM_LBUTTONUP arrives
        if (Environment.TickCount64 - _lastFlyoutDeactivatedTick < 260)
            return;

        _flyoutWindow = new TrayFlyoutWindow(_engine, clickPhysX, clickPhysY, ShowMainWindow);
        _flyoutWindow.DeactivatedClosed += () => _lastFlyoutDeactivatedTick = Environment.TickCount64;
        _flyoutWindow.Closed += (_, _) =>
        {
            _flyoutWindow = null;
            if (_mainWindow == null && !_isExiting)
            {
                Task.Run(async () =>
                {
                    await Task.Delay(300);
                    ProcessThrottler.TrimSelfWorkingSet();
                });
            }
        };
        _flyoutWindow.Show();
    }

    public void ShowMainWindow()
    {
        if (_isExiting || _engine == null) return;

        if (_flyoutWindow != null)
        {
            var f = _flyoutWindow;
            _flyoutWindow = null;
            try { f.Close(); } catch { }
        }

        if (_mainWindow == null)
        {
            _mainWindow = new MainWindow(_engine, ExitCompletely);
            MainWindow = _mainWindow;
            _mainWindow.Closed += OnMainWindowClosed;
            _mainWindow.Show();
        }
        else
        {
            if (_mainWindow.WindowState == WindowState.Minimized)
                _mainWindow.WindowState = WindowState.Normal;
            _mainWindow.Activate();
        }
    }

    private void OnMainWindowClosed(object? sender, EventArgs e)
    {
        _mainWindow = null;
        if (_isExiting) return;

        if (_trayIcon != null)
        {
            if (!_trayIcon.IsVisible) _trayIcon.Show();
            if (!_shownTrayHintOnce)
            {
                _shownTrayHintOnce = true;
                _trayIcon.ShowBalloon("已退至托盘后台（0 MB 显存）", "左键单击托盘弹出屏幕亮度/快捷控制，右键可打开主控制台或彻底退出。");
            }
        }

        Task.Run(async () =>
        {
            await Task.Delay(300);
            ProcessThrottler.TrimSelfWorkingSet();
        });
    }

    private void OnEngineTelemetry(TelemetryFrame frame)
    {
        if (_trayIcon == null || _isExiting) return;
        string modeLabel = frame.InGameMode ? $"游戏模式({frame.ModeReason})" : "日常模式";
        string tip = frame.Gpu.Available
            ? $"OmniPortal · {modeLabel} | GPU {frame.Gpu.Watts:F0}W | 显存 {frame.Gpu.UsedMb}/{frame.Gpu.TotalMb}M（左键调亮度）"
            : $"OmniPortal · {modeLabel}（左键快捷调光与模式）";

        Dispatcher.BeginInvoke(() => _trayIcon?.UpdateState(frame.InGameMode, tip));
    }

    private void OnEngineNotification(string msg, bool isSuccess)
    {
        if (_mainWindow == null && _flyoutWindow == null && _trayIcon?.IsVisible == true)
        {
            Dispatcher.BeginInvoke(() => _trayIcon?.ShowBalloon("OmniPortal", msg));
        }
    }

    public void ExitCompletely()
    {
        if (_isExiting) return;
        _isExiting = true;

        ColorMatchCoordinator.CloseAll();
        TunGuardWindow.CloseIfOpen();

        var fly = _flyoutWindow;
        _flyoutWindow = null;
        if (fly != null) { try { fly.Close(); } catch { } }

        var win = _mainWindow;
        _mainWindow = null;
        if (win != null)
        {
            win.Closed -= OnMainWindowClosed;
            try { win.Close(); } catch { }
        }

        try { _trayIcon?.Dispose(); } catch { }
        _trayIcon = null;

        var eng = _engine;
        _engine = null;
        if (eng != null)
        {
            eng.TelemetryUpdated -= OnEngineTelemetry;
            eng.StatusNotification -= OnEngineNotification;
            Task.Run(() => { try { eng.Dispose(); } catch { } }).Wait(400);
        }

        try { _showEvent?.Dispose(); } catch { }
        try { _mutex?.ReleaseMutex(); } catch { }
        try { _mutex?.Dispose(); } catch { }

        Shutdown(0);
    }
}
