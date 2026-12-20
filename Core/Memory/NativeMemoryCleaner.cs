using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Principal;
using OmniPortal.Core.Telemetry;

namespace OmniPortal.Core.Memory;

public readonly record struct CleanResult(
    bool UsedKernelClean,
    double BeforeUsedGb,
    double AfterUsedGb,
    double FreedGb,
    string Summary);

/// <summary>
/// Native Windows NT kernel memory-list cleaner (replaces Mem Reduct with 0 external exe dependency).
/// </summary>
public static class NativeMemoryCleaner
{
    private const uint TOKEN_ADJUST_PRIVILEGES = 0x0020;
    private const uint TOKEN_QUERY = 0x0008;
    private const uint SE_PRIVILEGE_ENABLED = 0x00000002;

    private const int SystemFileCacheInformation = 21;
    private const int SystemMemoryListInformation = 80;

    private const int MemoryEmptyWorkingSets = 2;
    private const int MemoryFlushModifiedList = 3;
    private const int MemoryPurgeStandbyList = 4;
    private const int MemoryPurgeLowPriorityStandbyList = 5;

    private const uint PROCESS_SET_QUOTA = 0x0100;
    private const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;

    [StructLayout(LayoutKind.Sequential)]
    private struct LUID { public uint LowPart; public int HighPart; }

    [StructLayout(LayoutKind.Sequential)]
    private struct TOKEN_PRIVILEGES
    {
        public uint PrivilegeCount;
        public LUID Luid;
        public uint Attributes;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SYSTEM_FILECACHE_INFORMATION
    {
        public nuint CurrentSize;
        public nuint PeakSize;
        public uint PageFaultCount;
        public nuint MinimumWorkingSet;
        public nuint MaximumWorkingSet;
        public nuint CurrentSizeIncludingTransitionInPages;
        public nuint PeakSizeIncludingTransitionInPages;
        public uint TransitionRePurposeCount;
        public uint Flags;
    }

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool OpenProcessToken(IntPtr processHandle, uint desiredAccess, out IntPtr tokenHandle);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool LookupPrivilegeValueW(string? systemName, string name, out LUID luid);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool AdjustTokenPrivileges(IntPtr tokenHandle, bool disableAllPrivileges, ref TOKEN_PRIVILEGES newState, uint bufferLength, IntPtr previousState, IntPtr returnLength);

