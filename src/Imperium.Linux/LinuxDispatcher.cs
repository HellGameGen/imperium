using Imperium.Core;

namespace Imperium.Linux;

/// <summary>
/// Linux executor dispatcher: the AT-SPI2 counterpart of the Windows
/// CommandDispatcher, deliberately minimal. Every request goes through the
/// SAME gate as Windows — <see cref="RiskClassifier"/> + the single-slot
/// <see cref="PendingConfirmationStore"/> freeze gate:
///
///   Safe    -> execute (snapshot / semantic click / set text).
///   Confirm -> stored as a pending and answered <c>confirmation_required</c>;
///              Linux has no physical-confirm surface yet (overlay/polkit
///              are future work), so a Confirm action is NEVER executed here
///              — it expires after the store TTL (30 s) rejected. This mirrors
///              Windows' "nothing executes without physical approval", just
///              without an approval channel yet.
///   Block   -> refused (<c>blocked</c>), confirmation or not.
///
/// Target resolution precedes classification (fail-closed, same as Windows):
/// for click/set_value the element is looked up in a fresh AT-SPI snapshot
/// and <see cref="AtSpiMapper.FillResolvedFacts"/> fills the Resolved*
/// password/input facts BEFORE RiskClassifier runs, so a password field or
/// an unresolvable by-name target Confirms instead of executing blind.
///
/// Supported commands (a subset of the shared protocol on purpose):
/// status/health/ping, pending_status, stop/kill/abort, snapshot/observe,
/// click, set_value, type (via EditableText when available). Everything else
/// is answered <c>unsupported_on_linux</c> — never silently ignored, and
/// unknown commands still Block via the classifier's default arm.
/// </summary>
internal sealed class LinuxDispatcher
{
    private readonly Func<AtSpiClient> _clientFactory;
    private readonly PendingConfirmationStore _pending = new();
    private AtSpiClient? _client;
    private readonly object _clientLock = new();

    /// <param name="clientFactory">Creates the AT-SPI client lazily (tests
    /// inject a fake-connection factory; production uses the real bus).</param>
    public LinuxDispatcher(Func<AtSpiClient>? clientFactory = null)
    {
        _clientFactory = clientFactory ?? (() => AtSpiClient.Connect());
    }

    /// <summary>Exposed for tests (gate state inspection).</summary>
    internal PendingConfirmationStore PendingStore => _pending;

