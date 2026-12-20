using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32;

namespace OmniPortal.Core.Display;

public sealed class DisplayMonitorInfo
{
    public required string DeviceName { get; init; }
    public required string FriendlyName { get; init; }
    public required bool IsInternal { get; init; }
    public required bool SupportsBrightness { get; init; }
    public int Brightness { get; set; }
    public required int Width { get; init; }
    public required int Height { get; init; }
    public int CurrentHz { get; set; }
    public required IReadOnlyList<int> SupportedHz { get; init; }
    public bool SupportsHdr { get; init; }
    public bool HdrEnabled { get; set; }

    public string SpecLabel => $"{Width}×{Height} · {CurrentHz}Hz";
}

/// <summary>
/// Zero-WMI Native Multi-Monitor Brightness & Refresh Rate Engine (replaces 117 MB Twinkle Tray):
/// - Internal laptop panels: Direct kernel IOCTL (\\.\LCD IOCTL_VIDEO_QUERY/SET_DISPLAY_BRIGHTNESS, ~0.1 ms, 0 WMI)
/// - External monitors: Direct dxva2.dll DDC/CI VCP 0x10 (GetVCPFeatureAndVCPFeatureReply / SetVCPFeature)
/// - Model identification: Direct Registry EDID 0xFC descriptor parser (e.g. "G72plus", "TL160ADMP11-0")
/// - Coalescing background writer queue: silky-smooth 240 FPS slider dragging without blocking UI on I2C bus
/// - Refresh rate control: Direct Win32 EnumDisplaySettingsW / ChangeDisplaySettingsExW
/// </summary>
public sealed class DisplayControlService : IDisposable
{
    private const uint GENERIC_READ = 0x80000000u;
    private const uint GENERIC_WRITE = 0x40000000u;
    private const uint FILE_SHARE_READ_WRITE = 0x00000003u;
    private const uint OPEN_EXISTING = 3u;

    private const uint IOCTL_VIDEO_QUERY_SUPPORTED_BRIGHTNESS = 0x00230494u;
    private const uint IOCTL_VIDEO_QUERY_DISPLAY_BRIGHTNESS = 0x00230498u;
    private const uint IOCTL_VIDEO_SET_DISPLAY_BRIGHTNESS = 0x0023049Cu;
    private const byte DISPLAYPOLICY_BOTH = 0x03;

