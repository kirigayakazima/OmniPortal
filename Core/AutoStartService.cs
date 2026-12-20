using System.Diagnostics;
using System.IO;
using System.Security;
using System.Security.Principal;
using System.Text;
using Microsoft.Win32;
using OmniPortal.Core.Memory;

namespace OmniPortal.Core;

public readonly record struct AutoStartStatus(bool Enabled, bool IsElevatedTask);

/// <summary>
/// Manages silent Windows logon auto-start (--tray):
/// - Elevated mode: creates a Windows Scheduled Task (HighestAvailable) for zero-UAC admin boot.
/// - Standard mode: uses HKCU\...\Run for instant zero-UAC user boot.
/// </summary>
public static class AutoStartService
{
    private const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string ApprovedRunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run";
    private const string EntryName = "OmniPortal";
    private const string TaskName = "OmniPortal_AutoStart";

    public static AutoStartStatus GetStatus()
    {
        if (IsTaskRegistered())
            return new AutoStartStatus(true, true);

        return new AutoStartStatus(IsRegistryRunEnabled(), false);
    }

    public static (bool Ok, bool Enabled, bool IsElevatedTask, string Message) SetEnabled(bool enable)
    {
        try
        {
            return enable ? EnableInternal() : DisableInternal();
        }
        catch (Exception ex)
        {
            var cur = GetStatus();
            return (false, cur.Enabled, cur.IsElevatedTask, $"设置开机自启失败：{ex.Message}");
        }
    }

    private static (bool Ok, bool Enabled, bool IsElevatedTask, string Message) EnableInternal()
    {
        string? exePath = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(exePath) || !File.Exists(exePath))
            return (false, false, false, "无法获取程序路径，设置开机自启失败");

        if (NativeMemoryCleaner.IsElevated())
        {
            if (CreateElevatedScheduledTask(exePath))
            {
                RemoveRegistryRun();
                return (true, true, true, "已开启开机自启（管理员静默托盘，免 UAC 弹窗）");
            }
            return (false, false, false, "创建管理员开机自启计划任务失败");
        }

        if (IsTaskRegistered())
            return (true, true, true, "已存在管理员静默开机自启任务");

