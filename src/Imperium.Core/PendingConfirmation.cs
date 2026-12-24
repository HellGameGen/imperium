using System.Text.Json;

namespace Imperium.Core;

/// <summary>Lifecycle of a stored Confirm action. Pending/Executing occupy the
/// single pending slot; the terminal states free it but stay queryable by id
/// until pruned.</summary>
public enum PendingStatus
{
    Pending,
    Executing,
    Completed,
    Rejected,
    Expired,
    Cancelled
}

/// <summary>Decision of <see cref="PendingConfirmationStore.EvaluateGate"/> for
/// one agent command while a confirmation may be active.</summary>
public enum PendingGateDecision
{
    Allow,
    RejectBusy,
    RejectFrozen,
    RejectBlocked
}

/// <summary>
/// Whether a command may run while a confirmation pending is active (UX
/// fix, pure). Read-only/navigation commands stay allowed during the
/// 30 s window so the agent can keep observing (snapshot/status/apps/
/// pending_status/…) instead of freezing for the full TTL; every
/// state-changing command is denied (the dispatcher maps a deny to
/// RejectFrozen/RejectBusy by verdict). Blind/unknown commands (null,
/// empty, unknown words) are treated as WRITES (fail-closed deny) —
/// a caller must name a known read-only command to pass. `cancel_pending`
/// and stop-family are control commands, not reads: they pass through
/// their own explicit gates (dispatcher), and are listed here only so
/// <see cref="PendingConfirmationStore.EvaluateGate"/> can let them
/// through without a verdict. `overlay` is a WRITE here (it draws on the
/// confirmation surface — never allowed while pending, fail-closed).
/// Single source of truth shared by both dispatchers through the store.
/// </summary>
public static class PendingGatePolicy
{
    private static readonly HashSet<string> ReadOnlyCommands = new(StringComparer.OrdinalIgnoreCase)
    {
        // Observation / queries (no UI mutation).
        "status", "health", "ping", "pending_status",
        "apps", "windows", "list_windows",
        "snapshot", "observe", "screenshot", "capture", "diff", "ocr",
        // NOTE: window_state/resize/focus are MUTATIONS (window chrome),
        // not reads — deliberately absent here (fail-closed frozen).
        // Local waits (observe-only; they never touch the UI).
        "wait_change", "wait_stable", "wait_pixel", "wait_text",
        // Cursor/scroll navigation that does not commit anything: the
        // agent may keep looking around while the user decides.
        "move", "scroll",
        // Policy read (mode get/default). Mutating modes classify Block
        // upstream and never reach here as writes.
        "policy",
    };

    /// <summary>True for commands that never mutate UI/desktop state and
    /// may run while a confirmation is pending. Unknown/empty = false
    /// (fail-closed write).</summary>
    public static bool IsReadOnlyDuringPending(string? command)
    {
        if (string.IsNullOrWhiteSpace(command)) return false;
        return ReadOnlyCommands.Contains(command.Trim());
    }

    /// <summary>True when the command counts as a write for the pending
    /// gate (the complement of read-only, fail-closed for unknown/empty).
    /// Stop/cancel_pending are control, not writes: they return false here
    /// because their own gates handle them.</summary>
    public static bool IsWriteDuringPending(string? command)
    {
        if (string.IsNullOrWhiteSpace(command)) return true; // fail-closed
        var c = command.Trim();
        if (IsStopCommand(c) || IsCancelPendingCommand(c)) return false;
        return !IsReadOnlyDuringPending(c);
    }

    public static bool IsStopCommand(string? command)
    {
        var cmd = (command ?? string.Empty).Trim().ToLowerInvariant();
        return cmd is "stop" or "kill" or "abort";
    }

    public static bool IsCancelPendingCommand(string? command) =>
        string.Equals((command ?? string.Empty).Trim(), "cancel_pending", StringComparison.OrdinalIgnoreCase);
}