    private const uint EDD_GET_DEVICE_INTERFACE_NAME = 0x00000001u;
    private const int ENUM_CURRENT_SETTINGS = -1;
    private const int DM_DISPLAYFREQUENCY = 0x00400000;
    private const uint CDS_UPDATEREGISTRY = 0x00000001u;
    private const int DISP_CHANGE_SUCCESSFUL = 0;
    private const byte VCP_BRIGHTNESS = 0x10;

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct MONITORINFOEXW
    {
        public int cbSize;
        public RECT rcMonitor;
        public RECT rcWork;
        public uint dwFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string szDevice;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DISPLAY_DEVICEW
    {
        public int cb;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string DeviceName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string DeviceString;
        public int StateFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string DeviceID;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string DeviceKey;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DEVMODEW
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string dmDeviceName;
        public short dmSpecVersion;
        public short dmDriverVersion;
        public short dmSize;
        public short dmDriverExtra;
        public int dmFields;
        public int dmPositionX;
        public int dmPositionY;
        public int dmDisplayOrientation;
        public int dmDisplayFixedOutput;
        public short dmColor;
        public short dmDuplex;
        public short dmYResolution;
        public short dmTTOption;
        public short dmCollate;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string dmFormName;
        public short dmLogPixels;
        public int dmBitsPerPel;
        public int dmPelsWidth;
        public int dmPelsHeight;
        public int dmDisplayFlags;
        public int dmDisplayFrequency;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct PHYSICAL_MONITOR
    {
        public IntPtr hPhysicalMonitor;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string szPhysicalMonitorDescription;
    }

    private delegate bool MonitorEnumProc(IntPtr hMonitor, IntPtr hdcMonitor, IntPtr lprcMonitor, IntPtr dwData);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateFileW(
        string lpFileName, uint dwDesiredAccess, uint dwShareMode,
        IntPtr lpSecurityAttributes, uint dwCreationDisposition,
        uint dwFlagsAndAttributes, IntPtr hTemplateFile);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool DeviceIoControl(
        IntPtr hDevice, uint dwIoControlCode,
        byte[]? lpInBuffer, uint nInBufferSize,
        byte[]? lpOutBuffer, uint nOutBufferSize,
        out uint lpBytesReturned, IntPtr lpOverlapped);

    [DllImport("kernel32.dll")]
    private static extern bool CloseHandle(IntPtr hObject);

    [DllImport("user32.dll")]
    private static extern bool EnumDisplayMonitors(IntPtr hdc, IntPtr lprcClip, MonitorEnumProc lpfnEnum, IntPtr dwData);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool GetMonitorInfoW(IntPtr hMonitor, ref MONITORINFOEXW lpmi);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool EnumDisplayDevicesW(string? lpDevice, uint iDevNum, ref DISPLAY_DEVICEW lpDisplayDevice, uint dwFlags);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool EnumDisplaySettingsW(string lpszDeviceName, int iModeNum, ref DEVMODEW lpDevMode);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int ChangeDisplaySettingsExW(string lpszDeviceName, ref DEVMODEW lpDevMode, IntPtr hwnd, uint dwflags, IntPtr lParam);

    [DllImport("dxva2.dll", SetLastError = true)]
    private static extern bool GetNumberOfPhysicalMonitorsFromHMONITOR(IntPtr hMonitor, out uint pdwNumberOfPhysicalMonitors);

    [DllImport("dxva2.dll", SetLastError = true)]
    private static extern bool GetPhysicalMonitorsFromHMONITOR(IntPtr hMonitor, uint dwPhysicalMonitorArraySize, [Out] PHYSICAL_MONITOR[] pPhysicalMonitorArray);

    [DllImport("dxva2.dll", SetLastError = true)]
    private static extern bool DestroyPhysicalMonitor(IntPtr hMonitor);

    [DllImport("dxva2.dll", SetLastError = true)]
    private static extern bool GetVCPFeatureAndVCPFeatureReply(IntPtr hMonitor, byte bVCPCode, IntPtr pvct, out uint pdwCurrentValue, out uint pdwMaximumValue);

    [DllImport("dxva2.dll", SetLastError = true)]
    private static extern bool SetVCPFeature(IntPtr hMonitor, byte bVCPCode, uint dwNewValue);

    [DllImport("dxva2.dll", SetLastError = true)]
    private static extern bool GetMonitorBrightness(IntPtr hMonitor, out uint pdwMinimumBrightness, out uint pdwCurrentBrightness, out uint pdwMaximumBrightness);

    [DllImport("dxva2.dll", SetLastError = true)]
    private static extern bool SetMonitorBrightness(IntPtr hMonitor, uint dwNewBrightness);

    private readonly object _lock = new();
    private readonly Dictionary<string, (IntPtr Handle, uint MaxValue)> _ddcHandles = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, int> _pendingWrites = new(StringComparer.OrdinalIgnoreCase);
    private readonly AutoResetEvent _writeSignal = new(false);
    private readonly Thread _writerThread;

    private List<DisplayMonitorInfo> _monitors = new();
    private string? _internalDeviceName;
    private byte[] _lcdSupportedLevels = Array.Empty<byte>();
    private volatile bool _handlesDirty;
    private volatile bool _disposed;

    public event Action<string, int>? BrightnessChanged; // (deviceName, newBrightness)

    public DisplayControlService()
    {
        SystemEvents.DisplaySettingsChanged += OnDisplaySettingsChanged;
        SystemEvents.PowerModeChanged += OnPowerModeChanged;

        _writerThread = new Thread(WriterLoop)
        {
            IsBackground = true,
            Name = "OmniPortal_DisplayBrightnessWriter"
        };
        _writerThread.Start();
    }

    private void OnDisplaySettingsChanged(object? sender, EventArgs e)
    {
        _handlesDirty = true;
    }

    private void OnPowerModeChanged(object? sender, PowerModeChangedEventArgs e)
    {
        if (e.Mode == PowerModes.Resume)
            _handlesDirty = true;
    }

    public IReadOnlyList<DisplayMonitorInfo> GetMonitors(bool forceRefresh = false)
    {
        lock (_lock)
        {
            if (_disposed) return Array.Empty<DisplayMonitorInfo>();
            if (forceRefresh || _handlesDirty || _monitors.Count == 0)
            {
                _handlesDirty = false;
                RefreshMonitorsLocked();
            }
            return _monitors.ToList();
        }
    }

    public void QueueSetBrightness(string deviceName, int percent, bool linkAll = false)
    {
        if (_disposed) return;
        int clamped = Math.Clamp(percent, 0, 100);

        List<string> targets = new();
        lock (_lock)
        {
            foreach (var m in _monitors)
            {
                if (!m.SupportsBrightness) continue;
                if (linkAll || string.Equals(m.DeviceName, deviceName, StringComparison.OrdinalIgnoreCase))
                {
                    m.Brightness = clamped;
                    targets.Add(m.DeviceName);
                }
            }
        }

        foreach (var dev in targets)
        {
            _pendingWrites[dev] = clamped;
            BrightnessChanged?.Invoke(dev, clamped);
        }

        if (targets.Count > 0)
            _writeSignal.Set();
    }

    public (bool Ok, string Message) SetRefreshRate(string deviceName, int targetHz)
    {
        if (_disposed) return (false, "显示器服务已关闭");

        var dm = new DEVMODEW { dmSize = (short)Marshal.SizeOf<DEVMODEW>() };
        if (!EnumDisplaySettingsW(deviceName, ENUM_CURRENT_SETTINGS, ref dm))
            return (false, "读取当前显示模式失败");

        if (dm.dmDisplayFrequency == targetHz)
            return (true, $"当前已是 {targetHz}Hz");

        dm.dmDisplayFrequency = targetHz;
        dm.dmFields = DM_DISPLAYFREQUENCY;

        int rc = ChangeDisplaySettingsExW(deviceName, ref dm, IntPtr.Zero, CDS_UPDATEREGISTRY, IntPtr.Zero);
        if (rc == DISP_CHANGE_SUCCESSFUL)
        {
            _handlesDirty = true;
            string friendly = deviceName;
            lock (_lock)
            {
                var m = _monitors.FirstOrDefault(x => string.Equals(x.DeviceName, deviceName, StringComparison.OrdinalIgnoreCase));
                if (m != null)
                {
                    m.CurrentHz = targetHz;
                    friendly = m.FriendlyName;
                }
            }
            return (true, $"已将 [{friendly}] 切换至 {targetHz}Hz");
        }
        return (false, $"切换 {targetHz}Hz 失败（代码 {rc}）");
    }

    public (bool Ok, string Message) SetHdrEnabled(string deviceName, bool enable)
    {
        if (_disposed) return (false, "显示器服务已关闭");

        var (ok, msg) = HdrControlService.SetEnabled(deviceName, enable);
        if (ok)
        {
            _handlesDirty = true;
            string friendly = deviceName;
            lock (_lock)
            {
                var m = _monitors.FirstOrDefault(x => string.Equals(x.DeviceName, deviceName, StringComparison.OrdinalIgnoreCase));
                if (m != null)
                {
                    m.HdrEnabled = enable;
                    friendly = m.FriendlyName;
                }
            }
            return (true, $"[{friendly}] {msg}");
        }
        return (false, msg);
    }

    private void WriterLoop()
    {
        while (!_disposed)
        {
            _writeSignal.WaitOne(500);
            if (_disposed) break;

            if (_pendingWrites.IsEmpty)
                continue;

            // Brief coalesce window so rapid slider drags send clean I2C DDC/CI packets
            Thread.Sleep(25);
            if (_disposed) break;

            foreach (var key in _pendingWrites.Keys.ToArray())
            {
                if (_disposed) break;
                if (!_pendingWrites.TryRemove(key, out int targetPct))
                    continue;

                ApplyHardwareBrightness(key, targetPct);
            }
        }
    }

    private void ApplyHardwareBrightness(string deviceName, int percent)
    {
        string? internalDev;
        byte[] levels;
        (IntPtr Handle, uint MaxValue) ddc = default;
        bool hasDdc;
        bool needRefresh;

        lock (_lock)
        {
            if (_disposed) return;
            needRefresh = _handlesDirty;
            if (needRefresh)
            {
                _handlesDirty = false;
                RefreshMonitorsLocked();
            }
            internalDev = _internalDeviceName;
            levels = _lcdSupportedLevels;
            hasDdc = _ddcHandles.TryGetValue(deviceName, out ddc);
        }

        if (!string.IsNullOrEmpty(internalDev) &&
            string.Equals(deviceName, internalDev, StringComparison.OrdinalIgnoreCase))
        {
            SetInternalLcdBrightness(percent, levels);
            return;
        }

        if (TryWriteExternalBrightness(ddc, percent))
            return;

        // Handle may have gone stale (sleep/wake, mode switch, hotplug) -> re-acquire once and retry
        lock (_lock)
        {
            if (_disposed) return;
            RefreshMonitorsLocked();
            hasDdc = _ddcHandles.TryGetValue(deviceName, out ddc);
        }

        if (hasDdc)
            TryWriteExternalBrightness(ddc, percent);
    }

    private static bool TryWriteExternalBrightness((IntPtr Handle, uint MaxValue) ddc, int percent)
    {
        if (ddc.Handle == IntPtr.Zero || ddc.MaxValue == 0)
            return false;

        uint raw = (uint)Math.Clamp((int)Math.Round(percent * ddc.MaxValue / 100.0), 0, (int)ddc.MaxValue);
        try
        {
            if (SetVCPFeature(ddc.Handle, VCP_BRIGHTNESS, raw))
                return true;
        }
        catch { }

        // Fallback to high-level MCCS SetMonitorBrightness
        try
        {
            if (SetMonitorBrightness(ddc.Handle, raw))
                return true;
        }
        catch { }

        return false;
    }

    private void RefreshMonitorsLocked()
    {
        ReleaseDdcHandlesLocked();
        _monitors.Clear();
        _internalDeviceName = null;

        var rawHMonitors = new List<IntPtr>();
        EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, (IntPtr hMon, IntPtr _, IntPtr _, IntPtr _) =>
        {
            rawHMonitors.Add(hMon);
            return true;
        }, IntPtr.Zero);

        bool hasLcd = TryQueryInternalLcdBrightness(out int lcdPct, out byte[] lcdLevels);
        _lcdSupportedLevels = lcdLevels;
        bool lcdBound = false;
        int extIndex = 1;
        var hdrMap = HdrControlService.QueryAll();

        var discovered = new List<DisplayMonitorInfo>();

        foreach (IntPtr hMon in rawHMonitors)
        {
            var mi = new MONITORINFOEXW { cbSize = Marshal.SizeOf<MONITORINFOEXW>() };
            if (!GetMonitorInfoW(hMon, ref mi) || string.IsNullOrWhiteSpace(mi.szDevice))
                continue;

            string devName = mi.szDevice;
            var curDm = new DEVMODEW { dmSize = (short)Marshal.SizeOf<DEVMODEW>() };
            if (!EnumDisplaySettingsW(devName, ENUM_CURRENT_SETTINGS, ref curDm))
                continue;

            // Gather supported refresh rates at current resolution & color depth
            var rates = new SortedSet<int>();
            int modeIdx = 0;
            var dm = new DEVMODEW { dmSize = (short)Marshal.SizeOf<DEVMODEW>() };
            while (EnumDisplaySettingsW(devName, modeIdx++, ref dm))
            {
                if (dm.dmPelsWidth == curDm.dmPelsWidth &&
                    dm.dmPelsHeight == curDm.dmPelsHeight &&
                    dm.dmBitsPerPel == curDm.dmBitsPerPel &&
                    dm.dmDisplayFrequency >= 48)
                {
                    rates.Add(dm.dmDisplayFrequency);
                }
            }
            if (curDm.dmDisplayFrequency > 0) rates.Add(curDm.dmDisplayFrequency);

            string? edidModel = ReadEdidModelName(devName);

            // 1. Probe DDC/CI VCP 0x10
            bool ddcOk = false;
            int ddcPct = 50;
            if (GetNumberOfPhysicalMonitorsFromHMONITOR(hMon, out uint physCount) && physCount > 0)
            {
                var arr = new PHYSICAL_MONITOR[physCount];
                if (GetPhysicalMonitorsFromHMONITOR(hMon, physCount, arr))
                {
                    for (int i = 0; i < arr.Length; i++)
                    {
                        IntPtr hPhys = arr[i].hPhysicalMonitor;
                        bool ok = false;
                        uint curV = 0, maxV = 0;
                        if (!ddcOk)
                        {
                            ok = GetVCPFeatureAndVCPFeatureReply(hPhys, VCP_BRIGHTNESS, IntPtr.Zero, out curV, out maxV) && maxV > 0;
                            if (!ok && GetMonitorBrightness(hPhys, out _, out uint hiCur, out uint hiMax) && hiMax > 0)
                            {
                                ok = true;
                                curV = hiCur;
                                maxV = hiMax;
                            }
                        }
                        if (ok)
                        {
                            ddcOk = true;
                            ddcPct = Math.Clamp((int)Math.Round(curV * 100.0 / maxV), 0, 100);
                            _ddcHandles[devName] = (hPhys, maxV);
                        }
                        else
                        {
                            try { DestroyPhysicalMonitor(hPhys); } catch { }
                        }
                    }
                }
            }

            hdrMap.TryGetValue(devName, out var hdr);

            if (ddcOk)
            {
                string label = !string.IsNullOrWhiteSpace(edidModel) ? $"外接屏 · {edidModel}" : $"外接显示器 {extIndex}";
                extIndex++;
                discovered.Add(new DisplayMonitorInfo
                {
                    DeviceName = devName,
                    FriendlyName = label,
                    IsInternal = false,
                    SupportsBrightness = true,
                    Brightness = ddcPct,
                    Width = curDm.dmPelsWidth,
                    Height = curDm.dmPelsHeight,
                    CurrentHz = curDm.dmDisplayFrequency,
                    SupportedHz = rates.ToList(),
                    SupportsHdr = hdr.Supported,
                    HdrEnabled = hdr.Enabled
                });
            }
            else if (hasLcd && !lcdBound)
            {
                lcdBound = true;
                _internalDeviceName = devName;
                string label = !string.IsNullOrWhiteSpace(edidModel) ? $"内置屏幕 · {edidModel}" : "笔记本内置屏幕";
                discovered.Add(new DisplayMonitorInfo
                {
                    DeviceName = devName,
                    FriendlyName = label,
                    IsInternal = true,
                    SupportsBrightness = true,
                    Brightness = lcdPct,
                    Width = curDm.dmPelsWidth,
                    Height = curDm.dmPelsHeight,
                    CurrentHz = curDm.dmDisplayFrequency,
                    SupportedHz = rates.ToList(),
                    SupportsHdr = hdr.Supported,
                    HdrEnabled = hdr.Enabled
                });
            }
            else
            {
                string label = !string.IsNullOrWhiteSpace(edidModel) ? edidModel : $"显示器 {extIndex++}";
                discovered.Add(new DisplayMonitorInfo
                {
                    DeviceName = devName,
                    FriendlyName = label,
                    IsInternal = false,
                    SupportsBrightness = false,
                    Brightness = 100,
                    Width = curDm.dmPelsWidth,
                    Height = curDm.dmPelsHeight,
                    CurrentHz = curDm.dmDisplayFrequency,
                    SupportedHz = rates.ToList(),
                    SupportsHdr = hdr.Supported,
                    HdrEnabled = hdr.Enabled
                });
            }
        }

        // Put internal screen first, then external monitors sorted by device name
        _monitors = discovered
            .OrderByDescending(m => m.IsInternal)
            .ThenBy(m => m.DeviceName, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static bool TryQueryInternalLcdBrightness(out int brightnessPercent, out byte[] supportedLevels)
    {
        brightnessPercent = 50;
        supportedLevels = Array.Empty<byte>();

        IntPtr hLcd = CreateFileW("\\\\.\\LCD", GENERIC_READ | GENERIC_WRITE, FILE_SHARE_READ_WRITE, IntPtr.Zero, OPEN_EXISTING, 0, IntPtr.Zero);
        if (hLcd == IntPtr.Zero || hLcd == new IntPtr(-1))
            return false;

        try
        {
            var supBuf = new byte[256];
            if (DeviceIoControl(hLcd, IOCTL_VIDEO_QUERY_SUPPORTED_BRIGHTNESS, null, 0, supBuf, (uint)supBuf.Length, out uint supBytes, IntPtr.Zero) && supBytes > 0)
            {
                supportedLevels = supBuf.Take((int)supBytes).OrderBy(b => b).ToArray();
            }

            var curBuf = new byte[3];
            if (DeviceIoControl(hLcd, IOCTL_VIDEO_QUERY_DISPLAY_BRIGHTNESS, null, 0, curBuf, 3, out uint ret, IntPtr.Zero) && ret >= 3)
            {
                // curBuf[0] = Policy (1=AC, 2=DC), curBuf[1] = AC, curBuf[2] = DC
                byte active = curBuf[0] == 2 ? curBuf[2] : curBuf[1];
                brightnessPercent = Math.Clamp((int)active, 0, 100);
                return true;
            }
            return false;
        }
        finally
        {
            CloseHandle(hLcd);
        }
    }

    private static bool SetInternalLcdBrightness(int percent, byte[] supportedLevels)
    {
        byte target = (byte)Math.Clamp(percent, 0, 100);
        if (supportedLevels.Length > 0)
        {
            byte best = supportedLevels[0];
            int bestDiff = Math.Abs(best - target);
            foreach (byte lv in supportedLevels)
            {
                int d = Math.Abs(lv - target);
                if (d < bestDiff)
                {
                    best = lv;
                    bestDiff = d;
                }
            }
            target = best;
        }

        IntPtr hLcd = CreateFileW("\\\\.\\LCD", GENERIC_READ | GENERIC_WRITE, FILE_SHARE_READ_WRITE, IntPtr.Zero, OPEN_EXISTING, 0, IntPtr.Zero);
        if (hLcd == IntPtr.Zero || hLcd == new IntPtr(-1))
            return false;

        try
        {
            byte[] inBuf = { DISPLAYPOLICY_BOTH, target, target };
            return DeviceIoControl(hLcd, IOCTL_VIDEO_SET_DISPLAY_BRIGHTNESS, inBuf, 3, null, 0, out _, IntPtr.Zero);
        }
        finally
        {
            CloseHandle(hLcd);
        }
    }

    private static string? ReadEdidModelName(string gdiDeviceName)
    {
        try
        {
            var mon = new DISPLAY_DEVICEW { cb = Marshal.SizeOf<DISPLAY_DEVICEW>() };
            if (!EnumDisplayDevicesW(gdiDeviceName, 0, ref mon, EDD_GET_DEVICE_INTERFACE_NAME))
                return null;

            string[] parts = mon.DeviceID.Split('#');
            if (parts.Length < 3) return null;

            string hwCode = parts[1];
            string instId = parts[2];
            using var key = Registry.LocalMachine.OpenSubKey($@"SYSTEM\CurrentControlSet\Enum\DISPLAY\{hwCode}\{instId}\Device Parameters");
            if (key?.GetValue("EDID") is not byte[] edid || edid.Length < 128)
                return string.IsNullOrWhiteSpace(hwCode) ? null : hwCode;

            for (int off = 54; off <= 108; off += 18)
            {
                if (edid[off] == 0 && edid[off + 1] == 0 && edid[off + 2] == 0 && edid[off + 3] == 0xFC)
                {
                    string name = Encoding.ASCII.GetString(edid, off + 5, 13).Trim('\r', '\n', ' ', '\0');
                    if (!string.IsNullOrWhiteSpace(name))
                        return name;
                }
            }
            return hwCode;
        }
        catch
        {
            return null;
        }
    }

    private void ReleaseDdcHandlesLocked()
    {
        foreach (var kv in _ddcHandles.Values)
        {
            if (kv.Handle != IntPtr.Zero)
            {
                try { DestroyPhysicalMonitor(kv.Handle); } catch { }
            }
        }
        _ddcHandles.Clear();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        SystemEvents.DisplaySettingsChanged -= OnDisplaySettingsChanged;
        SystemEvents.PowerModeChanged -= OnPowerModeChanged;
        _writeSignal.Set();

        lock (_lock)
        {
            ReleaseDdcHandlesLocked();
        }
        try { _writeSignal.Dispose(); } catch { }
    }
}
