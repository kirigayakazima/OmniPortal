using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using OmniPortal.Core;
using OmniPortal.Core.Network;

namespace OmniPortal.UI;

public sealed class AdapterVm
{
    public required string Name { get; init; }
    public required string Description { get; init; }
    public required uint InterfaceIndex { get; init; }
    public required bool IsPhysical { get; init; }
    public required bool ForwardingEnabled { get; init; }
    public required uint Metric { get; init; }

    public string TypeLabel => IsPhysical ? "物理网卡" : "虚拟网卡";
    public string MetricText => $"Metric {Metric}";
    public string StateLabel => ForwardingEnabled ? "转发: Enabled" : "转发: Disabled";
    public string ActionLabel => ForwardingEnabled ? "关闭转发" : "恢复开启";

    public Brush TypeBg => IsPhysical ? ThemeManager.GetBrush("BadgeGameBg") : ThemeManager.GetBrush("BadgeNormBg");
    public Brush TypeFg => IsPhysical ? ThemeManager.GetBrush("AccentGreen") : ThemeManager.GetBrush("TextMuted");
    public Brush StateBg => (IsPhysical && ForwardingEnabled) ? ThemeManager.GetBrush("DangerBg") : ThemeManager.GetBrush("RightRunBg");
    public Brush StateFg => (IsPhysical && ForwardingEnabled) ? ThemeManager.GetBrush("DangerFg") : (ForwardingEnabled ? ThemeManager.GetBrush("RightRunFg") : ThemeManager.GetBrush("AccentGreen"));
}

public sealed class SuspectVm
{
    public required string Name { get; init; }
    public required bool Running { get; init; }
    public required int Count { get; init; }
    public string StatusText => Running ? $"运行中 ×{Count}" : "未运行";
    public Brush StatusFg => Running ? ThemeManager.GetBrush("AccentAmber") : ThemeManager.GetBrush("TextMuted");
}

public partial class TunGuardWindow : Window
{
    private static TunGuardWindow? _instance;
    private readonly PortalEngine _engine;
    private bool _suppress;

    public static void OpenOrActivate(PortalEngine engine)
    {
        if (_instance != null)
        {
            if (_instance.WindowState == WindowState.Minimized)
                _instance.WindowState = WindowState.Normal;
            _instance.Activate();
            return;
        }
        _instance = new TunGuardWindow(engine);
        _instance.Closed += (_, _) => _instance = null;
        _instance.Show();
    }

    public static void CloseIfOpen()
    {
        try { _instance?.Close(); } catch { }
        _instance = null;
    }

    public TunGuardWindow(PortalEngine engine)
    {
        InitializeComponent();
        _engine = engine;
        Icon = NativeWindowHelper.CreateWindowIconSource();

        SourceInitialized += (_, _) => ThemeManager.Apply(_engine.Config.Theme, this);
        Loaded += (_, _) =>
        {
            _suppress = true;
            ChkTunGuardModal.IsChecked = _engine.TunGuard.IsEnabled;
            _suppress = false;
            _engine.TunGuard.StateChanged += OnGuardStateChanged;
            RefreshAll();
        };
        Closed += (_, _) => _engine.TunGuard.StateChanged -= OnGuardStateChanged;
    }

    private void OnGuardStateChanged(TunGuardSnapshot snap)
    {
        Dispatcher.BeginInvoke(() =>
        {
            _suppress = true;
            ChkTunGuardModal.IsChecked = snap.GuardEnabled;
            _suppress = false;
            TxtTunToast.Text = snap.LastEventText;
            RefreshAll();
        });
    }

    private void RefreshAll()
    {
        var adapters = TunGuardService.GetActiveAdapters();
        IcAdapters.ItemsSource = adapters.Select(a => new AdapterVm
        {
            Name = a.Name,
            Description = a.Description,
            InterfaceIndex = a.InterfaceIndex,
            IsPhysical = a.IsPhysical,
            ForwardingEnabled = a.ForwardingEnabled,
            Metric = a.Metric
        }).ToList();

        var suspects = TunGuardService.GetSuspectStatuses();
        IcSuspects.ItemsSource = suspects.Select(s => new SuspectVm
        {
            Name = s.Name,
            Running = s.Running,
            Count = s.Count
        }).ToList();

        var files = TunGuardService.ListRecentIncidentFiles(15);
        LbIncidents.ItemsSource = files.Count > 0
            ? files.Select(Path.GetFileName).ToList()
            : new List<string> { "暂无篡改拦截记录" };
    }

    private void ChkTunGuardModal_Changed(object sender, RoutedEventArgs e)
    {
        if (_suppress) return;
        bool on = ChkTunGuardModal.IsChecked == true;
        _engine.TunGuard.SetEnabled(on);
        TxtTunToast.Text = on ? "已开启后台 TUN 转发守护（每 1s 内核检测一次，篡改秒压制）" : "已关闭后台守护（零轮询、零开销）";
    }

    private void BtnRefreshTun_Click(object sender, RoutedEventArgs e)
    {
        RefreshAll();
        TxtTunToast.Text = "已刷新网卡与嫌疑进程状态";
    }

    private void BtnToggleForwarding_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button btn || btn.Tag is not AdapterVm vm) return;
        bool next = !vm.ForwardingEnabled;
        var (ok, msg) = TunGuardService.SetForwarding(vm.InterfaceIndex, next);
        TxtTunToast.Text = $"[{vm.Name}] {msg}";
        TxtTunToast.Foreground = ok ? ThemeManager.GetBrush("AccentGreen") : ThemeManager.GetBrush("AccentAmber");
        RefreshAll();
    }

    private void BtnOpenLogs_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Directory.CreateDirectory(TunGuardService.IncidentsDir);
            Process.Start(new ProcessStartInfo
            {
                FileName = TunGuardService.IncidentsDir,
                UseShellExecute = true
            });
        }
        catch { }
    }

    private void LbIncidents_DoubleClick(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (LbIncidents.SelectedItem is not string name || !name.EndsWith(".log", StringComparison.OrdinalIgnoreCase))
            return;
        string path = Path.Combine(TunGuardService.IncidentsDir, name);
        if (File.Exists(path))
        {
            try
            {
                Process.Start(new ProcessStartInfo { FileName = path, UseShellExecute = true });
            }
            catch { }
        }
    }
}
