using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using OmniPortal.Core;
using OmniPortal.Core.Cooler;

namespace OmniPortal.UI;

public partial class TrayFlyoutWindow : Window
{
    private readonly PortalEngine _engine;
    private readonly Action _openDashboard;
    private readonly int _clickPhysX;
    private readonly int _clickPhysY;
    private readonly ObservableCollection<DisplayMonitorVm> _monitors = new();
    private bool _suppressEvents = true;
    private bool _isClosing;

    public event Action? DeactivatedClosed;

    public TrayFlyoutWindow(PortalEngine engine, int clickPhysX, int clickPhysY, Action openDashboard)
    {
        InitializeComponent();
        _engine = engine;
        _clickPhysX = clickPhysX;
        _clickPhysY = clickPhysY;
        _openDashboard = openDashboard;

        IcMonitors.ItemsSource = _monitors;

        SourceInitialized += (_, _) => ThemeManager.Apply(_engine.Config.Theme, this);
        Loaded += OnLoaded;
        Deactivated += OnDeactivated;
        PreviewKeyDown += OnPreviewKeyDown;
        Closing += OnClosing;
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        _suppressEvents = true;
        ChkLinkFlyout.IsChecked = _engine.Config.LinkDisplayBrightness;
        _suppressEvents = false;

        _engine.TelemetryUpdated += OnTelemetryUpdated;
        _engine.Display.BrightnessChanged += OnEngineBrightnessChanged;
        _engine.Cooler.StateChanged += OnBs1StateChanged;

        ApplyTelemetry(_engine.SampleNow());
        ApplyBs1State(_engine.Cooler.GetSnapshot());
        await LoadMonitorsAsync(forceRefresh: false);

        UpdateLayout();
        NativeWindowHelper.PositionFlyoutNearTray(this, _clickPhysX, _clickPhysY);
        Activate();
    }

    private async Task LoadMonitorsAsync(bool forceRefresh)
    {
        var list = await Task.Run(() => _engine.Display.GetMonitors(forceRefresh));
        _monitors.Clear();
        foreach (var m in list)
        {
            _monitors.Add(new DisplayMonitorVm(m, (dev, pct) =>
            {
                _engine.Display.QueueSetBrightness(dev, pct, _engine.Config.LinkDisplayBrightness);
            }));
        }
        UpdateLayout();
        NativeWindowHelper.PositionFlyoutNearTray(this, _clickPhysX, _clickPhysY);
    }

    private void OnEngineBrightnessChanged(string dev, int pct)
    {
        Dispatcher.BeginInvoke(() =>
        {
            var vm = _monitors.FirstOrDefault(x => string.Equals(x.DeviceName, dev, StringComparison.OrdinalIgnoreCase));
            vm?.SyncBrightnessFromEngine(pct);
        });
    }

    private void OnTelemetryUpdated(TelemetryFrame frame)
    {
        Dispatcher.BeginInvoke(() => ApplyTelemetry(frame));
    }

    private void ApplyTelemetry(TelemetryFrame f)
    {
        if (f.InGameMode)
        {
            FlyModeBadge.Background = ThemeManager.GetBrush("BadgeGameBg");
            FlyModeText.Foreground = ThemeManager.GetBrush("AccentGreen");
            FlyModeText.Text = $"游戏模式({f.ModeReason})";
            BtnFlyToggleMode.Content = "恢复日常模式";
            BtnFlyToggleMode.Background = ThemeManager.GetBrush("BtnRestoreBg");
            BtnFlyToggleMode.Foreground = ThemeManager.GetBrush("TextPrimary");
        }
        else
        {
            FlyModeBadge.Background = ThemeManager.GetBrush("BadgeNormBg");
            FlyModeText.Foreground = ThemeManager.GetBrush("TextPrimary");
            FlyModeText.Text = "日常模式";
            BtnFlyToggleMode.Content = "开启游戏模式";
            BtnFlyToggleMode.Background = ThemeManager.GetBrush("AccentGreen");
            BtnFlyToggleMode.Foreground = ThemeManager.GetBrush("PrimaryBtnFg");
        }

        TxtFlyGpu.Text = f.Gpu.Available
            ? $"{f.Gpu.Watts:F1} W · {f.Gpu.TempC}°C · {f.Gpu.UsedMb}/{f.Gpu.TotalMb}M"
            : "NVML 不可用";
        TxtFlyRam.Text = $"{f.Ram.UsedGb:F1}/{f.Ram.TotalGb:F1} GB · 压制 {f.ThrottledCount}";
    }

    private void ChkLinkFlyout_Changed(object sender, RoutedEventArgs e)
    {
        if (_suppressEvents) return;
        _engine.Config.LinkDisplayBrightness = ChkLinkFlyout.IsChecked == true;
        _engine.Config.Save();
        TxtFlyToast.Text = _engine.Config.LinkDisplayBrightness ? "已开启双屏亮度同步调节" : "已切换为各屏幕独立调光";
    }

    private void BtnColorMatch_Click(object sender, RoutedEventArgs e)
    {
        SafeClose(fromDeactivate: false);
        ColorMatchCoordinator.ToggleOrOpen(_engine);
    }

    private async void BtnRescanDisplays_Click(object sender, RoutedEventArgs e)
    {
        TxtFlyToast.Text = "正在重新扫描连接的显示器...";
        await LoadMonitorsAsync(forceRefresh: true);
        TxtFlyToast.Text = $"已识别 {_monitors.Count} 台显示器";
    }

