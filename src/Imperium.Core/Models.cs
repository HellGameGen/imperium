using System.Text.Json;
using System.Text.Json.Serialization;

namespace Imperium.Core;

public static class ImperiumDefaults
{
    public const string Version = "1.0.0";
    public const int DefaultPort = 47921;
    public const string Host = "127.0.0.1";
    public static string DataDir =>
        Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Imperium");
    public static string SessionFile => Path.Combine(DataDir, "session.json");
    public static string PolicyFile => Path.Combine(DataDir, "policy.json");
    public static string TelemetryFile => Path.Combine(DataDir, "telemetry.jsonl");

    public static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        WriteIndented = false,
        PropertyNameCaseInsensitive = true
    };
}

public sealed class SessionInfo
{
    public int Pid { get; set; }
    public int Port { get; set; } = ImperiumDefaults.DefaultPort;
    public string Host { get; set; } = ImperiumDefaults.Host;
    public string Token { get; set; } = string.Empty;
    public string Version { get; set; } = ImperiumDefaults.Version;
    public string StartedAt { get; set; } = DateTimeOffset.UtcNow.ToString("O");
    public string BaseUrl => $"http://{Host}:{Port}";
    public string WsUrl => $"ws://{Host}:{Port}/ws";
}

public sealed class PolicyConfig
{
    public bool RequireApproval { get; set; } = false;
    /// <summary>Physical-confirmation panel gate (opt-in, default OFF).
    /// When false (default), a RiskClassifier Confirm verdict downgrades
    /// to Safe and executes immediately - no pending is stored and no
    /// approve panel ever appears. When true, the legacy behaviour
    /// applies: Confirm actions are stored as pendings and run only
    /// after a physical approve click. Block verdicts are unaffected
    /// either way: destructive system actions (daemon shutdown, policy
    /// self-approval, agent resume, unknown commands) stay Blocked
    /// unconditionally. This is the user's own policy file, so turning
    /// it on is a deliberate local setting, never an agent request.</summary>
    public bool RequireConfirmation { get; set; } = false;
    public List<string> AllowedApps { get; set; } = new();
    public List<string> BlockedApps { get; set; } = new();
    public List<string> ClickOnlyApps { get; set; } = new();
    public bool AllowKillSwitchEsc { get; set; } = true;
    public bool OverlayEnabled { get; set; } = true;
    public bool OverlayGhostCursor { get; set; } = true;
    public bool OverlayWindowGlow { get; set; } = true;
    public bool OverlayShowSom { get; set; } = false;
    public bool OverlayHudVisible { get; set; } = true;
    public bool ExcludeOverlayFromCapture { get; set; } = true;
    public int MaxBatchSteps { get; set; } = 64;
    public int DefaultJpegQuality { get; set; } = 78;

    /// <summary>Manual copy (PolicyConfig has no Clone): every field, so a
    /// stored pending's policy snapshot can never alias the live one.</summary>
    internal static PolicyConfig ClonePolicy(PolicyConfig p) => new()
    {
        RequireApproval = p.RequireApproval,
        RequireConfirmation = p.RequireConfirmation,
        AllowedApps = new List<string>(p.AllowedApps),
        BlockedApps = new List<string>(p.BlockedApps),
        ClickOnlyApps = new List<string>(p.ClickOnlyApps),
        AllowKillSwitchEsc = p.AllowKillSwitchEsc,
        OverlayEnabled = p.OverlayEnabled,
        OverlayGhostCursor = p.OverlayGhostCursor,
        OverlayWindowGlow = p.OverlayWindowGlow,
        OverlayShowSom = p.OverlayShowSom,
        OverlayHudVisible = p.OverlayHudVisible,
        ExcludeOverlayFromCapture = p.ExcludeOverlayFromCapture,
        MaxBatchSteps = p.MaxBatchSteps,
        DefaultJpegQuality = p.DefaultJpegQuality
    };

