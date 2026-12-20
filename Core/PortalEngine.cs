using System.Timers;
using OmniPortal.Core.Cooler;
using OmniPortal.Core.Display;
using OmniPortal.Core.Memory;
using OmniPortal.Core.Network;
using OmniPortal.Core.Power;
using OmniPortal.Core.Telemetry;
using OmniPortal.Core.Throttle;

namespace OmniPortal.Core;

public readonly record struct TelemetryFrame(
    GpuSnapshot Gpu,
    RamSnapshot Ram,
    string ActivePowerPlan,
    bool InGameMode,
    string ModeReason,
    int ThrottledCount,
    string AutoStatusText);

public sealed class PortalEngine : IDisposable
{
    public AppConfig Config { get; }
    public DisplayControlService Display { get; } = new();
    public Bs1CoolerService Cooler { get; }
    public TunGuardService TunGuard { get; }

    private readonly NvmlMonitor _nvml = new();
    private readonly ProcessScanner _scanner = new();
    private readonly ProcessThrottler _throttler = new();
    private readonly System.Timers.Timer _heartbeat;

    private bool _inGameMode;
    private string _modeReason = "";
    private DateTime? _highPowerSince;
    private DateTime? _lowPowerSince;
    private int _tickCount;
    private bool _disposed;

    public bool InGameMode => _inGameMode;
    public string ModeReason => _modeReason;

    public event Action<TelemetryFrame>? TelemetryUpdated;
    public event Action<string, bool>? StatusNotification;

    public PortalEngine()
    {
        Config = AppConfig.Load();
        Cooler = new Bs1CoolerService(Config);
        Cooler.Start();
        TunGuard = new TunGuardService(Config);
        TunGuard.IncidentAlert += msg => StatusNotification?.Invoke(msg, false);
        EnforceDailyThrottles();
        _heartbeat = new System.Timers.Timer(2000) { AutoReset = true };
        _heartbeat.Elapsed += OnHeartbeat;
        _heartbeat.Start();
    }

    public int EnforceDailyThrottles()
    {
        int count = 0;
        foreach (var name in Config.DailyThrottleList.ToArray())
            count += _throttler.ThrottleByName(name);
        return count;
    }

    private void OnHeartbeat(object? sender, ElapsedEventArgs e)
    {
        if (_disposed) return;
        _tickCount++;

        var gpu = _nvml.Sample();
        var ram = ProcessScanner.SampleRam();

        if (_tickCount % 3 == 0)
        {
            _throttler.PruneExitedPids();
            EnforceDailyThrottles();
            if (_inGameMode)
            {
                foreach (var name in Config.ThrottleList.ToArray())
                    _throttler.ThrottleByName(name);
            }
        }

        string autoStatus = ProcessAutoDetect(gpu);
        string activePlan = PowerPlanService.GetActiveSchemeName();
        Cooler.Tick(gpu.Available ? gpu.TempC : 0, _inGameMode);

        TelemetryUpdated?.Invoke(new TelemetryFrame(
            gpu, ram, activePlan, _inGameMode, _modeReason,
            _throttler.ActiveThrottledCount, autoStatus));
    }

    public TelemetryFrame SampleNow()
    {
        var gpu = _nvml.Sample();
        var ram = ProcessScanner.SampleRam();
        string activePlan = PowerPlanService.GetActiveSchemeName();
        return new TelemetryFrame(
            gpu, ram, activePlan, _inGameMode, _modeReason,
            _throttler.ActiveThrottledCount,
            Config.AutoDetectEnabled ? "自动检测已开启" : "自动检测关闭");
    }

    public List<ProcessEntry> SampleProcesses()
    {
        _throttler.PruneExitedPids();
        return _scanner.SampleProcesses(_throttler.SnapshotThrottledPids());
    }

    private string ProcessAutoDetect(GpuSnapshot gpu)
    {
        if (!Config.AutoDetectEnabled || !gpu.Available)
        {
            _highPowerSince = null;
            _lowPowerSince = null;
            return Config.AutoDetectEnabled ? "GPU 遥测不可用" : "自动检测关闭";
        }

        var now = DateTime.UtcNow;
        if (!_inGameMode)
        {
            if (gpu.Watts > Config.EnterWatts)
            {
                _highPowerSince ??= now;
                int elapsed = (int)(now - _highPowerSince.Value).TotalSeconds;
                if (elapsed >= Config.EnterSeconds)
                {
                    EnterGameMode("自动", allowCleanMem: false);
                    return "已自动进入游戏模式";
                }
                return $"高功耗检测 {elapsed}/{Config.EnterSeconds}s";
            }
            _highPowerSince = null;
            return $"待机监测中 (>{Config.EnterWatts}W)";
        }

        if (_modeReason == "自动")
        {
            if (gpu.Watts < Config.ExitWatts)
            {
                _lowPowerSince ??= now;
                int elapsed = (int)(now - _lowPowerSince.Value).TotalSeconds;
                if (elapsed >= Config.ExitSeconds)
                {
                    ExitGameMode("自动");
                    return "已自动恢复日常模式";
                }
                return $"低功耗回落 {elapsed}/{Config.ExitSeconds}s";
            }
            _lowPowerSince = null;
            return $"自动游戏模式中 (<{Config.ExitWatts}W 恢复)";
        }

        return "手动游戏模式（自动退出已暂停）";
    }