/// <summary>
/// One Confirm-classified action stored by the daemon exactly as sent, awaiting
/// physical approval. The agent only ever receives <see cref="Id"/> and may query
/// status with it; there is no approval token an agent can replay — Approve is
/// driven exclusively by the daemon-side low-level mouse hook (see daemon).
/// Timestamps are always supplied by the caller (daemon wall clock in
/// production, fixed values in tests) so this type stays pure.
/// </summary>
public sealed class PendingConfirmation
{
    internal PendingConfirmation(
        string id,
        ImperiumRequest request,
        string summary,
        string reason,
        RiskLevel riskLevel,
        DateTimeOffset createdAtUtc,
        long? targetHwnd,
        string? targetFingerprint)
    {
        Id = id;
        Request = request;
        Summary = summary;
        Reason = reason;
        RiskLevel = riskLevel;
        CreatedAtUtc = createdAtUtc;
        ApproveNotBeforeUtc = createdAtUtc + PendingConfirmationStore.ApproveDelay;
        ExpiresAtUtc = createdAtUtc + PendingConfirmationStore.TimeToLive;
        TargetHwnd = targetHwnd;
        TargetFingerprint = targetFingerprint;
        Status = PendingStatus.Pending;
    }

    public string Id { get; }
    /// <summary>Deep-cloned snapshot of the agent's request, taken at creation.
    /// Daemon-only (<c>[JsonIgnore]</c>) facts are not carried over; execution
    /// re-resolves targets live. Never serialized back to the agent.</summary>
    public ImperiumRequest Request { get; }
    public string Summary { get; }
    public string Reason { get; }
    public RiskLevel RiskLevel { get; }
    public DateTimeOffset CreatedAtUtc { get; }
    /// <summary>Approve is refused before this instant (accidental-click guard).</summary>
    public DateTimeOffset ApproveNotBeforeUtc { get; }
    /// <summary>At/after this instant the pending is expired (= rejected).</summary>
    public DateTimeOffset ExpiresAtUtc { get; }
    public long? TargetHwnd { get; }
    /// <summary>Opaque daemon-built identity of the target at creation time,
    /// compared against a freshly built one before execution.</summary>
    public string? TargetFingerprint { get; }
    public PendingStatus Status { get; internal set; }
    public string StatusName => Status.ToString().ToLowerInvariant();
    public DateTimeOffset? ResolvedAtUtc { get; internal set; }
    public string? ResolutionReason { get; internal set; }
    public bool? ExecutionOk { get; internal set; }
    public string? ExecutionCode { get; internal set; }
    public string? ExecutionError { get; internal set; }
    public string? ExecutionMessage { get; internal set; }
    /// <summary>Per-step risk baselines captured at creation time,
    /// identity -> named level (daemon-internal; never serialized to the
    /// agent). At approved execution the per-step gate allows exactly the
    /// approved level per step identity and halts only steps whose live
    /// risk escalated beyond them (focus drift) — bound to step identity
    /// (adversarial finding 8), never to a parent index. Settable only so
    /// the daemon (separate assembly) can stamp it at creation; agents
    /// never see this type at all.</summary>
    public IReadOnlyDictionary<string, string>? BatchStepBaselines { get; set; }
    /// <summary>Cooperative owner identity recorded at creation
    /// (<c>ImperiumRequest.AgentId</c>). <c>cancel_pending</c> may only
    /// cancel a pending whose recorded owner matches the caller's
    /// agent_id; when an owner is recorded and the caller presents a
    /// different (or no) id, the cancel is refused fail-closed. When no
    /// owner was recorded at creation (legacy clients), the store alone
    /// cannot attribute ownership — dispatcher-side the cancel still
    /// requires the exact active pending_id, and approve stays physical.
    /// Set only via <see cref="PendingConfirmationStore.TryCreate"/>'s
    /// owner parameter (or the dispatcher's creation stamp), never from
    /// the wire on a stored record.</summary>
    public string? OwnerAgentId { get; internal set; }
}

