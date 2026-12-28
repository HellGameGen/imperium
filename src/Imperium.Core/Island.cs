using System.Globalization;

namespace Imperium.Core;

/// <summary>One completed action in the Dynamic Island log ring. Content-free
/// like telemetry: typed/pasted text itself never appears, only lengths,
/// element labels the user can already see on screen, and process tokens.</summary>
public sealed record IslandLogEntry(
    DateTimeOffset Timestamp,
    string Description,
    RiskLevel Verdict,
    bool Ok,
    string? Code,
    double DurationMs);

/// <summary>Fixed-capacity ring of recent actions for the expanded island
/// panel. Pure and thread-safe; the daemon feeds it one entry per finished,
/// confirm-stored, or blocked action. Capacity is a hard bound (50) so the
/// log can never grow memory without limit.</summary>
public sealed class IslandRingBuffer
{
    public const int Capacity = 50;

    private readonly object _lock = new();
    private readonly Queue<IslandLogEntry> _entries = new(Capacity);

    public int Count { get { lock (_lock) return _entries.Count; } }

    public void Add(IslandLogEntry entry)
    {
        lock (_lock)
        {
            _entries.Enqueue(entry);
            while (_entries.Count > Capacity) _entries.Dequeue();
        }
    }

    public IslandLogEntry? Latest()
    {
        lock (_lock) return _entries.Count == 0 ? null : _entries.Last();
    }

    /// <summary>Newest-first copy (safe to hand to a renderer).</summary>
    public IReadOnlyList<IslandLogEntry> SnapshotNewestFirst()
    {
        lock (_lock)
        {
            var arr = _entries.ToArray();
            Array.Reverse(arr);
            return arr;
        }
    }
}

/// <summary>
/// Human-readable, present-continuous description of a request for the island
/// pill ("Clicking OK", "Typing 27 chars", "Launching notepad.exe").
/// Never includes typed/pasted text, clipboard content, key-burst bodies, or
/// free-text intents — only lengths, visible element labels, coordinates, and
/// plain process tokens (same privacy posture as telemetry summaries).
/// </summary>
public static class IslandText
{
    public static string Describe(ImperiumRequest? req)
    {
        if (req == null) return "Working";
        var cmd = (req.Command ?? string.Empty).Trim().ToLowerInvariant();
        switch (cmd)
        {
            case "click" or "double_click" or "right_click":
            {
                string verb = cmd == "right_click" ? "Right-clicking"
                    : cmd == "double_click" ? "Double-clicking" : "Clicking";
                var target = FirstLabel(req.ResolvedName, req.Name, req.ResolvedAutomationId, req.AutomationId);
                if (!string.IsNullOrEmpty(target)) return $"{verb} {Trim(target, 30)}";
                if (req.X.HasValue && req.Y.HasValue) return $"{verb} at ({req.X.Value}, {req.Y.Value})";
                return $"{verb} a button";
            }
            case "type":
                return $"Typing {req.Text?.Length ?? 0} chars";
            case "paste":
                return $"Pasting {req.Text?.Length ?? 0} chars";
            case "set_value":
                return $"Setting text ({req.Text?.Length ?? 0} chars)";
            case "launch":
            {
                var app = TelemetryPolicy.SafeAppToken(req.App);
                return app == null ? "Launching an app" : $"Launching {app}";
            }
            case "close" or "close_window":
            {
                var app = TelemetryPolicy.SafeAppToken(req.App);
                return app == null ? "Closing a window" : $"Closing {app}";
            }
            case "key" or "keys" or "hotkey":
                return $"Pressing {FirstChord(req.Keys)}";
            case "drag":
                return "Dragging";
            case "move":
                return "Moving the cursor";
            case "scroll":
                return "Scrolling";
            case "snapshot" or "observe":
                return "Taking a snapshot";
            case "screenshot" or "capture":
                return "Capturing the screen";
            case "diff":
                return "Comparing the screen";
            case "ocr":
                return "Reading text on screen";
            case "focus":
                return "Focusing a window";
            case "window_state" or "resize" or "resize_window":
                return "Adjusting a window";
            case "batch" or "run":
                return $"Running batch ({req.Steps?.Count ?? 0} steps)";
            case "burst":
                return "Capturing frames";
            case "wait_change" or "wait_stable" or "wait_pixel" or "wait_text":
                return "Waiting";
            case "do":
                return "Running an intent"; // free-text intent: never echoed
            case "pick":
            {
                // Tier-1 local pick: describe the picked element (never the
                // instruction text itself), tagged (local) so the user sees
                // the model chose the target. Falls back to a plain label
                // when the daemon has not resolved it yet.
                var target = FirstLabel(req.ResolvedName, req.Name, req.ResolvedAutomationId, req.AutomationId);
                return !string.IsNullOrEmpty(target)
                    ? $"Picking {Trim(target, 30)} (local)"
                    : "Picking an element (local)";
            }
            case "voice":
                return (req.Mode ?? "say").Trim().Equals("listen", StringComparison.OrdinalIgnoreCase)
                    ? "Listening" : "Speaking";
            case "stop" or "kill" or "abort":
                return "Stopping";
            case "apps" or "windows" or "list_windows":
                return "Listing windows";
            case "overlay":
                return "Updating the overlay";
            case "policy":
                return "Updating policy";
            case "pending_status":
                return "Checking confirmation";
            case "cancel_pending":
                return "Cancelling confirmation";
            case "status" or "health" or "ping":
                return "Checking status";
            case "shutdown":
                return "Shutting down";
            default:
                return cmd.Length == 0 ? "Working" : char.ToUpperInvariant(cmd[0]) + cmd[1..];
        }
    }

