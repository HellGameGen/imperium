using System.Text.Json;

namespace Imperium.Core;

/// <summary>One telemetry record: a single command's outcome and per-stage
/// durations. Durations are milliseconds; a stage that never ran (e.g. the
/// gate was never reached on an early kill-switch exit) stays null and is
/// omitted from the JSON line.</summary>
public sealed class TelemetryEntry
{
    public DateTimeOffset Timestamp { get; set; } = DateTimeOffset.UtcNow;
    public string Command { get; set; } = string.Empty;
    /// <summary>Gate decision: safe / confirm / block / busy / none (never reached).</summary>
    public string Gate { get; set; } = "none";
    public double? ResolveMs { get; set; }
    public double? GateMs { get; set; }
    public double? ExecuteMs { get; set; }
    public double? TotalMs { get; set; }
    public bool Ok { get; set; }
    public string? Code { get; set; }
    /// <summary>Already-safe action summary (see <see cref="TelemetryPolicy.SafeSummary"/>);
    /// never user content.</summary>
    public string? Summary { get; set; }
}

/// <summary>
/// Pure helpers for the telemetry JSONL format: sanitization, safe summaries,
/// rotation math, and line formatting. No clock or Windows dependency except
/// the entry's own timestamp, so everything here is unit-testable on Linux
/// (see tests/Imperium.Risk.Tests).
///
/// Privacy invariant: typed/pasted text, clipboard content, key chords, and
/// element labels (which routinely contain user data: names, emails, file
/// names) are NEVER logged. Only the command name, the gate decision, stage
/// durations, ok/code, and a summary built from non-content fields survive.
/// </summary>
public static class TelemetryPolicy
{
    public const string GateSafe = "safe";
    public const string GateConfirm = "confirm";
    public const string GateBlock = "block";
    public const string GateBusy = "busy";
    public const string GateNone = "none";

    public const int MaxSummaryLength = 120;
    public const int MaxTokenLength = 64;

    private static readonly HashSet<string> KnownGates = new(StringComparer.Ordinal)
    {
        GateSafe, GateConfirm, GateBlock, GateBusy, GateNone
    };

    /// <summary>Whitelist for the gate field; anything else collapses to "none".</summary>
    public static string NormalizeGate(string? gate)
    {
        var g = (gate ?? string.Empty).Trim().ToLowerInvariant();
        return KnownGates.Contains(g) ? g : GateNone;
    }

    /// <summary>Single-line, length-capped cleanup for free-form text that
    /// ends up in the log. Kills CR/LF so one entry can never split into two
    /// lines or forge a second record.</summary>
    public static string Sanitize(string? value)
    {
        if (string.IsNullOrEmpty(value)) return string.Empty;
        var cleaned = value.Replace('\r', ' ').Replace('\n', ' ').Trim();
        // Collapse runs of whitespace/control characters to a single space.
        var sb = new System.Text.StringBuilder(cleaned.Length);
        bool lastWasSpace = false;
        foreach (var ch in cleaned)
        {
            if (char.IsWhiteSpace(ch) || char.IsControl(ch))
            {
                if (!lastWasSpace) sb.Append(' ');
                lastWasSpace = true;
            }
            else
            {
                sb.Append(ch);
                lastWasSpace = false;
            }
        }
        var s = sb.ToString().Trim();
        return s.Length <= MaxSummaryLength ? s : s[..MaxSummaryLength];
    }

    /// <summary>Token cleanup for command/gate/code fields: no whitespace,
    /// no control characters, capped length.</summary>
    public static string SanitizeToken(string? value)
    {
        if (string.IsNullOrEmpty(value)) return string.Empty;
        var chars = value.Trim().Where(c => !char.IsWhiteSpace(c) && !char.IsControl(c)).ToArray();
        var s = new string(chars);
        return s.Length <= MaxTokenLength ? s : s[..MaxTokenLength];
    }

    /// <summary>Process-name token for launch/close summaries. App strings on
    /// the wire may be window-title fragments (user data), so only plain
    /// executable/process tokens pass; anything else is dropped entirely.</summary>
    public static string? SafeAppToken(string? app)
    {
        if (string.IsNullOrWhiteSpace(app)) return null;
        var a = app.Trim();
        if (a.Length == 0 || a.Length > 64) return null;
        foreach (var ch in a)
        {
            if (!(char.IsLetterOrDigit(ch) || ch is '.' or '_' or '-'))
                return null;
        }
        return a;
    }

