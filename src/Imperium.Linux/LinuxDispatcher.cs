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
/// Policy gate (finding 7): the Linux executor enforces the SAME
/// <see cref="PolicyConfig"/> as Windows — BlockedApps / RequireApproval /
/// ClickOnlyApps via the one <see cref="PolicyConfig.EvaluateAppPolicy"/>
/// evaluator in Core. The target application is the resolved element's
/// application (real process identity, never an agent-declared App field).
/// An unknown application fails closed. There is no Linux policy file
/// writer yet (agent `policy set` stays Blocked) — the constructor takes
/// the config to enforce (default: PolicyConfig defaults loaded from the
/// shared policy file when present).
///
/// Supported commands (a subset of the shared protocol on purpose):
/// status/health/ping, pending_status, cancel_pending, stop/kill/abort,
/// snapshot/observe, click, set_value, type (via EditableText when
/// available). Everything else is answered <c>unsupported_on_linux</c> —
/// never silently ignored, and unknown commands still Block via the
/// classifier's default arm. While a pending is active, read-only
/// commands keep running (shared <see cref="PendingGatePolicy"/>); writes
/// freeze (fail-closed).
/// </summary>
internal sealed class LinuxDispatcher
{
    private readonly Func<AtSpiClient> _clientFactory;
    private readonly PendingConfirmationStore _pending = new();
    private AtSpiClient? _client;
    private readonly object _clientLock = new();
    private readonly PolicyConfig _policy;

    /// <param name="clientFactory">Creates the AT-SPI client lazily (tests
    /// inject a fake-connection factory; production uses the real bus).</param>
    /// <param name="policy">Policy to enforce — the SAME PolicyConfig
    /// evaluator as Windows (finding 7). Null loads the shared defaults
    /// (the Linux executor has no policy-file writer; production shares
    /// policy.json under the Imperium data dir when it exists).</param>
    public LinuxDispatcher(Func<AtSpiClient>? clientFactory = null, PolicyConfig? policy = null)
    {
        _clientFactory = clientFactory ?? (() => AtSpiClient.Connect());
        _policy = policy ?? LoadDefaultPolicy();
    }

    /// <summary>Defaults for the policy the Linux executor enforces: the
    /// shared policy.json when present (same file Windows reads), else the
    /// built-in defaults. Never throws.</summary>
    private static PolicyConfig LoadDefaultPolicy()
    {
        try
        {
            var path = ImperiumDefaults.PolicyFile;
            if (File.Exists(path))
                return System.Text.Json.JsonSerializer.Deserialize<PolicyConfig>(
                    File.ReadAllText(path), ImperiumDefaults.JsonOptions) ?? new PolicyConfig();
        }
        catch { }
        return new PolicyConfig();
    }

    /// <summary>Exposed for tests (gate state inspection).</summary>
    internal PendingConfirmationStore PendingStore => _pending;

    /// <summary>Policy in force (tests/diagnostics).</summary>
    internal PolicyConfig Policy => _policy;