/// <summary>
/// Pure single-slot state machine for confirmation pendings: create (busy if one
/// is active), freeze gate for other commands, one-shot approve after a 1 s
/// delay, reject, 30 s expiry (= rejected), stop-cancellation, and completion
/// recording. Thread-safe; no clock, IO, or Windows dependency — every method
/// takes the caller's <paramref name="now"/> (as <c>now</c> parameters).
/// While a pending is active: stop-family, pending_status and
/// cancel_pending pass, and READ-ONLY commands (see
/// <see cref="PendingGatePolicy"/>) pass — everything else is busy/frozen.
/// Approve remains physical-only (the store never accepts an agent
/// approval token).
/// </summary>
public sealed class PendingConfirmationStore
{
    public static readonly TimeSpan TimeToLive = TimeSpan.FromSeconds(30);
    public static readonly TimeSpan ApproveDelay = TimeSpan.FromSeconds(1);

    private const int MaxRetainedTerminal = 32;

    private readonly object _lock = new();
    private readonly Dictionary<string, PendingConfirmation> _byId = new(StringComparer.Ordinal);
    private string? _activeId;

    /// <summary>Stores a deep clone of <paramref name="request"/> as the pending
    /// action. Returns false (busy) with <paramref name="existingBlocking"/> set
    /// when a non-expired Pending/Executing confirmation already occupies the slot.
    /// <paramref name="ownerAgentId"/> (optional) records the cooperative
    /// owner so <c>cancel_pending</c> can require an owner match; null
    /// keeps legacy behaviour (occurrence of an owner is stamped from the
    /// request's AgentId when the parameter is omitted AND the request
    /// carries one — see below).</summary>
    public bool TryCreate(
        ImperiumRequest request,
        string summary,
        string reason,
        RiskLevel riskLevel,
        long? targetHwnd,
        string? targetFingerprint,
        DateTimeOffset now,
        out PendingConfirmation? created,
        out PendingConfirmation? existingBlocking,
        Func<string>? idFactory = null,
        string? ownerAgentId = null)
    {
        ArgumentNullException.ThrowIfNull(request);
        lock (_lock)
        {
            SweepLocked(now);
            var active = ActiveLocked();
            if (active != null)
            {
                created = null;
                existingBlocking = active;
                return false;
            }

            var record = new PendingConfirmation(
                idFactory?.Invoke() ?? Guid.NewGuid().ToString("N"),
                CloneRequest(request),
                summary ?? string.Empty,
                reason ?? string.Empty,
                riskLevel,
                now,
                targetHwnd,
                targetFingerprint)
            {
                // Owner stamp: explicit parameter wins; otherwise fall back
                // to the request's cooperative AgentId. Cloned request keeps
                // AgentId (it is a wire field), so either source agrees.
                OwnerAgentId = !string.IsNullOrWhiteSpace(ownerAgentId)
                    ? ownerAgentId.Trim()
                    : (!string.IsNullOrWhiteSpace(request.AgentId) ? request.AgentId.Trim() : null)
            };
            _byId[record.Id] = record;
            _activeId = record.Id;
            PruneTerminalLocked();
            created = record;
            existingBlocking = null;
            return true;
        }
    }

    /// <summary>The occupying Pending/Executing record, expiring it first if due.</summary>
    public PendingConfirmation? Active(DateTimeOffset now)
    {
        lock (_lock)
        {
            SweepLocked(now);
            return ActiveLocked();
        }
    }

    /// <summary>Expires the active pending if due (now &gt;= ExpiresAtUtc) and
    /// returns it; otherwise null. Executing records never expire.</summary>
    public PendingConfirmation? Sweep(DateTimeOffset now)
    {
        lock (_lock) return SweepLocked(now);
    }

