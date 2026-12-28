using System.Globalization;
using System.Text;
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

/// <summary>Opt-in confirmation gate (pure, shared by both dispatchers).
/// RiskClassifier stays the single source of risk truth: with the
/// physical-confirmation panel ENABLED (require_confirmation=true in
/// policy) the verdict is returned untouched — Confirm actions go to
/// the pending store + approve overlay exactly as before. With it
/// disabled (the default), a Confirm verdict downgrades to Safe so the
/// action executes immediately and no panel ever appears; the original
/// reason is preserved in the downgraded verdict so telemetry/logs keep
/// the risk context. Block is NEVER downgraded: destructive system
/// actions (daemon shutdown, policy self-approval/revoke, agent resume,
/// unknown commands, ...) stay Blocked with confirmation off or on.</summary>
public static class ConfirmationGate
{
    public static RiskVerdict Apply(RiskVerdict verdict, bool requireConfirmation)
    {
        ArgumentNullException.ThrowIfNull(verdict);
        if (requireConfirmation || verdict.Level != RiskLevel.Confirm)
            return verdict;
        return verdict with
        {
            Level = RiskLevel.Safe,
            Reason = verdict.Reason +
                " [confirmation panel disabled by policy (require_confirmation=false); executed without physical approval]"
        };
    }

    /// <summary>Convenience for call sites that hold a PolicyConfig.</summary>
    public static RiskVerdict Apply(RiskVerdict verdict, PolicyConfig? policy) =>
        Apply(verdict, policy?.RequireConfirmation ?? false);
}

