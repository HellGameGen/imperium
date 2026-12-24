using Microsoft.Win32;

namespace Imperium.Core;

/// <summary>Windows-only HKCU Run autostart IO for the daemon. No admin
/// needed (per-user key). Default OFF: Enable is only ever called from an
/// explicit user action (CLI `imperium autostart on` or the tray toggle).
/// Excluded from the plain net10.0 slice of Imperium.Core (see csproj).</summary>
public static class AutostartRegistration
{
    public static bool IsWindows => OperatingSystem.IsWindows();

    /// <summary>Current Run value for the daemon, or null when absent.</summary>
    public static string? GetCommand()
    {
        if (!IsWindows) return null;
        using var key = Registry.CurrentUser.OpenSubKey(AutostartPolicy.RunKeyPath);
        return key?.GetValue(AutostartPolicy.ValueName) as string;
    }

    public static bool IsEnabled() => AutostartPolicy.IsEnabled(GetCommand());

    /// <summary>Registers the daemon exe to launch at logon (quoted path).</summary>
    public static void Enable(string daemonExePath)
    {
        if (!IsWindows) throw new PlatformNotSupportedException("Autostart registration is Windows-only.");
        var data = AutostartPolicy.BuildValueData(daemonExePath);
        if (data.Length == 0)
            throw new ArgumentException("Daemon executable path is empty.", nameof(daemonExePath));
        using var key = Registry.CurrentUser.CreateSubKey(AutostartPolicy.RunKeyPath);
        key.SetValue(AutostartPolicy.ValueName, data);
    }

    /// <summary>Removes the Run value (no-op when absent).</summary>
    public static void Disable()
    {
        if (!IsWindows) throw new PlatformNotSupportedException("Autostart registration is Windows-only.");
        using var key = Registry.CurrentUser.OpenSubKey(AutostartPolicy.RunKeyPath, writable: true);
        key?.DeleteValue(AutostartPolicy.ValueName, throwOnMissingValue: false);
    }
}