    /// <summary>First chord of a (possibly timed/burst) keys spec, title-cased
    /// for display: "ctrl+s" -> "Ctrl+S", "w:400,alt+f4:100" -> "W".</summary>
    public static string FirstChord(string? keys)
    {
        var normalized = RiskClassifier.NormalizeKeySpec(keys);
        if (string.IsNullOrEmpty(normalized)) return "keys";
        var first = normalized.Split(',', 2)[0];
        var chord = first.Split(':', 2)[0];
        var parts = chord.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length == 0) return "keys";
        return string.Join("+", parts.Select(TitleToken));
    }

    private static string TitleToken(string token)
    {
        token = token.Trim();
        if (token.Length == 0) return token;
        if (token.Length == 1) return token.ToUpperInvariant();
        return char.ToUpperInvariant(token[0]) + token[1..];
    }

    private static string? FirstLabel(params string?[] labels)
    {
        foreach (var l in labels)
        {
            var t = (l ?? string.Empty).Trim();
            if (t.Length > 0) return t;
        }
        return null;
    }

    private static string Trim(string s, int max) =>
        s.Length <= max ? s : s[..(max - 1)] + "…";
}

/// <summary>Island display modes. Idle = shrunk pill (dot + "Imperium");
/// Acting = live action with elapsed ms; Done = brief result flash
/// (desc + final ms) before shrinking back. Stopped overlays every mode.</summary>
public enum IslandMode { Idle, Acting, Done }

/// <summary>Pure island display state machine. All times are caller-supplied
/// millisecond ticks (daemon: Environment.TickCount64; tests: fixed values),
/// so the machine is testable anywhere with no clock dependency.</summary>
public sealed class IslandDisplayState
{
    /// <summary>How long the result flash stays up after an action ends.</summary>
    public const long DoneFlashMs = 1500;

    public IslandMode Mode { get; private set; } = IslandMode.Idle;
    public bool Stopped { get; private set; }
    public string? Description { get; private set; }
    /// <summary>Gate verdict of the current/last action; null = no verdict (idle accent dot).</summary>
    public RiskLevel? Verdict { get; private set; }
    public long StartedMs { get; private set; }
    public double DurationMs { get; private set; }
    public long DoneUntilMs { get; private set; }
    public bool LastOk { get; private set; }
    public string? LastCode { get; private set; }

    public void Begin(string description, RiskLevel verdict, long nowMs)
    {
        Description = description;
        Verdict = verdict;
        StartedMs = nowMs;
        DurationMs = 0;
        DoneUntilMs = 0;
        LastOk = false;
        LastCode = null;
        Mode = IslandMode.Acting;
    }

    /// <summary>Ends the acting segment into the Done flash.</summary>
    public void Finish(bool ok, string? code, double durationMs, long nowMs)
    {
        if (Description == null) { Mode = IslandMode.Idle; return; }
        LastOk = ok;
        LastCode = code;
        DurationMs = Math.Max(0, durationMs);
        DoneUntilMs = nowMs + DoneFlashMs;
        Mode = IslandMode.Done;
    }

