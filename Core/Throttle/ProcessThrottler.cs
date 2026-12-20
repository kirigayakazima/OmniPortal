using System.Diagnostics;
using System.Runtime.InteropServices;
using OmniPortal.Core.Memory;
using OmniPortal.Core.Telemetry;

namespace OmniPortal.Core.Throttle;

public sealed class ProcessThrottler
{
    private const uint PROCESS_SET_INFORMATION = 0x0200;
    private const int ProcessPowerThrottling = 4;
    private const uint PROCESS_POWER_THROTTLING_EXECUTION_SPEED = 0x1;

    [StructLayout(LayoutKind.Sequential)]
    private struct PROCESS_POWER_THROTTLING_STATE
    {
        public uint Version;
        public uint ControlMask;
        public uint StateMask;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint desiredAccess, bool inheritHandle, int processId);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr handle);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetProcessInformation(IntPtr process, int infoClass, ref PROCESS_POWER_THROTTLING_STATE info, int size);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetProcessWorkingSetSizeEx(IntPtr process, nint minSize, nint maxSize, uint flags);

    private readonly Dictionary<int, string> _throttledPids = new();
    private readonly object _lock = new();

    public IReadOnlySet<int> SnapshotThrottledPids()
    {
        lock (_lock) { return new HashSet<int>(_throttledPids.Keys); }
    }

    public int ActiveThrottledCount
    {
        get { lock (_lock) { return _throttledPids.Count; } }
    }

    private static bool SetEcoQoS(int pid, bool enable)
    {
        IntPtr h = OpenProcess(PROCESS_SET_INFORMATION, false, pid);
        if (h == IntPtr.Zero) return false;
        try
        {
            var state = new PROCESS_POWER_THROTTLING_STATE
            {
                Version = 1,
                ControlMask = PROCESS_POWER_THROTTLING_EXECUTION_SPEED,
                StateMask = enable ? PROCESS_POWER_THROTTLING_EXECUTION_SPEED : 0u
            };
            return SetProcessInformation(h, ProcessPowerThrottling, ref state, Marshal.SizeOf<PROCESS_POWER_THROTTLING_STATE>());
        }
        finally
        {
            CloseHandle(h);
        }
    }

    public int ThrottleByName(string processName)
    {
        if (string.IsNullOrWhiteSpace(processName) || ProcessScanner.IsProtected(processName))
            return 0;

        int affected = 0;
        foreach (var p in Process.GetProcessesByName(processName))
        {
            try
            {
                int pid = p.Id;
                try { p.PriorityClass = ProcessPriorityClass.BelowNormal; } catch { }
                SetEcoQoS(pid, true);
                lock (_lock) { _throttledPids[pid] = processName; }
                affected++;
            }
            catch { }
            finally { p.Dispose(); }
        }
        return affected;
    }

    public int RestoreByName(string processName)
    {
        int restored = 0;
        foreach (var p in Process.GetProcessesByName(processName))
        {
            try
            {
                int pid = p.Id;
                bool wasTracked;
                lock (_lock) { wasTracked = _throttledPids.Remove(pid); }
                if (wasTracked)
                {
                    try { p.PriorityClass = ProcessPriorityClass.Normal; } catch { }
                    SetEcoQoS(pid, false);
                    restored++;
                }
            }
            catch { }
            finally { p.Dispose(); }
        }
        return restored;
    }

    public int RestoreExcept(IReadOnlySet<string>? keepNames)
    {
        List<int> toRestore;
        lock (_lock)
        {
            toRestore = new List<int>();
            foreach (var kv in _throttledPids.ToArray())
            {
                if (keepNames != null && keepNames.Contains(kv.Value))
                    continue;
                toRestore.Add(kv.Key);
                _throttledPids.Remove(kv.Key);
            }
        }

        int restored = 0;
        foreach (int pid in toRestore)
        {
            try
            {
                using var p = Process.GetProcessById(pid);
                try { p.PriorityClass = ProcessPriorityClass.Normal; } catch { }
                SetEcoQoS(pid, false);
                restored++;
            }
            catch { }
        }
        return restored;
    }

    public void PruneExitedPids()
    {
        int[] pids;
        lock (_lock) { pids = _throttledPids.Keys.ToArray(); }
        foreach (int pid in pids)
        {
            try
            {
                using var p = Process.GetProcessById(pid);
                if (p.HasExited)
                {
                    lock (_lock) { _throttledPids.Remove(pid); }
                }
            }
            catch
            {
                lock (_lock) { _throttledPids.Remove(pid); }
            }
        }
    }

    public static (bool ok, string message) KillByName(string processName)
    {
        if (ProcessScanner.IsProtected(processName))
            return (false, $"{processName} 受系统保护，禁止结束");

        var procs = Process.GetProcessesByName(processName);
        if (procs.Length == 0)
            return (false, $"{processName} 已不在运行");

        int killed = 0;
        string? err = null;
        foreach (var p in procs)
        {
            try { p.Kill(); killed++; }
            catch (Exception ex) { err = ex.Message; }
            finally { p.Dispose(); }
        }
        return killed > 0
            ? (true, $"已结束 {processName}（{killed} 个实例）")
            : (false, $"结束失败（可能需管理员权限）：{err}");
    }

    public static CleanResult TriggerOneTimeMemoryClean(bool allowElevate = true) =>
        NativeMemoryCleaner.CleanMemory(allowElevate);

    public static void TrimSelfWorkingSet()
    {
        try
        {
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, true, true);
            GC.WaitForPendingFinalizers();
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, true, true);
            SetProcessWorkingSetSizeEx(Process.GetCurrentProcess().Handle, -1, -1, 0);
        }
        catch { }
    }
}