    private void MonitorCard_MouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (sender is FrameworkElement fe && fe.DataContext is DisplayMonitorVm vm && vm.SupportsBrightness)
        {
            int step = e.Delta > 0 ? 5 : -5;
            vm.Brightness = Math.Clamp(vm.Brightness + step, 0, 100);
            e.Handled = true;
        }
    }

    private void BtnHzPill_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button btn || btn.DataContext is not HzOptionVm opt) return;
        var (ok, msg) = _engine.Display.SetRefreshRate(opt.DeviceName, opt.Hz);
        if (ok)
        {
            var mon = _monitors.FirstOrDefault(m => string.Equals(m.DeviceName, opt.DeviceName, StringComparison.OrdinalIgnoreCase));
            mon?.SyncCurrentHz(opt.Hz);
        }
        TxtFlyToast.Text = msg;
    }

    private void BtnHdrPill_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button btn || btn.DataContext is not DisplayMonitorVm vm || !vm.SupportsHdr) return;
        bool target = !vm.HdrEnabled;
        var (ok, msg) = _engine.Display.SetHdrEnabled(vm.DeviceName, target);
        if (ok) vm.HdrEnabled = target;
        TxtFlyToast.Text = msg;
    }

    private async void BtnFlyToggleMode_Click(object sender, RoutedEventArgs e)
    {
        BtnFlyToggleMode.IsEnabled = false;
        try
        {
            bool exit = _engine.InGameMode;
            string msg = await Task.Run(() =>
                exit ? _engine.ExitGameMode("快捷面板") : _engine.EnterGameMode("手动", allowCleanMem: true));
            TxtFlyToast.Text = msg;
            ApplyTelemetry(_engine.SampleNow());
        }
        finally
        {
            BtnFlyToggleMode.IsEnabled = true;
        }
    }

    private async void BtnFlyCleanMem_Click(object sender, RoutedEventArgs e)
    {
        BtnFlyCleanMem.IsEnabled = false;
        TxtFlyToast.Text = "正在执行内核级内存清理...";
        try
        {
            var res = await Task.Run(() => _engine.CleanMemoryOnce(allowElevate: true));
            TxtFlyToast.Text = res.Summary;
            ApplyTelemetry(_engine.SampleNow());
        }
        finally
        {
            BtnFlyCleanMem.IsEnabled = true;
        }
    }

    private void BtnOpenDashboard_Click(object sender, RoutedEventArgs e)
    {
        SafeClose(fromDeactivate: false);
        _openDashboard();
    }

    private void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            SafeClose(fromDeactivate: false);
        }
    }

    private void OnDeactivated(object? sender, EventArgs e)
    {
        SafeClose(fromDeactivate: true);
    }

    private void SafeClose(bool fromDeactivate)
    {
        if (_isClosing) return;
        _isClosing = true;
        if (fromDeactivate)
            DeactivatedClosed?.Invoke();
        try { Close(); } catch { }
    }

    private void OnClosing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        _isClosing = true;
        _engine.TelemetryUpdated -= OnTelemetryUpdated;
        _engine.Display.BrightnessChanged -= OnEngineBrightnessChanged;
        _engine.Cooler.StateChanged -= OnBs1StateChanged;
    }

    private void OnBs1StateChanged(Bs1Snapshot s)
    {
        Dispatcher.BeginInvoke(() => ApplyBs1State(s));
    }

    private void ApplyBs1State(Bs1Snapshot s)
    {
        TxtFlyBs1Status.Text = s.Connected ? "已连接" : (s.Connecting ? "连接中..." : "未连接");
        TxtFlyBs1Status.Foreground = s.Connected
            ? ThemeManager.GetBrush("AccentGreen")
            : ThemeManager.GetBrush("TextMuted");
        TxtFlyBs1Rpm.Text = s.Connected && s.CurrentRpm > 0 ? $"{s.CurrentRpm} RPM" : "-- RPM";

        var accent = ThemeManager.GetBrush("AccentBlue");
        var norm = ThemeManager.GetBrush("ControlBg");
        var fgNorm = ThemeManager.GetBrush("TextPrimary");

        Button[] btns = { FlyBs1Off, FlyBs1G1, FlyBs1G2, FlyBs1G3, FlyBs1G4, FlyBs1Smart };
        foreach (var b in btns)
        {
            bool active = s.Connected && int.TryParse(b.Tag?.ToString(), out int g) && s.Mode == g;
            b.Background = active ? accent : norm;
            b.Foreground = active ? System.Windows.Media.Brushes.White : fgNorm;
            b.IsEnabled = s.Connected;
        }

        FlyBs1Rgb.IsEnabled = s.Connected;
        FlyBs1Rgb.Background = s.Connected && s.RgbOn == true ? ThemeManager.GetBrush("AccentAmber") : norm;
        FlyBs1Rgb.Foreground = s.Connected && s.RgbOn == true ? System.Windows.Media.Brushes.White : fgNorm;
    }

    private async void BtnFlyBs1Gear_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button btn || !int.TryParse(btn.Tag?.ToString(), out int mode)) return;
        var res = mode == 5
            ? await _engine.Cooler.EnableSmartModeAsync(Bs1CoolerService.ComputeSmartRpm(55, _engine.InGameMode))
            : await _engine.Cooler.SetManualGearAsync(mode);
        TxtFlyToast.Text = res.Message;
    }

    private async void BtnFlyBs1Rgb_Click(object sender, RoutedEventArgs e)
    {
        var cur = _engine.Cooler.GetSnapshot();
        var res = await _engine.Cooler.SetRgbAsync(!(cur.RgbOn ?? true));
        TxtFlyToast.Text = res.Message;
    }
}