    public string EnterGameMode(string reason, bool allowCleanMem)
    {
        var parts = new List<string>();
        if (PowerPlanService.SetActiveByName(Config.GamePlanName))
            parts.Add($"电源→{Config.GamePlanName}");

        int count = 0;
        foreach (var name in Config.ThrottleList.ToArray())
            count += _throttler.ThrottleByName(name);
        foreach (var name in Config.DailyThrottleList.ToArray())
            count += _throttler.ThrottleByName(name);
        parts.Add($"压制 {count} 个实例");

        if (allowCleanMem && Config.CleanMemoryOnManual)
            parts.Add(ProcessThrottler.TriggerOneTimeMemoryClean(allowElevate: true).Summary);
        else if (!allowCleanMem)
            parts.Add("跳过自动清内存(防卡顿)");

        _inGameMode = true;
        _modeReason = reason;
        _highPowerSince = null;
        _lowPowerSince = null;

        string msg = $"已进入游戏模式（{reason}）：{string.Join(" · ", parts)}";
        StatusNotification?.Invoke(msg, true);
        return msg;
    }

    public string ExitGameMode(string reason)
    {
        var parts = new List<string>();
        if (PowerPlanService.SetActiveByName(Config.NormalPlanName))
            parts.Add($"电源→{Config.NormalPlanName}");

        var dailyKeep = new HashSet<string>(Config.DailyThrottleList, StringComparer.OrdinalIgnoreCase);
        int restored = _throttler.RestoreExcept(dailyKeep);
        parts.Add(dailyKeep.Count > 0
            ? $"恢复 {restored} 个游戏压制实例（保留日常压制）"
            : $"恢复 {restored} 个实例");

        _inGameMode = false;
        _modeReason = "";
        _highPowerSince = null;
        _lowPowerSince = null;

        string msg = $"已恢复日常模式（{reason}）：{string.Join(" · ", parts)}";
        StatusNotification?.Invoke(msg, true);
        return msg;
    }

    public string AddToThrottleList(string processName)
    {
        if (string.IsNullOrWhiteSpace(processName) || ProcessScanner.IsProtected(processName))
            return "系统保护进程不可加入名单";

        Config.DailyThrottleList.RemoveAll(x => string.Equals(x, processName, StringComparison.OrdinalIgnoreCase));
        if (!Config.ThrottleList.Contains(processName, StringComparer.OrdinalIgnoreCase))
        {
            Config.ThrottleList.Add(processName);
            Config.Save();
        }

        if (_inGameMode)
        {
            int n = _throttler.ThrottleByName(processName);
            return $"已加入【游戏压制】并立即压制：{processName}（{n} 个实例）";
        }
        return $"已加入【游戏压制】名单：{processName}（进入游戏模式时生效）";
    }

    public string RemoveFromThrottleList(string processName)
    {
        Config.ThrottleList.RemoveAll(x => string.Equals(x, processName, StringComparison.OrdinalIgnoreCase));
        Config.Save();
        int n = _throttler.RestoreByName(processName);
        return n > 0
            ? $"已移出【游戏压制】并恢复：{processName}（{n} 个实例）"
            : $"已移出【游戏压制】名单：{processName}";
    }

    public string AddToDailyThrottleList(string processName)
    {
        if (string.IsNullOrWhiteSpace(processName) || ProcessScanner.IsProtected(processName))
            return "系统保护进程不可加入名单";

        Config.ThrottleList.RemoveAll(x => string.Equals(x, processName, StringComparison.OrdinalIgnoreCase));
        if (!Config.DailyThrottleList.Contains(processName, StringComparer.OrdinalIgnoreCase))
        {
            Config.DailyThrottleList.Add(processName);
            Config.Save();
        }

        int n = _throttler.ThrottleByName(processName);
        return n > 0
            ? $"已加入【日常压制】并立即生效：{processName}（{n} 个实例）"
            : $"已加入【日常压制】名单：{processName}（启动后自动持续压制）";
    }

    public string RemoveFromDailyThrottleList(string processName)
    {
        Config.DailyThrottleList.RemoveAll(x => string.Equals(x, processName, StringComparison.OrdinalIgnoreCase));
        Config.Save();
        int n = _throttler.RestoreByName(processName);
        return n > 0
            ? $"已移出【日常压制】并恢复：{processName}（{n} 个实例）"
            : $"已移出【日常压制】名单：{processName}";
    }

    public CleanResult CleanMemoryOnce(bool allowElevate = true) =>
        ProcessThrottler.TriggerOneTimeMemoryClean(allowElevate);

    public (bool ok, string msg) KillProcess(string name) => ProcessThrottler.KillByName(name);

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _heartbeat.Stop();
        _heartbeat.Dispose();
        TunGuard.Dispose();
        Cooler.Dispose();
        Display.Dispose();
        _scanner.Dispose();
        _nvml.Dispose();
    }
}
