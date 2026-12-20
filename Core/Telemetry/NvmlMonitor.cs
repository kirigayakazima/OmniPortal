using System.Runtime.InteropServices;
using System.Text;

namespace OmniPortal.Core.Telemetry;

public readonly record struct GpuSnapshot(
    bool Available,
    string Name,
    int UsedMb,
    int TotalMb,
    int FreeMb,
    double Watts,
    int UtilPercent,
    int TempC);

public sealed class NvmlMonitor : IDisposable
{
    [StructLayout(LayoutKind.Sequential)]
    private struct NvmlMemory { public ulong Total; public ulong Free; public ulong Used; }

    [StructLayout(LayoutKind.Sequential)]
    private struct NvmlUtilization { public uint Gpu; public uint Memory; }

    [DllImport("nvml.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int nvmlInit_v2();

    [DllImport("nvml.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int nvmlShutdown();

    [DllImport("nvml.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int nvmlDeviceGetHandleByIndex_v2(uint index, out IntPtr device);

    [DllImport("nvml.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int nvmlDeviceGetName(IntPtr device, [Out] byte[] name, uint length);

    [DllImport("nvml.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int nvmlDeviceGetMemoryInfo(IntPtr device, out NvmlMemory memory);

    [DllImport("nvml.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int nvmlDeviceGetPowerUsage(IntPtr device, out uint powerMw);

    [DllImport("nvml.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int nvmlDeviceGetTemperature(IntPtr device, int sensorType, out uint temp);

    [DllImport("nvml.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int nvmlDeviceGetUtilizationRates(IntPtr device, out NvmlUtilization utilization);

    private readonly bool _initialized;
    private readonly IntPtr _device;
    private readonly string _gpuName = "NVIDIA GPU";
    private readonly object _lock = new();
    private bool _disposed;

    public NvmlMonitor()
    {
        try
        {
            if (nvmlInit_v2() == 0 && nvmlDeviceGetHandleByIndex_v2(0, out _device) == 0)
            {
                _initialized = true;
                var buf = new byte[96];
                if (nvmlDeviceGetName(_device, buf, (uint)buf.Length) == 0)
                {
                    var name = Encoding.ASCII.GetString(buf).TrimEnd('\0').Trim();
                    if (!string.IsNullOrEmpty(name))
                        _gpuName = name.Replace("NVIDIA GeForce ", "");
                }
            }
        }
        catch
        {
            _initialized = false;
        }
    }

    public GpuSnapshot Sample()
    {
        lock (_lock)
        {
            if (!_initialized || _disposed)
                return new GpuSnapshot(false, "GPU 不可用", 0, 0, 0, 0, 0, 0);

            try
            {
                nvmlDeviceGetMemoryInfo(_device, out var mem);
                nvmlDeviceGetPowerUsage(_device, out var mw);
                nvmlDeviceGetTemperature(_device, 0, out var temp);
                nvmlDeviceGetUtilizationRates(_device, out var util);

                int usedMb = (int)(mem.Used / 1048576UL);
                int totalMb = (int)(mem.Total / 1048576UL);
                int freeMb = Math.Max(0, totalMb - usedMb);
                return new GpuSnapshot(true, _gpuName, usedMb, totalMb, freeMb, Math.Round(mw / 1000.0, 1), (int)util.Gpu, (int)temp);
            }
            catch
            {
                return new GpuSnapshot(false, _gpuName, 0, 0, 0, 0, 0, 0);
            }
        }
    }

    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed) return;
            _disposed = true;
            if (_initialized)
            {
                try { nvmlShutdown(); } catch { }
            }
        }
    }
}