    /// <summary>Shows a verdict flash without a preceding Begin (confirm-stored
    /// and blocked actions): pill with dot + description for the flash window.</summary>
    public void Flash(string description, RiskLevel verdict, bool ok, string? code, double durationMs, long nowMs)
    {
        Description = description;
        Verdict = verdict;
        StartedMs = nowMs;
        LastOk = ok;
        LastCode = code;
        DurationMs = Math.Max(0, durationMs);
        DoneUntilMs = nowMs + DoneFlashMs;
        Mode = IslandMode.Done;
    }

    public void SetStopped(bool stopped) => Stopped = stopped;

    /// <summary>Expires the Done flash back to Idle. Returns true on change.</summary>
    public bool Tick(long nowMs)
    {
        if (Mode == IslandMode.Done && nowMs >= DoneUntilMs)
        {
            Mode = IslandMode.Idle;
            Description = null;
            Verdict = null;
            DurationMs = 0;
            return true;
        }
        return false;
    }

    /// <summary>Verdict shown as the pill dot: stopped always Block (red);
    /// acting/done use the action verdict; idle has none (amber accent).</summary>
    public RiskLevel? DotVerdict =>
        Stopped ? RiskLevel.Block
        : Mode == IslandMode.Idle ? null
        : Verdict ?? RiskLevel.Safe;

    public string PillText(long nowMs)
    {
        if (Stopped) return "Stopped";
        return Mode switch
        {
            IslandMode.Acting => $"{Description} · {Math.Max(0, nowMs - StartedMs)} ms",
            IslandMode.Done => $"{Description} · {FormatMs(DurationMs)} ms",
            _ => "Imperium",
        };
    }

    public string StateWord => Stopped ? "Stopped"
        : Mode == IslandMode.Acting ? "Acting"
        : Mode == IslandMode.Done ? "Done" : "Ready";

    private static long FormatMs(double ms) => (long)Math.Round(Math.Max(0, ms));
}

/// <summary>Pure island geometry: pill/panel sizing, top-center placement on
/// the primary screen, expand/collapse interpolation, and Stop/Resume button
/// rectangles inside the expanded panel. Screen-space rectangles are
/// RectInfo ([X, X+Width) x [Y, Y+Height)), same convention as the hook.</summary>
public static class IslandGeometry
{
    public const int PillHeight = 36;
    public const int MinPillWidth = 104;
    public const int MaxPillWidth = 520;
    public const int PanelMinWidth = 420;
    public const int PanelMaxWidth = 560;
    public const int PanelHeight = 284;
    public const int TopMargin = 10;
    public const int MorphMs = 180;

    public const int ButtonWidth = 132;
    public const int ButtonHeight = 34;
    public const int ButtonPadding = 12;
    public const int ButtonGap = 10;

    public static int ClampPillWidth(int measuredWidth) =>
        Math.Clamp(measuredWidth, MinPillWidth, MaxPillWidth);

    /// <summary>Expanded width: at least the panel minimum (and never narrower
    /// than the pill it grew from), clamped to the screen.</summary>
    public static int ExpandedWidth(int pillWidth, int screenWidth)
    {
        int upper = Math.Max(MinPillWidth, Math.Min(PanelMaxWidth, screenWidth - 24));
        int want = Math.Max(PanelMinWidth, pillWidth);
        return Math.Clamp(want, MinPillWidth, upper);
    }

    public static int TopCenterX(int screenX, int screenWidth, int width) =>
        screenX + (screenWidth - width) / 2;

    public static int Lerp(int from, int to, double t)
    {
        t = Math.Clamp(t, 0.0, 1.0);
        return (int)Math.Round(from + (to - from) * t);
    }

    /// <summary>Stop/Resume rectangles (bottom-right of the expanded panel).
    /// Resume is rightmost; Stop sits to its left.</summary>
    public static (RectInfo Stop, RectInfo Resume) PanelButtons(RectInfo panel)
    {
        int y = panel.Y + panel.Height - ButtonPadding - ButtonHeight;
        int resumeX = panel.X + panel.Width - ButtonPadding - ButtonWidth;
        int stopX = resumeX - ButtonGap - ButtonWidth;
        return (
            new RectInfo { X = stopX, Y = y, Width = ButtonWidth, Height = ButtonHeight },
            new RectInfo { X = resumeX, Y = y, Width = ButtonWidth, Height = ButtonHeight });
    }
}