    public ImperiumResponse Dispatch(ImperiumRequest req)
    {
        var cmd = (req.Command ?? string.Empty).Trim().ToLowerInvariant();
        var now = DateTimeOffset.UtcNow;

        // pending_status is Safe and lookup-only (same as Windows): answer
        // before the freeze gate so it always passes while a pending is active.
        if (cmd == "pending_status")
            return HandlePendingStatus(req, now);

        // Resolve target facts BEFORE classification (fail-closed).
        EnrichResolvedTargets(req);

        var verdict = RiskClassifier.Classify(req);

        // Freeze gate (pure store decision; stop passes inside the store).
        var gate = _pending.EvaluateGate(cmd, verdict.Level, now);
        if (gate == PendingGateDecision.RejectBusy)
        {
            var active = _pending.Active(now);
            return new ImperiumResponse
            {
                Ok = false,
                Code = "busy",
                Error = $"Busy: confirmation pending ({active?.Summary}). " +
                        "Satu konfirmasi dalam satu waktu; tunggu approve/reject/expiry dulu.",
                Message = active?.Summary,
                Data = new Dictionary<string, object?>
                {
                    ["risk_level"] = "confirm",
                    ["risk_reason"] = verdict.Reason,
                    ["action_summary"] = verdict.Summary,
                    ["pending_id"] = active?.Id,
                    ["pending_status"] = active?.StatusName
                }
            };
        }
        if (gate == PendingGateDecision.RejectFrozen)
        {
            var active = _pending.Active(now);
            return new ImperiumResponse
            {
                Ok = false,
                Code = "pending_active",
                Error = $"Frozen: konfirmasi pending ({active?.Summary}) harus diselesaikan user dulu. " +
                        "Hanya stop dan query pending_status yang diizinkan.",
                Message = active?.Summary,
                Data = new Dictionary<string, object?>
                {
                    ["pending_id"] = active?.Id,
                    ["pending_status"] = active?.StatusName
                }
            };
        }
        if (gate == PendingGateDecision.RejectBlocked || verdict.Level == RiskLevel.Block)
            return BlockedResponse(verdict);

        if (verdict.Level == RiskLevel.Confirm)
        {
            // Store verbatim as a pending; Linux has no physical-confirm
            // channel yet, so it is never approved/executed here — it expires
            // rejected after the TTL. Honest refusal, not a silent execute.
            if (_pending.TryCreate(req, verdict.Summary, verdict.Reason, verdict.Level,
                    targetHwnd: null, targetFingerprint: null, now,
                    out var created, out var blocking))
            {
                return new ImperiumResponse
                {
                    Ok = false,
                    Code = "confirmation_required",
                    Error = $"Confirmation required: {verdict.Summary}. {verdict.Reason} " +
                            "Aksi disimpan sebagai pending dan TIDAK dijalankan: executor Linux belum punya " +
                            "kanal konfirmasi fisik (overlay/polkit menyusul). Query status dengan pending_id; " +
                            "aksi kedaluwarsa sebagai rejected setelah TTL.",
                    Message = verdict.Summary,
                    PendingId = created!.Id,
                    PendingStatus = created.StatusName,
                    ApproveReadyInMs = (int)PendingConfirmationStore.ApproveDelay.TotalMilliseconds,
                    ExpiresInMs = (int)PendingConfirmationStore.TimeToLive.TotalMilliseconds,
                    Data = new Dictionary<string, object?>
                    {
                        ["risk_level"] = "confirm",
                        ["risk_reason"] = verdict.Reason,
                        ["action_summary"] = verdict.Summary,
                        ["requires"] = "physical_confirmation",
                        ["platform"] = "linux",
                        ["pending_id"] = created.Id,
                        ["pending_status"] = created.StatusName,
                        ["approve_not_before_utc"] = created.ApproveNotBeforeUtc.ToString("O"),
                        ["expires_at_utc"] = created.ExpiresAtUtc.ToString("O")
                    }
                };
            }
            return new ImperiumResponse
            {
                Ok = false,
                Code = "busy",
                Error = $"Busy: confirmation pending ({blocking?.Summary}). " +
                        "Satu konfirmasi dalam satu waktu; tunggu approve/reject/expiry dulu.",
                Message = blocking?.Summary,
                PendingId = blocking?.Id,
                PendingStatus = blocking?.StatusName,
                Data = new Dictionary<string, object?>
                {
                    ["risk_level"] = "confirm",
                    ["risk_reason"] = verdict.Reason,
                    ["action_summary"] = verdict.Summary,
                    ["requires"] = "physical_confirmation",
                    ["platform"] = "linux",
                    ["pending_id"] = blocking?.Id,
                    ["pending_status"] = blocking?.StatusName
                }
            };
        }

        // Safe: execute. A missing desktop must surface as an honest JSON
        // error, never as an escaping exception.
        try
        {
            return ExecuteSafe(req, cmd);
        }
        catch (AtSpiClient.AtSpiException ex)
        {
            return Error(ex.Code, ex.Message);
        }
        catch (DbusConnection.DbusErrorException ex)
        {
            return Error("atspi_error", $"AT-SPI call failed ({ex.ErrorName}): {ex.Message}");
        }
        catch (Exception ex) when (ex is IOException or TimeoutException)
        {
            return Error("atspi_unavailable", $"AT-SPI bus tidak bisa dihubungi: {ex.Message}");
        }
    }

