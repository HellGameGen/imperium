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
    /// <summary>Named per-step risk levels of a batch captured at creation
    /// time (daemon-internal; never serialized to the agent). At approved
    /// execution the per-step gate allows exactly these levels and halts
    /// only steps whose live risk escalated beyond them (focus drift).
    /// Settable only so the daemon (separate assembly) can stamp it at
    /// creation; agents never see this type at all.</summary>
    public IReadOnlyList<string>? BatchStepBaselines { get; set; }
}

/// <summary>
/// Pure single-slot state machine for confirmation pendings: create (busy if one
/// is active), freeze gate for other commands, one-shot approve after a 1 s
/// delay, reject, 30 s expiry (= rejected), stop-cancellation, and completion
/// recording. Thread-safe; no clock, IO, or Windows dependency — every method
/// takes the caller's <paramref name="now"/> (as <c>now</c> parameters).
/// Only "stop"/"kill"/"abort" and the "pending_status" query pass the gate
/// while a pending is active.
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
    /// when a non-expired Pending/Executing confirmation already occupies the slot.</summary>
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
        Func<string>? idFactory = null)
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
                targetFingerprint);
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
    /// Freeze gate: with no active pending everything is allowed. While one is
    /// active, only stop commands and the pending-status query pass; a new
    /// Confirm verdict is busy, a Block verdict stays blocked, everything else
    /// (including Safe) is frozen. Expires a due pending first.
    ///
    /// Approved-execution exemption (<see cref="EvaluateGateForApprovedExecution"/>):
    /// the daemon's own re-entry of an approved pending carries the internal
    /// marker and must NEVER fail pending_active/pending executing — by the
    /// time it re-enters, the record is Executing and would freeze itself.
    /// Call sites: DispatchAsync's marker branch + ExecuteCore batch steps.
    /// </summary>
    public PendingGateDecision EvaluateGate(string? command, RiskLevel verdict, DateTimeOffset now)
    {
        lock (_lock)
        {
            SweepLocked(now);
            if (ActiveLocked() == null)
                return PendingGateDecision.Allow;
            if (IsStopCommand(command) || IsPendingStatusCommand(command))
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