    /// <summary>
    /// Builds the loggable summary for a request from non-content fields
    /// only. Text/keys/clipboard/labels/paths/queries never appear:
    /// type-like commands log a character count, keys a chord count, clicks
    /// coordinates or an element id, 'do' intents nothing beyond the command.
    /// </summary>
    public static string SafeSummary(ImperiumRequest req, string? command = null)
    {
        var cmd = SanitizeToken(command ?? req.Command).ToLowerInvariant();
        if (cmd.Length == 0) cmd = "(empty)";
        switch (cmd)
        {
            case "type" or "paste" or "set_value":
                return $"{cmd} {req.Text?.Length ?? 0} chars";
            case "key" or "keys" or "hotkey":
            {
                int chords = string.IsNullOrWhiteSpace(req.Keys)
                    ? 0
                    : req.Keys.Split(',', StringSplitOptions.RemoveEmptyEntries).Length;
                return chords == 0 ? $"{cmd} (empty)" : $"{cmd} {chords} chord(s)";
            }
            case "click" or "double_click" or "right_click":
                if (req.X.HasValue && req.Y.HasValue)
                    return $"{cmd} ({req.X.Value},{req.Y.Value})";
                return req.Id.HasValue ? $"{cmd} id={req.Id.Value}" : cmd;
            case "cancel_pending":
                return "cancel_pending"; // pending_id/agent_id never logged (identifiers)
            case "do":
                return "do"; // free-text intent: never logged
            case "pick":
                return req.Id.HasValue ? $"pick id={req.Id.Value}" : "pick"; // instruction never logged
            case "launch":
            {
                var app = SafeAppToken(req.App);
                return app == null ? cmd : $"{cmd} {app}";
            }
            case "close" or "close_window":
            {
                var app = SafeAppToken(req.App);
                return app == null ? cmd : $"{cmd} {app}";
            }
            case "voice":
            {
                var mode = SanitizeToken(req.Mode).ToLowerInvariant();
                return mode is "say" or "listen" ? $"voice {mode}" : "voice";
            }
            case "overlay":
            {
                var mode = SanitizeToken(req.Mode).ToLowerInvariant();
                return mode.Length == 0 ? "overlay" : $"overlay {mode}";
            }
            case "policy":
            {
                var mode = SanitizeToken(req.Mode).ToLowerInvariant();
                return mode is "get" or "set" or "approve" or "revoke" ? $"policy {mode}" : "policy";
            }
            case "batch" or "run":
                return $"{cmd} ({req.Steps?.Count ?? 0} steps)";
            case "drag":
                return req.Points != null ? $"drag {req.Points.Count} pts" : "drag";
            default:
                return cmd; // read-only/navigation commands carry no content fields
        }
    }

    /// <summary>Pure rotation decision: rotate once the file reaches the cap.</summary>
    public static bool NeedsRotation(long currentSize, long maxBytes) =>
        maxBytes > 0 && currentSize >= maxBytes;

    public static string RotatedPath(string path, int index) => $"{path}.{index}";

    /// <summary>Formats one entry as a single-line JSON object (no trailing
    /// newline). Command/gate/code are token-sanitized and the summary is
    /// sanitized again here, so even a hand-built entry cannot inject extra
    /// lines or unbounded content into the log.</summary>
    public static string FormatLine(TelemetryEntry entry)
    {
        var clean = new TelemetryEntry
        {
            Timestamp = entry.Timestamp,
            Command = SanitizeToken(entry.Command),
            Gate = NormalizeGate(entry.Gate),
            ResolveMs = entry.ResolveMs,
            GateMs = entry.GateMs,
            ExecuteMs = entry.ExecuteMs,
            TotalMs = entry.TotalMs,
            Ok = entry.Ok,
            Code = string.IsNullOrWhiteSpace(entry.Code) ? null : SanitizeToken(entry.Code),
            Summary = string.IsNullOrWhiteSpace(entry.Summary) ? null : Sanitize(entry.Summary)
        };
        return JsonSerializer.Serialize(clean, ImperiumDefaults.JsonOptions);
    }
}

/// <summary>
/// Appends telemetry lines to the JSONL file in the Imperium data folder.
/// Best-effort by contract: any IO failure is swallowed so telemetry can
/// never break command dispatch. Simple size rotation: at
/// <see cref="DefaultMaxBytes"/> the file shifts to <c>.1</c>, <c>.2</c>,
/// <c>.3</c> (oldest dropped), keeping total growth bounded (~4 MiB).
/// </summary>
public static class TelemetryLog
{
    public const long DefaultMaxBytes = 1_048_576; // 1 MiB per file
    public const int DefaultMaxBackups = 3;

    private static readonly object Gate = new();

    public static void Append(TelemetryEntry entry, string? path = null,
        long maxBytes = DefaultMaxBytes, int maxBackups = DefaultMaxBackups)
    {
        try
        {
            var file = path ?? ImperiumDefaults.TelemetryFile;
            var line = TelemetryPolicy.FormatLine(entry);
            lock (Gate)
            {
                var dir = Path.GetDirectoryName(file);
                if (!string.IsNullOrEmpty(dir))
                    Directory.CreateDirectory(dir);
                RotateIfNeeded(file, maxBytes, maxBackups);
                File.AppendAllText(file, line + "\n");
            }
        }
        catch
        {
            // Telemetry is observability only: never fail the command for it.
        }
    }

    /// <summary>Shifts <paramref name="path"/> to <c>.1</c> (and older backups
    /// down) when the file reached <paramref name="maxBytes"/>. Missing files
    /// and IO errors are ignored (best-effort, like <see cref="Append"/>).</summary>
    public static void RotateIfNeeded(string path, long maxBytes = DefaultMaxBytes,
        int maxBackups = DefaultMaxBackups)
    {
        try
        {
            if (maxBackups < 1 || maxBytes <= 0) return;
            if (!File.Exists(path)) return;
            if (!TelemetryPolicy.NeedsRotation(new FileInfo(path).Length, maxBytes)) return;

            var oldest = TelemetryPolicy.RotatedPath(path, maxBackups);
            if (File.Exists(oldest)) File.Delete(oldest);
            for (int i = maxBackups - 1; i >= 1; i--)
            {
                var src = TelemetryPolicy.RotatedPath(path, i);
                if (File.Exists(src))
                    File.Move(src, TelemetryPolicy.RotatedPath(path, i + 1), overwrite: true);
            }
            File.Move(path, TelemetryPolicy.RotatedPath(path, 1), overwrite: true);
        }
        catch
        {
            // Best-effort rotation: append continues against the old file.
        }
    }
}
