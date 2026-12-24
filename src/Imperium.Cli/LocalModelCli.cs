using System.Text.Json;
using Imperium.Core;

namespace Imperium.Cli;

/// <summary>`imperium local status|on|off` — manages the Tier-1 local model
/// config (%LOCALAPPDATA%\Imperium\local-model.json, default disabled). The
/// model itself runs as a separate llama-server process; Imperium only ever
/// toggles this client config and probes health over HTTP. Pure config
/// decisions live in Imperium.Core.LocalModelConfig; this class is IO only.</summary>
internal static class LocalModelCli
{
    public static async Task<int> RunAsync(string[] args)
    {
        // args[0] == "local"; args[1] = on|off|status (default status).
        string action = args.Length >= 2 ? args[1].Trim().ToLowerInvariant() : "status";
        switch (action)
        {
            case "on":
            {
                var cfg = LocalModelConfig.Load();
                cfg.Enabled = true;
                cfg.Save();
                Console.WriteLine($"local: ON — Tier-1 local model enabled (model {cfg.Model} at {cfg.NormalizedBaseUrl}, mode {cfg.NormalizedMode}).");
                Console.WriteLine("  Start the model separately if it is not running, e.g. (random free port + api key; the WebUI stays off):");
                Console.WriteLine("  llama-server -m LFM3-1.7B-Q4_K_M.gguf -ngl 99 -c 8192 --host 127.0.0.1 --port <random-free-port> --api-key <random-key> --no-webui");
                Console.WriteLine("  ...then set base_url/api_key in local-model.json to match (api_key is sent as a Bearer token).");
                return 0;
            }
            case "off":
            {
                var cfg = LocalModelConfig.Load();
                cfg.Enabled = false;
                cfg.Save();
                Console.WriteLine("local: OFF — Tier-1 local model disabled. `imperium pick` will fail honestly (local_model_unavailable).");
                return 0;
            }
            case "status":
            {
                var cfg = LocalModelConfig.Load();
                Console.WriteLine($"local: enabled={cfg.Enabled} model={cfg.Model} base_url={cfg.NormalizedBaseUrl} timeout_ms={cfg.ClampedTimeoutMs} mode={cfg.NormalizedMode} api_key={(cfg.NormalizedApiKey != null ? "(set)" : "(unset)")}");
                if (!cfg.Enabled)
                {
                    Console.WriteLine("local: OFF (default; enable with: imperium local on)");
                    return 0;
                }
                var transport = new LocalModelClient();
                var (_, available, detail) = await LocalPicker.ProbeAsync(cfg, transport).ConfigureAwait(false);
                Console.WriteLine(available ? $"local: available — {detail}" : $"local: unavailable — {detail}");
                Console.WriteLine("  Model runs separately (llama-server); the daemon never loads weights and stays ≤100 MB.");
                return available ? 0 : 1;
            }
            default:
                Console.WriteLine("Usage: imperium local <on|off|status>");
                Console.WriteLine("  on      Enable Tier-1 local model (config only; start llama-server separately)");
                Console.WriteLine("  off     Disable Tier-1 local model");
                Console.WriteLine("  status  Show config + health probe (GET /health on the model server)");
                return 2;
        }
    }

    /// <summary>`imperium pick --instruction "..." [--app X | --hwnd H]` —
    /// resolves the click target with the Tier-1 local model, then executes
    /// it through the normal daemon click path (same gate + confirm
    /// overlay). The CLI itself never clicks and never guesses: on any
    /// failure the daemon's honest error code is printed verbatim.</summary>
    public static async Task<int> RunPickAsync(string[] args)
    {
        string? instruction = null;
        string? app = null;
        long? hwnd = null;
        for (int i = 1; i < args.Length; i++)
        {
            switch (args[i].TrimStart('-').ToLowerInvariant())
            {
                case "instruction":
                    if (i + 1 < args.Length) instruction = args[++i];
                    break;
                case "app":
                    if (i + 1 < args.Length) app = args[++i];
                    break;
                case "hwnd":
                    if (i + 1 < args.Length && long.TryParse(args[++i], out var h)) hwnd = h;
                    break;
                default:
                    if (args[i].StartsWith("--instruction=", StringComparison.OrdinalIgnoreCase))
                        instruction = args[i]["--instruction=".Length..];
                    else if (args[i].StartsWith("--app=", StringComparison.OrdinalIgnoreCase))
                        app = args[i]["--app=".Length..];
                    else if (args[i].StartsWith("--hwnd=", StringComparison.OrdinalIgnoreCase)
                             && long.TryParse(args[i]["--hwnd=".Length..], out var hv))
                        hwnd = hv;
                    break;
            }
        }

        if (string.IsNullOrWhiteSpace(instruction))
        {
            Console.WriteLine("Usage: imperium pick --instruction \"<what to click, e.g. Save button>\" [--app <process/title> | --hwnd <handle>]");
            return 2;
        }

        var req = new ImperiumRequest
        {
            Command = "pick",
            Text = instruction,
            App = app,
            Hwnd = hwnd
        };
        using var client = new ImperiumClient();
        var resp = await client.SendAsync(req, autoStart: true).ConfigureAwait(false);
        Console.WriteLine(JsonSerializer.Serialize(resp, ImperiumDefaults.JsonOptions));
        return resp.Ok ? 0 : 1;
    }
}
