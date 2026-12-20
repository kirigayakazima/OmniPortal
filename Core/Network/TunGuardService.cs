using System.Diagnostics;
using System.IO;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using System.Text;
using OmniPortal.Core.Memory;

namespace OmniPortal.Core.Network;

public sealed record AdapterForwardingInfo(
    string Name,
    string Description,
    uint InterfaceIndex,
    bool IsPhysical,
    bool ForwardingEnabled,
    uint Metric);

public sealed record SuspectProcessStatus(string Name, bool Running, int Count);

public readonly record struct TunGuardSnapshot(
    bool GuardEnabled,
    string PrimaryAdapterName,
    bool PrimaryForwardingEnabled,
    int InterceptCount,
    string LastEventText);

/// <summary>
/// Zero-WMI, zero-PowerShell native IPv4 forwarding monitor &amp; auto-suppressor via iphlpapi.dll (&lt; 0.05 ms/poll).
/// Default OFF: 0 timers, 0 polling, +0 MB overhead until toggled on by the user.
/// Replaces the standalone 70 MB PowerShell Watch-ForwardingChanges.ps1 window.
/// </summary>
public sealed class TunGuardService : IDisposable
{
    private const ushort AF_INET = 2;

    [StructLayout(LayoutKind.Sequential)]
    private struct MIB_IPINTERFACE_ROW
    {
        public ushort Family;
        public ushort _pad0;
        public uint _pad1;
        public ulong InterfaceLuid;
        public uint InterfaceIndex;
        public uint MaxReassemblySize;
        public ulong InterfaceIdentifier;
        public uint MinRouterAdvertisementInterval;
        public uint MaxRouterAdvertisementInterval;
        public byte AdvertisingEnabled;
        public byte ForwardingEnabled;
        public byte WeakHostSend;
        public byte WeakHostReceive;
        public byte UseAutomaticMetric;
        public byte UseNeighborUnreachabilityDetection;
        public byte ManagedAddressConfigurationSupported;
        public byte OtherStatefulConfigurationSupported;
        public byte AdvertiseDefaultRoute;
        public uint RouterDiscoveryBehavior;
        public uint DadTransmits;
        public uint BaseReachableTime;
        public uint RetransmitTime;
        public uint PathMtuDiscoveryTimeout;
        public uint LinkLocalAddressBehavior;
        public uint LinkLocalAddressTimeout;
        public uint ZoneIndices0, ZoneIndices1, ZoneIndices2, ZoneIndices3, ZoneIndices4, ZoneIndices5, ZoneIndices6, ZoneIndices7;
        public uint ZoneIndices8, ZoneIndices9, ZoneIndices10, ZoneIndices11, ZoneIndices12, ZoneIndices13, ZoneIndices14, ZoneIndices15;
        public uint SitePrefixLength;
        public uint Metric;
        public uint NlMtu;
        public byte Connected;
        public byte SupportsWakeUpPatterns;
        public byte SupportsNeighborDiscovery;
        public byte SupportsRouterDiscovery;
        public uint ReachableTime;
        public byte TransmitOffload;
        public byte ReceiveOffload;
        public byte DisableDefaultRoutes;
    }

    [DllImport("iphlpapi.dll")]
    private static extern void InitializeIpInterfaceEntry(ref MIB_IPINTERFACE_ROW row);

    [DllImport("iphlpapi.dll")]
    private static extern uint GetIpInterfaceEntry(ref MIB_IPINTERFACE_ROW row);

    [DllImport("iphlpapi.dll")]
    private static extern uint SetIpInterfaceEntry(ref MIB_IPINTERFACE_ROW row);

    private static readonly string[] SuspectProcessNames =
    {
        "O+Connect",
        "oplus_remote_service",
        "devicespace",
        "pantaChannelService",
        "oplus_remote_ui",
        "XiaomiPcHost"
    };

    private readonly AppConfig _config;
    private readonly object _lock = new();
    private System.Threading.Timer? _timer;
    private bool _enabled;
    private bool _lastPrimaryForwarding;
    private string _primaryName = "";
    private uint _primaryIndex;
    private int _interceptCount;
    private string _lastEventText = "未开启（零后台开销）";
    private bool _disposed;

    public static string IncidentsDir => Path.Combine(AppContext.BaseDirectory, "tun_incidents");

    public event Action<TunGuardSnapshot>? StateChanged;
    public event Action<string>? IncidentAlert;