    public PendingConfirmation? Get(string? id, DateTimeOffset now)
    {
        if (string.IsNullOrWhiteSpace(id)) return null;
        lock (_lock)
        {
            SweepLocked(now);
            return _byId.TryGetValue(id.Trim(), out var rec) ? rec : null;
        }
    }

    /// <summary>Single-use approve: Pending -&gt; Executing, only inside
    /// [ApproveNotBeforeUtc, ExpiresAtUtc). Too-early leaves the record Pending;
    /// expired marks it Expired. Any second call fails.</summary>
    public bool TryApprove(string id, DateTimeOffset now, out PendingConfirmation? record, out string? failureCode)
    {
        lock (_lock)
        {
            SweepLocked(now);
            record = id != null && _byId.TryGetValue(id.Trim(), out var rec) ? rec : null;
            if (record == null)
            {
                failureCode = "pending_not_found";
                return false;
            }
            if (record.Status != PendingStatus.Pending)
            {
                failureCode = "not_pending";
                return false;
            }
            if (now < record.ApproveNotBeforeUtc)
            {
                failureCode = "approve_too_early";
                return false;
            }
            record.Status = PendingStatus.Executing;
            record.ResolvedAtUtc = now;
            record.ResolutionReason = "approved";
            failureCode = null;
            return true;
        }
    }

    /// <summary>Pending -&gt; Rejected (physical reject button / Esc).</summary>
    public bool TryReject(string id, DateTimeOffset now, string reason)
    {
        lock (_lock)
        {
            SweepLocked(now);
            if (id == null || !_byId.TryGetValue(id.Trim(), out var rec) || rec.Status != PendingStatus.Pending)
                return false;
            rec.Status = PendingStatus.Rejected;
            rec.ResolvedAtUtc = now;
            rec.ResolutionReason = string.IsNullOrWhiteSpace(reason) ? "rejected_by_user" : reason;
            if (_activeId == rec.Id) _activeId = null;
            return true;
        }
    }

    /// <summary>Cancels an active Pending (agent/tray stop). An Executing record
    /// is left to finish via Complete/CancelExecuting (its action token observes
    /// the stop).</summary>
    public bool CancelActive(DateTimeOffset now, string reason)
    {
        lock (_lock)
        {
            SweepLocked(now);
            var active = ActiveLocked();
            if (active == null || active.Status != PendingStatus.Pending)
                return false;
            active.Status = PendingStatus.Cancelled;
            active.ResolvedAtUtc = now;
            active.ResolutionReason = string.IsNullOrWhiteSpace(reason) ? "cancelled" : reason;
            _activeId = null;
            return true;
        }
    }

    /// <summary>Executing -&gt; Completed with the execution outcome recorded for
    /// the agent's status query.</summary>
    public bool Complete(string id, bool ok, string? code, string? error, string? message, DateTimeOffset now)
    {
        lock (_lock)
        {
            if (id == null || !_byId.TryGetValue(id.Trim(), out var rec) || rec.Status != PendingStatus.Executing)
                return false;
            rec.Status = PendingStatus.Completed;
            rec.ResolvedAtUtc = now;
            rec.ResolutionReason = "executed";
            rec.ExecutionOk = ok;
            rec.ExecutionCode = code;
            rec.ExecutionError = error;
            rec.ExecutionMessage = message;
            if (_activeId == rec.Id) _activeId = null;
            return true;
        }
    }

    /// <summary>Executing -&gt; Cancelled (target changed, stopped, error...).</summary>
    public bool CancelExecuting(string id, DateTimeOffset now, string reason)
    {
        lock (_lock)
        {
            if (id == null || !_byId.TryGetValue(id.Trim(), out var rec) || rec.Status != PendingStatus.Executing)
                return false;
            rec.Status = PendingStatus.Cancelled;
            rec.ResolvedAtUtc = now;
            rec.ResolutionReason = string.IsNullOrWhiteSpace(reason) ? "cancelled" : reason;
            if (_activeId == rec.Id) _activeId = null;
            return true;
        }
    }

