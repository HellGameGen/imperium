using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Imperium.Core;

namespace Imperium.Cli;

internal static class Program
{
    static async Task<int> Main(string[] args)
    {
        Console.OutputEncoding = new UTF8Encoding(false);

        if (args.Length == 0 || args[0] is "-h" or "--help" or "help")
        {
            PrintUsage();
            return 0;
        }

        if (args[0] == "--mcp" || args[0] == "mcp")
        {
            await McpServer.RunAsync().ConfigureAwait(false);
            return 0;
        }

        if (args[0] == "autostart")
            return AutostartCli.Run(args);

        if (args[0] == "local")
            return await LocalModelCli.RunAsync(args).ConfigureAwait(false);

        if (args[0] == "pick")
            return await LocalModelCli.RunPickAsync(args).ConfigureAwait(false);

        // Daemon batch (recipes/next-task-batch.md): ONE CLI spawn runs the
        // whole step list inside the daemon. Usage:
        //   imperium batch --steps-file steps.json [--hwnd H] [--timing]
        // steps.json is a JSON array of ImperiumRequest-shaped steps
        // (find/click/set_value/key/expect/wait_for/...). The reply is the
        // normal JSON response with step_results + data.ledger + the last
        // step's diff_text and frame_token. Exit code mirrors resp.Ok.
        if (args[0] is "batch" or "run")
        {
            var breq = new ImperiumRequest { Command = "batch" };
            for (int i = 1; i < args.Length; i++)
            {
                var a = args[i];
                string NextA() => (i + 1 < args.Length) ? args[++i] : "";
                switch (a.ToLowerInvariant())
                {
                    case "--steps-file":
                        var pf = NextA();
                        if (!File.Exists(pf)) { Console.Error.WriteLine($"steps file not found: {pf}"); return 2; }
                        breq.Steps = JsonSerializer.Deserialize<List<ImperiumRequest>>(File.ReadAllText(pf), ImperiumDefaults.JsonOptions);
                        break;
                    case "--steps": breq.Steps = JsonSerializer.Deserialize<List<ImperiumRequest>>(NextA(), ImperiumDefaults.JsonOptions); break;
                    case "--hwnd": breq.Hwnd = long.TryParse(NextA(), out var bh) ? bh : null; break;
                    case "--app": breq.App = NextA(); break;
                    case "--fast": breq.Fast = true; break;
                    case "--timing": breq.ShowTiming = true; break;
                }
            }
            if (breq.Steps == null || breq.Steps.Count == 0) { Console.Error.WriteLine("batch needs --steps-file <file> (or --steps '<json>')"); return 2; }
            using var bclient = new ImperiumClient();
            var swall = Stopwatch.StartNew();
            var bresp = await bclient.SendAsync(breq, autoStart: true).ConfigureAwait(false);
            swall.Stop();
            var bjson = JsonSerializer.Serialize(bresp, ImperiumDefaults.JsonOptions);
            Console.WriteLine(bjson);
            if (breq.ShowTiming ?? false)
            {
                var t = bclient.LastTiming;
                Console.Error.WriteLine(
                    $"[timing] cmd=batch daemon_ms={bresp.ElapsedMs:0.00} http_ms={(t != null ? t.WallMs.ToString("0") : "-")} cli_wall_ms={swall.ElapsedMilliseconds:0} out_bytes={Encoding.UTF8.GetByteCount(bjson)} nodes={bresp.NodeCount?.ToString() ?? "-"}");
            }
            return bresp.Ok ? 0 : 1;
        }

        var req = ParseCliArgs(args);
        if (req == null) return 2;

        using var client = new ImperiumClient();
        bool autoStart = req.Command is not ("shutdown" or "stop");
        var resp = await client.SendAsync(req, autoStart: autoStart).ConfigureAwait(false);
        var json = JsonSerializer.Serialize(resp, ImperiumDefaults.JsonOptions);
        // find prints compact lines instead of JSON (feature 2): the
        // Compact field carries the whole payload, so emit it verbatim.
        // stdout stays parseable line-by-line for an agent loop.
        // QC-E (Round 3): compact mode is determined by the REQUEST (Compact ==
        // true, e.g. `snapshot --compact` / `find`), not by a non-empty payload.
        // A zero-match compact view ("(no matches)") must still print the
        // stable `frame_token=...` header + line view instead of falling back
        // to JSON; and `--timing` follows the same contract for every compact
        // reply (one [timing] line on stderr, except `find`).
        bool compactRequested = req.Compact == true;
        if (compactRequested)
        {
            // The frame_token line is REQUIRED for usability: compact ids
            // (find/snapshot --compact) are only actionable together with
            // the token that bound them (click/set_value --frame-token).
            // Emit it first, machine-parseable, then the lines verbatim.
            Console.WriteLine($"frame_token={resp.FrameToken}");
            Console.WriteLine(string.IsNullOrEmpty(resp.Compact) ? "(no matches)" : resp.Compact);
        }
        else
            Console.WriteLine(json);
        // Per-step instrumentation (feature 1, opt-in --timing): one stderr
        // line with daemon time, HTTP wall time, output bytes and node
        // count, so an agent loop can see where each round trip went.
        // find is exempt: its compact lines ARE the compact output.
        if ((req.ShowTiming ?? false) && req.Command != "find" && !compactRequested)
        {
            var t = client.LastTiming;
            Console.Error.WriteLine(
                $"[timing] cmd={req.Command} daemon_ms={resp.ElapsedMs:0.00} " +
                $"http_ms={(t != null ? t.WallMs.ToString("0") : "-")} " +
                $"out_bytes={Encoding.UTF8.GetByteCount(json)} nodes={resp.NodeCount?.ToString() ?? "-"}");
        }
        // `imperium status` reports current working set AND the lifetime OS
        // peak against the hard 100 MB budget; a transient gate-on spike can
        // leave the final current value under budget, so the peak is printed
        // and flagged on its own.
        if (req.Command is "status" or "health" or "ping" && resp.Data != null)
        {
            long currentBytes = ReadLong(resp.Data, "working_set_bytes");
            if (currentBytes <= 0)
                currentBytes = (long)(ReadDouble(resp.Data, "working_set_mb") * 1048576);
            if (currentBytes > 0)
            {
                bool hasPeak = resp.Data.ContainsKey("peak_working_set_bytes") || resp.Data.ContainsKey("peak_working_set_mb");
                long peakBytes = ReadLong(resp.Data, "peak_working_set_bytes");
                if (peakBytes <= 0)
                    peakBytes = (long)(ReadDouble(resp.Data, "peak_working_set_mb") * 1048576);
                foreach (var line in DaemonMemoryBudget.StatusLines(currentBytes, peakBytes, hasPeak))
                    Console.WriteLine(line);
            }
        }
        return resp.Ok ? 0 : 1;
    }