        using (var key = Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: true)
            ?? Registry.CurrentUser.CreateSubKey(RunKeyPath, writable: true))
        {
            key.SetValue(EntryName, $"\"{exePath}\" --tray", RegistryValueKind.String);
        }

        try
        {
            using var approved = Registry.CurrentUser.OpenSubKey(ApprovedRunKeyPath, writable: true);
            approved?.DeleteValue(EntryName, throwOnMissingValue: false);
        }
        catch { }

        return (true, true, false, "已开启开机自启（静默启动至托盘，0 MB 显存）");
    }

    private static (bool Ok, bool Enabled, bool IsElevatedTask, string Message) DisableInternal()
    {
        RemoveRegistryRun();

        if (IsTaskRegistered())
        {
            bool deleted = DeleteElevatedScheduledTask();
            if (!deleted && IsTaskRegistered())
            {
                return (false, true, true, "已取消移除管理员自启任务");
            }
        }

        return (true, false, false, "已关闭开机自启");
    }

    private static bool IsRegistryRunEnabled()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: false);
            var val = key?.GetValue(EntryName) as string;
            if (string.IsNullOrWhiteSpace(val)) return false;

            using var approved = Registry.CurrentUser.OpenSubKey(ApprovedRunKeyPath, writable: false);
            if (approved?.GetValue(EntryName) is byte[] bytes && bytes.Length > 0 && (bytes[0] & 1) == 1)
                return false;

            return true;
        }
        catch
        {
            return false;
        }
    }

    private static void RemoveRegistryRun()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: true);
            key?.DeleteValue(EntryName, throwOnMissingValue: false);
        }
        catch { }

        try
        {
            using var approved = Registry.CurrentUser.OpenSubKey(ApprovedRunKeyPath, writable: true);
            approved?.DeleteValue(EntryName, throwOnMissingValue: false);
        }
        catch { }
    }

    private static bool IsTaskRegistered()
    {
        try
        {
            using var p = Process.Start(new ProcessStartInfo
            {
                FileName = "schtasks.exe",
                Arguments = $"/Query /TN \"{TaskName}\"",
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            });
            if (p == null) return false;
            p.WaitForExit(3000);
            return p.ExitCode == 0;
        }
        catch
        {
            return false;
        }
    }

    private static bool CreateElevatedScheduledTask(string exePath)
    {
        string userName = WindowsIdentity.GetCurrent().Name;
        string userSid = WindowsIdentity.GetCurrent().User?.Value ?? userName;
        string workDir = Path.GetDirectoryName(exePath) ?? AppContext.BaseDirectory;

        string escUser = SecurityElement.Escape(userName) ?? userName;
        string escSid = SecurityElement.Escape(userSid) ?? userSid;
        string escExe = SecurityElement.Escape(exePath) ?? exePath;
        string escDir = SecurityElement.Escape(workDir) ?? workDir;

        string xml = $@"<?xml version=""1.0"" encoding=""UTF-16""?>
<Task version=""1.2"" xmlns=""http://schemas.microsoft.com/windows/2004/02/mit/task"">
  <RegistrationInfo>
    <Description>OmniPortal 静默托盘开机自启（管理员免 UAC）</Description>
  </RegistrationInfo>
  <Triggers>
    <LogonTrigger>
      <Enabled>true</Enabled>
      <UserId>{escUser}</UserId>
      <Delay>PT3S</Delay>
    </LogonTrigger>
  </Triggers>
  <Principals>
    <Principal id=""Author"">
      <UserId>{escSid}</UserId>
      <LogonType>InteractiveToken</LogonType>
      <RunLevel>HighestAvailable</RunLevel>
    </Principal>
  </Principals>
  <Settings>
    <MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy>
    <DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>
    <StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>
    <AllowHardTerminate>true</AllowHardTerminate>
    <StartWhenAvailable>true</StartWhenAvailable>
    <RunOnlyIfNetworkAvailable>false</RunOnlyIfNetworkAvailable>
    <IdleSettings>
      <StopOnIdleEnd>false</StopOnIdleEnd>
      <RestartOnIdle>false</RestartOnIdle>
    </IdleSettings>
    <AllowStartOnDemand>true</AllowStartOnDemand>
    <Enabled>true</Enabled>
    <Hidden>false</Hidden>
    <RunOnlyIfIdle>false</RunOnlyIfIdle>
    <WakeToRun>false</WakeToRun>
    <ExecutionTimeLimit>PT0S</ExecutionTimeLimit>
    <Priority>7</Priority>
  </Settings>
  <Actions Context=""Author"">
    <Exec>
      <Command>{escExe}</Command>
      <Arguments>--tray</Arguments>
      <WorkingDirectory>{escDir}</WorkingDirectory>
    </Exec>
  </Actions>
</Task>";

        string tmpXml = Path.Combine(Path.GetTempPath(), $"omni_task_{Environment.ProcessId}.xml");
        try
        {
            File.WriteAllText(tmpXml, xml, Encoding.Unicode);
            using var p = Process.Start(new ProcessStartInfo
            {
                FileName = "schtasks.exe",
                Arguments = $"/Create /TN \"{TaskName}\" /XML \"{tmpXml}\" /F",
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            });
            if (p == null) return false;
            p.WaitForExit(5000);
            return p.ExitCode == 0;
        }
        finally
        {
            try { File.Delete(tmpXml); } catch { }
        }
    }

    private static bool DeleteElevatedScheduledTask()
    {
        try
        {
            if (NativeMemoryCleaner.IsElevated())
            {
                using var p = Process.Start(new ProcessStartInfo
                {
                    FileName = "schtasks.exe",
                    Arguments = $"/Delete /TN \"{TaskName}\" /F",
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true
                });
                if (p == null) return false;
                p.WaitForExit(5000);
                return p.ExitCode == 0;
            }
            else
            {
                using var p = Process.Start(new ProcessStartInfo
                {
                    FileName = "schtasks.exe",
                    Arguments = $"/Delete /TN \"{TaskName}\" /F",
                    UseShellExecute = true,
                    Verb = "runas",
                    WindowStyle = ProcessWindowStyle.Hidden
                });
                if (p == null) return false;
                p.WaitForExit(15000);
                return p.ExitCode == 0;
            }
        }
        catch
        {
            return false;
        }
    }
}