/// <summary>Approval-time risk baseline for ONE batch step, bound to the
/// step's <see cref="RiskClassifier.StepIdentity"/> — not to its index in the
/// parent batch (adversarial finding 8: a nested batch whose steps shift
/// index between approval and execution must never inherit another step's
/// approved level). Daemon-internal only; never serialized to an agent.</summary>
public sealed record StepBaseline(string Identity, string Level);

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
/// The Confirm→pending+panel step is OPT-IN: dispatchers pass every
/// verdict through <see cref="ConfirmationGate"/> with
/// PolicyConfig.RequireConfirmation (default false = panel off, Confirm
/// executes immediately as Safe). Block is never downgraded. The
/// classifier itself is unchanged and always reports the raw verdict.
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
        "cancel_pending",
        "shutdown", "overlay", "policy",
        "apps", "windows", "list_windows", "launch", "focus", "close", "close_window",
        "window_state", "resize", "resize_window", "snapshot", "observe", "screenshot",
        "capture", "diff", "ocr", "click", "double_click", "right_click", "move",
        "drag", "scroll", "key", "keys", "hotkey", "type", "paste", "set_value",
        "wait_change", "wait_stable", "wait_pixel", "wait_text", "burst", "do",
        "batch", "run", "voice", "pick", "find", "wait_for", "expect", "attach_file", "search"
    };

    // Element labels whose activation is destructive or commits something.
    // CamelCase/PascalCase aware word boundaries:
    //   start: (?<![a-z]) — a lowercase letter before the word means it is a
    //          continuation of a longer word ("sender" contains "send" but
    //          starts after a lowercase letter? no — see below), while an
    //          uppercase start of a new camelCase segment counts ("btnSave",
    //          "ClickOK", "DeleteBtn" all match). The old (?<![A-Za-z])
    //          rejected btnSave/ClickOK outright (adversarial finding 4).
    //   end:   (?![a-z]) case-SENSITIVE (scoped (?i:...) on the word only):
    //          a lowercase letter continues the same word ("Sender",
    //          "passwordbox" stay Safe), while an uppercase letter starts
    //          a new word ("DeleteBtn", "PasswordBox", "PayNow" match).
    // A plain IgnoreCase regex makes [a-z] case-insensitive too and
    // rejects "DeleteBtn" — the Windows Loop failures proved that.
    // Note "Sender"/"Sendable" stay Safe via the END rule (lowercase
    // continuation), not the start rule.
    private static readonly Regex DangerousLabel = new(
        @"(?<![a-z])(?i:delete|hapus|remove|erase|wipe|discard|buang|uninstall|format|" +
        @"send|kirim|submit|pay|bayar|checkout|purchase|beli|order|transfer|" +
        @"save|simpan|overwrite|timpa|confirm|ok|" +
        @"close|tutup|exit|quit|keluar|sign[^\p{L}\p{N}]*out|log[^\p{L}\p{N}]*out)(?![a-z])",
        RegexOptions.Compiled);

    private static readonly Regex PasswordLabel = new(
        @"(?<![a-z])(?i:password|passwd|sandi|kata[\s_-]?sandi|pin)(?![a-z])",
        RegexOptions.Compiled);

    // Destructive/commit words matched against whole split words (below).
    private static readonly HashSet<string> DangerousWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "delete", "hapus", "remove", "erase", "wipe", "discard", "buang",
        "uninstall", "format", "send", "kirim", "submit", "pay", "bayar",
        "checkout", "purchase", "beli", "order", "transfer", "save", "simpan",
        "overwrite", "timpa", "confirm", "ok", "close", "tutup", "exit",
        "quit", "keluar", "signout", "logout"
    };

    private static readonly HashSet<string> PasswordWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "password", "passwd", "sandi", "katasandi", "pin"
    };

    // DangerousWords that are still allowed inside a dialog-proven close
    // label: the close/cancel/discard tail itself plus the explicit "Save" /
    // "Simpan" commit the Gmail compose UX whitelist covers. Every other
    // DangerousWords entry (remove, erase, overwrite, uninstall, exit, quit,
    // delete, send, pay, ...) keeps the click Confirm (adversarial B4).
    private static readonly HashSet<string> DialogSafeCloseWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "save", "simpan", "close", "tutup", "cancel", "batal", "discard", "buang"
    };

    /// <summary>Folds invisible/format characters out of a label (zero-width
    /// space/joiner, soft hyphen, bidi overrides, control chars, combining
    /// marks) and applies Unicode compatibility normalization (NFKC) so
    /// fullwidth/mathematical lookalikes fold to their plain forms. Every
    /// dangerous/password label check and SplitLabelWords runs on this form:
    /// "De\u200Blete", "Del\u00ADete", "Dele\u0301te" and "Ｄｅｌｅｔｅ" all read
    /// as Delete (adversarial B3).</summary>
    internal static string NormalizeLabelForMatch(string? label)
    {
        if (string.IsNullOrEmpty(label)) return string.Empty;
        var sb = new StringBuilder(label.Length);
        foreach (var rune in label.EnumerateRunes())
        {
            int cp = rune.Value;
            var cat = Rune.GetUnicodeCategory(rune);
            // B8a/B8b: Unicode TAG characters (U+E0001 language tag,
            // U+E0020..U+E007F) are invisible and category Format. They are
            // stripped here; IsDangerousLabel/IsPasswordLabel ALSO evaluate
            // the tag->ASCII folded form ("Sen<tag d>" -> Send drop-fold
            // gives "Sen", fold gives "Send" -> Confirm; "De<tag e>lete"
            // drop-fold gives Delete -> Confirm).
            if (cp == 0xE0001) continue;
            if (cat is UnicodeCategory.Format or UnicodeCategory.Control
                or UnicodeCategory.NonSpacingMark or UnicodeCategory.EnclosingMark
                or UnicodeCategory.SpacingCombiningMark
                or UnicodeCategory.Surrogate)
                continue;
            // B8a (Round 3): invisible filler characters that render as blank
            // but are not category Format: Braille pattern blank U+2800,
            // Hangul fillers U+3164/U+1160/U+115F/U+FFA0, Ogham space U+1680,
            // NBSP/NNBSP/ideographic space, U+2065, U+180E. They split
            // "De lete" / "Pass word" and made destructive labels read Safe.
            if (cp is 0x2800 or 0x3164 or 0xFFA0 or 0x1160 or 0x115F or 0x180E or 0x2065 or 0x034F or 0xFEFF)
                continue;
            if (cp >= 0xE0000 && cp <= 0xE007F) continue;
            // Non-ASCII space separators (NBSP, Ogham space, NNBSP, ideographic
            // space, ...) are invisible word-joiners for matching purposes:
            // strip them so "De\u3000lete" collapses to Delete. Plain ASCII
            // space stays a normal word separator.
            if (cat == UnicodeCategory.SpaceSeparator && cp != 0x20) continue;
            // B8b: apostrophe-like characters (ASCII ', U+2019 right single
            // quote, U+02BC modifier apostrophe, U+02BB turned comma, U+FF07,
            // U+FE58) inside a word must not split it. Unlike a dash (which is
            // a word separator: "Sign-out" -> sign out), an apostrophe is
            // elided: "Sign\u02BCout" renders as Sign'out and reads as Sign out.
            if (cp is 0x27 or 0x2019 or 0x02BC or 0x02BB or 0xFF07 or 0xFE58) continue;
            sb.Append(rune.ToString());
        }
        var stripped = sb.ToString();
        try { return stripped.Normalize(NormalizationForm.FormKC); }
        catch { return stripped; }
    }

    // B8b (Round 3): a label word separator for dangerous/password matching
    // is any run of non-letter/digit characters (ASCII space/underscore/
    // hyphen, Unicode dashes U+2010..U+2015, minus U+2212, middle dot,
    // bullet, slash, colon, period, apostrophe, ...) OR a case transition.
    // "Sign‑out" (non-breaking hyphen), "Log—out", "Sign/out" all fold to
    // words sign+out; the joined forms "signout"/"logout" are checked too.
    internal static bool HasSignOrLogOut(IReadOnlyList<string> words)
    {
        for (int i = 0; i < words.Count; i++)
        {
            var w = words[i];
            if (w.Equals("signout", StringComparison.OrdinalIgnoreCase)
                || w.Equals("logout", StringComparison.OrdinalIgnoreCase)) return true;
            if (i + 1 < words.Count
                && (w.Equals("sign", StringComparison.OrdinalIgnoreCase)
                    || w.Equals("log", StringComparison.OrdinalIgnoreCase))
                && words[i + 1].Equals("out", StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }

    // Dialog-safe endings (UX fix): a click whose RESOLVED label's final
    // word is a close/cancel/discard ending AND whose daemon-filled
    // container facts prove the element lives inside a dialog pane that is
    // not the request's top-level window is Safe — Gmail's "Save & close" /
    // "Discard" inside a compose dialog (role Dialog, a descendant of the
    // main window) must not demand physical confirmation. The whitelist is
    // END-anchored and CLOSED-PATTERN: exactly the tail shapes
    //   "<verb> & close|tutup", "<verb> close|tutup", bare "Close|Tutup|
    //   Cancel|Batal|Discard|Buang" in a dialog, and "Save & close" is
    //   handled by the "& close|tutup" tail (the leading Save is a commit
    //   inside a DIALOG only — never on a main window).
    // Anything else (delete/send/pay/… anywhere, close on a main window,
    // unknown context) stays Confirm. See IsDialogSafeClose and the click
    // gate below.
    private static readonly Regex DialogCloseTail = new(
        @"(?<![a-z])(?i:(?:&|and|dan)\s*(close|tutup)|close|tutup|cancel|batal|discard|buang)(?![a-z])\s*$",
        RegexOptions.Compiled);

    /// <summary>Dialog-close tail proof: the label ENDS with a close/cancel
    /// phrase ("Save & close", "Close", "Tutup dialog", "Discard draft" is
    /// NOT matched — discard must be the whole label or the tail after &
    /// e.g. "Discard" / "Save & Discard"). Whole-label or ampersand-tail
    /// forms only; prefix words like "CloseAllTabs" fail (word boundary).</summary>
    internal static bool HasDialogCloseTail(string? label)
    {
        var norm = NormalizeLabelForMatch(label);
        if (string.IsNullOrWhiteSpace(norm)) return false;
        var words = SplitLabelWords(norm);
        if (words.Count == 0) return false;
        string last = words[^1];
        if (last.Equals("close", StringComparison.OrdinalIgnoreCase)
            || last.Equals("tutup", StringComparison.OrdinalIgnoreCase)
            || last.Equals("cancel", StringComparison.OrdinalIgnoreCase)
            || last.Equals("batal", StringComparison.OrdinalIgnoreCase))
            return true;
        // Whole label is exactly Discard/Buang (Gmail compose "Discard").
        if (words.Count == 1
            && (last.Equals("discard", StringComparison.OrdinalIgnoreCase)
                || last.Equals("buang", StringComparison.OrdinalIgnoreCase)))
            return true;
        // "& close|tutup|cancel|batal|discard|buang" tail ("Save & close").
        if (words.Count >= 2)
        {
            string prev = words[^2];
            if ((last.Equals("close", StringComparison.OrdinalIgnoreCase)
                    || last.Equals("tutup", StringComparison.OrdinalIgnoreCase)
                    || last.Equals("cancel", StringComparison.OrdinalIgnoreCase)
                    || last.Equals("batal", StringComparison.OrdinalIgnoreCase)
                    || last.Equals("discard", StringComparison.OrdinalIgnoreCase)
                    || last.Equals("buang", StringComparison.OrdinalIgnoreCase))
                && words.Count >= 2)
                return true;
        }
        // Legacy regex keeps spaced forms ("sign out" style) covered.
        return DialogCloseTail.IsMatch(norm.Trim());
    }

    /// <summary>Whether gathering dialog ancestry could affect a click verdict.</summary>
    public static bool IsDialogCloseCandidate(string? name, string? automationId) =>
        HasDialogCloseTail(string.IsNullOrWhiteSpace(name) ? automationId : name);

    /// <summary>Pure dialog-safe proof for a click (UX fix), fail-closed:
    /// Safe ONLY when ALL of these daemon-filled facts hold:
    ///   1. the RESOLVED label (never the agent's declared Name) ends with
    ///      a close/cancel/batal/tutup/discard dialog tail
    ///      (<see cref="HasDialogCloseTail"/>);
    ///   2. <see cref="ImperiumRequest.ResolvedIsInDialog"/> == true — UIA
    ///      proved the element is inside a dialog-pane ancestor;
    ///   3. <see cref="ImperiumRequest.ResolvedIsTopLevelWindow"/> == false —
    ///      that ancestor is NOT the request's main/top-level window.
    /// Any null/false/missing fact Confirms. Main-window Close buttons,
    /// Delete/Send/Pay anywhere, and coordinate clicks (no resolved element
    /// at all) never pass. The caller checks this BEFORE the generic
    /// dangerous-label Confirm, and only for clicks by id/name with
    /// resolved facts (never for coordinate clicks).</summary>
    internal static bool IsDialogSafeClose(ImperiumRequest req, string? resolvedLabel)
    {
        if (req.ResolvedIsInDialog != true) return false;
        if (req.ResolvedIsTopLevelWindow != false) return false;
        // Judge the ELEMENT NAME (ResolvedName), not the joined
        // ResolvedLabel: ResolvedLabel appends the role ("... Button"),
        // whose last word would mask a "... & close" tail. Fall back to
        // the automation-id only when no name exists (IsDangerousLabel
        // still judges the joined label below, so nothing is weakened:
        // a dangerous automation-id Confirm stays Confirm).
        string? nameLabel = !string.IsNullOrWhiteSpace(req.ResolvedName)
            ? req.ResolvedName
            : (!string.IsNullOrWhiteSpace(req.ResolvedAutomationId) ? req.ResolvedAutomationId : resolvedLabel);
        if (string.IsNullOrWhiteSpace(nameLabel)) return false;
        if (!HasDialogCloseTail(nameLabel)) return false;
        // The automation-id is judged too: a dialog button NAMED "Close"
        // whose automation-id says "btnDelete" Confirm (generic
        // dangerous-label rule below would also catch it, but the dialog
        // exemption must never pre-empt it — fail-closed composition).
        if (IsDangerousLabel(req.ResolvedAutomationId)) return false;
        // Any dangerous word besides the close/cancel/discard tail itself and
        // the explicit Save/Simpan UX whitelist keeps the click Confirm:
        // "Remove & close", "Erase & close", "Sign out & close", "Overwrite &
        // close", "Uninstall & close", "Exit & close", "Quit & close", "Delete
        // & close", "Send & close" all fail here (adversarial B4).
        var safeWords = SplitLabelWords(nameLabel);
        for (int i = 0; i < safeWords.Count; i++)
        {
            var w = safeWords[i];
            if (DialogSafeCloseWords.Contains(w)) continue;
            if (DangerousWords.Contains(w)) return false;
            // Two-word destructive phrases the word set stores joined
            // ("sign out", "log out").
            if (i + 1 < safeWords.Count
                && (w.Equals("sign", StringComparison.OrdinalIgnoreCase)
                    || w.Equals("log", StringComparison.OrdinalIgnoreCase))
                && safeWords[i + 1].Equals("out", StringComparison.OrdinalIgnoreCase))
                return false;
        }
        return true;
    }

    /// <summary>Splits a label into words on every plausible boundary:
    /// non-letters, lower-&gt;upper transitions ("btnSave" -&gt; btn|Save,
    /// "ClickOK" -&gt; Click|OK), and upper-run ends ("OKButton" -&gt; OK|Button,
    /// "PasswordBox" -&gt; Password|Box). Whole-word matching then catches
    /// every camelCase/PascalCase form (finding 4) while "Sender"/"Saved"
    /// stay single words and never match.</summary>
    internal static List<string> SplitLabelWords(string? label)
    {
        if (string.IsNullOrEmpty(label)) return new List<string>();
        return SplitLabelWordsNormalized(NormalizeLabelForMatch(label));
    }

    private static List<string> SplitLabelWordsNormalized(string label)
    {
        var words = new List<string>();
        if (string.IsNullOrEmpty(label)) return words;
        var cur = new StringBuilder();
        void Flush() { if (cur.Length > 0) { words.Add(cur.ToString()); cur.Clear(); } }
        for (int i = 0; i < label.Length; i++)
        {
            char c = label[i];
            if (!char.IsLetter(c)) { Flush(); continue; }
            if (cur.Length > 0)
            {
                char prev = cur[^1];
                bool lowerToUpper = char.IsLower(prev) && char.IsUpper(c);
                bool upperRunEnd = char.IsUpper(prev) && char.IsUpper(c)
                    && i + 1 < label.Length && char.IsLower(label[i + 1]);
                if (lowerToUpper || upperRunEnd) Flush();
            }
            cur.Append(c);
        }
        Flush();
        return words;
    }

    private static string FoldTagChars(string? label)
    {
        if (string.IsNullOrEmpty(label)) return string.Empty;
        var sb = new StringBuilder(label.Length);
        foreach (var rune in label.EnumerateRunes())
        {
            int cp = rune.Value;
            if (cp >= 0xE0020 && cp <= 0xE007E) sb.Append((char)(cp - 0xE0000));
            else sb.Append(rune.ToString());
        }
        return sb.ToString();
    }

    // Legacy regex fallback for multi-word dangerous phrases joined by
    // separators ("sign out", "log out", "kata sandi" splits cleanly too,
    // but the phrase regexes keep the old behavior for spaced forms).
    private static bool LabelRegexDangerous(string? label, bool password = false) =>
        !string.IsNullOrEmpty(label)
        && (password ? PasswordLabel : DangerousLabel).IsMatch(NormalizeLabelForMatch(label));

    private static bool IsDangerousNormalized(string norm) =>
        norm.Length > 0
        && (SplitLabelWordsNormalized(norm).Any(w => DangerousWords.Contains(w))
            || HasSignOrLogOut(SplitLabelWordsNormalized(norm))
            || DangerousLabel.IsMatch(norm));

    private static bool IsPasswordNormalized(string norm) =>
        norm.Length > 0
        && (SplitLabelWordsNormalized(norm).Any(w => PasswordWords.Contains(w))
            || PasswordLabel.IsMatch(norm));

    internal static bool IsDangerousLabel(string? label)
    {
        if (string.IsNullOrEmpty(label)) return false;
        if (IsDangerousNormalized(NormalizeLabelForMatch(label))) return true;
        // Invisible Unicode TAG characters fold to ASCII as a second chance:
        // "Sen<tag d>" drops to "Sen" but folds to "Send" -> Confirm.
        var folded = FoldTagChars(label);
        return !string.Equals(folded, label, StringComparison.Ordinal)
            && IsDangerousNormalized(NormalizeLabelForMatch(folded));
    }

    internal static bool IsPasswordLabel(string? label)
    {
        if (string.IsNullOrEmpty(label)) return false;
        if (IsPasswordNormalized(NormalizeLabelForMatch(label))) return true;
        var folded = FoldTagChars(label);
        return !string.Equals(folded, label, StringComparison.Ordinal)
            && IsPasswordNormalized(NormalizeLabelForMatch(folded));
    }

    // Search composites only act on elements whose OWN UIA label (or
    // automation-id) identifies search semantics; browser omnibox labels are
    // explicitly excluded — navigating the address bar is `launch`, not
    // `search`. The leading boundary keeps "Research notes" from matching
    // "search"; camelCase ids like "searchInput" still match at the start.
    private static readonly Regex SearchSemanticsLabel = new(
        @"(?<![A-Za-z])(?:search|find|query|what\s+do\s+you\s+want|jump\s+to|cari|telusuri)",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex BrowserOmniboxSemantics = new(
        @"address and search|search or (?:type|enter) (?:a )?(?:url|web address|address)|type a web address|omnibox",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    /// <summary>True when a label belongs to a browser address/search bar
    /// (omnibox), which the search composite must never drive.</summary>
    public static bool IsBrowserOmniboxLabel(string? name, string? automationId = null) =>
        (!string.IsNullOrWhiteSpace(name) && BrowserOmniboxSemantics.IsMatch(name))
        || (!string.IsNullOrWhiteSpace(automationId) && BrowserOmniboxSemantics.IsMatch(automationId));

    /// <summary>True when the element's own UIA name or automation-id marks it
    /// as a search input/opener. The search composite refuses arbitrary Edit
    /// fields ("Message", "Notes", …) so `search` can never become a generic
    /// write + Enter gadget over a non-search control.</summary>
    public static bool IsSearchBoxLabel(string? name, string? automationId = null)
    {
        if (IsBrowserOmniboxLabel(name, automationId)) return false;
        return (!string.IsNullOrWhiteSpace(name) && SearchSemanticsLabel.IsMatch(name))
            || (!string.IsNullOrWhiteSpace(automationId) && SearchSemanticsLabel.IsMatch(automationId));
    }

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
                // Only daemon-resolved UIA facts may prove safety. The
                // agent's declarative Name/Role/AutomationId are lookup
                // hints (ExecuteCore resolves by them, but the LABEL that
                // matters is the one UIA reports for the element actually
                // clicked) — so IsDangerousLabel is judged on the RESOLVED
                // label alone here, NOT on the joined TargetLabel: a by-id
                // click with agent Name="OK" whose resolved element is
                // really "Delete" Confirms (finding 3), and a coordinate
                // click (no resolved element at all) Confirms below.
                string resolvedLabel = ResolvedLabel(req);
                // UX fix (dialog-safe close): a compose-dialog "Save & close"
                // / "Discard" / "Cancel" button is Safe ONLY on daemon-proven
                // dialog context (IsDialogSafeClose: resolved label tail +
                // ResolvedIsInDialog==true + ResolvedIsTopLevelWindow==false).
                // This runs BEFORE the generic dangerous-label Confirm and
                // only for by-element clicks (coordinate clicks have no
                // resolved element and are still Confirm below). Main-window
                // Close, and delete/send/pay anywhere, stay Confirm.
                // Fail-closed: any unknown context fact Confirms.
                if (!(req.X.HasValue || req.Y.HasValue)
                    && IsDialogSafeClose(req, resolvedLabel))
                    return Safe("Tombol tutup/cancel di dalam dialog (konteks dialog terverifikasi daemon; bukan jendela utama).",
                        $"{cmd}{TargetSuffix(resolvedLabel)} (dialog)");
                if (IsDangerousLabel(resolvedLabel))
                    return Confirm("Aksi berisiko ini memerlukan persetujuan fisik.",
                        $"{cmd} '{Trim(resolvedLabel)}'");
                // A coordinate click ALWAYS Confirms, even when the agent
                // also supplies a declarative name/role: ExecuteCore clicks
                // the pixel and the label metadata is never consulted for
                // the clicked element, so "name=OK + x,y on Delete" must
                // not be waved through Safe from the spoofable label.
                if (req.X.HasValue || req.Y.HasValue)
                    return Confirm("Klik berbasis koordinat tidak bisa diverifikasi labelnya (label deklaratif agent tidak dipakai untuk piksel yang diklik).",
                        $"{cmd} ({req.X?.ToString() ?? "?"},{req.Y?.ToString() ?? "?"})");
                // Fail closed unless the daemon resolved the targeted
                // element: a click by id whose resolve failed (dispatcher
                // could not fill Resolved*), a bare click with no target at
                // all, and a role-only target carry no UIA-verified label
                // to verify. An agent-declared name alone proves nothing
                // about the element ExecuteCore will actually click
                // (finding 3: only resolved facts UIA may prove safety).
                // EXCEPTION — wait_target_ms: the element legitimately does
                // not exist YET at classification time (it appears later).
                // The wait path re-gates the WAITED element's own UIA label
                // at execution time (exact-name match on the freshest
                // snapshot) before clicking, so an unverifiable-yet element
                // is not penalized here — but a DECLARED dangerous label
                // still Confirms above (IsDangerousLabel on the resolved
                // label is empty now), and the execution-time re-gate is
                // what proves safety for the element actually clicked.
                bool targeted = req.Id.HasValue
                    || !string.IsNullOrWhiteSpace(req.Name) || !string.IsNullOrWhiteSpace(req.Role)
                    || !string.IsNullOrWhiteSpace(req.AutomationId);
                if (!targeted)
                    return Confirm("Klik tanpa target elemen yang bisa diverifikasi labelnya.",
                        $"{cmd} ({req.X?.ToString() ?? "?"},{req.Y?.ToString() ?? "?"})");
                if (!HasResolvedLabel(req))
                {
                    bool waitMayFind = (req.WaitTargetMs ?? 0) > 0 && TargetedByNameRoleAutomationId(req);
                    if (!waitMayFind)
                        return Confirm("Klik tanpa label elemen ter-resolve UIA yang bisa membuktikan aman (label deklaratif agent diabaikan untuk gate).",
                            $"{cmd} '{Trim(TargetLabel(req))}'");
                }
                return Safe("Klik elemen biasa.", $"{cmd}{TargetSuffix(resolvedLabel)}");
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
                // Paste ALWAYS writes to the element holding keyboard focus:
                // ExecuteCore's paste ignores any declarative target (Name/
                // Role/AutomationId/Id). So a paste is judged from the
                // FOCUSED element facts, never from its declared target —
                // a targeted paste into a harmless declared target still
                // Confirms when the focused element is a password field /
                // destructively-labelled / unverified (findings 1 and 11).
                // This rule runs before every declared-target rule below.
                if (cmd == "paste")
                {
                    string focusedPasteLabel = string.Join(" ", new[] { req.FocusedName, req.FocusedAutomationId }
                        .Where(s => !string.IsNullOrWhiteSpace(s)));
                    if (IsPasswordLabel(focusedPasteLabel) || IsDangerousLabel(focusedPasteLabel))
                        return Confirm("Paste menulis ke elemen terfokus yang berlabel password/destruktif (paste selalu ke fokus; target deklaratif diabaikan).",
                            $"{cmd} {chars} chars into focused '{Trim(focusedPasteLabel)}'");
                    if (req.FocusedIsPassword == true)
                        return Confirm("Paste menulis ke field password yang sedang terfokus (paste mengabaikan target deklaratif; dinilai dari elemen terfokus sebenarnya).",
                            $"{cmd} {chars} chars into focused password field");
                    bool pasteFocusedInput = req.FocusedIsInput ?? false;
                    if (pasteFocusedInput && req.FocusedIsPassword == null)
                        return Confirm("Paste menulis ke elemen terfokus yang tidak bisa dipastikan bukan password (IsPassword tidak terbaca) pada field input.",
                            $"{cmd} {chars} chars into unverified focused input");
                    // No focused facts at all (focus unreadable / enrichment
                    // failed): the write destination is entirely unverified
                    // — fail closed (finding 1; was fail-open when the
                    // declared target looked harmless).
                    if (req.FocusedIsPassword == null && req.FocusedIsInput == null)
                        return Confirm("Paste tanpa fakta elemen terfokus yang terbaca; paste selalu menulis ke fokus yang tidak terverifikasi.",
                            $"{cmd} {chars} chars into unverified focused element (paste judged by focus, not declared target)");
                    if (req.FocusedIsPassword == false && req.FocusedIsInput == false)
                        return Confirm("Paste menulis ke elemen terfokus yang bukan field input; menulis ke elemen non-input tidak aman.",
                            $"{cmd} {chars} chars into focused non-input element");
                    return Safe("Menulis teks biasa.", $"{cmd} {chars} chars (focused element verified non-password input)");
                }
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
                // EXCEPTION — wait_target_ms: the target may legitimately
                // appear during the wait; the execution-time wait path
                // re-gates the WAITED element's UIA facts (input/password
                // verified on the freshest snapshot) before writing, so an
                // unverifiable-yet target is not penalized here.
                if (targetedRequest && req.ResolvedIsInput == null && req.ResolvedIsPassword == null
                    && string.IsNullOrWhiteSpace(req.ResolvedRole))
                {
                    bool waitMayFind = (req.WaitTargetMs ?? 0) > 0 && TargetedByNameRoleAutomationId(req);
                    if (!waitMayFind)
                        return Confirm("Target tulis tidak ter-resolve; destinasi tidak terverifikasi bukan input/password.",
                            $"{cmd} {chars} chars into unverified target '{Trim(target)}'");
                }
                // Untargeted type/set_value with NO focused facts at all
                // (focus unreadable: FocusedIsPassword/FocusedIsInput/
                // FocusedName/FocusedAutomationId all null): the text lands
                // in whatever holds focus, which could not be verified as
                // a non-password input — fail closed (finding 6; was
                // fail-open Safe). A focused non-input element is the same:
                // daemon facts prove the destination is not an input field.
                if (!targetedRequest)
                {
                    string focusedLabel = string.Join(" ", new[] { req.FocusedName, req.FocusedAutomationId }
                        .Where(s => !string.IsNullOrWhiteSpace(s)));
                    if (IsPasswordLabel(focusedLabel) || IsDangerousLabel(focusedLabel))
                        return Confirm("Menulis ke elemen terfokus yang berlabel password/destruktif.",
                            $"{cmd} {chars} chars into focused '{Trim(focusedLabel)}'");
                    if (req.FocusedIsPassword == null && req.FocusedIsInput == null)
                        return Confirm("Menulis tanpa target dengan fakta fokus tidak terbaca; destinasi tidak terverifikasi bukan password/input.",
                            $"{cmd} {chars} chars into unverified focused element (untargeted write)");
                    if (req.FocusedIsPassword == false && req.FocusedIsInput == false)
                        return Confirm("Menulis ke elemen terfokus yang bukan field input; menulis ke elemen non-input tidak aman.",
                            $"{cmd} {chars} chars into focused non-input element");
                }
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

            // find/wait_for/expect are read-only observation/wait verbs
            // (batch step vocabulary): find is a compact snapshot, wait_for
            // polls snapshots in-daemon, expect as a standalone step only
            // asserts a condition. None delivers input, so nothing to
            // confirm. (expect attached to an ACTION rides that action's
            // own verdict, exactly as before.)
            case "find" or "wait_for" or "expect":
                return Safe("Observasi/pengamatan baca-saja di dalam daemon.", cmd);

            // search: fill a search-like input (proven search semantics by the
            // dispatcher at execution time) and — unless Mode="fill" — submit
            // it with Enter. Submitting presses a keystroke the standalone
            // gate classifies Confirm ("Enter can submit/commit"), so the
            // composite can never be weaker than type/set_value + key enter:
            // submit mode is Confirm. Mode="fill" (write the query only, no
            // keystroke) follows the set_value write rules; the dispatcher
            // re-gates the actual resolved search element before writing.
            // The query text is never echoed into the summary, only its length.
            case "search":
            {
                int chars = req.Text?.Length ?? 0;
                if (string.IsNullOrWhiteSpace(req.Text))
                    return Safe("Search tanpa query ditolak validasi downstream.", "search (empty text)");
                bool fillOnly = string.Equals((req.Mode ?? string.Empty).Trim(), "fill", StringComparison.OrdinalIgnoreCase);
                string label = string.Join(" ", new[] { req.ResolvedName, req.ResolvedAutomationId, req.Name, req.AutomationId }
                    .Where(s => !string.IsNullOrWhiteSpace(s)));
                if (req.Text.Contains('\n') || req.Text.Contains('\r'))
                    return Confirm("Query search berisi newline/CR yang berfungsi sebagai Enter di tengah penulisan.",
                        $"search {chars} chars (contains newline)");
                if (IsPasswordLabel(label))
                    return Confirm("Search menulis ke field password/PIN.", $"search {chars} chars into '{Trim(label)}'");
                if (IsDangerousLabel(label))
                    return Confirm($"Search menulis ke elemen '{Trim(label)}' yang bersifat destruktif/komit.",
                        $"search {chars} chars into '{Trim(label)}'");
                if (req.ResolvedIsPassword == true)
                    return Confirm("Search menulis ke field password (fakta ter-resolve daemon).",
                        $"search {chars} chars (resolved password)");
                if (!fillOnly)
                    return Confirm("Search mode submit menulis query lalu menekan Enter (bisa submit/komit); diperlakukan sama seperti perintah key enter.",
                        $"search {chars} chars (submit via Enter)");
                // Mode=fill writes the query only. Judge the resolved target
                // like set_value when daemon facts exist; with no resolved
                // facts yet the dispatcher proves the actual search input
                // through VerifyWaitedElementSafe before writing.
                bool hasResolvedFacts = req.ResolvedIsPassword.HasValue || req.ResolvedIsInput.HasValue
                    || !string.IsNullOrWhiteSpace(req.ResolvedRole);
                bool hasTargetWindow = req.Hwnd.HasValue || !string.IsNullOrWhiteSpace(req.App);
                if (hasResolvedFacts || !hasTargetWindow)
                {
                    bool input = req.ResolvedIsInput ?? (IsInputRole(req.ResolvedRole) || IsInputRole(req.Role));
                    if (!input || !hasTargetWindow)
                        return Confirm("Target search belum/tidak terverifikasi sebagai field input pada window eksplisit; menulis ke destinasi tidak terverifikasi tidak aman.",
                            $"search {chars} chars into unverified target '{Trim(label)}'");
                    if (req.ResolvedIsPassword == null)
                        return Confirm("Tidak bisa dipastikan target search bukan password (IsPassword tidak terbaca) pada field input.",
                            $"search {chars} chars into unverified input");
                }
                return Safe("Search mengisi kotak pencarian (mode fill, tanpa Enter).", $"search {chars} chars (fill only)");
            }

            // attach_file is a batch composite (Attach click -> picker ->
            // filename -> Open), NOT a read-only verb: its inner actions are
            // judged like the click that opens the picker. A path that
            // looks like a system location Confirms (same rule as launch);
            // anything else follows the Attach click's own verdict.
            case "attach_file":
            {
                var p = (req.Text ?? string.Empty).Trim();
                if (p.Length == 0)
                    return Confirm("attach_file tanpa path file tidak bisa dinilai; gagalkan di downstream.", "attach_file (empty)");
                var low = p.ToLowerInvariant();
                if (low.StartsWith("c:\\windows") || low.StartsWith("c:\\program files") || low.Contains("\\system32\\"))
                    return Confirm($"Lampiran dari lokasi sistem: {Trim(p)}", $"attach_file -> {Trim(p)}");
                return Safe("attach_file: klik Attach biasa (picker modal, tanpa eksekusi).", $"attach_file -> {Trim(p)}");
            }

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
                // Too deep to inspect safely: BLOCK (never approvable), not
                // Confirm. A Confirm here used to hide the inner destructive
                // steps from the prompt and baseline map, then approve-execute
                // them (adversarial B1); Block guarantees zero execution and
                // no pending can be created for hidden steps.
                if (depth >= MaxBatchDepth)
                    return Block("Batch bersarang terlalu dalam untuk diverifikasi (fail-closed; tidak bisa di-approve).",
                        "batch (nested too deep)");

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
            // cancel_pending: an agent may cancel ITS OWN stored pending
            // without physical approval (cancelling can only ABANDON a
            // Confirm action, never execute one — approve stays physical).
            // Safe at classification; the dispatcher additionally requires
            // the pending_id to name the ACTIVE pending and, when that
            // pending recorded an owner agent_id, the caller's agent_id to
            // match (fail-closed: unknown/other owner -> refused, and a
            // cancel of an Executing/terminal record does nothing).
            case "cancel_pending":
                return Safe("Agent membatalkan pending miliknya sendiri (tidak pernah mengeksekusi).",
                    "cancel_pending");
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

    // --- Batch baseline identity (finding 8) ---

    /// <summary>Stable identity of one batch step: a hash over the command
    /// plus the identity-defining fields (target selectors, hwnd, text
    /// length — never the text itself), recursively over nested steps'
    /// identities. Two identical steps in different positions share an
    /// identity; the baseline store rides on the step objects themselves
    /// (<see cref="ImperiumRequest.InternalBatchBaselinesByIdentity"/>), so
    /// identity equality is resolved per step object, never by parent
    /// index. Changing which step runs, or its declared target, changes
    /// the identity and the stored approval does not apply (fail-closed).</summary>
    public static string StepIdentity(ImperiumRequest step)
    {
        var cmd = (step.Command ?? string.Empty).Trim().ToLowerInvariant();
        var sb = new StringBuilder(cmd.Length + 64);
        sb.Append(cmd);
        sb.Append('|').Append(step.Id?.ToString() ?? "-");
        sb.Append('|').Append(step.Hwnd?.ToString() ?? "-");
        sb.Append('|').Append(Norm(step.Name));
        sb.Append('|').Append(Norm(step.AutomationId));
        sb.Append('|').Append(Norm(step.Role));
        sb.Append('|').Append(step.X?.ToString() ?? "-");
        sb.Append('|').Append(step.Y?.ToString() ?? "-");
        sb.Append('|').Append(step.Text?.Length.ToString() ?? "-");
        sb.Append('|').Append(Norm(step.Keys));
        sb.Append('|').Append(Norm(step.App));
        sb.Append('|').Append(Norm(step.Args));
        sb.Append('|').Append(Norm(step.OutPath));
        if (!string.IsNullOrEmpty(step.Mode))
            sb.Append('|').Append(Norm(step.Mode));
        if (step.Steps != null)
            foreach (var sub in step.Steps)
                sb.Append('|').Append(StepIdentity(sub));
        return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString())))[..16];
    }

    private static string Norm(string? s) => (s ?? string.Empty).Trim().ToLowerInvariant();

    /// <summary>Approval-time baseline map for a (possibly nested) batch:
    /// every step's own identity -> its classified level name. Nested
    /// sub-steps are captured with their own identities too, so a nested
    /// batch step halts at execution only when ITS level escalated beyond
    /// ITS OWN approval — never because a parent index shifted.</summary>
    public static Dictionary<string, string> CaptureStepBaselines(ImperiumRequest req)
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        if (req.Steps == null) return map;
        foreach (var step in req.Steps)
            CaptureStepBaselineRecursive(step, map);
        return map;
    }

    private static void CaptureStepBaselineRecursive(ImperiumRequest step, Dictionary<string, string> map)
    {
        map[StepIdentity(step)] = Classify(step).Level.ToString().ToLowerInvariant();
        if (step.Steps != null)
            foreach (var sub in step.Steps)
                CaptureStepBaselineRecursive(sub, map);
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
            // UX fix: editing/navigation chords are Safe. Ctrl+A/C/V/X/Z are
            // ordinary text editing (select-all/copy/paste-text/cut/undo) and
            // Ctrl+W closes the current TAB (not the window/app) — all Safe.
            // Ctrl+S stays Confirm (checked above). Ctrl+Q stays Confirm
            // (quit app). Checked AFTER the ctrl+s rule above, before the
            // generic allowlist Confirm below.
            if (parts.SetEquals(new[] { "ctrl", "a" })
                || parts.SetEquals(new[] { "ctrl", "c" })
                || parts.SetEquals(new[] { "ctrl", "v" })
                || parts.SetEquals(new[] { "ctrl", "x" })
                || parts.SetEquals(new[] { "ctrl", "z" })
                || parts.SetEquals(new[] { "ctrl", "w" }))
                return Safe("Chord edit/navigasi aman (ctrl+a/c/v/x/z, ctrl+w tutup tab).", summary);
            if (parts.Contains("delete"))
                return Confirm("Tombol Delete menghapus seleksi/file.", summary);
            if (parts.Contains("ctrl") && parts.Contains("q"))
                return Confirm("Ctrl+Q keluar aplikasi.", summary);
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

    // Daemon's own UIA-verified target facts ([JsonIgnore] Resolved* fields):
    // only THESE may prove a target safe. Agent-declared Name/Role/AutomationId
    // are hints for locating the element — they never prove safety (finding 3
    // of the adversarial review: a by-id click with agent-supplied Name="OK"
    // Role="Button" must Confirm when UIA resolved to "Delete"; and a by-id
    // click with NO resolved facts Confirms even when the agent declares a
    // harmless name, because the clicked element's true label is unknown).
    private static bool HasResolvedLabel(ImperiumRequest req) =>
        !string.IsNullOrWhiteSpace(req.ResolvedName)
        || !string.IsNullOrWhiteSpace(req.ResolvedAutomationId);

    private static string ResolvedLabel(ImperiumRequest req) =>
        string.Join(" ", new[] { req.ResolvedName, req.ResolvedAutomationId, req.ResolvedRole }
            .Where(s => !string.IsNullOrWhiteSpace(s)));

    private static bool TargetedByNameRoleAutomationId(ImperiumRequest req) =>
        !string.IsNullOrWhiteSpace(req.Name) || !string.IsNullOrWhiteSpace(req.Role)
        || !string.IsNullOrWhiteSpace(req.AutomationId);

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
        // B9 (Round 3): approval-prompt integrity. The launch summary/detail
        // must expose the COMPLETE command arguments; truncating at 80 chars
        // let a harmless prefix hide the payload tail from the user. The panel
        // refuses Approve when the resulting detail cannot fit on screen
        // (ConfirmForm detailFits=false) instead of showing an incomplete
        // action.
        var app = Trim(req.App);
        var args = (req.Args ?? string.Empty).Trim();
        return args.Length == 0 ? $"launch {app}" : $"launch {app} {args}";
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
        if (cmd == "launch" && !string.IsNullOrWhiteSpace(req.Args)
            && !summary.Equals(BuildLaunchSummary(req), StringComparison.Ordinal))
            parts.Add($"args: {Trim(req.Args)}");
        if (!string.IsNullOrWhiteSpace(req.OutPath) && !summary.Contains(Trim(req.OutPath), StringComparison.Ordinal))
            parts.Add($"menulis file: {Trim(req.OutPath)}");
        if (req.Steps != null)
        {
            for (int i = 0; i < req.Steps.Count; i++)
            {
                var step = req.Steps[i];
                var verdict = Classify(step);
                if (verdict.Level == RiskLevel.Safe) continue;
                var scmd = (step.Command ?? string.Empty).Trim().ToLowerInvariant();
                string line = $"step {i + 1}: {verdict.Summary}";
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