    private static long ReadLong(IDictionary<string, object?> data, string key)
    {
        if (!data.TryGetValue(key, out var v) || v == null) return 0;
        if (v is System.Text.Json.JsonElement je)
        {
            if (je.ValueKind != System.Text.Json.JsonValueKind.Number) return 0;
            if (je.TryGetInt64(out var l)) return l;
            return je.TryGetDouble(out var d) ? (long)d : 0;
        }
        try { return Convert.ToInt64(v); } catch { }
        try { return (long)Convert.ToDouble(v); } catch { }
        return 0;
    }

    private static double ReadDouble(IDictionary<string, object?> data, string key)
    {
        if (!data.TryGetValue(key, out var v) || v == null) return 0;
        if (v is System.Text.Json.JsonElement je)
        {
            if (je.ValueKind != System.Text.Json.JsonValueKind.Number) return 0;
            return je.TryGetDouble(out var d) ? d : 0;
        }
        try { return Convert.ToDouble(v); } catch { return 0; }
    }

    private static ImperiumRequest? ParseCliArgs(string[] args)
    {
        var cmd = args[0].ToLowerInvariant();
        if (cmd == "raw")
        {
            if (args.Length < 2) return null;
            return JsonSerializer.Deserialize<ImperiumRequest>(args[1], ImperiumDefaults.JsonOptions);
        }
        // find: a wide snapshot filtered to interactive+visible lines,
        // printed as plain text by Main (the Compact field replaces the
        // JSON). It binds a real frame exactly like snapshot, so printed
        // ids work with click/set_value --frame-token. Defaults: 3000
        // nodes (past the 250 cap that hid Gmail compose), depth 24.
        if (cmd == "find")
        {
            var fq = new ImperiumRequest
            {
                Command = "snapshot",
                Compact = true,
                MaxNodes = 3000,
                MaxDepth = 24,
                ForceRefresh = true
            };
            for (int j = 1; j < args.Length; j++)
            {
                switch (args[j].ToLowerInvariant())
                {
                    case "--hwnd" when j + 1 < args.Length: fq.Hwnd = long.TryParse(args[++j], out var hv) ? hv : null; break;
                    case "--app" when j + 1 < args.Length: fq.App = args[++j]; break;
                    case "--role" when j + 1 < args.Length: fq.Role = args[++j]; break;
                    case "--name" when j + 1 < args.Length: fq.Name = args[++j]; break;
                    case "--query" when j + 1 < args.Length: fq.Query = args[++j]; break;
                    case "--automation-id" when j + 1 < args.Length: fq.AutomationId = args[++j]; break;
                    case "--max-nodes" when j + 1 < args.Length: fq.MaxNodes = int.TryParse(args[++j], out var nv) ? nv : null; break;
                    case "--max-depth" when j + 1 < args.Length: fq.MaxDepth = int.TryParse(args[++j], out var dv) ? dv : null; break;
                    case "--timeout-ms" when j + 1 < args.Length: fq.TimeoutMs = int.TryParse(args[++j], out var tv) ? tv : null; break;
                }
            }
            return fq;
        }

        var req = new ImperiumRequest { Command = cmd };
        int i = 1;

        // Optional positional sub-mode for overlay / policy / voice
        if (cmd is "overlay" or "policy" or "voice" && i < args.Length && !args[i].StartsWith("--"))
        {
            req.Mode = args[i++];
        }

        while (i < args.Length)
        {
            var flag = args[i];
            if (!flag.StartsWith("--")) { i++; continue; }
            var key = flag[2..].ToLowerInvariant();

            string Next() => (i + 1 < args.Length) ? args[++i] : "";
            int NextInt() => int.TryParse(Next(), out var v) ? v : 0;
            long NextLong() => long.TryParse(Next(), out var v) ? v : 0;
            double NextDbl() => double.TryParse(Next(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var v) ? v : 0;
            bool NextBool()
            {
                if (i + 1 < args.Length && !args[i + 1].StartsWith("--"))
                {
                    var val = args[i + 1].ToLowerInvariant();
                    if (val is "true" or "false" or "1" or "0") { i++; return val is "true" or "1"; }
                }
                return true;
            }

            switch (key)
            {
                case "hwnd": req.Hwnd = NextLong(); break;
                case "id": req.Id = NextInt(); break;
                case "app": req.App = Next(); break;
                case "args": req.Args = Next(); break;
                case "query": req.Query = Next(); break;
                case "name": req.Name = Next(); break;
                case "role": req.Role = Next(); break;
                case "automation-id": req.AutomationId = Next(); break;
                case "text": req.Text = Next(); break;
                case "keys": req.Keys = Next(); break;
                case "button": req.Button = Next(); break;
                case "clicks": req.Clicks = NextInt(); break;
                case "double": req.Double = NextBool(); break;
                case "semantic": req.Semantic = NextBool(); break;
                case "x": req.X = NextInt(); break;
                case "y": req.Y = NextInt(); break;
                case "to-x": req.ToX = NextInt(); break;
                case "to-y": req.ToY = NextInt(); break;
                case "width": req.Width = NextInt(); break;
                case "height": req.Height = NextInt(); break;
                case "delta": req.Delta = NextInt(); break;
                case "delta-x": req.DeltaX = NextInt(); break;
                case "image": req.IncludeImage = NextBool(); break;
                case "save": req.SaveImage = NextBool(); break;
                case "out": req.OutPath = Next(); break;
                case "format": req.Format = Next(); break;
                case "quality": req.Quality = NextInt(); break;
                case "max-width": req.MaxWidth = NextInt(); break;
                case "max-nodes": req.MaxNodes = NextInt(); break;
                case "max-depth": req.MaxDepth = NextInt(); break;
                case "timeout-ms": req.TimeoutMs = NextInt(); break;
                case "interval-ms": req.IntervalMs = NextInt(); break;
                case "settle-ms": req.SettleMs = NextInt(); break;
                case "frames": req.Frames = NextInt(); break;
                case "min-change": req.MinChangeRatio = NextDbl(); break;
                case "until": req.UntilText = Next(); break;
                case "until-gone": req.UntilGoneText = Next(); break;
                case "color": req.Color = Next(); break;
                case "tolerance": req.ColorTolerance = NextInt(); break;
                case "state": req.State = Next(); break;
                case "reason": req.Reason = Next(); break;
                case "mode": req.Mode = Next(); break;
                case "enabled": req.Enabled = NextBool(); break;
                case "animate": req.Animate = NextBool(); break;
                case "som": req.DrawSom = NextBool(); break;
                case "diff": req.ReturnDiff = NextBool(); break;
                case "tree": req.ReturnTree = NextBool(); break;
                case "force": req.ForceRefresh = NextBool(); break;
                case "compact": req.Compact = NextBool(); break;
                case "diff-after": req.DiffAfter = NextBool(); break;
                case "timing": req.ShowTiming = NextBool(); break;
                case "region":
                    var parts = Next().Split(',');
                    if (parts.Length == 4 && int.TryParse(parts[0], out var rx) && int.TryParse(parts[1], out var ry) && int.TryParse(parts[2], out var rw) && int.TryParse(parts[3], out var rh))
                        req.Region = new RectInfo { X = rx, Y = ry, Width = rw, Height = rh };
                    break;
                case "frame-token": req.FrameToken = Next(); break;
                case "pending-id": req.PendingId = Next(); break;
                case "agent-id": req.AgentId = Next(); break;
                case "steps-file":
                    var filePath = Next();
                    if (File.Exists(filePath))
                        req.Steps = JsonSerializer.Deserialize<List<ImperiumRequest>>(File.ReadAllText(filePath), ImperiumDefaults.JsonOptions);
                    break;
                case "steps":
                    req.Steps = JsonSerializer.Deserialize<List<ImperiumRequest>>(Next(), ImperiumDefaults.JsonOptions);
                    break;
                case "items":
                    req.Items = JsonSerializer.Deserialize<List<OverlayItem>>(Next(), ImperiumDefaults.JsonOptions);
                    break;
                case "json":
                    return JsonSerializer.Deserialize<ImperiumRequest>(Next(), ImperiumDefaults.JsonOptions);
            }
            i++;
        }
        return req;
    }

    private static void PrintUsage()
    {
        Console.WriteLine("""
Imperium v1.0.0 — Universal Real-Time Desktop Engine (Rp 0/min Local-First)

Usage:
  imperium --mcp                       Start stdio MCP server (Antigravity, Claude Code, Codex, Cursor, etc.)
  imperium status                      Daemon state + working set MB (hard limit 100 MB, warns when over)
  imperium autostart on|off|status     Start daemon at logon via HKCU Run (no admin, default off)
  imperium local on|off|status         Tier-1 local model (LFM3-1.7B via llama-server): enable/disable/probe (default off)
  imperium pick --instruction "..."    Let the local model pick which element to click (same gate; --app/--hwnd to target)
  imperium apps                        List visible desktop windows
  imperium launch --app notepad.exe    Launch app and return hwnd
  imperium snapshot --app Notepad [--som] [--image --out snap.jpg]
  imperium snapshot --hwnd H --compact       Compact lines: interactive+visible only (id role name state)
  imperium find --hwnd H [--role Button] [--name Send]   Find controls as compact lines (wide scan, no 250 cap)
  imperium screenshot [--hwnd H] [--out cap.jpg] [--som]
  imperium diff [--hwnd H]             Fast tile-based dirty-rect diff (~1-4ms)
  imperium ocr [--hwnd H]              Zero-cost local Windows OCR
  imperium click --id 3 --hwnd H [--diff-after]  Click (+ optional post-action UI diff in the reply)
  imperium type --text "Hello"         Fast Unicode typing
  imperium key --keys "ctrl+s"         Chord or timed burst ("w:400,none:100")
  imperium set_value --id 2 --text hi  Instant UIA ValuePattern set
  imperium drag --x 100 --y 100 --to-x 300 --to-y 200
  imperium batch --steps-file plan.json
  imperium wait_change --hwnd H [--timeout-ms 5000]
  imperium wait_stable --hwnd H [--settle-ms 300]
  imperium wait_text --hwnd H --until "Done"
  imperium burst --hwnd H --frames 6 --interval-ms 120 --out sheet.jpg
  imperium overlay <annotate|highlight|point|caption|som|clear|show|hide|snapshot> ...
  imperium voice <say|listen> [--text "Halo"]
  imperium policy <get|approve|revoke> [--app notepad]
  imperium pending_status --pending-id <id>          Query a stored confirmation (lookup only)
  imperium cancel_pending --pending-id <id> [--agent-id A]  Cancel YOUR OWN pending (never executes; approve stays physical)
  imperium stop | resume | shutdown
  imperium raw '<json>'                Send raw ImperiumRequest JSON
""");
    }
}
