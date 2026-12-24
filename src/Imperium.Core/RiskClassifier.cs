using System.Text.RegularExpressions;

namespace Imperium.Core;

public enum RiskLevel
{
    Safe,
    Confirm,
    Block
}

/// <summary>Verdict of <see cref="RiskClassifier"/>: level, why, and a short
/// human-readable summary of the action (never includes typed/pasted text).</summary>
public sealed record RiskVerdict(RiskLevel Level, string Reason, string Summary);

/// <summary>
/// Pure risk classification of an <see cref="ImperiumRequest"/>: no Windows,
/// UIA, IO, or clock dependency, so it can be unit-tested anywhere.
///
/// Safe    = may run immediately.
/// Confirm = destructive/irreversible: the daemon stores the request as a
///           pending action (PendingConfirmationStore) and a physical user
///           approval (low-level mouse hook, daemon-side) executes it once.
///           Nothing in the request itself can approve it (no self-approve
///           field is read; pending_id is a status lookup only).
/// Block   = an agent must never do this (policy self-approval, daemon
///           shutdown), confirmation or not.
///
/// Fail-closed limits of classifying from the request alone: a click aimed
/// by coordinates or by element id without a resolved name carries no target
/// label to judge, so — unless the dispatcher resolved one — it is Confirm;
/// 'do' intents are always Confirm (keyword regexes cannot prove an intent
/// read-only); drags are always Confirm; type/paste/set_value are Confirm
/// when the target (or, untargeted, the focused element) is a password field
/// or cannot be proven not one while being an input field. The dispatcher
/// fills Resolved*/Focused* from UIA before classification.
/// </summary>
public static class RiskClassifier
{
    private const int MaxBatchDepth = 4;

    // Every command registered in CommandDispatcher (lock-free fast paths in
    // DispatchAsync + ExecuteCore cases). A command with no explicit case in
    // Classify() must be added here AND get a case; anything not listed here
    // is unknown and Blocked (see the default arm). tests/Imperium.Risk.Tests
    // mirrors this set against CommandDispatcher.cs so a newly registered
    // command without a classification fails the tests.
    public static readonly IReadOnlySet<string> KnownCommands = new HashSet<string>
    {
        "stop", "kill", "abort", "resume", "reset", "status", "health", "ping", "pending_status",
        "shutdown", "overlay", "policy",
        "apps", "windows", "list_windows", "launch", "focus", "close", "close_window",
        "window_state", "resize", "resize_window", "snapshot", "observe", "screenshot",
        "capture", "diff", "ocr", "click", "double_click", "right_click", "move",
        "drag", "scroll", "key", "keys", "hotkey", "type", "paste", "set_value",
        "wait_change", "wait_stable", "wait_pixel", "wait_text", "burst", "do",
        "batch", "run", "voice"
    };