/// <summary>Screen-space hit areas of the island window for the low-level
/// mouse hook. Pill is the whole island window rect (pill or expanded panel);
/// Panel is non-null only while expanded; Stop/Resume only while expanded.</summary>
public sealed record IslandHitAreas(
    RectInfo Pill,
    RectInfo? Panel,
    RectInfo? StopButton,
    RectInfo? ResumeButton,
    bool StopEnabled,
    bool ResumeEnabled);

/// <summary>Physical gesture resolved by the island hit logic.</summary>
public enum IslandGesture { None, Toggle, Stop, Resume }

/// <summary>
/// Pure click decider for the island (fed by ConfirmHook with real hook events;
/// unit-tested with synthetic ones):
/// - Ctrl+click (physical, non-injected) anywhere on pill/panel toggles
///   expand/collapse — down+up inside the island, swallowed so it never falls
///   through to the app underneath.
/// - Plain click on Stop/Resume (expanded panel only, button enabled) fires
///   Stop/Resume — same down+up-inside + swallow discipline as confirmation.
/// - A plain click anywhere else on the pill passes through untouched
///   (the window stays WS_EX_TRANSPARENT for ordinary clicks).
/// - Injected events (agent SendInput) never toggle and never fire.
/// Ctrl held at the DOWN event marks a toggle gesture; the UP only needs to
/// land inside the island (releasing Ctrl mid-click still counts the gesture
/// the user physically started, exactly like a button press).
/// </summary>
public static class IslandHit
{
    public static bool Contains(RectInfo? rect, int x, int y) =>
        rect != null && x >= rect.X && x < rect.X + rect.Width
                      && y >= rect.Y && y < rect.Y + rect.Height;

    private static bool InToggleZone(IslandHitAreas a, int x, int y) =>
        Contains(a.Pill, x, y) || Contains(a.Panel, x, y);

    private static IslandGesture ZoneAt(IslandHitAreas a, int x, int y, bool ctrlDown)
    {
        if (ctrlDown && InToggleZone(a, x, y)) return IslandGesture.Toggle;
        if (a.StopEnabled && Contains(a.StopButton, x, y)) return IslandGesture.Stop;
        if (a.ResumeEnabled && Contains(a.ResumeButton, x, y)) return IslandGesture.Resume;
        return IslandGesture.None;
    }

    private static bool InsideZone(IslandGesture zone, IslandHitAreas a, int x, int y) => zone switch
    {
        IslandGesture.Toggle => InToggleZone(a, x, y),
        IslandGesture.Stop => Contains(a.StopButton, x, y),
        IslandGesture.Resume => Contains(a.ResumeButton, x, y),
        _ => false,
    };

    /// <summary>One mouse event through the decider. <paramref name="downZone"/>
    /// is the zone tracked since LBUTTONDOWN (None when no gesture is armed).</summary>
    /// <returns>(Swallow, Fire, NewDownZone).</returns>
    public static (bool Swallow, IslandGesture Fire, IslandGesture DownZone) Decide(
        bool isDown, bool isUp, bool isMove, bool isCancel,
        int x, int y, bool injected, bool ctrlDown,
        IslandHitAreas areas, IslandGesture downZone)
    {
        if (isDown)
        {
            if (injected) return (false, IslandGesture.None, IslandGesture.None);
            var zone = ZoneAt(areas, x, y, ctrlDown);
            return zone == IslandGesture.None
                ? (false, IslandGesture.None, IslandGesture.None)
                : (true, IslandGesture.None, zone);
        }
        if (isUp)
        {
            if (injected || downZone == IslandGesture.None)
                return (false, IslandGesture.None, IslandGesture.None);
            return InsideZone(downZone, areas, x, y)
                ? (true, downZone, IslandGesture.None)
                : (false, IslandGesture.None, IslandGesture.None);
        }
        if (isMove)
        {
            if (downZone != IslandGesture.None && !InsideZone(downZone, areas, x, y))
                return (false, IslandGesture.None, IslandGesture.None);
            return (false, IslandGesture.None, downZone);
        }
        if (isCancel)
            return (false, IslandGesture.None, IslandGesture.None);
        return (false, IslandGesture.None, downZone);
    }
}

/// <summary>Hard RAM budget for daemon+island (single process): working set
/// must stay at or under 100 MB idle and under execution. Pure arithmetic;
/// the daemon supplies its own working set, the CLI displays the verdict.</summary>
public static class DaemonMemoryBudget
{
    public const int LimitMb = 100;
    public const long LimitBytes = LimitMb * 1024L * 1024L;