    private ImperiumResponse ExecuteSafe(ImperiumRequest req, string cmd)
    {
        switch (cmd)
        {
            case "stop" or "kill" or "abort":
                // Cancel any waiting pending (same semantics as Windows);
                // there is no held input to release on this executor yet.
                _pending.CancelActive(DateTimeOffset.UtcNow, "stopped_by_stop_command");
                return new ImperiumResponse { Ok = true, Message = "Imperium Linux executor stopped; pending confirmation cancelled." };

            case "status" or "health" or "ping":
                return new ImperiumResponse
                {
                    Ok = true,
                    Message = "Imperium Linux executor ready.",
                    Data = new Dictionary<string, object?>
                    {
                        ["version"] = ImperiumDefaults.Version,
                        ["pid"] = Environment.ProcessId,
                        ["platform"] = "linux",
                        ["executor"] = "atspi2",
                        ["confirm_channel"] = "none_yet"
                    }
                };

            case "snapshot" or "observe":
            {
                var (nodes, apps) = SnapshotAll(req);
                return new ImperiumResponse
                {
                    Ok = true,
                    Tree = nodes,
                    NodeCount = nodes.Count,
                    Data = new Dictionary<string, object?>
                    {
                        ["platform"] = "linux",
                        ["applications"] = apps
                    }
                };
            }

            case "click":
            {
                var target = ResolveTarget(req);
                if (target == null)
                    return Error("target_not_found", "Elemen target tidak ditemukan di snapshot AT-SPI; klik dibatalkan.");
                var click = SemanticClick(target);
                if (!click.Activated)
                    return Error("action_unavailable",
                        $"Elemen '{target.Name}' ({AtSpiMapper.ToUiRole(target)}) tidak punya aksi klik yang bisa dijalankan (punya: {string.Join(", ", target.ActionNames)}).");
                return new ImperiumResponse
                {
                    Ok = true,
                    Message = $"Clicked '{target.Name}' via AT-SPI Action '{click.ActionName}'.",
                    Data = new Dictionary<string, object?>
                    {
                        ["platform"] = "linux",
                        ["action"] = click.ActionName,
                        ["element"] = new Dictionary<string, object?>
                        {
                            ["name"] = target.Name,
                            ["role"] = AtSpiMapper.ToUiRole(target)
                        }
                    }
                };
            }

            case "set_value" or "type":
            {
                if (req.Text == null)
                    return Error("missing_text", "Specify 'text'.");
                var target = ResolveTarget(req);
                if (target == null)
                    return Error("target_not_found", "Elemen target tidak ditemukan di snapshot AT-SPI; tidak ada teks yang ditulis.");
                if (!target.HasEditableTextInterface)
                    return Error("action_unavailable",
                        $"Elemen '{target.Name}' tidak mengekspos EditableText; set_value tidak tersedia untuknya.");
                Client().SetTextContents(target.BusName, target.ObjectPath, req.Text);
                return new ImperiumResponse
                {
                    Ok = true,
                    Message = $"Set text on '{target.Name}' via EditableText ({req.Text.Length} chars).",
                    Data = new Dictionary<string, object?>
                    {
                        ["platform"] = "linux",
                        ["chars"] = req.Text.Length
                    }
                };
            }

            default:
                // Registered commands this minimal executor does not implement
                // yet (launch, focus, keys, drag, screenshot... are future
                // Wayland/portal work). Honest refusal, never a silent no-op.
                // Unknown commands never reach here (classifier Blocks them).
                return Error("unsupported_on_linux",
                    $"Perintah '{cmd}' belum didukung executor Linux (AT-SPI2 semantic-first). " +
                    "Yang tersedia: status, snapshot, click, set_value/type, pending_status, stop.");
        }
    }

    // --- Target resolution + gate enrichment (fail-closed, mirrors Windows) ---

    private void EnrichResolvedTargets(ImperiumRequest req)
    {
        var cmd = (req.Command ?? string.Empty).Trim().ToLowerInvariant();
        if (cmd is not ("click" or "double_click" or "right_click" or "type" or "paste" or "set_value"))
            return;
        bool targeted = req.Id.HasValue
            || !string.IsNullOrWhiteSpace(req.Name) || !string.IsNullOrWhiteSpace(req.Role)
            || !string.IsNullOrWhiteSpace(req.AutomationId);
        if (!targeted) return; // untargeted: Focused* stay unknown; classifier decides
        try
        {
            var target = ResolveTarget(req);
            if (target != null)
                AtSpiMapper.FillResolvedFacts(req, target);
        }
        catch
        {
            // Resolution failure leaves facts null (unknown) and the
            // classifier fails closed — exactly like the Windows path.
        }
    }

