using System.Runtime.InteropServices;

namespace OmniPortal.Core.Power;

public sealed record PowerPlanInfo(Guid Guid, string Name, bool IsActive);

public static class PowerPlanService
{
    private const uint ACCESS_SCHEME = 16;
    private const uint ERROR_SUCCESS = 0;

    [DllImport("powrprof.dll")]
    private static extern uint PowerEnumerate(IntPtr rootPowerKey, IntPtr schemeGuid, IntPtr subGroupOfPowerSettingsGuid, uint accessFlags, uint index, IntPtr buffer, ref uint bufferSize);

    [DllImport("powrprof.dll")]
    private static extern uint PowerReadFriendlyName(IntPtr rootPowerKey, ref Guid schemeGuid, IntPtr subGroupOfPowerSettingsGuid, IntPtr powerSettingGuid, IntPtr buffer, ref uint bufferSize);

    [DllImport("powrprof.dll")]
    private static extern uint PowerGetActiveScheme(IntPtr userRootPowerKey, out IntPtr activePolicyGuid);

    [DllImport("powrprof.dll")]
    private static extern uint PowerSetActiveScheme(IntPtr userRootPowerKey, ref Guid schemeGuid);

    [DllImport("kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr hMem);

    public static Guid GetActiveSchemeGuid()
    {
        if (PowerGetActiveScheme(IntPtr.Zero, out var ptr) == ERROR_SUCCESS && ptr != IntPtr.Zero)
        {
            try { return Marshal.PtrToStructure<Guid>(ptr); }
            finally { LocalFree(ptr); }
        }
        return Guid.Empty;
    }

    public static string ReadFriendlyName(Guid scheme)
    {
        uint size = 0;
        if (PowerReadFriendlyName(IntPtr.Zero, ref scheme, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, ref size) != ERROR_SUCCESS || size == 0)
            return scheme.ToString();

        IntPtr buf = Marshal.AllocHGlobal((int)size);
        try
        {
            if (PowerReadFriendlyName(IntPtr.Zero, ref scheme, IntPtr.Zero, IntPtr.Zero, buf, ref size) == ERROR_SUCCESS)
                return Marshal.PtrToStringUni(buf)?.TrimEnd('\0') ?? scheme.ToString();
            return scheme.ToString();
        }
        finally
        {
            Marshal.FreeHGlobal(buf);
        }
    }

    public static List<PowerPlanInfo> GetAllPlans()
    {
        var active = GetActiveSchemeGuid();
        var list = new List<PowerPlanInfo>();
        uint guidSize = (uint)Marshal.SizeOf<Guid>();
        IntPtr buf = Marshal.AllocHGlobal((int)guidSize);
        try
        {
            uint idx = 0;
            while (true)
            {
                uint size = guidSize;
                if (PowerEnumerate(IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, ACCESS_SCHEME, idx, buf, ref size) != ERROR_SUCCESS)
                    break;

                var g = Marshal.PtrToStructure<Guid>(buf);
                list.Add(new PowerPlanInfo(g, ReadFriendlyName(g), g == active));
                idx++;
            }
        }
        finally
        {
            Marshal.FreeHGlobal(buf);
        }
        return list;
    }

    public static string GetActiveSchemeName()
    {
        var active = GetActiveSchemeGuid();
        return active == Guid.Empty ? "未知" : ReadFriendlyName(active);
    }

    public static bool SetActiveByName(string name)
    {
        var target = GetAllPlans().FirstOrDefault(p => string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase));
        if (target == null) return false;
        var guid = target.Guid;
        return PowerSetActiveScheme(IntPtr.Zero, ref guid) == ERROR_SUCCESS;
    }
}