    public static double ToMb(long bytes) => bytes / 1048576.0;

    public static bool OverLimit(long workingSetBytes) => workingSetBytes > LimitBytes;

    /// <summary>Warning text when over budget, else null.</summary>
    public static string? Warning(long workingSetBytes) =>
        OverLimit(workingSetBytes)
            ? string.Create(CultureInfo.InvariantCulture,
                $"WARNING: Imperium daemon working set {ToMb(workingSetBytes):F1} MB exceeds the {LimitMb} MB budget")
            : null;

    public static string Describe(long workingSetBytes) =>
        string.Create(CultureInfo.InvariantCulture,
            $"daemon working set: {ToMb(workingSetBytes):F1} MB (limit {LimitMb} MB)");

    /// <summary>Lifetime peak (OS PeakWorkingSet64) line for `imperium status`:
    /// current working set can drop below the budget after a transient spike,
    /// so the peak is reported and flagged separately.</summary>
    public static string DescribePeak(long peakWorkingSetBytes) =>
        string.Create(CultureInfo.InvariantCulture,
            $"daemon peak working set: {ToMb(peakWorkingSetBytes):F1} MB (limit {LimitMb} MB)");

    /// <summary>Pure lines printed by `imperium status`: current working set
    /// plus the lifetime OS peak (and each one's own over-budget warning).
    /// Current can sit under budget after a transient gate-on spike, so the
    /// peak is always shown and flagged on its own.</summary>
    public static List<string> StatusLines(long workingSetBytes, long peakWorkingSetBytes, bool hasPeak)
    {
        var lines = new List<string> { Describe(workingSetBytes) };
        if (Warning(workingSetBytes) is string w) lines.Add(w);
        if (hasPeak)
        {
            lines.Add(DescribePeak(peakWorkingSetBytes));
            if (Warning(peakWorkingSetBytes) is string pw) lines.Add("PEAK: " + pw);
        }
        return lines;
    }
}

/// <summary>Pure autostart decisions (HKCU Run registration): value name,
/// the quoted command data written for a daemon exe path, and enabled
/// detection from the current value. Default is OFF: nothing is written
/// until the user runs autostart on (CLI) or toggles the tray item.
/// The Windows-only registry IO lives in AutostartRegistration (Windows
/// slice of this assembly).</summary>
public static class AutostartPolicy
{
    public const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    public const string ValueName = "ImperiumDaemon";

    public static string BuildValueData(string? daemonExePath)
    {
        var exe = (daemonExePath ?? string.Empty).Trim().Trim('"');
        return exe.Length == 0 ? string.Empty : $"\"{exe}\"";
    }

    public static bool IsEnabled(string? currentValue) =>
        !string.IsNullOrWhiteSpace(currentValue);
}

/// <summary>
/// Pure confirmation-panel countdown math (UX fix: expiry must be
/// VISIBLE). All times are caller-supplied millisecond ticks (daemon:
/// Environment.TickCount64; tests: fixed values), so the panel text is
/// deterministic and unit-testable on Linux:
///   RemainingSeconds — ceil of the remaining TTL (30 at show, 1 in the
///                      last second, 0 at/after expiry);
///   ApproveWaitSeconds — ceil of the remaining 1 s lockout (1 at show,
///                      0 once approve is enabled);
///   Describe — the exact panel line ("Berakhir dalam N detik …").
/// </summary>
public static class ConfirmCountdown
{
    /// <summary>Whole seconds remaining until expiry, rounded UP so the
    /// panel never shows 0 while time still remains (0 only at expiry).</summary>
    public static int RemainingSeconds(long expiresAtMs, long nowMs)
    {
        long ms = expiresAtMs - nowMs;
        if (ms <= 0) return 0;
        return (int)((ms + 999) / 1000);
    }

    /// <summary>Seconds until Approve unlocks (1 s lockout), rounded UP
    /// (0 once ready).</summary>
    public static int ApproveWaitSeconds(long approveAtMs, long nowMs)
    {
        long ms = approveAtMs - nowMs;
        if (ms <= 0) return 0;
        return (int)((ms + 999) / 1000);
    }

    /// <summary>Panel line for the expiry countdown.</summary>
    public static string Describe(int remainingSeconds) =>
        remainingSeconds <= 0
            ? "Kedaluarsa — tanpa klik = ditolak."
            : $"Berakhir dalam {remainingSeconds} detik — tanpa klik = ditolak.";
}
