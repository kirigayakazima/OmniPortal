using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using OmniPortal.Core;
using OmniPortal.Core.Cooler;
using OmniPortal.Core.Memory;
using OmniPortal.Core.Network;
using OmniPortal.Core.Power;
using OmniPortal.Core.Telemetry;
using OmniPortal.Core.Throttle;

namespace OmniPortal.UI;

public sealed class LeftItemVm
{
    public required string Name { get; init; }
    public required int Count { get; init; }
    public required int VramMb { get; init; }
    public required int RamMb { get; init; }
    public required Brush VramBadgeBg { get; init; }
    public required Brush VramBadgeFg { get; init; }

    public string CountBadge => Count > 1 ? $"×{Count}" : "";
    public string VramText => $"显存 {VramMb} MB";
    public string RamText => $"{RamMb} MB";
    public Visibility VramVis => VramMb > 0 ? Visibility.Visible : Visibility.Collapsed;
}

public sealed class RightItemVm
{
    public required string Name { get; init; }
    public required string StatusText { get; init; }
    public required Brush StatusBg { get; init; }
    public required Brush StatusFg { get; init; }
}

public partial class MainWindow : Window
{
    private readonly PortalEngine _engine;
    private readonly Action _exitApp;
    private readonly DispatcherTimer _procTimer;
    private readonly ObservableCollection<DisplayMonitorVm> _monitors = new();

    private List<ProcessEntry> _latestProcesses = new();
    private TelemetryFrame? _lastFrame;
    private string _lastLeftSig = "";
    private string _lastRightSig = "";
    private bool _rightTabDaily;
    private bool _suppressConfigEvents = true;
    private bool _isRefreshingProcs;

    public MainWindow(PortalEngine engine, Action exitApp)
    {
        InitializeComponent();
        _engine = engine;
        _exitApp = exitApp;

        Icon = NativeWindowHelper.CreateWindowIconSource();
        IcDashboardMonitors.ItemsSource = _monitors;

        SourceInitialized += (_, _) => ThemeManager.Apply(_engine.Config.Theme, this);
        Loaded += OnLoaded;
        Closing += OnWindowClosing;
        SizeChanged += (_, _) =>
        {
            if (_lastFrame.HasValue) UpdateProgressBars(_lastFrame.Value);
        };

        _procTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(5) };
        _procTimer.Tick += async (_, _) => await RefreshProcessesAsync();
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        LoadConfigIntoControls();
        UpdateRightTabVisuals();

        if (NativeMemoryCleaner.IsElevated())
        {
            BtnElevate.Visibility = Visibility.Collapsed;
            TxtSubtitle.Text = "管理员模式 · 零 WMI 多屏调光/刷新率 · 内核深度清理免弹窗 · 0 MB 显存";
        }
        else
        {
            TxtSubtitle.Text = "零 WMI 原生多屏调光/刷新率 · 内核深度清内存 · 双模 EcoQoS 压制 · 0 MB 显存";
        }

        _engine.TelemetryUpdated += OnTelemetryUpdated;
        _engine.StatusNotification += OnStatusNotification;
        _engine.Display.BrightnessChanged += OnEngineBrightnessChanged;
        _engine.Cooler.StateChanged += OnBs1StateChanged;
        _engine.TunGuard.StateChanged += OnTunGuardStateChanged;

        ApplyTelemetry(_engine.SampleNow());
        ApplyBs1State(_engine.Cooler.GetSnapshot());
        ApplyTunGuardState(_engine.TunGuard.GetSnapshot());
        _ = SyncAutoStartStateAsync();
        await LoadMonitorsAsync(forceRefresh: false);
        await RefreshProcessesAsync();
        _procTimer.Start();

