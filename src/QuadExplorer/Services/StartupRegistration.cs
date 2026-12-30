using System;
using Microsoft.Win32;

namespace QuadExplorer.Services;

/// <summary>"Windows 시작 시 실행"(HKCU\Software\Microsoft\Windows\CurrentVersion\Run). 기본값은 꺼짐.</summary>
public static class StartupRegistration
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string ValueName = "QuadExplorer";
    public const string BackgroundArgument = "--background";

    public static bool IsEnabled()
    {
        if (!OperatingSystem.IsWindows()) return false;
        try
        {
            using RegistryKey? key = Registry.CurrentUser.OpenSubKey(RunKey, false);
            return key?.GetValue(ValueName) is string s && s.Length > 0;
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>설정 변경. 실패하면 false.</summary>
    public static bool SetEnabled(bool enabled, string executablePath)
    {
        if (!OperatingSystem.IsWindows()) return false;
        try
        {
            using RegistryKey key = Registry.CurrentUser.CreateSubKey(RunKey, true);
            if (enabled) key.SetValue(ValueName, $"\"{executablePath}\" {BackgroundArgument}");
            else key.DeleteValue(ValueName, false);
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }
}