    /// <summary>App-list policy verdict: fail-closed on an unknown/empty
    /// target process; BlockedApps always refuse; RequireApproval refuses
    /// unlisted apps; ClickOnlyApps refuse text/key input only. Matching is
    /// case-insensitive substring, same as production PolicyGuard.</summary>
    public (bool Allowed, string? Reason) EvaluateAppPolicy(string? processName, bool isTextOrKeyInput, bool stopped)
    {
        if (stopped)
            return (false, "Stopped by kill-switch (call resume to continue).");
        if (string.IsNullOrWhiteSpace(processName))
            return (false, "Target process could not be determined (no hwnd/app/focused element); refusing to act blind (fail-closed policy).");
        if (BlockedApps.Any(b => !string.IsNullOrWhiteSpace(b) && processName.Contains(b.Trim(), StringComparison.OrdinalIgnoreCase)))
            return (false, $"App '{processName}' is blocked by Imperium policy.");
        if (RequireApproval && !AllowedApps.Any(a => !string.IsNullOrWhiteSpace(a) && processName.Contains(a.Trim(), StringComparison.OrdinalIgnoreCase)))
            return (false, $"App '{processName}' is not approved yet. Call policy approve first.");
        if (isTextOrKeyInput && ClickOnlyApps.Any(c => !string.IsNullOrWhiteSpace(c) && processName.Contains(c.Trim(), StringComparison.OrdinalIgnoreCase)))
            return (false, $"App '{processName}' is click-only under Imperium policy.");
        return (true, null);
    }
}

public sealed class WindowInfo
{
    public long Hwnd { get; set; }
    public int Pid { get; set; }
    public string Process { get; set; } = string.Empty;
    public string Title { get; set; } = string.Empty;
    public string ClassName { get; set; } = string.Empty;
    public RectInfo Bounds { get; set; } = new();
    public RectInfo ClientBounds { get; set; } = new();
    public bool IsForeground { get; set; }
    public bool IsMinimized { get; set; }
    public bool IsMaximized { get; set; }
    public int Dpi { get; set; } = 96;
}

public sealed class RectInfo
{
    public int X { get; set; }
    public int Y { get; set; }
    public int Width { get; set; }
    public int Height { get; set; }
    public int CenterX => X + Width / 2;
    public int CenterY => Y + Height / 2;
}

public sealed class UiNode
{
    public int Id { get; set; }
    public string Role { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string AutomationId { get; set; } = string.Empty;
    public string Value { get; set; } = string.Empty;
    public RectInfo Bounds { get; set; } = new();
    public bool Enabled { get; set; }
    public bool Focusable { get; set; }
    public bool? IsPassword { get; set; } // UIA IsPassword (ValuePattern.Current.IsPassword); null = unreadable/unsupported
    public bool Offscreen { get; set; }
    public int Depth { get; set; }
    public List<string>? Actions { get; set; }
}

public sealed class DiffInfo
{
    public bool Changed { get; set; }
    public double ChangeRatio { get; set; }
    public int ChangedTiles { get; set; }
    public int TotalTiles { get; set; }
    public RectInfo? DirtyBounds { get; set; }
    public ulong FrameId { get; set; }
    public double CaptureMs { get; set; }
    public double DiffMs { get; set; }
}

public sealed class ImagePayload
{
    public string Format { get; set; } = "jpeg";
    public int Width { get; set; }
    public int Height { get; set; }
    public int SourceWidth { get; set; }
    public int SourceHeight { get; set; }
    public int OriginX { get; set; }
    public int OriginY { get; set; }
    public double ScaleX { get; set; } = 1.0;
    public double ScaleY { get; set; } = 1.0;
    public int Bytes { get; set; }
    public ulong FrameId { get; set; }
    public string? Base64 { get; set; }
    public string? Path { get; set; }
}

public sealed class OverlayItem
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N")[..8];
    public string Kind { get; set; } = "rect"; // rect, circle, arrow, line, label, spotlight, som
    public int X { get; set; }
    public int Y { get; set; }
    public int Width { get; set; }
    public int Height { get; set; }
    public int X2 { get; set; }
    public int Y2 { get; set; }
    public string? Text { get; set; }
    public string Color { get; set; } = "#38BDF8";
    public float StrokeWidth { get; set; } = 2.5f;
    public int TtlMs { get; set; } = 3500;
}

