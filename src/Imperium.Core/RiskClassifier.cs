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
/// Fail-closed limits of classifying from the request alone: a click by
/// coordinates ALWAYS Confirms (a declarative name/role from the agent is
/// not trusted for a coordinate click: ExecuteCore ignores the label and
/// clicks the pixel); a click by element id without a resolved name
/// Confirms; 'do' intents are always Confirm (keyword regexes cannot
/// prove an intent read-only); drags are always Confirm; any request
/// carrying out_path Confirms (it writes a file to an agent-chosen path);
/// type/paste/set_value Confirm when the target label is destructive
/// (same label rules as click) or when the resolved target is provably
/// not an input field, and Confirm for password fields / unverified
/// inputs. The dispatcher fills Resolved*/Focused* from UIA before
/// classification and re-gates every batch step at execution time.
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
        "batch", "run", "voice", "pick"
    };

    // Element labels whose activation is destructive or commits something.
    // Word boundaries are camelCase/PascalCase aware — NOT \b:
    //   start: (?<![A-Za-z]) so "btn_delete" / "txtPin" style ids count;
    //   end:   (?![a-z]) case-SENSITIVE (scoped (?i:...) on the word only):
    //          a lowercase letter continues the same word ("Sender",
    //          "passwordbox" stay Safe), while an uppercase letter starts
    //          a new word ("DeleteBtn", "PasswordBox", "PayNow" match).
    // A plain IgnoreCase regex makes [a-z] case-insensitive too and
    // rejects "DeleteBtn" — the Windows Loop failures proved that.
    private static readonly Regex DangerousLabel = new(
        @"(?<![A-Za-z])(?i:delete|hapus|remove|erase|wipe|discard|buang|uninstall|format|" +
        @"send|kirim|submit|pay|bayar|checkout|purchase|beli|order|transfer|" +
        @"close|tutup|exit|quit|keluar|sign[\s_-]?out|log[\s_-]?out)(?![a-z])",
        RegexOptions.Compiled);

    private static readonly Regex PasswordLabel = new(
        @"(?<![A-Za-z])(?i:password|passwd|sandi|kata[\s_-]?sandi|pin)(?![a-z])",
        RegexOptions.Compiled);

    internal static bool IsDangerousLabel(string? label) =>
        !string.IsNullOrEmpty(label) && DangerousLabel.IsMatch(label);

    internal static bool IsPasswordLabel(string? label) =>
        !string.IsNullOrEmpty(label) && PasswordLabel.IsMatch(label);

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

        // Any request that carries an agent-chosen out_path writes a file
        // (screenshot save, overlay snapshot, burst sheet, PostAction image
        // save...) on an agent-chosen path — Confirm whatever the command,
        // before every other rule. Block rules still win (shutdown /
        // policy-mutating / resume stay Block even with an out_path: agent
        // never, confirmation or not), and an unknown command still falls
        // through to the fail-closed Block default arm.
        var preCmd0 = (req.Command ?? string.Empty).Trim().ToLowerInvariant();
        if (!string.IsNullOrWhiteSpace(req.OutPath) && KnownCommands.Contains(preCmd0)
            && preCmd0 is not ("shutdown" or "resume" or "reset")
            && !(preCmd0 == "policy" && (req.Mode ?? "get").Trim().ToLowerInvariant() is "approve" or "revoke" or "set"))
            return Confirm("Request menulis file ke path pilihan agent (out_path).",
                $"{cmd} -> {Trim(req.OutPath)}");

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
                    // Args are part of what the user approves: a launch of
                    // powershell.exe --evil must read as such on the panel,
                    // never as a bare "launch powershell.exe".
                    : Confirm("Meluncurkan aplikasi/proses baru.", BuildLaunchSummary(req));

            case "close" or "close_window":
                return Confirm("Menutup jendela bisa membuang pekerjaan yang belum tersimpan.",
                    $"close window{AppSuffix(req)}");

            case "click" or "double_click" or "right_click":
            {
                if (IsDangerousLabel(target))
                    return Confirm($"Elemen '{Trim(target)}' bersifat destruktif/komit (hapus/kirim/bayar/tutup).",
                        $"{cmd} '{Trim(target)}'");
                // A coordinate click ALWAYS Confirms, even when the agent
                // also supplies a declarative name/role: ExecuteCore clicks
                // the pixel and the label metadata is never consulted for
                // the clicked element, so "name=OK + x,y on Delete" must
                // not be waved through Safe from the spoofable label.
                if (req.X.HasValue || req.Y.HasValue)
                    return Confirm("Klik berbasis koordinat tidak bisa diverifikasi labelnya (label deklaratif agent tidak dipakai untuk piksel yang diklik).",
                        $"{cmd} ({req.X?.ToString() ?? "?"},{req.Y?.ToString() ?? "?"})");
                // Fail closed when nothing judged the target: a click by id
                // whose resolve failed (dispatcher could not fill Resolved*),
                // a bare click with no target at all, and a role-only target
                // carry no element label to verify. Only an explicitly named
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
                if (IsPasswordLabel(target))
                    return Confirm("Menulis ke field password/PIN.", $"{cmd} {chars} chars into '{Trim(target)}'");
                // A targeted write into a destructively/commit-labelled
                // element (type name=Delete into a Delete button, ...) is
                // judged by the same label rules as click: typing into it
                // lands text in / activates semantics of that element, so
                // never wave it through Safe from an absent password fact.
                if (IsDangerousLabel(target))
                    return Confirm($"Menulis ke elemen '{Trim(target)}' yang bersifat destruktif/komit (hapus/kirim/bayar/tutup).",
                        $"{cmd} {chars} chars into '{Trim(target)}'");
                var passwordVerdict = ClassifyPasswordTarget(req, cmd, chars);
                if (passwordVerdict != null)
                    return passwordVerdict;
                // Targeted write with daemon-resolved facts proving the
                // destination is NOT an input field must Confirm (the
                // dispatcher may still click it to focus for 'type', and
                // set_value falls back to click+Ctrl+A+type): only an
                // input field may receive agent text as Safe.
                bool targetedRequest = req.Id.HasValue
                    || !string.IsNullOrWhiteSpace(req.Name) || !string.IsNullOrWhiteSpace(req.Role)
                    || !string.IsNullOrWhiteSpace(req.AutomationId);
                if (targetedRequest && req.ResolvedIsInput == false)
                    return Confirm("Target ter-resolve bukan field input; menulis ke elemen non-input tidak aman.",
                        $"{cmd} {chars} chars into non-input '{Trim(target)}'");
                // Resolved role present but not an input role is the same
                // proof, even when the IsInput flag itself was left null.
                if (targetedRequest && req.ResolvedIsInput != true
                    && !string.IsNullOrWhiteSpace(req.ResolvedRole) && !IsInputRole(req.ResolvedRole))
                    return Confirm("Target ter-resolve bukan field input (role non-input); menulis ke elemen non-input tidak aman.",
                        $"{cmd} {chars} chars into non-input '{Trim(target)}'");
                // Targeted write whose target could NOT be resolved at all
                // (no Resolved* facts): the destination is unverified, so
                // fail closed — a speculative name must not wave the write
                // through Safe (finding 1; ExecuteCore refuses typed text
                // for unresolved targets, but the gate must not call it Safe).
                // Paste is exempt here: it is judged by the ACTUAL focused
                // element above (finding 11), not by its declared target.
                if (cmd != "paste" && targetedRequest && req.ResolvedIsInput == null && req.ResolvedIsPassword == null
                    && string.IsNullOrWhiteSpace(req.ResolvedRole))
                    return Confirm("Target tulis tidak ter-resolve; destinasi tidak terverifikasi bukan input/password.",
                        $"{cmd} {chars} chars into unverified target '{Trim(target)}'");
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

            // Tier-1 local pick: the dispatcher resolves the element via the
            // local model, then re-dispatches an ordinary by-id click
            // through this same gate — so a pick is never Safe-by-itself and
            // a dangerous label still Confirms. Classifying 'pick' itself:
            // the instruction is free text and the dispatched click is what
            // Confirm must judge, so — like 'do' — fail closed as Confirm
            // (the re-dispatched click is gated again on its own merits).
            case "pick":
                return string.IsNullOrWhiteSpace(req.Text)
                    ? Safe("Instruksi pick kosong ditolak validasi downstream.", "pick (empty)")
                    : Confirm("Pick Tier-1 lokal mengeksekusi klik elemen hasil pilihan model; kliknya digate ulang sebagai click biasa.",
                        $"pick (local): {Trim(req.Text)}");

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
                var confirmSteps = new List<string>();
                var blockSteps = new List<string>();
                for (int i = 0; i < req.Steps.Count; i++)
                {
                    var step = Classify(req.Steps[i], depth + 1);
                    if (step.Level == RiskLevel.Confirm) confirmSteps.Add($"#{i + 1} {step.Summary}");
                    if (step.Level == RiskLevel.Block) blockSteps.Add($"#{i + 1} {step.Summary}");
                    if (step.Level > worst.Level)
                        worst = step with
                        {
                            Reason = $"Step {i + 1}/{req.Steps.Count}: {step.Reason}",
                            Summary = $"batch step {i + 1}: {step.Summary} ({req.Steps.Count} steps)"
                        };
                    if (worst.Level == RiskLevel.Block) break;
                }
                // The confirmation summary must name EVERY risky step, not
                // just the worst one (a launch's args and a later Delete
                // click must both be visible before the user approves).
                if (worst.Level == RiskLevel.Confirm && confirmSteps.Count > 0)
                    worst = worst with { Summary = worst.Summary + " | risky steps: " + string.Join("; ", confirmSteps) };
                if (worst.Level == RiskLevel.Block && blockSteps.Count > 0)
                    worst = worst with { Summary = worst.Summary + " | blocked steps: " + string.Join("; ", blockSteps) };
                return worst;
            }

            // --- Read-only / stopping / ordinary navigation ---
            // ("resume"/"reset" are Block above: user-only via the tray.)
            // "voice listen" opens the microphone and returns a transcript
            // to the agent: recording the user needs physical confirmation,
            // so voice is handled before the Safe fallthrough below.
            case "voice":
            {
                var vmode = (req.Mode ?? "say").Trim().ToLowerInvariant();
                return vmode == "listen"
                    ? Confirm("Voice listen merekam audio dan mengirim transkrip ke agent.",
                        "voice listen (microphone)")
                    : Safe("Voice say memutar audio lokal.", $"voice {vmode}");
            }

            case "stop" or "kill" or "abort"
                or "status" or "health" or "ping" or "pending_status"
                or "apps" or "windows" or "list_windows"
                or "focus" or "window_state" or "resize" or "resize_window"
                or "move" or "scroll"
                or "diff"
                or "wait_change" or "wait_stable" or "wait_pixel" or "wait_text"
                or "ocr":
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

        // Normalize first: "none" is a wait/no-key marker in burst specs
        // (InputEngine.SendKeysChord skips it). Strip it from every chord
        // BEFORE judging, so "none+enter" == "enter" and "none+alt+f4" ==
        // "alt+f4" — the old code skipped any segment merely CONTAINING
        // "none", silently waving the real key through Safe.
        // normalizeKeys returns the cleaned spec (empty = no-op spec).
        var normalized = NormalizeKeySpec(keys);
        if (normalized == null)
            return Safe("Key navigasi/modifier aman.", $"key {Trim(keys)}");

        // Chord spec: "ctrl+a", timed bursts "w:500,alt+f4:100".
        foreach (var segment in normalized.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var chord = segment.Split(':', 2)[0].Trim().ToLowerInvariant();
            var parts = chord.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                             .Select(NormalizeKey)
                             .Where(p => p.Length > 0 && p != "none")
                             .ToHashSet();
            if (parts.Count == 0) continue;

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
            // bare F4 alone is outside the Safe allowlist (generic rule below
            // catches it too); explicit so "none+f4" reads as decided here.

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
            // Paste with a declared target: ExecuteCore's paste IGNORES the
            // target and always writes to the focused element, so the
            // focused element is what must be judged (finding 11) — a
            // verified focused password field Confirms even when the
            // declared target looks harmless.
            if (cmd == "paste")
            {
                if (req.FocusedIsPassword == true)
                    return Confirm("Paste menulis ke field password yang sedang terfokus (paste mengabaikan target deklaratif; dinilai dari elemen terfokus sebenarnya).",
                        $"{cmd} {chars} chars into focused password field");
                bool pasteFocusedInput = req.FocusedIsInput ?? false;
                if (pasteFocusedInput && req.FocusedIsPassword == null)
                    return Confirm("Paste menulis ke elemen terfokus yang tidak bisa dipastikan bukan password (IsPassword tidak terbaca) pada field input.",
                        $"{cmd} {chars} chars into unverified focused input");
                // No focused facts at all (enrichment failed): the write
                // destination is entirely unverified — fail closed.
                if (req.FocusedIsPassword == null && req.FocusedIsInput == null)
                    return Confirm("Paste bertarget tanpa fakta elemen terfokus; paste selalu menulis ke fokus yang tidak terverifikasi.",
                        $"{cmd} {chars} chars into unverified focused element (targeted paste)");
                return null; // focused element verified non-password
            }
            // type/set_value refuse to write when the target cannot be
            // resolved, so an unverified targeted write never lands text.
            return null; // label rules above already applied
        }
        // Focused element labelled like a password field (its NAME, e.g.
        // "PasswordBox"): an untargeted write lands there, so the label
        // alone Confirms even when UIA IsPassword reads false — a
        // WinForms TextBox does not set IsPassword unless UseSystemPasswordChar
        // is on, and a batch click just moved focus onto it (F5).
        string focusedLabel = string.Join(" ", new[] { req.FocusedName, req.FocusedAutomationId }
            .Where(s => !string.IsNullOrWhiteSpace(s)));
        if (IsPasswordLabel(focusedLabel) || IsDangerousLabel(focusedLabel))
            return Confirm("Menulis ke elemen terfokus yang berlabel password/destruktif.",
                $"{cmd} {chars} chars into focused '{Trim(focusedLabel)}'");
        if (req.FocusedIsPassword == true)
            return Confirm("Menulis ke field password yang sedang terfokus (UIA IsPassword).",
                $"{cmd} {chars} chars into focused password field");
        bool focusedInput = req.FocusedIsInput ?? false;
        if (focusedInput && req.FocusedIsPassword == null)
            return Confirm("Tidak bisa dipastikan elemen terfokus bukan password (IsPassword tidak terbaca) pada field input.",
                $"{cmd} {chars} chars into unverified focused input");
        return null;
    }

    // Strips the "none" no-op marker from every chord of a keys spec and
    // returns the cleaned spec, or null when nothing actionable remains
    // (bare "none", "none:500" wait, "none,none:100"). Timed suffixes
    // (":ms") are preserved per segment; a bare "none" segment (pure wait)
    // is dropped, a "none+key" segment becomes just "key".
    public static string? NormalizeKeySpec(string? keys)
    {
        if (string.IsNullOrWhiteSpace(keys)) return null;
        var kept = new List<string>();
        foreach (var rawSegment in keys.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            // timed burst: split chord from ":ms" duration (digits only)
            string chordPart = rawSegment;
            string? suffix = null;
            int colon = rawSegment.IndexOf(':');
            if (colon >= 0)
            {
                var tail = rawSegment[(colon + 1)..].Trim();
                if (tail.Length > 0 && tail.All(char.IsDigit))
                {
                    chordPart = rawSegment[..colon];
                    suffix = ":" + tail;
                }
            }
            var pieces = chordPart.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                                  .Select(p => p.Trim().ToLowerInvariant())
                                  .Where(p => p.Length > 0 && p != "none")
                                  .ToList();
            if (pieces.Count == 0) continue; // bare-none wait segment: no-op
            kept.Add(string.Join("+", pieces) + (suffix ?? string.Empty));
        }
        return kept.Count == 0 ? null : string.Join(",", kept);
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

    /// <summary>Confirmation-panel summary for a launch: app + args, so the
    /// user approves exactly what will run (args included). Pure function —
    /// the panel shows this verbatim; the agent's own Reason text never
    /// replaces it.</summary>
    public static string BuildLaunchSummary(ImperiumRequest req)
    {
        var app = Trim(req.App);
        var args = (req.Args ?? string.Empty).Trim();
        return args.Length == 0 ? $"launch {app}" : $"launch {app} {Trim(args)}";
    }

    /// <summary>Human-readable detail lines for the confirmation panel.
    /// Built only from daemon/classifier facts (never req.Reason): launch
    /// app+args, every risky batch step, out_path writes. The agent's
    ///_reason_ field is deliberately excluded so it cannot mislead.</summary>
    public static string BuildConfirmDetail(ImperiumRequest req, string summary)
    {
        var cmd = (req.Command ?? string.Empty).Trim().ToLowerInvariant();
        var parts = new List<string>();
        if (!string.IsNullOrWhiteSpace(summary)) parts.Add(summary);
        if (cmd == "launch" && !string.IsNullOrWhiteSpace(req.Args))
            parts.Add($"args: {Trim(req.Args)}");
        if (!string.IsNullOrWhiteSpace(req.OutPath))
            parts.Add($"menulis file: {Trim(req.OutPath)}");
        if (req.Steps != null)
        {
            for (int i = 0; i < req.Steps.Count; i++)
            {
                var step = req.Steps[i];
                var verdict = Classify(step);
                if (verdict.Level == RiskLevel.Safe) continue;
                var scmd = (step.Command ?? string.Empty).Trim().ToLowerInvariant();
                string line = $"step {i + 1}: {scmd} — {verdict.Summary}";
                if (scmd == "launch" && !string.IsNullOrWhiteSpace(step.Args))
                    line += $" | args: {Trim(step.Args)}";
                if (!string.IsNullOrWhiteSpace(step.OutPath))
                    line += $" | out_path: {Trim(step.OutPath)}";
                parts.Add(line);
            }
        }
        return string.Join(" | ", parts.Where(p => p.Length > 0));
    }

    private static string Trim(string? s)
    {
        s = (s ?? string.Empty).Trim();
        return s.Length <= 80 ? s : s[..77] + "...";
    }

    private static RiskVerdict Safe(string reason, string summary) => new(RiskLevel.Safe, reason, summary);
    private static RiskVerdict Confirm(string reason, string summary) => new(RiskLevel.Confirm, reason, summary);
    private static RiskVerdict Block(string reason, string summary) => new(RiskLevel.Block, reason, summary);
}
