using System.Diagnostics;
using System.Runtime.InteropServices;

namespace OmniPortal.Core.Telemetry;

public readonly record struct RamSnapshot(double UsedGb, double TotalGb, double FreeGb, int UsedPercent);

public sealed record ProcessEntry(
    string Name,
    int InstanceCount,
    int VramMb,
    int RamMb,
    bool IsThrottled);

/// <summary>
/// Ultra-fast zero-bloat process & GPU VRAM scanner:
/// - Single-call NtQuerySystemInformation(5) reading WorkingSetPrivateSize (offset 0x08, exact 1:1 Task Manager match)
/// - Direct D3DKMTQueryStatistics(PROCESS_SEGMENT_GROUP / LOCAL) for per-process Dedicated VRAM
/// </summary>
public sealed class ProcessScanner : IDisposable
{
    private const uint PROCESS_QUERY_INFORMATION = 0x0400;
    private const int D3DKMT_QUERYSTATISTICS_PROCESS_SEGMENT_GROUP = 9;
    private const int D3DKMT_MEMORY_SEGMENT_GROUP_LOCAL = 0;
    private const int SystemProcessInformation = 5;
    private const uint STATUS_INFO_LENGTH_MISMATCH = 0xC0000004;

    [StructLayout(LayoutKind.Sequential)]
    private struct LUID { public uint LowPart; public int HighPart; }

    [StructLayout(LayoutKind.Sequential)]
    private struct D3DKMT_ENUMADAPTERS2 { public uint NumAdapters; public IntPtr pAdapters; }

    [StructLayout(LayoutKind.Sequential)]
    private struct D3DKMT_ADAPTERINFO
    {
        public uint hAdapter;
        public LUID AdapterLuid;
        public uint NumOfSources;
        public int bPresentMoveRegionsPreferred;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct D3DKMT_CLOSEADAPTER { public uint hAdapter; }

    [StructLayout(LayoutKind.Sequential)]
    private struct MEMORYSTATUSEX
    {
        public uint dwLength;
        public uint dwMemoryLoad;
        public ulong ullTotalPhys;
        public ulong ullAvailPhys;
        public ulong ullTotalPageFile;
        public ulong ullAvailPageFile;
        public ulong ullTotalVirtual;
        public ulong ullAvailVirtual;
        public ulong ullAvailExtendedVirtual;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GlobalMemoryStatusEx(ref MEMORYSTATUSEX lpBuffer);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint desiredAccess, bool inheritHandle, int processId);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr handle);

    [DllImport("ntdll.dll")]
    private static extern uint NtQuerySystemInformation(int infoClass, IntPtr buffer, uint length, out uint returnLength);

    [DllImport("gdi32.dll")]
    private static extern int D3DKMTEnumAdapters2(ref D3DKMT_ENUMADAPTERS2 arg);

    [DllImport("gdi32.dll")]
    private static extern int D3DKMTCloseAdapter(ref D3DKMT_CLOSEADAPTER arg);

    [DllImport("gdi32.dll")]
    private static extern int D3DKMTQueryStatistics(IntPtr arg);