    /// <summary>
    /// Pending gate: with no active pending everything is allowed. While one is
    /// active (UX fix): stop commands, the pending-status query,
    /// cancel_pending (own-pending cancel; ownership enforced by
    /// <see cref="TryCancelOwn"/>), and READ-ONLY commands
    /// (<see cref="PendingGatePolicy.IsReadOnlyDuringPending"/>) pass — so
    /// the agent can keep observing during the 30 s window instead of
    /// freezing until expiry. A write with a Confirm verdict is busy, a
    /// Block verdict stays blocked, any other write is frozen. Expires a
    /// due pending first.
    ///
    /// Approved-execution exemption (<see cref="EvaluateGateForApprovedExecution"/>):
    /// the daemon's own re-entry of an approved pending carries the internal
    /// marker and must NEVER fail pending_active/pending executing — by the
    /// time it re-enters, the record is Executing and would freeze itself.
    /// Call sites: DispatchAsync's marker branch + ExecuteCore batch steps.
    /// (Note: <c>overlay</c> is a write here — it can draw on the
    /// confirmation surface — so it freezes while pending, by design.)
    /// </summary>
    public PendingGateDecision EvaluateGate(string? command, RiskLevel verdict, DateTimeOffset now)
    {
        lock (_lock)
        {
            SweepLocked(now);
            if (ActiveLocked() == null)
                return PendingGateDecision.Allow;
            if (IsStopCommand(command) || IsPendingStatusCommand(command)
                || IsCancelPendingCommand(command)
                || PendingGatePolicy.IsReadOnlyDuringPending(command))
                return PendingGateDecision.Allow;
            return verdict switch
            {
                RiskLevel.Confirm => PendingGateDecision.RejectBusy,
                RiskLevel.Block => PendingGateDecision.RejectBlocked,
                _ => PendingGateDecision.RejectFrozen
            };
        }
    }

    /// <summary>
    /// Agent-cancel of ONE pending (UX fix): Pending -&gt; Cancelled,
    /// only when the record is the currently ACTIVE pending and the
    /// caller proves ownership. Cancelling can only ABANDON an action
    /// (never execute it), so no physical approval is needed — but it
    /// must never become a cross-agent kill or an approve bypass:
    ///   * unknown / non-active / terminal / Executing ids are refused;
    ///   * when the record recorded an <see cref="PendingConfirmation.OwnerAgentId"/>,
    ///     the caller's agent id must match it exactly (Ordinal);
    ///     a missing or different caller id is refused fail-closed;
    ///   * when NO owner was recorded (legacy clients without agent_id),
    ///     the exact active pending_id is still required and the cancel
    ///     succeeds (the single-slot store means there is exactly one
    ///     active owner at a time; approve remains physical).
    /// Returns (cancelled, failureCode, record). failureCode is null on
    /// success; otherwise one of pending_not_found / not_pending /
    /// not_owner. Never touches Executing records (they finish via
    /// Complete/CancelExecuting, like CancelActive).
    /// </summary>
    public bool TryCancelOwn(string? id, string? callerAgentId, DateTimeOffset now,
        out PendingConfirmation? record, out string? failureCode)
    {
        lock (_lock)
        {
            SweepLocked(now);
            record = null;
            failureCode = null;
            if (string.IsNullOrWhiteSpace(id) || !_byId.TryGetValue(id.Trim(), out var rec))
            {
                failureCode = "pending_not_found";
                return false;
            }
            record = rec;
            // Only the ACTIVE pending may be agent-cancelled: a terminal
            // record is history, an Executing one is already approved and
            // running (physical approve happened — agent cancel must not
            // claw it back; CancelExecuting/stop-token own that path).
            if (rec.Status != PendingStatus.Pending || _activeId != rec.Id)
            {
                failureCode = "not_pending";
                return false;
            }
            if (!string.IsNullOrWhiteSpace(rec.OwnerAgentId))
            {
                if (string.IsNullOrWhiteSpace(callerAgentId)
                    || !string.Equals(callerAgentId.Trim(), rec.OwnerAgentId.Trim(), StringComparison.Ordinal))
                {
                    failureCode = "not-owner";
                    // Stable wire code used by dispatchers:
                    failureCode = "not_owner";
                    return false;
                }
            }
            rec.Status = PendingStatus.Cancelled;
            rec.ResolvedAtUtc = now;
            rec.ResolutionReason = "cancelled_by_owner";
            if (_activeId == rec.Id) _activeId = null;
            return true;
        }
    }