    [DllImport("ntdll.dll")]
    private static extern uint NtSetSystemInformation(int infoClass, IntPtr info, uint infoLength);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint desiredAccess, bool inheritHandle, int processId);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr handle);

    [DllImport("psapi.dll", SetLastError = true)]
    private static extern bool EmptyWorkingSet(IntPtr process);

    public static bool IsElevated()
    {
        try
        {
            using var id = WindowsIdentity.GetCurrent();
            return new WindowsPrincipal(id).IsInRole(WindowsBuiltInRole.Administrator);
        }
        catch
        {
            return false;
        }
    }

    private static bool EnablePrivilege(string privilegeName)
    {
        if (!OpenProcessToken(Process.GetCurrentProcess().Handle, TOKEN_ADJUST_PRIVILEGES | TOKEN_QUERY, out var token))
            return false;

        try
        {
            if (!LookupPrivilegeValueW(null, privilegeName, out var luid))
                return false;

            var tp = new TOKEN_PRIVILEGES
            {
                PrivilegeCount = 1,
                Luid = luid,
                Attributes = SE_PRIVILEGE_ENABLED
            };

            return AdjustTokenPrivileges(token, false, ref tp, 0, IntPtr.Zero, IntPtr.Zero) &&
                   Marshal.GetLastWin32Error() == 0;
        }
        finally
        {
            CloseHandle(token);
        }
    }

    private static bool IssueMemoryListCommand(int command)
    {
        IntPtr buf = Marshal.AllocHGlobal(sizeof(int));
        try
        {
            Marshal.WriteInt32(buf, command);
            return NtSetSystemInformation(SystemMemoryListInformation, buf, sizeof(int)) == 0;
        }
        finally
        {
            Marshal.FreeHGlobal(buf);
        }
    }

    private static bool FlushSystemFileCache()
    {
        int sz = Marshal.SizeOf<SYSTEM_FILECACHE_INFORMATION>();
        IntPtr buf = Marshal.AllocHGlobal(sz);
        try
        {
            var info = new SYSTEM_FILECACHE_INFORMATION
            {
                MinimumWorkingSet = unchecked((nuint)(-1)),
                MaximumWorkingSet = unchecked((nuint)(-1))
            };
            Marshal.StructureToPtr(info, buf, false);
            return NtSetSystemInformation(SystemFileCacheInformation, buf, (uint)sz) == 0;
        }
        finally
        {
            Marshal.FreeHGlobal(buf);
        }
    }

    public static int ExecuteKernelPurgeInProcess()
    {
        int okCount = 0;

        if (EnablePrivilege("SeIncreaseQuotaPrivilege"))
        {
            if (FlushSystemFileCache()) okCount++;
        }

        if (EnablePrivilege("SeProfileSingleProcessPrivilege"))
        {
            if (IssueMemoryListCommand(MemoryEmptyWorkingSets)) okCount++;
            if (IssueMemoryListCommand(MemoryFlushModifiedList)) okCount++;
            if (IssueMemoryListCommand(MemoryPurgeLowPriorityStandbyList)) okCount++;
            if (IssueMemoryListCommand(MemoryPurgeStandbyList)) okCount++;
        }

        TrimUserWorkingSets();
        return okCount;
    }

    private static int TrimUserWorkingSets()
    {
        int trimmed = 0;
        foreach (var p in Process.GetProcesses())
        {
            try
            {
                IntPtr h = OpenProcess(PROCESS_SET_QUOTA | PROCESS_QUERY_LIMITED_INFORMATION, false, p.Id);
                if (h != IntPtr.Zero)
                {
                    try { if (EmptyWorkingSet(h)) trimmed++; }
                    finally { CloseHandle(h); }
                }
            }
            catch { }
            finally { p.Dispose(); }
        }
        return trimmed;
    }

    public static CleanResult CleanMemory(bool allowElevate = true)
    {
        var before = ProcessScanner.SampleRam();
        bool kernelDone = false;

        if (IsElevated())
        {
            kernelDone = ExecuteKernelPurgeInProcess() > 0;
        }
        else if (allowElevate)
        {
            string? exePath = Environment.ProcessPath;
            if (!string.IsNullOrEmpty(exePath))
            {
                try
                {
                    using var helper = Process.Start(new ProcessStartInfo
                    {
                        FileName = exePath,
                        Arguments = "--clean-only",
                        UseShellExecute = true,
                        Verb = "runas",
                        WindowStyle = ProcessWindowStyle.Hidden
                    });
                    if (helper != null)
                    {
                        helper.WaitForExit(8000);
                        kernelDone = helper.HasExited && helper.ExitCode == 0;
                    }
                }
                catch
                {
                    kernelDone = false;
                }
            }
        }

        if (!kernelDone)
            TrimUserWorkingSets();

        Thread.Sleep(250);
        var after = ProcessScanner.SampleRam();
        double freed = Math.Max(0, Math.Round(before.UsedGb - after.UsedGb, 2));

        string modeLabel = kernelDone ? "内核深度清理" : "用户态轻清理";
        string summary = freed >= 0.05
            ? $"{modeLabel}完成：已用 {before.UsedGb:F1} → {after.UsedGb:F1} GB（释放 {freed:F2} GB）"
            : $"{modeLabel}完成：内存已较干净（当前 {after.UsedGb:F1} / {after.TotalGb:F1} GB）";

        return new CleanResult(kernelDone, before.UsedGb, after.UsedGb, freed, summary);
    }
}