    public ImperiumResponse Dispatch(ImperiumRequest req)
    {
        var cmd = (req.Command ?? string.Empty).Trim().ToLowerInvariant();
        var now = DateTimeOffset.UtcNow;

        // pending_status is Safe and lookup-only (same as Windows): answer
        // before the pending gate so it always passes while a pending is active.
        if (cmd == "pending_status")
            return HandlePendingStatus(req, now);

        // cancel_pending (own pending only — shared UX fix): abandons a
        // Confirm action, never executes one; ownership enforced in the
        // store. Linux has no physical approve channel, so this is the
        // only way out besides expiry/stop.
        if (cmd == "cancel_pending")
            return HandleCancelPending(req, now);

        // Resolve target facts BEFORE classification (fail-closed).
        EnrichResolvedTargets(req);

        // Opt-in panel (default off): Confirm downgrades to Safe, Block stands.
        var verdict = ConfirmationGate.Apply(RiskClassifier.Classify(req), _policy);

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
                        "Perintah baca-saja tetap jalan; tulis lain ditolak busy. " +
                        "Batalkan pending milik sendiri dengan cancel_pending, atau stop.",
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

        // Safe: re-enrich + RE-CLASSIFY immediately before execution — the
        // Linux analog of the Windows under-lock gate (finding 2). Facts
        // (element labels, password-ness) can change between the first
        // classification and the action; an escalation refuses fail-closed
        // instead of executing on stale facts.
        EnrichResolvedTargets(req);
        var reVerdict = ConfirmationGate.Apply(RiskClassifier.Classify(req), _policy);
        if (reVerdict.Level > verdict.Level)
        {
            return new ImperiumResponse
            {
                Ok = false,
                Code = reVerdict.Level == RiskLevel.Block ? "blocked" : "confirmation_required",
                Error = $"Re-classification before execution escalated: {reVerdict.Summary}. {reVerdict.Reason} " +
                        "Fakta target berubah sejak klasifikasi awal (TOCTOU); aksi tidak dijalankan (fail-closed).",
                Message = reVerdict.Summary,
                Data = new Dictionary<string, object?>
                {
                    ["risk_level"] = reVerdict.Level.ToString().ToLowerInvariant(),
                    ["risk_reason"] = reVerdict.Reason,
                    ["action_summary"] = reVerdict.Summary,
                    ["reclassified_before_execute"] = true,
                    ["platform"] = "linux",
                    ["requires"] = reVerdict.Level == RiskLevel.Block ? "never_for_agent" : "physical_confirmation"
                }
            };
        }

        // Safe: policy gate (finding 7) BEFORE any action: the SAME
        // PolicyConfig evaluator as Windows, judged on the resolved
        // element's application (real identity from the AT-SPI bus, never
        // the agent-declared App field). Unknown application fails closed.
        // Read-only commands (snapshot/status/...) skip it — Windows does
        // the same (CheckApp is only called on state-changing paths).
        bool policyChecked = cmd is "click" or "double_click" or "right_click"
            or "type" or "paste" or "set_value" or "key" or "keys" or "hotkey" or "drag";
        AtSpiElementData? policyTarget = null;
        if (policyChecked)
        {
            var policyResult = CheckPolicyFor(req, isTextOrKeyInput: cmd is "type" or "paste" or "set_value" or "key" or "keys" or "hotkey");
            policyTarget = policyResult.Target;
            if (!policyResult.Allowed)
                return Error("policy_blocked", policyResult.Reason ?? "Aksi diblokir policy.");
        }

        // Safe: execute. A missing desktop must surface as an honest JSON
        // error, never as an escaping exception.
        try
        {
            return ExecuteSafe(req, cmd, policyTarget);
        }
        catch (AtSpiClient.AtSpiException ex)
        {
            return Error(ex.Code, ex.Message);
        }
        catch (DbusConnection.DbusErrorException ex)
        {
            return Error("atspi_error", $"AT-SPI call failed ({ex.ErrorName}): {ex.Message}");
        }
        catch (InvalidDataException ex)
        {
            // Malformed/truncated D-Bus frame or body: honest JSON error,
            // never an exception escaping Dispatch into an embedder.
            return Error("atspi_error", $"Balasan AT-SPI/D-Bus tidak valid: {ex.Message}");
        }
        catch (Exception ex) when (ex is IOException or TimeoutException)
        {
            return Error("atspi_unavailable", $"AT-SPI bus tidak bisa dihubungi: {ex.Message}");
        }
    }

    /// <summary>Policy check on the resolved target's application (finding
    /// 7): the process name comes from the AT-SPI bus (the application's
    /// root name / bus name), NEVER from the agent's declared App field.
    /// Returns the target too so ExecuteSafe acts on the SAME element the
    /// policy judged (no second, looser lookup).</summary>
    private (bool Allowed, string? Reason, AtSpiElementData? Target) CheckPolicyFor(ImperiumRequest req, bool isTextOrKeyInput)
    {
        AtSpiElementData? target = null;
        string? proc = null;
        try
        {
            target = ResolveTarget(req);
            proc = target != null ? ApplicationNameFor(target) : null;
        }
        catch { proc = null; }
        var (allowed, reason) = _policy.EvaluateAppPolicy(proc, isTextOrKeyInput, stopped: false);
        return (allowed, reason, target);
    }