    public TunGuardService(AppConfig config)
    {
        _config = config;
        _enabled = config.TunGuardEnabled;
        if (_enabled)
            StartTimer();
    }

    public bool IsEnabled => _enabled;

    public TunGuardSnapshot GetSnapshot()
    {
        lock (_lock)
        {
            return new TunGuardSnapshot(_enabled, _primaryName, _lastPrimaryForwarding, _interceptCount, _lastEventText);
        }
    }

    public void SetEnabled(bool enabled)
    {
        lock (_lock)
        {
            if (_disposed) return;
            _enabled = enabled;
            _config.TunGuardEnabled = enabled;
            _config.Save();

            if (!enabled)
            {
                _timer?.Dispose();
                _timer = null;
                _lastEventText = "已关闭（零后台开销）";
            }
            else
            {
                _lastEventText = "守护中（每 1s 内核检测）";
                StartTimer();
            }
        }

        if (enabled)
            Task.Run(CheckOnce);

        Notify();
    }

    private void StartTimer()
    {
        _timer?.Dispose();
        _timer = new System.Threading.Timer(_ => CheckOnce(), null, 150, 1000);
    }

    private void CheckOnce()
    {
        if (_disposed || !_enabled) return;

        var adapters = GetActiveAdapters();
        var primary = adapters
            .Where(a => a.IsPhysical)
            .OrderBy(a => a.Metric)
            .FirstOrDefault();

        if (primary == null) return;

        bool triggerIncident = false;
        lock (_lock)
        {
            bool changed = _primaryIndex != primary.InterfaceIndex;
            bool wasDisabled = !changed && !_lastPrimaryForwarding;
            _primaryName = primary.Name;
            _primaryIndex = primary.InterfaceIndex;
            _lastPrimaryForwarding = primary.ForwardingEnabled;

            if (primary.ForwardingEnabled && (wasDisabled || changed))
                triggerIncident = true;
        }

        if (triggerIncident)
        {
            var suspects = GetSuspectStatuses();
            bool suppressed = false;
            string suppressMsg = "需管理员权限才能自动压制";

            if (NativeMemoryCleaner.IsElevated())
            {
                var (ok, msg) = SetForwarding(primary.InterfaceIndex, enable: false);
                suppressed = ok;
                suppressMsg = ok ? "已秒级自动压回 Disabled" : msg;
                if (ok)
                {
                    lock (_lock) { _lastPrimaryForwarding = false; }
                }
            }

            string logPath = WriteIncidentLog(primary, suspects, suppressed, suppressMsg);
            int count;
            lock (_lock)
            {
                _interceptCount++;
                count = _interceptCount;
                _lastEventText = $"[{DateTime.Now:HH:mm:ss}] 拦截 {primary.Name} 转发篡改 · {suppressMsg}";
            }

            string alert = $"检测到 [{primary.Name}] IPv4 转发被开启（第 {count} 次），{suppressMsg}。\n证据已写入：{Path.GetFileName(logPath)}";
            IncidentAlert?.Invoke(alert);
            Notify();
        }
    }

    public static List<AdapterForwardingInfo> GetActiveAdapters()
    {
        var list = new List<AdapterForwardingInfo>();
        try
        {
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up) continue;
                if (nic.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;

                IPv4InterfaceProperties? v4;
                try { v4 = nic.GetIPProperties().GetIPv4Properties(); }
                catch { continue; }
                if (v4 == null) continue;

                var row = new MIB_IPINTERFACE_ROW();
                InitializeIpInterfaceEntry(ref row);
                row.Family = AF_INET;
                row.InterfaceIndex = (uint)v4.Index;
                if (GetIpInterfaceEntry(ref row) != 0) continue;

                string name = nic.Name;
                string desc = nic.Description;
                bool isVirtual =
                    name.Contains("vgate", StringComparison.OrdinalIgnoreCase) ||
                    name.Contains("Mihomo", StringComparison.OrdinalIgnoreCase) ||
                    name.Contains("utun", StringComparison.OrdinalIgnoreCase) ||
                    name.Contains("VMware", StringComparison.OrdinalIgnoreCase) ||
                    name.Contains("Loopback", StringComparison.OrdinalIgnoreCase) ||
                    desc.Contains("wintun", StringComparison.OrdinalIgnoreCase) ||
                    desc.Contains("virtual", StringComparison.OrdinalIgnoreCase) ||
                    desc.Contains("tap", StringComparison.OrdinalIgnoreCase) ||
                    desc.Contains("tunnel", StringComparison.OrdinalIgnoreCase) ||
                    desc.Contains("vmware", StringComparison.OrdinalIgnoreCase) ||
                    desc.Contains("hyper-v", StringComparison.OrdinalIgnoreCase);

                bool isPhysical = !isVirtual &&
                    (nic.NetworkInterfaceType == NetworkInterfaceType.Ethernet ||
                     nic.NetworkInterfaceType == NetworkInterfaceType.Wireless80211 ||
                     nic.NetworkInterfaceType == NetworkInterfaceType.GigabitEthernet);

                list.Add(new AdapterForwardingInfo(
                    name, desc, (uint)v4.Index, isPhysical,
                    row.ForwardingEnabled != 0, row.Metric));
            }
        }
        catch { }

