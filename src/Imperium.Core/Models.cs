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
    public string? Source { get; set; } // for policy/voice
    public List<OverlayItem>? Items { get; set; }
    public List<ImperiumRequest>? Steps { get; set; }
    public PolicyConfig? Policy { get; set; }
    public string? PendingId { get; set; } // Query a stored Confirm action's status (command "pending_status"). Lookup only; never approves.
    public int? WaitTargetMs { get; set; } // Poll locally until a name/role/automation_id target is actionable, then act on it.
    public ExpectSpec? Expect { get; set; } // Post-action local verification; failure returns code=expect_failed.

    // Daemon-internal only: set exclusively on the stored copy when an approved
    // pending re-enters DispatchAsync for execution. Agents cannot set it
    // (JsonIgnore: never deserialized from the wire).
    [JsonIgnore] public string? PendingExecutionMarker { get; set; }
    // Daemon-internal per-step baseline risk levels (named levels) captured
    // when a batch pending was created, injected onto the stored clone at
    // approved execution so the per-step gate only halts steps whose risk
    // ESCALATED since approval (focus/target drift), never the steps the
    // user already approved. JsonIgnore: never deserialized from the wire.
    [JsonIgnore] public List<string>? InternalBatchBaseline { get; set; }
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
}

public sealed class ImperiumResponse
{
    public bool Ok { get; set; }
    public string? Error { get; set; }
    public string? Code { get; set; }
    public string State { get; set; } = "ready"; // ready, acting, paused, stopped
    public double ElapsedMs { get; set; }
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
    public PolicyConfig? Policy { get; set; }
    public Dictionary<string, object?>? Data { get; set; }
}

public sealed class RectText
{
    public string Text { get; set; } = string.Empty;
    public RectInfo Bounds { get; set; } = new();
}