    /// <summary>The application identity of a resolved element: the name
    /// of the application root it was snapshotted under (read from the bus
    /// at depth 0 — the real process identity, e.g. "gedit"), falling back
    /// to the bus name's application segment when the root name is empty.
    /// NEVER derived from request fields (agent-declared App is ignored,
    /// exactly like Windows' real-process rule). Null when the application
    /// cannot be identified — CheckApp then fail-closes.</summary>
    private static string? ApplicationNameFor(AtSpiElementData el)
    {
        if (!string.IsNullOrWhiteSpace(el.ApplicationName)) return el.ApplicationName;
        // Bus name fallback: AT-SPI bus names look like ":1.42" (unique per
        // connection) or a well-known name like "org.gnome.gedit". Only a
        // stable well-known name is a usable policy identity; a unique
        // ":1.x" name matches nothing in BlockedApps by accident — and
        // returning it would wrongly ALLOW unknown apps, so decline.
        if (!string.IsNullOrWhiteSpace(el.BusName) && !el.BusName.StartsWith(":"))
            return el.BusName;
        return null;
    }

    private ImperiumResponse ExecuteSafe(ImperiumRequest req, string cmd, AtSpiElementData? preResolved = null)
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
                // Compact/find view (feature 2, shared with Windows): Tree
                // stays null, Compact carries interactive+visible lines.
                // Opt-in only — plain snapshot keeps its exact legacy shape.
                bool compactMode = req.Compact ?? false;
                return new ImperiumResponse
                {
                    Ok = true,
                    Tree = compactMode ? null : nodes,
                    Compact = compactMode
                        ? CompactView.FormatLines(
                            req.Role != null || req.Name != null || req.AutomationId != null
                                ? CompactView.InteractiveVisible(
                                    CompactView.Find(nodes, req.Role, req.Name, req.AutomationId))
                                : CompactView.InteractiveVisible(nodes))
                        : null,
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
                var target = preResolved ?? ResolveTarget(req);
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
                var target = preResolved ?? ResolveTarget(req);
                if (target == null)
                    return Error("target_not_found", "Elemen target tidak ditemukan di snapshot AT-SPI; tidak ada teks yang ditulis.");
                if (!target.HasEditableTextInterface)
                    return Error("action_unavailable",
                        $"Elemen '{target.Name}' tidak mengekspos EditableText; set_value tidak tersedia untuknya.");
                bool? setOk = Client().SetTextContents(target.BusName, target.ObjectPath, req.Text);
                if (setOk != true)
                    return Error("action_failed", setOk == null
                        ? $"Elemen '{target.Name}' tidak mengonfirmasi teks: EditableText.SetTextContents tidak mengembalikan balasan boolean (balasan kosong/tidak valid); teks tidak ditulis."
                        : $"Elemen '{target.Name}' menolak teks: EditableText.SetTextContents mengembalikan false; teks tidak ditulis.");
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
            {
                AtSpiMapper.FillResolvedFacts(req, target);
                // Dialog-safe close context (daemon-filled, fail-closed):
                // AT-SPI carries no parent chain here, so only a dialog-role
                // element below the app root proves context; else null.
                var (isinDialog, isTop, cRole, cName) = AtSpiMapper.ContainerContextFor(target);
                req.ResolvedIsInDialog = isinDialog;
                req.ResolvedIsTopLevelWindow = isTop;
                req.ResolvedContainerRole = cRole;
                req.ResolvedContainerName = cName;
            }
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
        // No criteria at all: nothing to resolve. Without this guard the
        // matcher below accepts every element and returns the first
        // actionable one anywhere — an arbitrary click/write (same class of
        // bug as id-only targeting, which finding 11 closed).
        bool hasCriteria = !string.IsNullOrWhiteSpace(req.Name)
            || !string.IsNullOrWhiteSpace(req.Role)
            || !string.IsNullOrWhiteSpace(req.AutomationId);
        if (!hasCriteria) return null;
        // AT-SPI elements expose no AutomationId (AtSpiMapper.Map always
        // emits an empty one). A request that filters on AutomationId cannot
        // be verified on this platform: fail closed instead of silently
        // dropping that constraint and matching by name/role alone.
        if (!string.IsNullOrWhiteSpace(req.AutomationId)) return null;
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
        // View-only application filter (CLI --app): case-insensitive substring
        // on the application root name or bus name, same spirit as policy app
        // matching. Never used for gate identity (the policy gate reads the
        // real application name from the snapshot, never req.App).
        string? appFilter = string.IsNullOrWhiteSpace(req.App) ? null : req.App.Trim();
        var nodes = new List<UiNode>();
        var appNames = new List<string>();
        foreach (var app in apps)
        {
            var elements = client.SnapshotTree(app.BusName, app.ObjectPath,
                maxNodes: req.MaxNodes ?? 250, maxDepth: req.MaxDepth ?? 22);
            var rootName = elements.Count > 0 ? elements[0].Name : app.ObjectPath;
            var displayName = string.IsNullOrWhiteSpace(rootName) ? app.BusName : rootName;
            if (appFilter != null
                && displayName.IndexOf(appFilter, StringComparison.OrdinalIgnoreCase) < 0
                && app.BusName.IndexOf(appFilter, StringComparison.OrdinalIgnoreCase) < 0)
                continue;
            int nextId = nodes.Count + 1;
            foreach (var el in elements)
            {
                var node = AtSpiMapper.Map(el);
                if (node == null) continue;
                node.Id = nextId++;
                nodes.Add(node);
            }
            appNames.Add(displayName);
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
        // Fall back to the first advertised action that has a name (the list
        // index is the wire action index, empty entries are unnamed actions);
        // index 0 if none carry a name.
        int fallback = 0;
        while (fallback < target.ActionNames.Count && string.IsNullOrEmpty(target.ActionNames[fallback])) fallback++;
        if (fallback >= target.ActionNames.Count) fallback = 0;
        var fallbackName = target.ActionNames[fallback];
        return Client().DoAction(target.BusName, target.ObjectPath, fallback)
            ? (true, fallbackName)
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

    /// <summary>Agent-cancel of its OWN pending (shared with Windows):
    /// store-enforced ownership; never executes anything.</summary>
    private ImperiumResponse HandleCancelPending(ImperiumRequest req, DateTimeOffset now)
    {
        if (string.IsNullOrWhiteSpace(req.PendingId))
        {
            var active = _pending.Active(now);
            if (active == null)
                return new ImperiumResponse
                {
                    Ok = false,
                    Code = "pending_not_found",
                    Error = "No active confirmation pending to cancel."
                };
            if (!_pending.TryCancelOwn(active.Id, req.AgentId, now, out var rec, out var fail))
                return CancelPendingFailure(req, active, fail);
            return CancelPendingSuccess(rec!);
        }
        if (!_pending.TryCancelOwn(req.PendingId, req.AgentId, now, out var record, out var failure))
            return CancelPendingFailure(req, record, failure);
        return CancelPendingSuccess(record!);
    }

    private static ImperiumResponse CancelPendingSuccess(PendingConfirmation rec) => new()
    {
        Ok = true,
        Code = "cancelled",
        Message = $"Pending '{rec.Summary}' dibatalkan oleh pemiliknya (tidak pernah dieksekusi).",
        PendingId = rec.Id,
        PendingStatus = rec.StatusName,
        Data = new Dictionary<string, object?>
        {
            ["pending_id"] = rec.Id,
            ["pending_status"] = rec.StatusName,
            ["resolution_reason"] = rec.ResolutionReason,
            ["action_summary"] = rec.Summary,
            ["platform"] = "linux"
        }
    };

    private static ImperiumResponse CancelPendingFailure(ImperiumRequest req, PendingConfirmation? rec, string? failure)
    {
        string code = failure switch
        {
            "pending_not_found" => "pending_not_found",
            "not_owner" => "not_owner",
            _ => "not_pending"
        };
        string err = code switch
        {
            "pending_not_found" => $"Konfirmasi '{req.PendingId}' tidak ditemukan atau sudah kedaluwarsa.",
            "not_owner" => "Pending ini milik agent lain (agent_id tidak cocok); cancel ditolak.",
            _ => "Pending tidak lagi aktif; cancel ditolak, tidak ada yang dijalankan."
        };
        return new ImperiumResponse
        {
            Ok = false,
            Code = code,
            Error = err,
            PendingId = rec?.Id ?? req.PendingId,
            PendingStatus = rec?.StatusName,
            Data = new Dictionary<string, object?>
            {
                ["pending_id"] = rec?.Id ?? req.PendingId,
                ["pending_status"] = rec?.StatusName,
                ["platform"] = "linux"
            }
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
