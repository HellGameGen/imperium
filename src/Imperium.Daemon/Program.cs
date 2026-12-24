using Imperium.Core;

namespace Imperium.Daemon;

internal static class Program
{
    private static readonly ManualResetEventSlim ExitEvent = new(false);

    [STAThread]
    static int Main(string[] args)
    {
        NativeMethods.EnablePerMonitorDpiV2();

        int port = ImperiumDefaults.DefaultPort;
        bool noTray = false;
        for (int i = 0; i < args.Length; i++)
        {
            if (args[i] == "--port" && i + 1 < args.Length && int.TryParse(args[i + 1], out var p))
                port = p;
            if (args[i] == "--no-tray")
                noTray = true;
        }

        using var mutex = new Mutex(true, @"Local\Imperium.Daemon.SingleInstance", out bool createdNew);
        if (!createdNew)
            return 0;

        var token = SessionStore.GenerateToken();
        var policy = new PolicyGuard();
        using var capture = new FastCapture();
        var uia = new UiaEngine();
        var watch = new WatchEngine(capture, uia);
        using var overlay = new OverlayEngine(policy);

        HttpWsServer? server = null;
        var dispatcher = new CommandDispatcher(
            capture,
            uia,
            watch,
            overlay,
            policy,
            onEvent: ev => server?.BroadcastEvent(ev),
            onShutdown: () => ExitEvent.Set());

        // Bind to default port or fallback if occupied
        int chosenPort = port;
        for (int attempt = 0; attempt < 5; attempt++)
        {
            try
            {
                server = new HttpWsServer(chosenPort, token, dispatcher, capture);
                server.Start();
                break;
            }
            catch
            {
                server?.Dispose();
                server = null;
                chosenPort++;
            }
        }

        if (server == null)
            return 2;

        var session = new SessionInfo
        {
            Pid = Environment.ProcessId,
            Port = chosenPort,
            Host = ImperiumDefaults.Host,
            Token = token,
            Version = ImperiumDefaults.Version,
            StartedAt = DateTimeOffset.UtcNow.ToString("O")
        };
        SessionStore.SaveSession(session);

        if (!noTray)
            overlay.ConfigureTray(chosenPort, () => ExitEvent.Set());
        overlay.SetStatus("READY", $"Warm :{chosenPort}");
        AppDomain.CurrentDomain.ProcessExit += (_, _) => SessionStore.DeleteSessionIfOwned(Environment.ProcessId);

        ExitEvent.Wait();

        server.Dispose();
        SessionStore.DeleteSessionIfOwned(Environment.ProcessId);
        return 0;
    }
}