        _ = Task.Run(async () =>
        {
            await Task.Delay(1200);
            ProcessThrottler.TrimSelfWorkingSet();
        });
    }

    private void OnWindowClosing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        _procTimer.Stop();
        _engine.TelemetryUpdated -= OnTelemetryUpdated;
        _engine.StatusNotification -= OnStatusNotification;
        _engine.Display.BrightnessChanged -= OnEngineBrightnessChanged;
        _engine.Cooler.StateChanged -= OnBs1StateChanged;
        _engine.TunGuard.StateChanged -= OnTunGuardStateChanged;
    }

    private bool _suppressTunEvents;

    private void OnTunGuardStateChanged(TunGuardSnapshot s)
    {
        Dispatcher.BeginInvoke(() => ApplyTunGuardState(s));
    }

    private void ApplyTunGuardState(TunGuardSnapshot s)
    {
        _suppressTunEvents = true;
        try
        {
            ChkTunGuardBar.IsChecked = s.GuardEnabled;
        }
        finally
        {
            _suppressTunEvents = false;
        }
    }

    private void ChkTunGuardBar_Changed(object sender, RoutedEventArgs e)
    {
        if (_suppressTunEvents) return;
        bool on = ChkTunGuardBar.IsChecked == true;
        _engine.TunGuard.SetEnabled(on);
        ShowToast(on ? "已开启 TUN 转发守护（每 1s 内核检测）" : "已关闭 TUN 转发守护（零后台开销）", isPositive: on);
    }

    private void BtnOpenTunRadar_Click(object sender, RoutedEventArgs e)
    {
        TunGuardWindow.OpenOrActivate(_engine);
    }

    private bool _suppressBs1Events;

    private void OnBs1StateChanged(Bs1Snapshot s)
    {
        Dispatcher.BeginInvoke(() => ApplyBs1State(s));
    }

    private void ApplyBs1State(Bs1Snapshot s)
    {
        _suppressBs1Events = true;
        try
        {
            TxtBs1Status.Text = s.Connected ? "已连接" : (s.Connecting ? "连接中..." : s.StatusText);
            TxtBs1Status.Foreground = s.Connected
                ? ThemeManager.GetBrush("AccentGreen")
                : ThemeManager.GetBrush("TextSecondary");
            Bs1StatusBadge.Background = s.Connected
                ? ThemeManager.GetBrush("BadgeGameBg")
                : ThemeManager.GetBrush("BadgeNormBg");

            TxtBs1Rpm.Text = s.Connected && s.CurrentRpm > 0 ? $"{s.CurrentRpm} RPM" : "-- RPM";

            var accent = ThemeManager.GetBrush("AccentBlue");
            var norm = ThemeManager.GetBrush("ControlBg");
            var fgNorm = ThemeManager.GetBrush("TextPrimary");

            Button[] gearBtns = { BtnBs1Off, BtnBs1G1, BtnBs1G2, BtnBs1G3, BtnBs1G4, BtnBs1Smart };
            foreach (var b in gearBtns)
            {
                bool active = s.Connected && int.TryParse(b.Tag?.ToString(), out int g) && s.Mode == g;
                b.Background = active ? accent : norm;
                b.Foreground = active ? Brushes.White : fgNorm;
                b.IsEnabled = s.Connected;
            }

            if (s.AutoStart.HasValue) ChkBs1AutoStart.IsChecked = s.AutoStart.Value;
            ChkBs1AutoStart.IsEnabled = s.Connected;

            if (s.RgbOn.HasValue) ChkBs1Rgb.IsChecked = s.RgbOn.Value;
            ChkBs1Rgb.IsEnabled = s.Connected;
        }
        finally
        {
            _suppressBs1Events = false;
        }
    }

    private async void BtnBs1Gear_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button btn || !int.TryParse(btn.Tag?.ToString(), out int mode)) return;
        var res = mode == 5
            ? await _engine.Cooler.EnableSmartModeAsync(Bs1CoolerService.ComputeSmartRpm(_lastFrame?.Gpu.TempC ?? 55, _engine.InGameMode))
            : await _engine.Cooler.SetManualGearAsync(mode);
        ShowToast(res.Message, isPositive: res.Ok);
    }

    private async void ChkBs1AutoStart_Changed(object sender, RoutedEventArgs e)
    {
        if (_suppressBs1Events) return;
        var res = await _engine.Cooler.SetAutoStartAsync(ChkBs1AutoStart.IsChecked == true);
        ShowToast(res.Message, isPositive: res.Ok);
    }

    private async void ChkBs1Rgb_Changed(object sender, RoutedEventArgs e)
    {
        if (_suppressBs1Events) return;
        var res = await _engine.Cooler.SetRgbAsync(ChkBs1Rgb.IsChecked == true);
        ShowToast(res.Message, isPositive: res.Ok);
    }

    private void BtnBs1Reconnect_Click(object sender, RoutedEventArgs e)
    {
        _engine.Cooler.TriggerReconnect();
        ShowToast("正在重新扫描并连接飞智 BS1...", isPositive: true);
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
    }

    private void OnEngineBrightnessChanged(string dev, int pct)
    {
        Dispatcher.BeginInvoke(() =>
        {
            var vm = _monitors.FirstOrDefault(x => string.Equals(x.DeviceName, dev, StringComparison.OrdinalIgnoreCase));
            vm?.SyncBrightnessFromEngine(pct);
        });
    }

    private void ChkLinkBrightness_Changed(object sender, RoutedEventArgs e)
    {
        if (_suppressConfigEvents) return;
        _engine.Config.LinkDisplayBrightness = ChkLinkBrightness.IsChecked == true;
        _engine.Config.Save();
        ShowToast(_engine.Config.LinkDisplayBrightness ? "已开启双屏同步亮度调节" : "已切换为各屏幕独立调光", isPositive: true);
    }

    private void BtnColorMatch_Click(object sender, RoutedEventArgs e)
    {
        ColorMatchCoordinator.ToggleOrOpen(_engine);
    }

    private async void BtnRescanMonitors_Click(object sender, RoutedEventArgs e)
    {
        await LoadMonitorsAsync(forceRefresh: true);
        ShowToast($"已重新枚举显示器（共识别 {_monitors.Count} 台）", isPositive: true);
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
        ShowToast(msg, isPositive: ok);
    }

    private void BtnHdrPill_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button btn || btn.DataContext is not DisplayMonitorVm vm || !vm.SupportsHdr) return;
        bool target = !vm.HdrEnabled;
        var (ok, msg) = _engine.Display.SetHdrEnabled(vm.DeviceName, target);
        if (ok) vm.HdrEnabled = target;
        ShowToast(msg, isPositive: ok);
    }

    private void LoadConfigIntoControls()
    {
        _suppressConfigEvents = true;
        try
        {
            CmbTheme.ItemsSource = ThemeManager.Themes;
            CmbTheme.SelectedValue = ThemeManager.NormalizeKey(_engine.Config.Theme);

            var plans = PowerPlanService.GetAllPlans();
            var names = plans.Select(p => p.Name).ToList();
            CmbGamePlan.ItemsSource = names;
            CmbNormalPlan.ItemsSource = names;

            CmbGamePlan.SelectedItem = names.FirstOrDefault(n =>
                string.Equals(n, _engine.Config.GamePlanName, StringComparison.OrdinalIgnoreCase)) ?? names.FirstOrDefault();
            CmbNormalPlan.SelectedItem = names.FirstOrDefault(n =>
                string.Equals(n, _engine.Config.NormalPlanName, StringComparison.OrdinalIgnoreCase)) ?? names.FirstOrDefault();

            ChkLinkBrightness.IsChecked = _engine.Config.LinkDisplayBrightness;
            ChkCleanManual.IsChecked = _engine.Config.CleanMemoryOnManual;
            ChkAutoDetect.IsChecked = _engine.Config.AutoDetectEnabled;
            SyncAutoLabels();
        }
        finally
        {
            _suppressConfigEvents = false;
        }
    }

    private void CmbTheme_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressConfigEvents) return;
        if (CmbTheme.SelectedValue is not string key) return;

        _engine.Config.Theme = key;
        _engine.Config.Save();
        ThemeManager.Apply(key, this);

        foreach (var mon in _monitors) mon.RefreshTheme();
        UpdateRightTabVisuals();
        _lastLeftSig = "";
        _lastRightSig = "";
        RenderShuttleLists();
        if (_lastFrame.HasValue) ApplyTelemetry(_lastFrame.Value);

        var display = ThemeManager.Themes.FirstOrDefault(t => t.Key == key)?.DisplayName ?? key;
        ShowToast($"已切换主题：{display}", isPositive: true);
    }

    private void SyncAutoLabels()
    {
        TxtEnterW.Text = $"{_engine.Config.EnterWatts} W";
        TxtEnterS.Text = $"{_engine.Config.EnterSeconds} s";
        TxtExitW.Text = $"{_engine.Config.ExitWatts} W";
        TxtExitHint.Text = $"持续 {_engine.Config.ExitSeconds}s 恢复";
    }

    private void ConfigControl_Changed(object sender, RoutedEventArgs e)
    {
        if (_suppressConfigEvents) return;

        if (CmbGamePlan.SelectedItem is string gp) _engine.Config.GamePlanName = gp;
        if (CmbNormalPlan.SelectedItem is string np) _engine.Config.NormalPlanName = np;
        _engine.Config.CleanMemoryOnManual = ChkCleanManual.IsChecked == true;
        _engine.Config.AutoDetectEnabled = ChkAutoDetect.IsChecked == true;
        _engine.Config.Save();
        ShowToast("偏好已自动保存", isPositive: true);
    }

    private async Task SyncAutoStartStateAsync()
    {
        var st = await Task.Run(AutoStartService.GetStatus);
        _suppressConfigEvents = true;
        try
        {
            ChkAutoStart.IsChecked = st.Enabled;
            UpdateAutoStartTooltip(st.Enabled, st.IsElevatedTask);
        }
        finally
        {
            _suppressConfigEvents = false;
        }
    }

    private void UpdateAutoStartTooltip(bool enabled, bool isElevatedTask)
    {
        ChkAutoStart.ToolTip = enabled
            ? (isElevatedTask
                ? "当前已开启：管理员静默开机自启（计划任务免 UAC，启动直入托盘 0 MB 显存）"
                : "当前已开启：普通权限静默开机自启（启动直入托盘 0 MB 显存；切至管理员模式重开可免 UAC）")
            : "随 Windows 开机静默启动至托盘后台（0 MB 显存，自动生效日常压制；管理员模式下开启可免 UAC 弹窗）";
    }

    private async void ChkAutoStart_Changed(object sender, RoutedEventArgs e)
    {
        if (_suppressConfigEvents) return;
        bool wantEnable = ChkAutoStart.IsChecked == true;
        ChkAutoStart.IsEnabled = false;
        try
        {
            var res = await Task.Run(() => AutoStartService.SetEnabled(wantEnable));
            _suppressConfigEvents = true;
            try
            {
                ChkAutoStart.IsChecked = res.Enabled;
                UpdateAutoStartTooltip(res.Enabled, res.IsElevatedTask);
            }
            finally
            {
                _suppressConfigEvents = false;
            }
            ShowToast(res.Message, isPositive: res.Ok);
        }
        finally
        {
            ChkAutoStart.IsEnabled = true;
        }
    }

    private void OnTelemetryUpdated(TelemetryFrame frame)
    {
        Dispatcher.BeginInvoke(() => ApplyTelemetry(frame));
    }

    private void OnStatusNotification(string msg, bool isSuccess)
    {
        Dispatcher.BeginInvoke(() =>
        {
            ShowToast(msg, isSuccess);
            _ = RefreshProcessesAsync();
        });
    }

    private void ApplyTelemetry(TelemetryFrame f)
    {
        _lastFrame = f;

        if (f.InGameMode)
        {
            ModeBadge.Background = ThemeManager.GetBrush("BadgeGameBg");
            ModeDot.Fill = ThemeManager.GetBrush("AccentGreen");
            ModeBadgeText.Text = $"游戏模式 · {f.ModeReason}";
            BtnToggleMode.Content = "恢复日常模式";
            BtnToggleMode.Background = ThemeManager.GetBrush("BtnRestoreBg");
            BtnToggleMode.Foreground = ThemeManager.GetBrush("TextPrimary");
        }
        else
        {
            ModeBadge.Background = ThemeManager.GetBrush("BadgeNormBg");
            ModeDot.Fill = ThemeManager.GetBrush("TextSecondary");
            ModeBadgeText.Text = "日常模式";
            BtnToggleMode.Content = "开启游戏模式";
            BtnToggleMode.Background = ThemeManager.GetBrush("AccentGreen");
            BtnToggleMode.Foreground = ThemeManager.GetBrush("PrimaryBtnFg");
        }

        if (f.Gpu.Available)
        {
            TxtGpuName.Text = $"{f.Gpu.Name} 显存";
            TxtVramMain.Text = $"{f.Gpu.UsedMb:N0} / {f.Gpu.TotalMb:N0} MiB";
            TxtVramFree.Text = $"剩 {f.Gpu.FreeMb:N0} MiB";
            var vramColor = f.Gpu.FreeMb < 1500
                ? ThemeManager.GetBrush("AccentRed")
                : f.Gpu.FreeMb < 5000
                    ? ThemeManager.GetBrush("AccentAmber")
                    : ThemeManager.GetBrush("AccentGreen");
            TxtVramFree.Foreground = vramColor;
            BarVram.Background = vramColor;

            TxtGpuWatts.Text = $"{f.Gpu.Watts:F1} W";
            TxtGpuUtilTemp.Text = $"{f.Gpu.UtilPercent}% · {f.Gpu.TempC}°C";
        }
        else
        {
            TxtGpuName.Text = "GPU 显存";
            TxtVramMain.Text = "NVML 不可用";
            TxtVramFree.Text = "--";
            TxtGpuWatts.Text = "-- W";
        }

        TxtAutoStatus.Text = f.AutoStatusText;
        TxtActivePlan.Text = $"当前：{f.ActivePowerPlan}";

        TxtRamMain.Text = $"{f.Ram.UsedGb:F1} / {f.Ram.TotalGb:F1} GB";
        TxtRamFree.Text = $"可用 {f.Ram.FreeGb:F1} GB";

        TxtThrottledSummary.Text = $"已压制 {f.ThrottledCount} 个实例";
        UpdateProgressBars(f);
    }

    private void UpdateProgressBars(TelemetryFrame f)
    {
        if (f.Gpu.Available && BarVram.Parent is FrameworkElement vParent && vParent.ActualWidth > 0)
        {
            double vramPct = f.Gpu.TotalMb > 0 ? Math.Clamp((double)f.Gpu.UsedMb / f.Gpu.TotalMb, 0, 1) : 0;
            BarVram.Width = vParent.ActualWidth * vramPct;
        }
        if (f.Gpu.Available && BarWatts.Parent is FrameworkElement wParent && wParent.ActualWidth > 0)
        {
            double wattsPct = Math.Clamp(f.Gpu.Watts / 100.0, 0, 1);
            BarWatts.Width = wParent.ActualWidth * wattsPct;
            BarWatts.Background = f.Gpu.Watts >= _engine.Config.EnterWatts
                ? ThemeManager.GetBrush("AccentGreen")
                : f.Gpu.Watts >= 22
                    ? ThemeManager.GetBrush("AccentAmber")
                    : ThemeManager.GetBrush("AccentBlue");
        }
        if (BarRam.Parent is FrameworkElement rParent && rParent.ActualWidth > 0)
        {
            double ramPct = Math.Clamp(f.Ram.UsedPercent / 100.0, 0, 1);
            BarRam.Width = rParent.ActualWidth * ramPct;
        }
    }

    private async Task RefreshProcessesAsync()
    {
        if (_isRefreshingProcs) return;
        _isRefreshingProcs = true;
        try
        {
            var list = await Task.Run(() => _engine.SampleProcesses());
            _latestProcesses = list;
            RenderShuttleLists();
        }
        catch { }
        finally
        {
            _isRefreshingProcs = false;
        }
    }

    private void RenderShuttleLists()
    {
        string? prevLeft = (LbLeft.SelectedItem as LeftItemVm)?.Name;
        string? prevRight = (LbRight.SelectedItem as RightItemVm)?.Name;
        string filter = TxtSearch.Text.Trim();

        var allListedSet = new HashSet<string>(_engine.Config.ThrottleList, StringComparer.OrdinalIgnoreCase);
        foreach (var d in _engine.Config.DailyThrottleList) allListedSet.Add(d);

        var vHighBg = ThemeManager.GetBrush("VramHighBg");
        var vHighFg = ThemeManager.GetBrush("VramHighFg");
        var vLowBg = ThemeManager.GetBrush("VramLowBg");
        var vLowFg = ThemeManager.GetBrush("VramLowFg");

        var leftItems = _latestProcesses
            .Where(p => !allListedSet.Contains(p.Name))
            .Where(p => string.IsNullOrEmpty(filter) || p.Name.Contains(filter, StringComparison.OrdinalIgnoreCase))
            .Select(p => new LeftItemVm
            {
                Name = p.Name,
                Count = p.InstanceCount,
                VramMb = p.VramMb,
                RamMb = p.RamMb,
                VramBadgeBg = p.VramMb >= 250 ? vHighBg : vLowBg,
                VramBadgeFg = p.VramMb >= 250 ? vHighFg : vLowFg
            })
            .ToList();

        string leftSig = $"{_engine.Config.Theme}#" + string.Join('|', leftItems.Select(x => $"{x.Name}:{x.Count}:{x.VramMb}:{x.RamMb / 4}"));
        if (leftSig != _lastLeftSig)
        {
            _lastLeftSig = leftSig;
            LbLeft.ItemsSource = leftItems;
            TxtLeftCount.Text = leftItems.Count.ToString();
            if (prevLeft != null)
                LbLeft.SelectedItem = leftItems.FirstOrDefault(x => x.Name == prevLeft);
        }

        TxtGameCount.Text = $" {_engine.Config.ThrottleList.Count}";
        TxtDailyCount.Text = $" {_engine.Config.DailyThrottleList.Count}";

        var activeList = _rightTabDaily ? _engine.Config.DailyThrottleList : _engine.Config.ThrottleList;
        var procLookup = _latestProcesses.ToDictionary(p => p.Name, StringComparer.OrdinalIgnoreCase);
        var rightItems = new List<RightItemVm>();

        var badgeGameBg = ThemeManager.GetBrush("BadgeGameBg");
        var accentGreen = ThemeManager.GetBrush("AccentGreen");
        var rightRunBg = ThemeManager.GetBrush("RightRunBg");
        var rightRunFg = ThemeManager.GetBrush("RightRunFg");
        var rightOffBg = ThemeManager.GetBrush("RightOffBg");
        var textMuted = ThemeManager.GetBrush("TextMuted");

        foreach (var name in activeList)
        {
            int count = 0;
            bool throttled = false;
            if (procLookup.TryGetValue(name, out var entry))
            {
                count = entry.InstanceCount;
                throttled = entry.IsThrottled;
            }
            else
            {
                var live = Process.GetProcessesByName(name);
                count = live.Length;
                foreach (var p in live) p.Dispose();
            }

            if (throttled && count > 0)
            {
                rightItems.Add(new RightItemVm
                {
                    Name = name,
                    StatusText = _rightTabDaily ? $"● 日常压制中 ×{count}" : $"● 已压制 ×{count}",
                    StatusBg = _rightTabDaily ? rightRunBg : badgeGameBg,
                    StatusFg = _rightTabDaily ? rightRunFg : accentGreen
                });
            }
            else if (count > 0)
            {
                rightItems.Add(new RightItemVm
                {
                    Name = name,
                    StatusText = $"● 运行中 ×{count}",
                    StatusBg = rightRunBg,
                    StatusFg = rightRunFg
                });
            }
            else
            {
                rightItems.Add(new RightItemVm
                {
                    Name = name,
                    StatusText = "○ 未运行",
                    StatusBg = rightOffBg,
                    StatusFg = textMuted
                });
            }
        }

        string rightSig = $"{_engine.Config.Theme}#{_rightTabDaily}#" + string.Join('|', rightItems.Select(x => $"{x.Name}:{x.StatusText}"));
        if (rightSig != _lastRightSig)
        {
            _lastRightSig = rightSig;
            LbRight.ItemsSource = rightItems;
            if (prevRight != null)
                LbRight.SelectedItem = rightItems.FirstOrDefault(x => x.Name == prevRight);
        }
    }

    private void ShowToast(string msg, bool isPositive)
    {
        TxtToast.Text = msg;
        TxtToast.Foreground = isPositive
            ? ThemeManager.GetBrush("AccentGreen")
            : ThemeManager.GetBrush("AccentAmber");
    }

    private async void BtnToggleMode_Click(object sender, RoutedEventArgs e)
    {
        BtnToggleMode.IsEnabled = false;
        try
        {
            bool shouldExit = _engine.InGameMode;
            ShowToast(shouldExit ? "正在恢复日常模式..." : "正在进入游戏模式...", isPositive: true);
            await Task.Run(() =>
            {
                if (shouldExit) _engine.ExitGameMode("手动");
                else _engine.EnterGameMode("手动", allowCleanMem: true);
            });
            ApplyTelemetry(_engine.SampleNow());
            await RefreshProcessesAsync();
        }
        finally
        {
            BtnToggleMode.IsEnabled = true;
        }
    }

    private async void BtnCleanMem_Click(object sender, RoutedEventArgs e)
    {
        BtnCleanMem.IsEnabled = false;
        ShowToast("正在执行内核级深度内存清理...", isPositive: true);
        try
        {
            var res = await Task.Run(() => _engine.CleanMemoryOnce(allowElevate: true));
            ShowToast(res.Summary, isPositive: true);
            ApplyTelemetry(_engine.SampleNow());
            await RefreshProcessesAsync();
        }
        finally
        {
            BtnCleanMem.IsEnabled = true;
        }
    }

    private void BtnElevate_Click(object sender, RoutedEventArgs e)
    {
        string? exePath = Environment.ProcessPath;
        if (string.IsNullOrEmpty(exePath)) return;

        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = exePath,
                Arguments = "--elevate-handoff",
                UseShellExecute = true,
                Verb = "runas"
            });
            _exitApp();
        }
        catch
        {
            ShowToast("已取消管理员提权", isPositive: false);
        }
    }

    private async void BtnRefresh_Click(object sender, RoutedEventArgs e)
    {
        ApplyTelemetry(_engine.SampleNow());
        await RefreshProcessesAsync();
        ShowToast("已刷新显存与进程列表", isPositive: true);
    }

    private void EnterW_Minus(object s, RoutedEventArgs e) { _engine.Config.EnterWatts = Math.Max(15, _engine.Config.EnterWatts - 5); SaveAutoParams(); }
    private void EnterW_Plus(object s, RoutedEventArgs e)  { _engine.Config.EnterWatts = Math.Min(200, _engine.Config.EnterWatts + 5); SaveAutoParams(); }
    private void EnterS_Minus(object s, RoutedEventArgs e) { _engine.Config.EnterSeconds = Math.Max(3, _engine.Config.EnterSeconds - 2); SaveAutoParams(); }
    private void EnterS_Plus(object s, RoutedEventArgs e)  { _engine.Config.EnterSeconds = Math.Min(120, _engine.Config.EnterSeconds + 2); SaveAutoParams(); }
    private void ExitW_Minus(object s, RoutedEventArgs e)  { _engine.Config.ExitWatts = Math.Max(5, _engine.Config.ExitWatts - 5); SaveAutoParams(); }
    private void ExitW_Plus(object s, RoutedEventArgs e)   { _engine.Config.ExitWatts = Math.Min(100, _engine.Config.ExitWatts + 5); SaveAutoParams(); }

    private void SaveAutoParams()
    {
        if (_engine.Config.ExitWatts >= _engine.Config.EnterWatts)
            _engine.Config.ExitWatts = Math.Max(5, _engine.Config.EnterWatts - 5);
        SyncAutoLabels();
        _engine.Config.Save();
    }

    private void UpdateRightTabVisuals()
    {
        if (_rightTabDaily)
        {
            BtnTabGame.Background = Brushes.Transparent;
            TxtTabGame.Foreground = ThemeManager.GetBrush("TextSecondary");
            BtnTabDaily.Background = ThemeManager.GetBrush("RightRunBg");
            TxtTabDaily.Foreground = ThemeManager.GetBrush("TextPrimary");
            TxtRightDesc.Text = "常驻压制：只要门户运行即始终保持低优先级 + 效率模式（退出游戏不解除）";
            TxtLeftHint.Text = "右键 / 双击 → 日常压制";
        }
        else
        {
            BtnTabGame.Background = ThemeManager.GetBrush("BadgeGameBg");
            TxtTabGame.Foreground = ThemeManager.GetBrush("TextPrimary");
            BtnTabDaily.Background = Brushes.Transparent;
            TxtTabDaily.Foreground = ThemeManager.GetBrush("TextSecondary");
            TxtRightDesc.Text = "仅进入游戏模式时压制（低优先级 + Win11 效率模式），恢复日常自动解除";
            TxtLeftHint.Text = "右键 / 双击 → 游戏压制";
        }
    }

    private void BtnTabGame_Click(object sender, RoutedEventArgs e)
    {
        if (!_rightTabDaily) return;
        _rightTabDaily = false;
        UpdateRightTabVisuals();
        RenderShuttleLists();
    }

    private void BtnTabDaily_Click(object sender, RoutedEventArgs e)
    {
        if (_rightTabDaily) return;
        _rightTabDaily = true;
        UpdateRightTabVisuals();
        RenderShuttleLists();
    }

    private void MoveLeftToRight(LeftItemVm? item)
    {
        if (item == null) return;
        var msg = _rightTabDaily
            ? _engine.AddToDailyThrottleList(item.Name)
            : _engine.AddToThrottleList(item.Name);
        ShowToast(msg, isPositive: true);
        _lastLeftSig = "";
        _lastRightSig = "";
        RenderShuttleLists();
        ApplyTelemetry(_engine.SampleNow());
    }

    private void MoveRightToLeft(RightItemVm? item)
    {
        if (item == null) return;
        var msg = _rightTabDaily
            ? _engine.RemoveFromDailyThrottleList(item.Name)
            : _engine.RemoveFromThrottleList(item.Name);
        ShowToast(msg, isPositive: false);
        _lastLeftSig = "";
        _lastRightSig = "";
        RenderShuttleLists();
        ApplyTelemetry(_engine.SampleNow());
    }

    private void BtnMoveRight_Click(object sender, RoutedEventArgs e) =>
        MoveLeftToRight(LbLeft.SelectedItem as LeftItemVm);

    private void BtnMoveLeft_Click(object sender, RoutedEventArgs e) =>
        MoveRightToLeft(LbRight.SelectedItem as RightItemVm);

    private void LbLeft_DoubleClick(object sender, MouseButtonEventArgs e) =>
        MoveLeftToRight(LbLeft.SelectedItem as LeftItemVm);

    private void LbRight_DoubleClick(object sender, MouseButtonEventArgs e) =>
        MoveRightToLeft(LbRight.SelectedItem as RightItemVm);

    private void LbLeft_RightClick(object sender, MouseButtonEventArgs e)
    {
        var item = FindVisualItem<LeftItemVm>(e.OriginalSource as DependencyObject);
        if (item != null)
        {
            e.Handled = true;
            MoveLeftToRight(item);
        }
    }

    private void LbRight_RightClick(object sender, MouseButtonEventArgs e)
    {
        var item = FindVisualItem<RightItemVm>(e.OriginalSource as DependencyObject);
        if (item != null)
        {
            e.Handled = true;
            MoveRightToLeft(item);
        }
    }

    private static T? FindVisualItem<T>(DependencyObject? dep) where T : class
    {
        while (dep != null)
        {
            if (dep is ListBoxItem lbi && lbi.DataContext is T vm) return vm;
            dep = VisualTreeHelper.GetParent(dep);
        }
        return null;
    }

    private void TxtSearch_TextChanged(object sender, TextChangedEventArgs e) => RenderShuttleLists();

    private async void BtnKillLeft_Click(object sender, RoutedEventArgs e)
    {
        if (LbLeft.SelectedItem is not LeftItemVm item)
        {
            ShowToast("请先在左栏点选一个进程", isPositive: false);
            return;
        }

        string detail = item.VramMb > 0 ? $"\n预计释放独显显存约 {item.VramMb} MB。" : "";
        var res = MessageBox.Show(
            $"确定要关闭所有 [{item.Name}] 进程（共 {item.Count} 个实例）吗？{detail}",
            "确认关闭进程",
            MessageBoxButton.YesNo,
            MessageBoxImage.Question);

        if (res != MessageBoxResult.Yes) return;

        var (ok, msg) = _engine.KillProcess(item.Name);
        ShowToast(msg, isPositive: ok);
        await Task.Delay(300);
        ApplyTelemetry(_engine.SampleNow());
        await RefreshProcessesAsync();
    }
}