    /// <summary>
    /// Gate for the daemon's own approved-pending re-entry. When
    /// <paramref name="isApprovedExecution"/> is true (the stored request
    /// carries the daemon-internal <c>[JsonIgnore]</c> marker set only by
    /// <c>ApproveAndExecuteAsync</c>), the gate ALWAYS allows — including
    /// while the record sits in Executing (the normal case) — so an approved
    /// action can never fail with pending_active. Agent requests can never
    /// carry the marker (it is never deserialized from the wire), so this
    /// exemption is not forgeable. Without the marker this is exactly
    /// <see cref="EvaluateGate"/>.
    /// </summary>
    public PendingGateDecision EvaluateGateForApprovedExecution(string? command, RiskLevel verdict, bool isApprovedExecution, DateTimeOffset now)
    {
        if (isApprovedExecution) return PendingGateDecision.Allow;
        return EvaluateGate(command, verdict, now);
    }

    public static bool IsStopCommand(string? command)
    {
        var cmd = (command ?? string.Empty).Trim().ToLowerInvariant();
        return cmd is "stop" or "kill" or "abort";
    }

    public static bool IsPendingStatusCommand(string? command) =>
        string.Equals((command ?? string.Empty).Trim(), "pending_status", StringComparison.OrdinalIgnoreCase);

    public static bool IsCancelPendingCommand(string? command) =>
        PendingGatePolicy.IsCancelPendingCommand(command);

    /// <summary>Snapshot clone taken at creation so later mutation of the
    /// caller's object cannot rewrite the stored action. JSON round-trip drops
    /// the daemon-only <c>[JsonIgnore]</c> resolution facts by design.</summary>
    public static ImperiumRequest CloneRequest(ImperiumRequest request)
    {
        var json = JsonSerializer.Serialize(request, ImperiumDefaults.JsonOptions);
        return JsonSerializer.Deserialize<ImperiumRequest>(json, ImperiumDefaults.JsonOptions)
            ?? throw new InvalidOperationException("Failed to clone pending request.");
    }

    private PendingConfirmation? SweepLocked(DateTimeOffset now)
    {
        var active = ActiveLocked();
        if (active == null || active.Status != PendingStatus.Pending)
            return null;
        if (now < active.ExpiresAtUtc)
            return null;
        active.Status = PendingStatus.Expired;
        active.ResolvedAtUtc = now;
        active.ResolutionReason = "expired";
        _activeId = null;
        return active;
    }

    private PendingConfirmation? ActiveLocked() =>
        _activeId != null && _byId.TryGetValue(_activeId, out var rec)
            && rec.Status is PendingStatus.Pending or PendingStatus.Executing
            ? rec
            : null;

    private void PruneTerminalLocked()
    {
        var terminal = _byId.Values
            .Where(r => r.Status is PendingStatus.Completed or PendingStatus.Rejected
                             or PendingStatus.Expired or PendingStatus.Cancelled)
            .OrderBy(r => r.CreatedAtUtc)
            .ToList();
        for (int i = 0; i < terminal.Count - MaxRetainedTerminal; i++)
            _byId.Remove(terminal[i].Id);
    }
}