    /// <summary>
    /// Finds the AT-SPI element a request targets, from a fresh snapshot of
    /// all applications. Matching mirrors the CLI contract: exact name then
    /// substring (case-insensitive); role filters on the mapped UIA role.
    /// An id-only request NEVER matches by position/name: AT-SPI has no
    /// stable integer element ids (UiNode ids are snapshot-local), so an
    /// id-only target fails closed (null) instead of clicking an arbitrary
    /// first element (finding 11: "Linux target hanya id tidak boleh cocok
    /// elemen sembarang").
    /// </summary>
    private AtSpiElementData? ResolveTarget(ImperiumRequest req)
    {
        // Id-only targeting is unsupported on AT-SPI (no stable ids):
        // refuse rather than guess. Callers get target_not_found, fail-safe.
        bool idOnly = req.Id.HasValue
            && string.IsNullOrWhiteSpace(req.Name) && string.IsNullOrWhiteSpace(req.Role)
            && string.IsNullOrWhiteSpace(req.AutomationId);
        if (idOnly) return null;
        try
        {
            var client = Client();
            foreach (var app in client.GetApplications())
            {
                var elements = client.SnapshotTree(app.BusName, app.ObjectPath,
                    maxNodes: req.MaxNodes ?? 250, maxDepth: req.MaxDepth ?? 22);
                var match = FindTarget(elements, req);
                if (match != null) return match;
            }
        }
        catch (AtSpiClient.AtSpiException)
        {
            return null; // no desktop: facts stay unknown, gate fails closed
        }
        return null;
    }

    private static AtSpiElementData? FindTarget(List<AtSpiElementData> elements, ImperiumRequest req)
    {
        bool Matches(AtSpiElementData el, bool exactName)
        {
            if (!string.IsNullOrWhiteSpace(req.Role)
                && !AtSpiMapper.ToUiRole(el).Equals(req.Role.Trim(), StringComparison.OrdinalIgnoreCase)
                && !el.RoleName.Equals(req.Role.Trim(), StringComparison.OrdinalIgnoreCase))
                return false;
            if (!string.IsNullOrWhiteSpace(req.Name))
            {
                return exactName
                    ? el.Name.Equals(req.Name.Trim(), StringComparison.OrdinalIgnoreCase)
                    : el.Name.Contains(req.Name.Trim(), StringComparison.OrdinalIgnoreCase);
            }
            return true;
        }

        AtSpiElementData? first = null;
        foreach (var el in elements)
        {
            if (!Matches(el, exactName: true)) continue;
            first ??= el;
            // Prefer an actionable (clickable/editable) exact match.
            if (IsActionable(el)) return el;
        }
        if (first != null) return first;
        foreach (var el in elements)
            if (Matches(el, exactName: false)) return el;
        return null;
    }

    private static bool IsActionable(AtSpiElementData el) =>
        el.HasActionInterface || el.HasEditableTextInterface;

    private (List<UiNode> Nodes, IReadOnlyList<string> Applications) SnapshotAll(ImperiumRequest req)
    {
        var client = Client();
        var apps = client.GetApplications();
        var nodes = new List<UiNode>();
        var appNames = new List<string>();
        foreach (var app in apps)
        {
            var elements = client.SnapshotTree(app.BusName, app.ObjectPath,
                maxNodes: req.MaxNodes ?? 250, maxDepth: req.MaxDepth ?? 22);
            int nextId = nodes.Count + 1;
            foreach (var el in elements)
            {
                var node = AtSpiMapper.Map(el);
                if (node == null) continue;
                node.Id = nextId++;
                nodes.Add(node);
            }
            var rootName = elements.Count > 0 ? elements[0].Name : app.ObjectPath;
            appNames.Add(string.IsNullOrWhiteSpace(rootName) ? app.BusName : rootName);
        }
        return (nodes, appNames);
    }

    private AtSpiClient Client()
    {
        lock (_clientLock)
        {
            _client ??= _clientFactory();
            return _client;
        }
    }

