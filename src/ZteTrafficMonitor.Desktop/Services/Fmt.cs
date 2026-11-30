using System;
using System.Globalization;
using System.Diagnostics;
using System.IO;
using System.ServiceProcess;
using Microsoft.Win32;
using ZteTrafficMonitor.Core;

namespace ZteTrafficMonitor.Desktop.Services;

/// <summary>Formatting helpers that follow the user's unit and language choices.</summary>
public static class Fmt
{
    public static DisplayUnit Unit => AppState.Settings.Ui.Unit;

    public static string Bytes(long bytes) => ByteUnits.FormatSmart(bytes, Unit);

    public static string BytesIn(long bytes, DisplayUnit unit) => ByteUnits.Format(bytes, unit, unit == DisplayUnit.MB ? 1 : 3);

    public static string Rate(double? bytesPerSecond) => bytesPerSecond is null ? "-" : ByteUnits.FormatRate(bytesPerSecond.Value);

    public static string Time(long ms) =>
        ms <= 0 ? "-" : TimeUtil.FromMs(ms).ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);

    public static string Time(DateTimeOffset? value) =>
        value is null ? "-" : value.Value.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);

    public static string Percent(double value) => value.ToString("N1", CultureInfo.InvariantCulture) + "%";

    public static string Duration(long seconds) => TimeUtil.FormatDuration(seconds * 1000);

    public static string Connection(ConnectionType type) => Loc.T("Conn_" + type);

    public static string Quality(DataQuality quality) => Loc.T("Quality_" + quality);

    public static string Capability(CapabilityStatus status) => Loc.T("Cap_" + status);

    public static string Severity(AlertSeverity severity) => Loc.T("Sev_" + severity);
}

/// <summary>Windows integration: service control (elevated), start with Windows, open folders.</summary>
public static class SystemIntegration
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string RunValue = "ZteTrafficMonitorTray";

    public static ServiceControllerStatus? QueryService()
    {
        try
        {
            using var sc = new ServiceController(AppInfo.ServiceName);
            return sc.Status;
        }
        catch (InvalidOperationException)
        {
            return null;
        }
    }

    /// <summary>Runs "sc.exe start|stop" with a UAC prompt (the dashboard itself never runs elevated).</summary>
    public static bool RunScElevated(string verb)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = "sc.exe",
                Arguments = verb + " " + AppInfo.ServiceName,
                UseShellExecute = true,
                Verb = "runas",
                WindowStyle = ProcessWindowStyle.Hidden,
            };
            using var p = Process.Start(psi);
            if (p is null || !p.WaitForExit(15000))
            {
                return false;
            }

            return p.ExitCode == 0;
        }
        catch (System.ComponentModel.Win32Exception)
        {
            return false;
        }
    }

    public static bool IsStartWithWindowsEnabled()
    {
        using var key = Registry.CurrentUser.OpenSubKey(RunKey, false);
        return key?.GetValue(RunValue) is string;
    }

    public static void SetStartWithWindows(bool enabled)
    {
        using var key = Registry.CurrentUser.OpenSubKey(RunKey, true) ?? Registry.CurrentUser.CreateSubKey(RunKey);
        if (enabled)
        {
            var exe = Environment.ProcessPath ?? Path.Combine(AppContext.BaseDirectory, "ZteTrafficMonitor.exe");
            key.SetValue(RunValue, "\"" + exe + "\" --tray");
        }
        else
        {
            key.DeleteValue(RunValue, false);
        }
    }

    public static void OpenFolder(string path)
    {
        try
        {
            Directory.CreateDirectory(path);
            Process.Start(new ProcessStartInfo { FileName = path, UseShellExecute = true });
        }
        catch (System.ComponentModel.Win32Exception)
        {
        }
    }

    public static void OpenFile(string path)
    {
        try
        {
            Process.Start(new ProcessStartInfo { FileName = path, UseShellExecute = true });
        }
        catch (System.ComponentModel.Win32Exception)
        {
        }
    }
}