        return list
            .OrderByDescending(a => a.IsPhysical)
            .ThenBy(a => a.Metric)
            .ToList();
    }

    public static List<SuspectProcessStatus> GetSuspectStatuses()
    {
        var result = new List<SuspectProcessStatus>();
        foreach (var name in SuspectProcessNames)
        {
            var procs = Process.GetProcessesByName(name);
            result.Add(new SuspectProcessStatus(name, procs.Length > 0, procs.Length));
            foreach (var p in procs) p.Dispose();
        }
        return result;
    }

    public static (bool Ok, string Message) SetForwarding(uint ifIndex, bool enable)
    {
        try
        {
            var row = new MIB_IPINTERFACE_ROW();
            InitializeIpInterfaceEntry(ref row);
            row.Family = AF_INET;
            row.InterfaceIndex = ifIndex;
            uint getRc = GetIpInterfaceEntry(ref row);
            if (getRc != 0)
                return (false, $"读取网卡状态失败（错误码 {getRc}）");

            row.ForwardingEnabled = (byte)(enable ? 1 : 0);
            // SitePrefixLength must be reset on write for AF_INET per MSDN
            row.SitePrefixLength = 0;

            uint setRc = SetIpInterfaceEntry(ref row);
            if (setRc == 0)
                return (true, enable ? "已恢复 IPv4 转发为 Enabled" : "已关闭 IPv4 转发为 Disabled");

            if (setRc == 5)
                return (false, "权限不足，请先点击右上角「管理员模式」");

            return (false, $"修改转发失败（错误码 {setRc}）");
        }
        catch (Exception ex)
        {
            return (false, $"修改转发异常：{ex.Message}");
        }
    }

    public static List<string> ListRecentIncidentFiles(int max = 12)
    {
        try
        {
            if (!Directory.Exists(IncidentsDir)) return new List<string>();
            return Directory.GetFiles(IncidentsDir, "incident-*.log")
                .OrderByDescending(File.GetLastWriteTimeUtc)
                .Take(max)
                .ToList();
        }
        catch
        {
            return new List<string>();
        }
    }

    private static string WriteIncidentLog(AdapterForwardingInfo adapter, List<SuspectProcessStatus> suspects, bool suppressed, string suppressMsg)
    {
        try
        {
            Directory.CreateDirectory(IncidentsDir);
            var now = DateTime.Now;
            var path = Path.Combine(IncidentsDir, $"incident-{now:yyyyMMdd-HHmmss}.log");
            var sb = new StringBuilder();
            sb.AppendLine("==================================================================");
            sb.AppendLine("OmniPortal · TUN IPv4 转发篡改现场证据");
            sb.AppendLine("==================================================================");
            sb.AppendLine($"捕获时刻: {now:yyyy-MM-dd HH:mm:ss.fff}");
            sb.AppendLine($"受影响网卡: {adapter.Name} (Index={adapter.InterfaceIndex}, {adapter.Description})");
            sb.AppendLine($"状态变更: Disabled -> Enabled");
            sb.AppendLine($"自动压制: {(suppressed ? "成功" : "未执行")} ({suppressMsg})");
            sb.AppendLine();
            sb.AppendLine("--- 嫌疑进程快照 ---");
            foreach (var s in suspects)
            {
                sb.AppendLine($"  [{(s.Running ? "运行中" : "未运行")}] {s.Name} (x{s.Count})");
            }
            File.WriteAllText(path, sb.ToString(), Encoding.UTF8);
            return path;
        }
        catch
        {
            return "(写入失败)";
        }
    }

    private void Notify() => StateChanged?.Invoke(GetSnapshot());

    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed) return;
            _disposed = true;
            _timer?.Dispose();
            _timer = null;
        }
    }
}