public sealed class ImperiumRequest
{
    public string Command { get; set; } = string.Empty;
    public long? Hwnd { get; set; }
    public int? Id { get; set; } // Set-of-Marks element id
    public string? FrameToken { get; set; }
    public string? App { get; set; }
    public string? Args { get; set; }
    public string? Query { get; set; }
    public string? Name { get; set; }
    public string? Role { get; set; }
    public string? AutomationId { get; set; }
    public string? Text { get; set; }
    public string? Keys { get; set; }
    public string? Button { get; set; } // left, right, middle
    public int? Clicks { get; set; }
    public bool? Double { get; set; }
    public bool? Semantic { get; set; } // UIA invoke/set_value instead of physical click
    public bool? RestoreFocus { get; set; }
    public int? X { get; set; }
    public int? Y { get; set; }
    public int? ToX { get; set; }
    public int? ToY { get; set; }
    public int? Width { get; set; }
    public int? Height { get; set; }
    public int? Delta { get; set; }
    public int? DeltaX { get; set; }
    public List<int[]>? Points { get; set; }
    public RectInfo? Region { get; set; }
    public bool? IncludeImage { get; set; }
    public bool? SaveImage { get; set; }
    public string? OutPath { get; set; }
    public string? Format { get; set; } // jpeg, png
    public int? Quality { get; set; }
    public int? MaxWidth { get; set; }
    public int? MaxNodes { get; set; }
    public int? MaxDepth { get; set; }
    public int? TimeoutMs { get; set; }
    public int? IntervalMs { get; set; }
    public int? SettleMs { get; set; }
    public int? Frames { get; set; }
    public double? MinChangeRatio { get; set; }
    public string? UntilText { get; set; }
    public string? UntilGoneText { get; set; }
    /// <summary>wait_for condition (in-daemon wait, no outer polling):
    /// poll fresh snapshots until a node matching name/role/automation_id/
    /// value_contains exists (or is gone when Gone=true). TimeoutMs caps the
    /// wait (default 15000, clamp 15000). The final snapshot's frame_token
    /// is returned so chained steps bind to it.</summary>
    public ExpectSpec? WaitFor { get; set; }
    /// <summary>Batch name-target disambiguation: only matches whose value
    /// contains this substring (case-insensitive). Empty string means the
    /// value must be EMPTY (a fresh, untouched field) — the disambiguator
    /// when the same label exists in two compose windows. Null = no filter.</summary>
    public string? ValueContains { get; set; }
    /// <summary>Batch name-target tie-break (explicit opt-in per step): when
    /// several elements share the step's name/role/aid, pick the LAST one
    /// in tree order instead of refusing as ambiguous. Gmail appends each
    /// newly opened compose at the end of the tree, so the last toolbar is
    /// the live compose's; the resolver ledgers pick_last_of_N. Default
    /// (absent/false) keeps the fail-closed ambiguous refusal.</summary>
    public bool? PickLast { get; set; }
    public string? Color { get; set; } // hex for wait_pixel or overlay
    public int? ColorTolerance { get; set; }
    public string? State { get; set; } // minimize, maximize, restore
    public string? Reason { get; set; }
    public string? Mode { get; set; } // overlay/voice sub-action
    public bool? Enabled { get; set; }
    public bool? Animate { get; set; }
    public bool? StopOnError { get; set; }
    public bool? ForceRefresh { get; set; }
    public bool? DrawSom { get; set; }
    public bool? ReturnTree { get; set; }
    public bool? ReturnDiff { get; set; }
    // View flags (feature 2/3). Compact asks the daemon for the
    // interactive+visible line view instead of the full tree; DiffAfter asks
    // for a post-action UI diff appended to the action response. They ARE
    // serialized: the CLI/MCP layer is a localhost client talking to the
    // daemon over its own session-token HTTP, exactly like every other
    // request field (name/role/query/...). They are view-only — they cannot
    // approve, unblock, or otherwise change any gate decision.
    //
    // ShowTiming contract (QC-E Round 3, observable, CLI-only):
    //   - parsed by the CLI: `--timing` / `--timing false` on single commands
    //     and `imperium batch --timing`;
    //   - the CLI emits exactly one `[timing] ...` line to STDERR (never
    //     stdout, so JSON/compact output stays parseable) when ShowTiming is
    //     true for a single command whose reply is not compact, or for
    //     `imperium batch` regardless of step shape;
    //   - the line carries cmd=, daemon_ms= (response ElapsedMs), http_ms=
    //     (client round trip), cli_wall_ms= (batch only), out_bytes=, nodes=;
    //   - `imperium find` never emits [timing] (its stdout is the compact
    //     line view);
    //   - the daemon ignores the flag for gate purposes; CloneStepForBatch
    //     only carries it as a view/defaulting flag for nested steps and it
    //     never affects classification, approval or execution.
    public bool? Compact { get; set; }
    public bool? DiffAfter { get; set; }
    public bool? ShowTiming { get; set; }
    // Fast-sequence batch mode (Round 4): on the parent batch/run request,
    // `fast: true` selects the selector-fresh, event-woken, canvas-guarded
    // runner. It is NOT a safety bypass: the batch and every step still pass
    // the same classifiers/gates/destination-proof checks; the fast runner
    // resolves compiled selectors fresh right before each dispatch (nothing
    // pre-bound across steps), waits on state predicates with a ~50 ms poll
    // fallback, verifies canvas geometry + pixels before/after drags, and
    // binds approval to a hash of the exact action list + window/rect/DPI.
    public bool? Fast { get; set; }
    // Optional ancestor/scope selector for a step's fresh scoped snapshot.
    public string? ScopeRole { get; set; }
    public string? ScopeName { get; set; }
    public string? ScopeAutomationId { get; set; }
    public string? Source { get; set; } // for policy/voice
    public List<OverlayItem>? Items { get; set; }
    public List<ImperiumRequest>? Steps { get; set; }
    public PolicyConfig? Policy { get; set; }
    public string? PendingId { get; set; } // Query a stored Confirm action's status (command "pending_status"). Lookup only; never approves. Also the target of "cancel_pending" (own pending only; never approves).
    public string? AgentId { get; set; } // Cooperative owner identity stamped onto a stored pending at creation ("agent-A"). "cancel_pending" may only cancel a pending whose owner matches (fail-closed when an owner is recorded). All local clients share one session token, so this is ownership bookkeeping between cooperating agents, NOT an authentication boundary — approve stays physical-only regardless.
    public int? WaitTargetMs { get; set; } // Poll locally until a name/role/automation_id target is actionable, then act on it.
    public ExpectSpec? Expect { get; set; } // Post-action local verification; failure returns code=expect_failed.