    private (bool Activated, string? ActionName) SemanticClick(AtSpiElementData target)
    {
        if (!target.HasActionInterface || target.ActionNames.Count == 0)
            return (false, null);
        foreach (var preferred in new[] { "click", "press", "activate", "toggle" })
        {
            int idx = IndexOfAction(target, preferred);
            if (idx < 0) continue;
            if (Client().DoAction(target.BusName, target.ObjectPath, idx))
                return (true, preferred);
        }
        // Fall back to the first advertised action.
        return Client().DoAction(target.BusName, target.ObjectPath, 0)
            ? (true, target.ActionNames[0])
            : (false, null);
    }

    private static int IndexOfAction(AtSpiElementData target, string name)
    {
        for (int i = 0; i < target.ActionNames.Count; i++)
            if (string.Equals(target.ActionNames[i], name, StringComparison.OrdinalIgnoreCase)) return i;
        return -1;
    }

    // --- Pending status (lookup only; mirrors Windows HandlePendingStatus) ---

    private ImperiumResponse HandlePendingStatus(ImperiumRequest req, DateTimeOffset now)
    {
        _pending.Sweep(now);
        PendingConfirmation? rec = null;
        if (!string.IsNullOrWhiteSpace(req.PendingId))
            rec = _pending.Get(req.PendingId, now);
        else
            rec = _pending.Active(now);

        if (rec == null)
        {
            return new ImperiumResponse
            {
                Ok = false,
                Code = "pending_not_found",
                Error = string.IsNullOrWhiteSpace(req.PendingId)
                    ? "No active confirmation pending."
                    : $"Konfirmasi '{req.PendingId}' tidak ditemukan (sudah dibersihkan atau tidak pernah ada).",
                PendingId = req.PendingId
            };
        }

        int approveInMs = rec.Status == PendingStatus.Pending
            ? (int)Math.Max(0, (rec.ApproveNotBeforeUtc - now).TotalMilliseconds)
            : 0;
        int expiresInMs = rec.Status is PendingStatus.Pending or PendingStatus.Executing
            ? (int)Math.Max(0, (rec.ExpiresAtUtc - now).TotalMilliseconds)
            : 0;
        var data = new Dictionary<string, object?>
        {
            ["pending_id"] = rec.Id,
            ["pending_status"] = rec.StatusName,
            ["action_summary"] = rec.Summary,
            ["risk_reason"] = rec.Reason,
            ["risk_level"] = rec.RiskLevel.ToString().ToLowerInvariant(),
            ["created_at_utc"] = rec.CreatedAtUtc.ToString("O"),
            ["approve_not_before_utc"] = rec.ApproveNotBeforeUtc.ToString("O"),
            ["expires_at_utc"] = rec.ExpiresAtUtc.ToString("O"),
            ["resolved_at_utc"] = rec.ResolvedAtUtc?.ToString("O"),
            ["resolution_reason"] = rec.ResolutionReason,
            ["execution_ok"] = rec.ExecutionOk,
            ["execution_code"] = rec.ExecutionCode,
            ["execution_message"] = rec.ExecutionMessage,
            ["execution_error"] = rec.ExecutionError
        };
        return new ImperiumResponse
        {
            Ok = true,
            Message = rec.Status == PendingStatus.Pending
                ? $"Pending confirmation: {rec.Summary} (executor Linux belum punya kanal approve fisik; akan kedaluwarsa rejected)."
                : $"Confirmation {rec.StatusName}: {rec.Summary}",
            PendingId = rec.Id,
            PendingStatus = rec.StatusName,
            ApproveReadyInMs = approveInMs,
            ExpiresInMs = expiresInMs,
            Data = data
        };
    }

    private static ImperiumResponse BlockedResponse(RiskVerdict verdict) => new()
    {
        Ok = false,
        Code = "blocked",
        Error = $"Blocked: {verdict.Summary}. {verdict.Reason}",
        Message = verdict.Summary,
        Data = new Dictionary<string, object?>
        {
            ["risk_level"] = "block",
            ["risk_reason"] = verdict.Reason,
            ["action_summary"] = verdict.Summary,
            ["requires"] = "never_for_agent",
            ["platform"] = "linux"
        }
    };

    private static ImperiumResponse Error(string code, string msg) =>
        new() { Ok = false, Code = code, Error = msg };
}