    private static readonly HashSet<string> ProtectedNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "System", "Idle", "Registry", "Secure System", "Memory Compression",
        "smss", "csrss", "wininit", "services", "lsass", "winlogon", "dwm",
        "fontdrvhost", "explorer", "svchost", "SearchHost", "StartMenuExperienceHost",
        "ShellExperienceHost", "TextInputHost", "ShellHost", "ApplicationFrameHost",
        "dllhost", "WmiPrvSE", "conhost", "audiodg", "ctfmon", "sihost", "taskhostw",
        "RuntimeBroker", "SecurityHealthService", "SecurityHealthSystray", "MsMpEng",
        "HipsDaemon", "HipsTray", "wsctrlsvc", "clash-verge", "clash-verge-service", "verge-mihomo", "mihomo",
        "OmniPortal", "GameModePortal", "TDPC", "nvcontainer", "NVDisplay.Container", "Start11_64", "Start11Srv"
    };

    private LUID _primaryLuid;
    private bool _luidResolved;
    private IntPtr _queryBuf;
    private IntPtr _sysInfoBuf;
    private uint _sysInfoBufLen;
    private readonly object _lock = new();
    private bool _disposed;

    public ProcessScanner()
    {
        _queryBuf = Marshal.AllocHGlobal(1024);
        _sysInfoBufLen = 512 * 1024;
        _sysInfoBuf = Marshal.AllocHGlobal((int)_sysInfoBufLen);
    }

    public static bool IsProtected(string processName) => ProtectedNames.Contains(processName);

    public static RamSnapshot SampleRam()
    {
        var ms = new MEMORYSTATUSEX { dwLength = (uint)Marshal.SizeOf<MEMORYSTATUSEX>() };
        if (GlobalMemoryStatusEx(ref ms))
        {
            double totalGb = ms.ullTotalPhys / (1024.0 * 1024.0 * 1024.0);
            double freeGb = ms.ullAvailPhys / (1024.0 * 1024.0 * 1024.0);
            double usedGb = Math.Max(0, totalGb - freeGb);
            return new RamSnapshot(Math.Round(usedGb, 1), Math.Round(totalGb, 1), Math.Round(freeGb, 1), (int)ms.dwMemoryLoad);
        }
        return new RamSnapshot(0, 0, 0, 0);
    }

    private unsafe void ZeroQueryBuf() => new Span<byte>((void*)_queryBuf, 1024).Clear();

    private void ResolvePrimaryAdapterLuid()
    {
        if (_luidResolved || _disposed) return;

        try
        {
            var ea = new D3DKMT_ENUMADAPTERS2();
            if (D3DKMTEnumAdapters2(ref ea) != 0 || ea.NumAdapters == 0) return;

            int infoSz = Marshal.SizeOf<D3DKMT_ADAPTERINFO>();
            ea.pAdapters = Marshal.AllocHGlobal((int)(ea.NumAdapters * infoSz));
            IntPtr selfHandle = Process.GetCurrentProcess().Handle;
            try
            {
                if (D3DKMTEnumAdapters2(ref ea) != 0) return;

                ulong bestBudget = 0;
                LUID bestLuid = default;

                for (int i = 0; i < ea.NumAdapters; i++)
                {
                    var info = Marshal.PtrToStructure<D3DKMT_ADAPTERINFO>(IntPtr.Add(ea.pAdapters, i * infoSz));
                    var cl = new D3DKMT_CLOSEADAPTER { hAdapter = info.hAdapter };
                    D3DKMTCloseAdapter(ref cl);

                    ZeroQueryBuf();
                    Marshal.WriteInt32(_queryBuf, 0, D3DKMT_QUERYSTATISTICS_PROCESS_SEGMENT_GROUP);
                    Marshal.WriteInt32(_queryBuf, 4, (int)info.AdapterLuid.LowPart);
                    Marshal.WriteInt32(_queryBuf, 8, info.AdapterLuid.HighPart);
                    Marshal.WriteIntPtr(_queryBuf, 0x10, selfHandle);
                    Marshal.WriteInt32(_queryBuf, 0x320, D3DKMT_MEMORY_SEGMENT_GROUP_LOCAL);

                    if (D3DKMTQueryStatistics(_queryBuf) == 0)
                    {
                        ulong budget = (ulong)Marshal.ReadInt64(_queryBuf, 0x18);
                        if (budget > bestBudget)
                        {
                            bestBudget = budget;
                            bestLuid = info.AdapterLuid;
                        }
                    }
                }

                if (bestBudget > 0)
                {
                    _primaryLuid = bestLuid;
                    _luidResolved = true;
                }
            }
            finally
            {
                Marshal.FreeHGlobal(ea.pAdapters);
            }
        }
        catch { }
    }

    private ulong QueryProcessDedicatedVramBytes(int pid)
    {
        if (!_luidResolved || _disposed) return 0;

        IntPtr h = OpenProcess(PROCESS_QUERY_INFORMATION, false, pid);
        if (h == IntPtr.Zero) return 0;
        try
        {
            ZeroQueryBuf();
            Marshal.WriteInt32(_queryBuf, 0, D3DKMT_QUERYSTATISTICS_PROCESS_SEGMENT_GROUP);
            Marshal.WriteInt32(_queryBuf, 4, (int)_primaryLuid.LowPart);
            Marshal.WriteInt32(_queryBuf, 8, _primaryLuid.HighPart);
            Marshal.WriteIntPtr(_queryBuf, 0x10, h);
            Marshal.WriteInt32(_queryBuf, 0x320, D3DKMT_MEMORY_SEGMENT_GROUP_LOCAL);

            if (D3DKMTQueryStatistics(_queryBuf) == 0)
                return (ulong)Marshal.ReadInt64(_queryBuf, 0x20);

            return 0;
        }
        finally
        {
            CloseHandle(h);
        }
    }

    public List<ProcessEntry> SampleProcesses(IReadOnlySet<int> throttledPids)
    {
        var grouped = new Dictionary<string, (int count, ulong vramBytes, long ramBytes, bool throttled)>(StringComparer.OrdinalIgnoreCase);

        lock (_lock)
        {
            if (_disposed) return new List<ProcessEntry>();
            ResolvePrimaryAdapterLuid();

            uint status;
            uint needed = 0;
            while ((status = NtQuerySystemInformation(SystemProcessInformation, _sysInfoBuf, _sysInfoBufLen, out needed)) == STATUS_INFO_LENGTH_MISMATCH)
            {
                _sysInfoBufLen = Math.Max(needed + 65536, _sysInfoBufLen * 2);
                Marshal.FreeHGlobal(_sysInfoBuf);
                _sysInfoBuf = Marshal.AllocHGlobal((int)_sysInfoBufLen);
            }
            if (status != 0) return new List<ProcessEntry>();

            int offset = 0;
            while (true)
            {
                IntPtr entry = IntPtr.Add(_sysInfoBuf, offset);
                uint nextOff = (uint)Marshal.ReadInt32(entry, 0);
                int pid = (int)Marshal.ReadIntPtr(entry, 0x50);
                ushort nameLenBytes = (ushort)Marshal.ReadInt16(entry, 0x38);
                IntPtr namePtr = Marshal.ReadIntPtr(entry, 0x40);
                long privWsBytes = Marshal.ReadInt64(entry, 0x08);
                if (privWsBytes < 0) privWsBytes = 0;

                if (pid > 4 && nameLenBytes > 0 && namePtr != IntPtr.Zero)
                {
                    string rawName = Marshal.PtrToStringUni(namePtr, nameLenBytes / 2);
                    string name = rawName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
                        ? rawName[..^4]
                        : rawName;

                    if (!ProtectedNames.Contains(name))
                    {
                        ulong vram = QueryProcessDedicatedVramBytes(pid);
                        bool isThrottled = throttledPids.Contains(pid);

                        if (grouped.TryGetValue(name, out var cur))
                            grouped[name] = (cur.count + 1, cur.vramBytes + vram, cur.ramBytes + privWsBytes, cur.throttled || isThrottled);
                        else
                            grouped[name] = (1, vram, privWsBytes, isThrottled);
                    }
                }

                if (nextOff == 0) break;
                offset += (int)nextOff;
            }
        }

        return grouped
            .Select(kv => new ProcessEntry(
                kv.Key,
                kv.Value.count,
                (int)(kv.Value.vramBytes / (1024UL * 1024UL)),
                (int)(kv.Value.ramBytes / (1024L * 1024L)),
                kv.Value.throttled))
            .Where(e => e.VramMb >= 8 || e.RamMb >= 25)
            .OrderByDescending(e => e.VramMb)
            .ThenByDescending(e => e.RamMb)
            .ToList();
    }

    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed) return;
            _disposed = true;
            if (_queryBuf != IntPtr.Zero) { Marshal.FreeHGlobal(_queryBuf); _queryBuf = IntPtr.Zero; }
            if (_sysInfoBuf != IntPtr.Zero) { Marshal.FreeHGlobal(_sysInfoBuf); _sysInfoBuf = IntPtr.Zero; }
        }
    }
}