    // Daemon-internal only: set exclusively on the stored copy when an approved
    // pending re-enters DispatchAsync for execution. Agents cannot set it
    // (JsonIgnore: never deserialized from the wire).
    [JsonIgnore] public string? PendingExecutionMarker { get; set; }
    // Daemon-internal approval binding for untargeted keyboard writes
    // (type/key/hotkey/paste): the focused-element identity captured at
    // approval time. ExecuteCore refuses when focus moved away before input
    // is delivered (adversarial B5). JsonIgnore: never deserialized from wire.
    [JsonIgnore] public string? ApprovedFocusIdentity { get; set; }
    // Daemon-internal search-submit handoff: the internal key step must not
    // refocus the window after the search handler verified live focus; it
    // re-checks this exact runtime-id expectation instead.
    [JsonIgnore] public bool InternalFocusVerified { get; set; }
    [JsonIgnore] public string? InternalExpectedFocusRuntimeId { get; set; }
    // Fast-batch approval binding: SHA-256 of the exact action list + bound
    // canvas window hwnd/process/rect/DPI stamped at pending creation and
    // re-verified before approved execution. Any change voids the approval.
    [JsonIgnore] public string? FastPlanHash { get; set; }
    // Fast-batch per-step baseline identity override: the pre-dispatch fresh
    // resolution stamps an element id/frame token, but the approved baseline
    // is keyed by the ORIGINAL selector identity. Never deserialized.
    [JsonIgnore] public string? InternalBaselineIdentity { get; set; }
    // Daemon-internal per-step baseline risk levels (step identity -> named
    // level) captured when a batch pending was created, injected onto the
    // stored clone at approved execution so the per-step gate only halts
    // steps whose risk ESCALATED since approval (focus/target drift),
    // never the steps the user already approved. Bound to each nested
    // step's OWN identity (adversarial finding 8) — never to a parent
    // batch index. JsonIgnore: never deserialized from the wire.
    [JsonIgnore] public Dictionary<string, string>? InternalBatchBaselinesByIdentity { get; set; }
    // Filled by the daemon from its UIA cache before risk classification when
    // the agent targeted an element by id only. JsonIgnore: an agent must not
    // be able to spoof a harmless label for a dangerous element.
    [JsonIgnore] public string? ResolvedName { get; set; }
    [JsonIgnore] public string? ResolvedRole { get; set; }
    [JsonIgnore] public string? ResolvedAutomationId { get; set; }
    // Daemon-filled security facts for the risk gate (JsonIgnore: never
    // agent-supplied). Resolved* describe the element the request targets by
    // id/name/role/automation_id; Focused* describe the element currently
    // holding keyboard focus when the request has no explicit target
    // (untargeted type/paste). Tri-state: null = unknown / not resolved.
    [JsonIgnore] public bool? ResolvedIsPassword { get; set; }
    [JsonIgnore] public bool? ResolvedIsInput { get; set; }
    [JsonIgnore] public bool? FocusedIsPassword { get; set; }
    [JsonIgnore] public bool? FocusedIsInput { get; set; }
    // Name/automation-id of the focused element (daemon-filled): an
    // untargeted write is judged by its label too, not only IsPassword —
    // a focused element NAMED like a password field must Confirm even
    // when its UIA IsPassword reads false (F5 focus-shift hole).
    [JsonIgnore] public string? FocusedName { get; set; }
    [JsonIgnore] public string? FocusedAutomationId { get; set; }
    // Daemon-filled tri-state: null = resolution not attempted,
    // true = targeted element resolved, false = attempted, not found.
    // A targeted type/set_value with false fails target_not_found at the
    // dispatcher WITHOUT storing a pending (the action cannot run, so
    // there is nothing meaningful to approve).
    [JsonIgnore] public bool? ResolvedTargetFound { get; set; }
    // Tier-1 pick snapshot binding (daemon-internal, JsonIgnore like the
    // other daemon-filled facts): the identity the local model picked
    // (window hwnd + element id + sanitized role/name). Set ONLY by the
    // daemon onto the re-dispatched click; carried into the stored pending
    // so that, before the click executes, a FRESH snapshot must still show
    // that id with the same role/name in the same window — otherwise
    // stale_snapshot and nothing is clicked.
    [JsonIgnore] public long? PickBindingHwnd { get; set; }
    [JsonIgnore] public int? PickBindingId { get; set; }
    [JsonIgnore] public string? PickBindingRole { get; set; }
    [JsonIgnore] public string? PickBindingName { get; set; }
    // Daemon-filled container context for the target element (JsonIgnore:
    // never agent-supplied, so it cannot spoof safety). Worker threads set:
    //   ResolvedIsInDialog      = the resolved element sits inside a
    //                             dialog-pane ancestor (UIA Window with
    //                             IsDialog, or the UIA dialog class name)
    //                             that is NOT the request's top-level target
    //                             window (null = unknown / not resolved).
    //   ResolvedIsTopLevelWindow= the resolved element (or its nearest
    //                             window ancestor) IS the request's
    //                             top-level target window itself (true) or is
    //                             demonstrably a different window (false).
    //   ResolvedContainerRole/Name — the nearest dialog/window ancestor's
    //                             role+name, for the fail-closed proof and
    //                             diagnostics; null role = no dialog proof.
    // RiskClassifier only treats a close/cancel/batal/tutup/discarded
    // ending label as Safe when ResolvedIsInDialog == true AND
    // ResolvedIsTopLevelWindow == false (see RiskClassifier). Any null/false
    // combination fails closed to Confirm.
    [JsonIgnore] public bool? ResolvedIsInDialog { get; set; }
    [JsonIgnore] public bool? ResolvedIsTopLevelWindow { get; set; }
    [JsonIgnore] public string? ResolvedContainerRole { get; set; }
    [JsonIgnore] public string? ResolvedContainerName { get; set; }
}