    // Element labels whose activation is destructive or commits something.
    // (?<![A-Za-z]) instead of \b so automation ids like "btn_delete" match.
    private static readonly Regex DangerousLabel = new(
        @"(?<![A-Za-z])(delete|hapus|remove|erase|wipe|discard|buang|uninstall|format|" +
        @"send|kirim|submit|pay|bayar|checkout|purchase|beli|order|transfer|" +
        @"close|tutup|exit|quit|keluar|sign[\s_-]?out|log[\s_-]?out)(?![A-Za-z])",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex PasswordLabel = new(
        @"(?<![A-Za-z])(password|passwd|sandi|kata[\s_-]?sandi|pin)(?![A-Za-z])",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    // Roles that accept typed/set text (UIA ControlType). Set/full entry:
    // UIA role names as produced by UiaEngine (ProgrammaticName minus the
    // "ControlType." prefix).
    private static readonly HashSet<string> InputRoles = new(StringComparer.OrdinalIgnoreCase)
    {
        "Edit", "ComboBox", "Document", "Slider", "Spinner", "SearchBox",
        "DatePicker", "TimePicker", "Calendar"
    };

    public static RiskVerdict Classify(ImperiumRequest req) => Classify(req, depth: 0);

    private static RiskVerdict Classify(ImperiumRequest req, int depth)
    {
        var cmd = (req.Command ?? string.Empty).Trim().ToLowerInvariant();
        var target = TargetLabel(req);

        switch (cmd)
        {
            // --- Never for an agent, confirmation or not ---
            case "shutdown":
                return Block("Agent tidak boleh mematikan daemon.", "shutdown daemon");

            case "policy":
            {
                var mode = (req.Mode ?? "get").Trim().ToLowerInvariant();
                return mode is "approve" or "revoke" or "set"
                    ? Block("Agent tidak boleh mengubah policy/approval sendiri.", $"policy {mode}")
                    : Safe("Baca policy.", "policy get");
            }

            // Resume is a user-only action: the only path an agent cannot
            // forge is the daemon's own tray menu (OverlayEngine calls
            // PolicyGuard.Resume() in-process). CLI/MCP resume travel over
            // the same HTTP + session-token channel as agent commands, so
            // the dispatcher cannot tell user from agent — Block here.
            case "resume" or "reset":
                return Block("Agent tidak boleh resume sendiri; resume hanya lewat menu tray overlay (kontrol fisik user).",
                    $"{cmd} daemon");

            // --- Needs physical confirmation ---
            case "launch":
                return string.IsNullOrWhiteSpace(req.App)
                    ? Safe("Launch tanpa app ditolak validasi downstream.", "launch (no app)")
                    : Confirm("Meluncurkan aplikasi/proses baru.", $"launch {Trim(req.App)}");

            case "close" or "close_window":
                return Confirm("Menutup jendela bisa membuang pekerjaan yang belum tersimpan.",
                    $"close window{AppSuffix(req)}");

            case "click" or "double_click" or "right_click":
            {
                if (DangerousLabel.IsMatch(target))
                    return Confirm($"Elemen '{Trim(target)}' bersifat destruktif/komit (hapus/kirim/bayar/tutup).",
                        $"{cmd} '{Trim(target)}'");
                // Fail closed when nothing judged the target: a click by id
                // whose resolve failed (dispatcher could not fill Resolved*),
                // a bare click with no target at all, and a pure coordinate
                // click carry no label to verify. Only an explicitly named
                // element, or an id/name whose resolved label the daemon
                // filled in, may be Safe.
                bool targeted = req.Id.HasValue
                    || !string.IsNullOrWhiteSpace(req.Name) || !string.IsNullOrWhiteSpace(req.Role)
                    || !string.IsNullOrWhiteSpace(req.AutomationId)
                    || !string.IsNullOrWhiteSpace(req.ResolvedName) || !string.IsNullOrWhiteSpace(req.ResolvedAutomationId)
                    || !string.IsNullOrWhiteSpace(req.ResolvedRole);
                if (!targeted)
                    return Confirm("Klik tanpa target elemen yang bisa diverifikasi labelnya.",
                        $"{cmd} ({req.X?.ToString() ?? "?"},{req.Y?.ToString() ?? "?"})");
                if (req.Id.HasValue && string.IsNullOrWhiteSpace(req.ResolvedName)
                    && string.IsNullOrWhiteSpace(req.ResolvedAutomationId)
                    && string.IsNullOrWhiteSpace(req.Name) && string.IsNullOrWhiteSpace(req.AutomationId))
                    return Confirm("Klik by-id gagal di-resolve; label elemen tidak diketahui.",
                        $"{cmd} id={req.Id.Value}");
                return Safe("Klik elemen biasa.", $"{cmd}{TargetSuffix(target)}");
            }

            case "key" or "keys" or "hotkey":
                return ClassifyKeys(req.Keys);

            case "type" or "paste" or "set_value":
            {
                int chars = req.Text?.Length ?? 0;
                // A newline in typed/pasted text acts as Enter: it can submit
                // forms, send messages, or run what precedes it (TypeUnicode
                // maps '\n' to VK_RETURN). Check the text, never echo it.
                if (req.Text != null && (req.Text.Contains('\n') || req.Text.Contains('\r')))
                    return Confirm("Teks berisi newline berfungsi sebagai Enter (bisa submit/kirim).",
                        $"{cmd} {chars} chars (contains newline)");
                if (PasswordLabel.IsMatch(target))
                    return Confirm("Menulis ke field password/PIN.", $"{cmd} {chars} chars into '{Trim(target)}'");
                var passwordVerdict = ClassifyPasswordTarget(req, cmd, chars);
                if (passwordVerdict != null)
                    return passwordVerdict;
                return Safe("Menulis teks biasa.", $"{cmd} {chars} chars{TargetSuffix(target)}");
            }

            // 'do' runs free-text intents (FastIntentRunner launches apps/URLs,
            // creates folders, types into browsers...). Keyword regexes cannot
            // prove an intent read-only — an unmatched-looking text can still
            // match a runner path or a future one — so fail closed: always
            // Confirm. Empty text is Safe only because ExecuteCore rejects it
            // (missing_text) without running anything.
            case "do":
                return string.IsNullOrWhiteSpace(req.Text)
                    ? Safe("Intent kosong tidak menjalankan apa-apa.", "do (empty)")
                    : Confirm("Intent 'do' tidak bisa dibuktikan baca-saja dari teksnya.", $"do: {Trim(req.Text)}");

            case "drag":
                return Confirm("Drag memindahkan/memilih/mengubah elemen secara fisik dan tidak bisa diverifikasi baca-saja.",
                    "drag");

            case "burst":
                return string.IsNullOrWhiteSpace(req.OutPath)
                    ? Safe("Burst capture tanpa menulis file.", "burst capture")
                    : Confirm("Burst menulis file ke path pilihan agent.", $"burst -> {Trim(req.OutPath)}");

            case "snapshot" or "observe" or "screenshot" or "capture":
                return !string.IsNullOrWhiteSpace(req.OutPath) || req.SaveImage == true
                    ? Confirm("Capture menulis file ke disk.", $"{cmd} -> {Trim(req.OutPath ?? "(default path)")}")
                    : Safe("Capture baca-saja.", cmd);

            case "overlay":
            {
                var mode = (req.Mode ?? "status").Trim().ToLowerInvariant();
                return mode == "snapshot" && !string.IsNullOrWhiteSpace(req.OutPath)
                    ? Confirm("Overlay snapshot menulis file ke path pilihan agent.", $"overlay snapshot -> {Trim(req.OutPath)}")
                    : Safe("Overlay visual saja.", $"overlay {mode}");
            }

            case "batch" or "run":
            {
                if (req.Steps == null || req.Steps.Count == 0)
                    return Safe("Batch kosong ditolak validasi downstream.", "batch (empty)");
                if (depth >= MaxBatchDepth)
                    return Confirm("Batch bersarang terlalu dalam untuk diverifikasi.", "batch (nested too deep)");

                RiskVerdict worst = Safe("Semua step aman.", $"batch ({req.Steps.Count} steps)");
                for (int i = 0; i < req.Steps.Count; i++)
                {
                    var step = Classify(req.Steps[i], depth + 1);
                    if (step.Level > worst.Level)
                        worst = step with
                        {
                            Reason = $"Step {i + 1}/{req.Steps.Count}: {step.Reason}",
                            Summary = $"batch step {i + 1}: {step.Summary}"
                        };
                    if (worst.Level == RiskLevel.Block) break;
                }
                return worst;
            }

            // --- Read-only / stopping / ordinary navigation ---
            // ("resume"/"reset" are Block above: user-only via the tray.)
            case "stop" or "kill" or "abort"
                or "status" or "health" or "ping" or "pending_status"
                or "apps" or "windows" or "list_windows"
                or "focus" or "window_state" or "resize" or "resize_window"
                or "move" or "scroll"
                or "diff"
                or "wait_change" or "wait_stable" or "wait_pixel" or "wait_text"
                or "ocr" or "voice":
                return Safe("Perintah baca-saja/navigasi biasa.", cmd);

            default:
                // Unknown command: a command registered in the dispatcher
                // without an explicit classification here must fail closed.
                return Block("Perintah tidak dikenal/tidak terklasifikasi; fail-closed.",
                    cmd.Length == 0 ? "(empty)" : cmd);
        }
    }

    // Allowlist for Safe keys (task rule 6): navigation keys and bare/modifier
    // combinations only (e.g. "tab", "shift+tab", "ctrl+home"). Everything
    // outside the allowlist is Confirm unless a Block rule above caught it.
    // Enter/space activate the focused button, ctrl+s saves, shift+delete
    // deletes permanently — all Confirm per explicit rules checked below
    // (they are also outside the allowlist; explicit checks keep reasons clear).
    private static readonly HashSet<string> SafeKeys = new()
    {
        "tab", "up", "down", "left", "right", "esc", "home", "end", "pageup", "pagedown"
    };

    private static readonly HashSet<string> Modifiers = new()
    {
        "ctrl", "alt", "shift", "win", "meta", "super"
    };

    private static RiskVerdict ClassifyKeys(string? keys)
    {
        if (string.IsNullOrWhiteSpace(keys))
            return Safe("Keys kosong ditolak validasi downstream.", "key (empty)");

        // Chord spec: "ctrl+a", timed bursts "w:500,alt+f4:100".
        foreach (var segment in keys.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var chord = segment.Split(':', 2)[0].Trim().ToLowerInvariant();
            var parts = chord.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                             .Select(NormalizeKey)
                             .ToHashSet();
            if (parts.Count == 0 || parts.Contains("none")) continue;

            string summary = $"key {chord}";
            // Explicit Confirm rules: focused-button activators, save, and
            // permanent delete. These are outside the Safe allowlist too.
            if (parts.Contains("enter") || parts.Contains("return") || parts.Contains("space"))
                return Confirm("Enter/Space menekan tombol fokus (bisa submit/komit).", summary);
            if (parts.SetEquals(new[] { "ctrl", "s" }))
                return Confirm("Ctrl+S menyimpan dokumen/file.", summary);
            if (parts.Contains("delete") && parts.Contains("shift"))
                return Confirm("Shift+Delete menghapus permanen.", summary);
            if (parts.SetEquals(new[] { "alt", "f4" }))
                return Confirm("Alt+F4 menutup aplikasi.", summary);
            if (parts.Contains("delete"))
                return Confirm("Tombol Delete menghapus seleksi/file.", summary);
            if (parts.Contains("ctrl") && (parts.Contains("w") || parts.Contains("q")))
                return Confirm("Ctrl+W/Q menutup tab/aplikasi.", summary);
            if (parts.Contains("ctrl") && parts.Contains("alt"))
                return Confirm("Chord Ctrl+Alt bersifat sistem/destruktif.", summary);
            if ((parts.Contains("win") || parts.Contains("meta") || parts.Contains("super"))
                && (parts.Contains("r") || parts.Contains("l") || parts.Contains("x")))
                return Confirm("Chord Win+R/L/X membuka Run, mengunci, atau menu sistem.", summary);
            if (parts.Contains("ctrl") && parts.Contains("shift") && parts.Contains("esc"))
                return Confirm("Ctrl+Shift+Esc membuka Task Manager.", summary);
            // Alt+Tab switches the focused window: the agent keeps acting,
            // but on a different surface than the caller may expect.
            if (parts.Contains("alt") && parts.Contains("tab"))
                return Confirm("Alt+Tab mengganti jendela fokus.", summary);

            // Allowlist check: Safe iff every non-modifier key is an allowed
            // navigation key. Modifiers alone are Safe; chords mixing a
            // navigation key with modifiers (shift+tab, ctrl+home) are Safe.
            // Any other key/chord (letters incl. ctrl+c, backspace, f-keys…)
            // is Confirm — inverting the previous denylist (rule 6).
            var nonModifiers = parts.Where(p => !Modifiers.Contains(p)).ToList();
            bool allowed = nonModifiers.Count == 0
                || nonModifiers.All(p => SafeKeys.Contains(p));
            if (!allowed)
                return Confirm("Key/chord di luar allowlist aman (tab/panah/esc/home/end/pgup/pgdn/modifier tunggal).", summary);
        }
        return Safe("Key navigasi/modifier aman.", $"key {Trim(keys)}");
    }

    // Password awareness for type/paste/set_value, from facts the daemon
    // resolved via UIA (Resolved* for an explicit target, Focused* for an
    // untargeted write into whatever has focus). Returns Confirm, or null
    // when the write is provably not into a password field. Pure/unknown
    // facts (IsPassword null) on an input field fail closed.
    private static RiskVerdict? ClassifyPasswordTarget(ImperiumRequest req, string cmd, int chars)
    {
        // Explicit target: the resolved element is the write destination.
        // (An input-role fallback also counts: a resolved Edit with unreadable
        // IsPassword is an unverified input and fails closed.)
        if (req.ResolvedIsPassword.HasValue || req.ResolvedIsInput.HasValue
            || IsInputRole(req.ResolvedRole))
        {
            if (req.ResolvedIsPassword == true)
                return Confirm("Menulis ke field password (UIA IsPassword).", $"{cmd} {chars} chars into password field");
            bool input = req.ResolvedIsInput ?? (IsInputRole(req.ResolvedRole) || IsInputRole(req.Role));
            if (input && req.ResolvedIsPassword == null)
                return Confirm("Tidak bisa dipastikan target bukan password (IsPassword tidak terbaca) pada field input.",
                    $"{cmd} {chars} chars into unverified input");
            return null;
        }

        // Untargeted write (type/paste with no id/name/role/automation_id):
        // text lands in the focused element, so judge that instead.
        bool targeted = req.Id.HasValue
            || !string.IsNullOrWhiteSpace(req.Name) || !string.IsNullOrWhiteSpace(req.Role)
            || !string.IsNullOrWhiteSpace(req.AutomationId);
        if (targeted)
        {
            // type/set_value refuse to write when the target cannot be
            // resolved, but paste ignores its target and always writes to
            // the focused element — so a targeted paste whose resolve
            // failed must fail closed here.
            if (cmd == "paste")
                return Confirm("Paste bertarget gagal di-resolve; paste tetap menulis ke elemen terfokus yang tidak terverifikasi.",
                    $"{cmd} {chars} chars into unresolved target");
            return null; // type/set_value: ExecuteCore refuses; label rules above already applied
        }
        if (req.FocusedIsPassword == true)
            return Confirm("Menulis ke field password yang sedang terfokus (UIA IsPassword).",
                $"{cmd} {chars} chars into focused password field");
        bool focusedInput = req.FocusedIsInput ?? false;
        if (focusedInput && req.FocusedIsPassword == null)
            return Confirm("Tidak bisa dipastikan elemen terfokus bukan password (IsPassword tidak terbaca) pada field input.",
                $"{cmd} {chars} chars into unverified focused input");
        return null;
    }

    private static bool IsInputRole(string? role) =>
        !string.IsNullOrWhiteSpace(role) && InputRoles.Contains(role.Trim());

    private static string NormalizeKey(string key) => key switch
    {
        "control" => "ctrl",
        "del" => "delete",
        "escape" => "esc",
        "windows" or "command" or "cmd" => "win",
        "pgup" => "pageup",
        "pgdn" => "pagedown",
        "menu" => "alt",
        _ => key
    };

    private static string TargetLabel(ImperiumRequest req) =>
        string.Join(" ", new[] { req.Name, req.ResolvedName, req.AutomationId, req.ResolvedAutomationId, req.Role, req.ResolvedRole }
            .Where(s => !string.IsNullOrWhiteSpace(s)));

    private static string TargetSuffix(string target) =>
        string.IsNullOrWhiteSpace(target) ? string.Empty : $" '{Trim(target)}'";

    private static string AppSuffix(ImperiumRequest req) =>
        string.IsNullOrWhiteSpace(req.App) ? string.Empty : $" ({Trim(req.App)})";

    private static string Trim(string? s)
    {
        s = (s ?? string.Empty).Trim();
        return s.Length <= 80 ? s : s[..77] + "...";
    }

    private static RiskVerdict Safe(string reason, string summary) => new(RiskLevel.Safe, reason, summary);
    private static RiskVerdict Confirm(string reason, string summary) => new(RiskLevel.Confirm, reason, summary);
    private static RiskVerdict Block(string reason, string summary) => new(RiskLevel.Block, reason, summary);
}
