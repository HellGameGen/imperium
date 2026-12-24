using System.Diagnostics;
using Imperium.Core;

namespace Imperium.Cli;

/// <summary>`imperium autostart on|off|status` — HKCU Run registration for
/// the daemon (no admin, off by default). Pure decisions live in
/// AutostartPolicy (Core); registry IO is AutostartRegistration (Windows).</summary>
internal static class AutostartCli
{
    public static int Run(string[] args)
    {
        // args[0] == "autostart"; args[1] = on|off|status (default status).
        string action = args.Length >= 2 ? args[1].Trim().ToLowerInvariant() : "status";
        switch (action)
        {
            case "on":
            {
                var exe = ImperiumClient.ResolveDaemonPath();
                if (string.IsNullOrWhiteSpace(exe))
                {
                    Console.WriteLine("autostart: daemon executable not found (looked next to this CLI and in src bin paths). Build Imperium.Daemon first, then retry.");
                    return 1;
                }
                AutostartRegistration.Enable(exe);
                Console.WriteLine($"autostart: ON — \"{exe}\" will start at logon (HKCU Run, no admin).");
                return 0;
            }
            case "off":
                AutostartRegistration.Disable();
                Console.WriteLine("autostart: OFF — removed from HKCU Run.");
                return 0;
            case "status":
            {
                var cmd = AutostartRegistration.GetCommand();
                Console.WriteLine(AutostartPolicy.IsEnabled(cmd)
                    ? $"autostart: ON — {cmd}"
                    : "autostart: OFF (default; enable with: imperium autostart on)");
                return 0;
            }
            default:
                Console.WriteLine("Usage: imperium autostart <on|off|status>");
                return 2;
        }
    }

    /// <summary>Locates the daemon exe for tray/CLI registration when the
    /// CLI itself is not next to it. Mirrors ImperiumClient.ResolveDaemonPath
    /// candidates plus the running daemon's own module path (tray path).</summary>
    public static string? ResolveDaemonExeForTray()
    {
        var fromClient = ImperiumClient.ResolveDaemonPath();
        if (!string.IsNullOrWhiteSpace(fromClient)) return fromClient;
        try
        {
            var self = Process.GetCurrentProcess().MainModule?.FileName;
            if (!string.IsNullOrWhiteSpace(self)
                && self.Contains("Daemon", StringComparison.OrdinalIgnoreCase))
                return self;
        }
        catch { }
        return null;
    }
}