public sealed class ExpectSpec
{
    [JsonIgnore] public bool AlreadyMet { get; set; } // Set by the daemon before acting.
    public string? Name { get; set; }
    public string? Role { get; set; }
    public string? AutomationId { get; set; }
    public string? ValueContains { get; set; }
    public bool? Gone { get; set; }
    public int? TimeoutMs { get; set; }
    /// <summary>Optional window-title predicate (substring; with Gone=true the
    /// title must not contain it). Satisfied from the OS window title, so a
    /// UIA event OR the title change can wake a fast wait before any scan.</summary>
    public string? WindowTitleContains { get; set; }
    // Optional ancestor/scope selector for a node-predicate wait (fresh
    // CacheRequest snapshot scoped to that subtree).
    public string? ScopeRole { get; set; }
    public string? ScopeName { get; set; }
    public string? ScopeAutomationId { get; set; }
}

public sealed class ImperiumResponse
{
    public bool Ok { get; set; }
    public string? Error { get; set; }
    public string? Code { get; set; }
    public string State { get; set; } = "ready"; // ready, acting, paused, stopped
    public double ElapsedMs { get; set; }
    /// <summary>Compact snapshot lines for interactive, on-screen elements
    /// (snapshot --compact and find): one "id role name state" line per node.
    /// Null on every other response, so the legacy full-tree shape is untouched.</summary>
    public string? Compact { get; set; }
    /// <summary>Post-action UI diff lines (one "~id/ +id/ -oldid" entry per line)
    /// present only when the request asked for a diff (CLI --diff-after).
    /// Null otherwise, so legacy responses keep their exact shape.</summary>
    public string? DiffText { get; set; }
    public string? Message { get; set; }
    public string? FrameToken { get; set; }
    public ulong? FrameId { get; set; }
    public WindowInfo? Window { get; set; }
    public List<WindowInfo>? Windows { get; set; }
    public List<UiNode>? Tree { get; set; }
    public int? NodeCount { get; set; }
    public bool? TreeCached { get; set; }
    public ImagePayload? Image { get; set; }
    public DiffInfo? Diff { get; set; }
    public string? OcrText { get; set; }
    public List<RectText>? OcrLines { get; set; }
    public bool? Changed { get; set; }
    public bool? TimedOut { get; set; }
    public string? PendingId { get; set; }
    public string? PendingStatus { get; set; }
    public int? ApproveReadyInMs { get; set; }
    public int? ExpiresInMs { get; set; }
    public int? CompletedSteps { get; set; }
    public List<ImperiumResponse>? StepResults { get; set; }
    // Fast-sequence batch result (Round 4): non-atomic batch contract. The
    // caller gets the last fully verified step; a step that was dispatched
    // but whose postcondition could not be verified is marked in-flight
    // UNKNOWN (reobserve the UI before deciding; never auto-replay
    // non-idempotent steps).
    public bool? Fast { get; set; }
    public int? LastVerifiedStep { get; set; }
    public int? InFlightStep { get; set; }
    public string? InFlightState { get; set; } // none | verified | unknown | not_dispatched
    public bool? ReobserveRequired { get; set; }
    public PolicyConfig? Policy { get; set; }
    public Dictionary<string, object?>? Data { get; set; }
}

public sealed class RectText
{
    public string Text { get; set; } = string.Empty;
    public RectInfo Bounds { get; set; } = new();
}
