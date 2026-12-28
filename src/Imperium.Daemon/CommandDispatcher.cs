using System.Diagnostics;
using System.Text.Json;
using Imperium.Core;

namespace Imperium.Daemon;

internal sealed partial class CommandDispatcher
{
    private readonly FastCapture _capture;
    private readonly UiaEngine _uia;
    private readonly WatchEngine _watch;
    private readonly OverlayEngine _overlay;
    private readonly PolicyGuard _policy;
    private readonly FastIntentRunner _intent;
    private readonly TargetWaiter _waiter;
    private readonly Action<string>? _onEvent;
    private readonly Action _onShutdown;
    private readonly SemaphoreSlim _actionLock = new(1, 1);
    private readonly PendingConfirmationStore _pending = new();

    // Test seams: Loop/GateAttack tests redirect telemetry to a temp file and
    // inject an in-memory local-model config, so test runs never touch the
    // user's live files under %LOCALAPPDATA%/Imperium. Production leaves both
    // null and uses the real defaults.
    internal string? TelemetryPathOverride { get; set; }
    internal LocalModelConfig? LocalModelConfigOverride { get; set; }

    // Commands that change UI/desktop state and must be blocked while stopped.
    private static readonly HashSet<string> StateChangingCommands = new(StringComparer.OrdinalIgnoreCase)
    {
        "launch", "focus", "close", "close_window", "window_state", "resize", "resize_window",
        "click", "double_click", "right_click", "move", "drag", "scroll",
        "key", "keys", "hotkey", "type", "paste", "set_value", "do", "batch", "run", "pick",
        "find", "wait_for", "expect", "attach_file", "search"
    };

    public CommandDispatcher(
        FastCapture capture,
        UiaEngine uia,
        WatchEngine watch,
        OverlayEngine overlay,
        PolicyGuard policy,
        Action<string>? onEvent,
        Action onShutdown)
    {
        _capture = capture;
        _uia = uia;
        _watch = watch;
        _overlay = overlay;
        _policy = policy;
        _intent = new FastIntentRunner(uia, capture, watch, overlay, policy);
        _waiter = new TargetWaiter(uia);
        _onEvent = onEvent;
        _onShutdown = onShutdown;
        // Physical approve/reject come only from the WH_MOUSE_LL hook
        // (OverlayEngine thread); the agent channel cannot express them.
        try { _overlay.SetConfirmCallbacks(OnPhysicalApprove, OnPhysicalReject); }
        catch { }
        // Island gestures are physical-hook only too: Ctrl+click toggles the
        // log panel; Stop/Resume buttons act directly (Resume never travels
        // the agent channel — RiskClassifier Blocks agent resume).
        try
        {
            _overlay.SetIslandCallbacks(
                onToggle: () => _overlay.ToggleIslandExpanded(),
                onStop: PhysicalIslandStop,
                onResume: PhysicalIslandResume);
        }
        catch { }
    }

    /// <summary>Store snapshot for Loop.Tests (physical paths are simulated
    /// there; the hook itself needs a real Windows session).</summary>
    internal PendingConfirmationStore PendingStore => _pending;

    /// <summary>Test seam: live UIA engine diagnostics (retained token count).</summary>
    internal UiaEngine UiaForTests => _uia;

    public async Task<ImperiumResponse> DispatchAsync(ImperiumRequest req, bool acquireLock = true)
    {
        var telem = new TelemetryEntry
        {
            Timestamp = DateTimeOffset.UtcNow,
            Command = (req.Command ?? string.Empty).Trim().ToLowerInvariant(),
            Gate = TelemetryPolicy.GateNone
        };
        var sw = Stopwatch.StartNew();
        var cmd = (req.Command ?? string.Empty).Trim().ToLowerInvariant();

        // Every exit reports exactly one telemetry line. Done wraps Finish
        // (existing elapsed/state/overlay behavior) and records stage
        // durations (resolve/gate) plus gate/ok/code. ExecuteMs is filled
        // at the lock-held ExecuteCore exit below. Telemetry is best-effort
        // and content-free (see TelemetryPolicy).
        ImperiumResponse Done(ImperiumResponse resp, bool wakeOverlay = true, string? gate = null, double? executeMs = null)
        {
            telem.Gate = gate ?? telem.Gate;
            if (executeMs.HasValue) telem.ExecuteMs = executeMs;
            telem.TotalMs = RoundMs(MsSince(sw));
            telem.Ok = resp.Ok;
            telem.Code = resp.Code;
            telem.Summary = TelemetryPolicy.SafeSummary(req, cmd);
            var finished = Finish(resp, sw, wakeOverlay);
            TelemetryLog.Append(telem, TelemetryPathOverride);
            // Dynamic Island: every finished action lands in the bounded ring
            // (≤50) with its gate verdict + duration. The description is the
            // content-free human form (never typed text / intents). Idle
            // release: the acting token is dropped here, so no action state
            // is retained between commands.
            try
            {
                _overlay.RecordAction(
                    IslandText.Describe(req),
                    ParseLevel(telem.Gate),
                    resp.Ok,
                    resp.Code,
                    telem.TotalMs ?? finished.ElapsedMs);
            }
            catch { }
            return finished;
        }

        // Kill-switch first: while stopped, state-changing commands report
        // 'stopped' regardless of risk (ExecuteCore re-checks for batch steps).
        // Resume is NOT one of those paths: 'resume'/'reset' are Blocked by
        // RiskClassifier below (agent cannot forge it); the physical user
        // resumes via the tray menu in OverlayEngine (direct PolicyGuard.Resume()).
        if (_policy.IsStopped && StateChangingCommands.Contains(cmd))
            return Done(Error("stopped", "Imperium is stopped by the kill-switch. Resume via the tray menu (physical user action); agents cannot resume."));

        // Oversized batches are refused BEFORE the risk/pending gate: an
        // over-limit request can never execute, so it must return
        // batch_too_large with zero input and no pending confirmation even
        // when require_confirmation=true (both legacy and find-first runners;
        // the per-runner checks remain as second lines).
        if ((cmd is "batch" or "run") && req.Steps is { Count: > 0 })
        {
            int batchCap = _policy.Policy.MaxBatchSteps;
            if (req.Steps.Count > batchCap)
                return Done(Error("batch_too_large", $"Batch exceeds max_batch_steps ({batchCap})."));
        }

        // Agent-initiated pending_execution (daemon-internal only): an
        // approved pending re-enters here with its stored request. Agents
        // can never reach this branch (their requests have no such field:
        // it is [JsonIgnore] in Core and never deserialized from the wire).
        if (req.PendingExecutionMarker == "imperium-daemon-approved")
        {
            var approvedStartMs = MsSince(sw);
            var result = ExecuteApprovedPending(req);
            return Done(result, gate: TelemetryPolicy.GateSafe,
                executeMs: RoundMs(MsSince(sw) - approvedStartMs));
        }

        // Reject malformed postconditions before asking to approve an action
        // that ExecuteCore could never run. This performs no input or UIA polling.
        if (req.Expect != null && cmd is "click" or "double_click" or "right_click"
            or "key" or "keys" or "hotkey" or "type" or "paste" or "set_value" or "search")
        {
            var invalid = ValidateExpect(req.Expect, ResolveWindow(req.Hwnd, req.App));
            if (invalid != null) return Done(invalid);
        }

        var now = DateTimeOffset.UtcNow;

        // Risk gate: every command passes here, including the lock-free
        // policy/shutdown paths below and 'do' (always Confirm past an
        // empty-text check; FastIntentRunner is only reached from
        // ExecuteCore, which is only reached past this gate; batch steps
        // are classified recursively by RiskClassifier AND re-gated per
        // step at execution time below — an initial-only classification
        // cannot see focus/target changes between steps).
        // Click/type targets are resolved from UIA first
        // (EnrichResolvedTargets) so an unresolvable by-id click or a
        // password field fails closed. No field of the request can approve
        // a Confirm verdict: Confirm actions are stored as pendings and
        // executed only after a physical WH_MOUSE_LL approve (daemon-side).
        // While a pending is active every other agent action is frozen
        // except stop and the pending_status query.
        var resolveStartMs = MsSince(sw);
        BindBatchScope(req);
        EnrichResolvedTargets(req, inheritedHwnd: null, inheritedFrameToken: null);
        telem.ResolveMs = RoundMs(MsSince(sw) - resolveStartMs);
        // No target means no execution, not a pending that freezes writes.
        // Coordinate clicks and focus-based paste aren't resolved this way.
        if (req.ResolvedTargetFound == false && cmd is "click" or "double_click" or "right_click" or "type" or "set_value")
            return Done(Error("target_not_found", "Target element or snapshot frame not found; no input delivered."));
        var gateStartMs = MsSince(sw);
        // Opt-in panel: policy RequireConfirmation=false (default)
        // downgrades Confirm to Safe (executes now, no pending/panel);
        // Block always stands. See ConfirmationGate in Core.
        var verdict = ConfirmationGate.Apply(RiskClassifier.Classify(req), _policy.Policy);
        telem.Gate = GateName(verdict.Level);
        telem.GateMs = RoundMs(MsSince(sw) - gateStartMs);

        if (cmd == "pending_status")
        {
            return Done(HandlePendingStatus(req, now));
        }

        // cancel_pending (own pending only, no physical approval — UX fix):
        // cancelling ABANDONS an action, never executes one. Ownership is
        // enforced in the store (TryCancelOwn): the pending_id must name
        // the ACTIVE pending and, when the pending recorded an
        // agent_id, the caller's agent_id must match. Approve stays
        // physical-only — there is no agent approve path here.
        if (cmd == "cancel_pending")
        {
            return Done(HandleCancelPending(req, now));
        }

        // Pending gate (pure store decision; stop/pending_status/
        // cancel_pending/read-only pass inside the store — writes freeze).
        // The approved-pending re-entry is exempt via the marker branch
        // above; EvaluateGate itself only ever sees agent requests here.
        var gate = _pending.EvaluateGate(cmd, verdict.Level, now);
        if (gate == PendingGateDecision.RejectBusy)
        {
            telem.Gate = TelemetryPolicy.GateBusy;
            var active = _pending.Active(now);
            return Done(new ImperiumResponse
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
            });
        }
        if (gate == PendingGateDecision.RejectFrozen)
        {
            var active = _pending.Active(now);
            return Done(new ImperiumResponse
            {
                Ok = false,
                Code = "pending_active",
                Error = $"Frozen: konfirmasi pending ({active?.Summary}) harus diselesaikan user dulu. " +
                        "Perintah baca-saja (snapshot/status/apps/pending_status) tetap jalan; tulis lain ditolak busy. " +
                        "Batalkan pending milik sendiri dengan cancel_pending, atau stop.",
                Message = active?.Summary,
                Data = new Dictionary<string, object?>
                {
                    ["pending_id"] = active?.Id,
                    ["pending_status"] = active?.StatusName
                }
            });
        }
        if (gate == PendingGateDecision.RejectBlocked)
        {
            return Done(BlockedResponse(verdict));
        }

        if (verdict.Level == RiskLevel.Block)
        {
            return Done(BlockedResponse(verdict));
        }
        if (verdict.Level == RiskLevel.Confirm)
        {
            // Store the request verbatim as a pending; never execute here.
            // The daemon executes it once after physical approval only.
            // B5: focus-dependent writes (untargeted type/key/paste) get the
            // focused element bound into the approval fingerprint below and
            // stamped for ExecuteCore's pre-input re-check.
            StampApprovalFocusIdentity(req);
            if (req.Fast == true)
                req.FastPlanHash = FastPlanHash.Compute(req, ResolveWindow(req.Hwnd, req.App));
            var (targetHwnd, fingerprint) = CaptureTargetIdentity(req, includeFocus: true);
            // Capture per-step baseline risk NOW (finding 5/9), bound to
            // step identities (finding 8): at approved execution the batch
            // gate allows steps at exactly their approved levels and halts
            // only steps whose live risk ESCALATED beyond them.
            var baselines = StampBatchBaselines(req);
            if (_pending.TryCreate(req, verdict.Summary, verdict.Reason, verdict.Level,
                    targetHwnd, fingerprint, now, out var created, out var blocking))
            {
                if (created != null)
                {
                    created.BatchStepBaselines = baselines;
                    if (req.Fast == true) created.Request.FastPlanHash = req.FastPlanHash;
                }
                var detail = RiskClassifier.BuildConfirmDetail(req, verdict.Summary);
                ShowPendingOverlay(created!, detail);
                return Done(new ImperiumResponse
                {
                    Ok = false,
                    Code = "confirmation_required",
                    Error = $"Confirmation required: {verdict.Summary}. {verdict.Reason} " +
                            "Aksi disimpan sebagai pending dan TIDAK dijalankan; menunggu Approve fisik user " +
                            "(klik mouse di overlay — klik overlay tidak tembus ke aplikasi di bawahnya). " +
                            (detail == verdict.Summary ? "" : $"Detail aksi: {detail}. ") +
                            "Query status dengan pending_id; approve hanya dari klik fisik di overlay.",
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
                        ["action_detail"] = detail,
                        ["requires"] = "physical_confirmation",
                        ["pending_id"] = created.Id,
                        ["pending_status"] = created.StatusName,
                        ["approve_not_before_utc"] = created.ApproveNotBeforeUtc.ToString("O"),
                        ["expires_at_utc"] = created.ExpiresAtUtc.ToString("O")
                    }
                });
            }
            // Lost the single-slot race (concurrent confirm): busy, nothing stored.
            telem.Gate = TelemetryPolicy.GateBusy;
            return Done(new ImperiumResponse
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
                    ["pending_id"] = blocking?.Id,
                    ["pending_status"] = blocking?.StatusName
                }
            });
        }

        // Fast lock-free commands (can interrupt running actions immediately!)
        if (cmd is "stop" or "kill" or "abort")
        {
            // Stop stays allowed while frozen: cancel a waiting pending too
            // (an Executing one observes the stop token inside ExecuteCore).
            if (_pending.CancelActive(DateTimeOffset.UtcNow, "stopped_by_stop_command"))
                _overlay.HideConfirmation();
            _policy.TriggerStop(req.Reason ?? "Stopped by command");
            _overlay.SetStatus("STOPPED", "Stopped by agent/user");
            _onEvent?.Invoke("stopped");
            return Done(new ImperiumResponse { Ok = true, Message = "Imperium stopped and all held inputs released." });
        }
        if (cmd is "resume" or "reset")
        {
            // Unreachable past the risk gate (RiskClassifier Blocks resume),
            // kept only as a fail-closed second line: the dispatcher cannot
            // distinguish a tray/CLI user from an agent on this channel, so
            // never resume from a request. Physical resume = tray menu
            // (OverlayEngine "Resume" menu item calls PolicyGuard.Resume() directly).
            return Done(Error("blocked", "Resume is user-only via the tray menu; agent resume requests are blocked."));
        }
        if (cmd is "status" or "health" or "ping")
        {
            var (cx, cy) = InputEngine.GetCursorPos();
            long workingSet = 0;
            long peakWorkingSet = 0;
            string? memWarning = null;
            string? peakMemWarning = null;
            try
            {
                using var proc = Process.GetCurrentProcess();
                workingSet = proc.WorkingSet64;
                peakWorkingSet = proc.PeakWorkingSet64;
                if (peakWorkingSet < workingSet) peakWorkingSet = workingSet;
                memWarning = DaemonMemoryBudget.Warning(workingSet);
                peakMemWarning = DaemonMemoryBudget.Warning(peakWorkingSet);
            }
            catch { }
            return Done(new ImperiumResponse
            {
                Ok = true,
                Message = _policy.StatusMessage,
                FrameId = _capture.CurrentFrameId,
                Policy = _policy.Policy,
                Data = new Dictionary<string, object?>
                {
                    ["version"] = ImperiumDefaults.Version,
                    ["pid"] = Environment.ProcessId,
                    ["cursor_x"] = cx,
                    ["cursor_y"] = cy,
                    ["virtual_screen"] = FastCapture.GetVirtualScreenBounds(),
                    // Hard budget: daemon+island working set ≤100 MB.
                    ["working_set_bytes"] = workingSet,
                    ["working_set_mb"] = Math.Round(DaemonMemoryBudget.ToMb(workingSet), 1),
                    ["peak_working_set_bytes"] = peakWorkingSet,
                    ["peak_working_set_mb"] = Math.Round(DaemonMemoryBudget.ToMb(peakWorkingSet), 1),
                    ["memory_limit_mb"] = DaemonMemoryBudget.LimitMb,
                    ["memory_over_limit"] = DaemonMemoryBudget.OverLimit(workingSet),
                    ["peak_memory_over_limit"] = DaemonMemoryBudget.OverLimit(peakWorkingSet),
                    ["memory_warning"] = memWarning,
                    ["peak_memory_warning"] = peakMemWarning,
                    ["island_log_entries"] = _overlay.LogSnapshot().Count
                }
            }, wakeOverlay: false);
        }
        if (cmd == "shutdown")
        {
            _ = Task.Run(() => { Thread.Sleep(120); _onShutdown(); });
            return Done(new ImperiumResponse { Ok = true, Message = "Imperium daemon shutting down." });
        }
        if (cmd == "overlay")
        {
            // Overlay must never become an agent command target while a
            // confirmation is showing (it would let the agent steer the very
            // surface the user must click). The freeze gate above already
            // rejects this before we get here; kept as a second line.
            if (_pending.Active(DateTimeOffset.UtcNow) != null
                && !PendingConfirmationStore.IsPendingStatusCommand(cmd))
                return Done(Error("pending_active", "Overlay tidak tersedia saat konfirmasi pending."));
            return Done(HandleOverlay(req), wakeOverlay: req.Mode is "point" or "caption" or "highlight" or "annotate",
                executeMs: RoundMs(MsSince(sw) - (telem.GateMs ?? 0) - (telem.ResolveMs ?? 0)));
        }
        if (cmd == "policy")
        {
            return Done(HandlePolicy(req), wakeOverlay: false,
                executeMs: RoundMs(MsSince(sw) - (telem.GateMs ?? 0) - (telem.ResolveMs ?? 0)));
        }
        if (cmd == "pick")
        {
            // Tier-1 local pick: resolve the element with the local model,
            // then dispatch an ordinary by-id click through THIS SAME
            // DispatchAsync — the click passes EnrichResolvedTargets +
            // RiskClassifier + pending/confirm overlay exactly like any
            // agent click. A dangerous label therefore still needs physical
            // confirmation; nothing here can execute a click directly.
            // Failures (model dead/timeout/invalid/out-of-snapshot) return
            // honestly WITHOUT dispatching any click — no guessed fallback.
            var pickResp = await HandlePickAsync(req).ConfigureAwait(false);
            if (!pickResp.Ok || pickResp.Data == null
                || !pickResp.Data.TryGetValue("local_pick_id", out var pidObj) || pidObj == null)
            {
                return Done(pickResp, wakeOverlay: false,
                    executeMs: RoundMs(MsSince(sw) - (telem.GateMs ?? 0) - (telem.ResolveMs ?? 0)));
            }
            var pickedId = Convert.ToInt32(pidObj);
            // Carry the snapshot binding onto the click so it survives into
            // the stored pending (if Confirm) and is re-verified against a
            // fresh snapshot immediately before the click executes.
            long? bindingHwnd = pickResp.Data.TryGetValue("local_binding_hwnd", out var bh) && bh != null
                ? Convert.ToInt64(bh) : null;
            string? bindingRole = pickResp.Data.TryGetValue("local_binding_role", out var br) ? br as string : null;
            string? bindingName = pickResp.Data.TryGetValue("local_binding_name", out var bn) ? bn as string : null;
            var clickReq = new ImperiumRequest
            {
                Command = "click",
                Hwnd = bindingHwnd ?? req.Hwnd,
                App = req.App,
                Id = pickedId,
                PickBindingHwnd = bindingHwnd,
                PickBindingId = pickedId,
                PickBindingRole = bindingRole,
                PickBindingName = bindingName,
                FrameToken = pickResp.FrameToken ?? req.FrameToken,
                Semantic = req.Semantic,
                Animate = req.Animate,
                SettleMs = req.SettleMs,
                IncludeImage = req.IncludeImage,
                ReturnDiff = req.ReturnDiff,
                ReturnTree = req.ReturnTree,
                OutPath = req.OutPath,
                Reason = "pick (local)"
            };
            var clickResp = await DispatchAsync(clickReq, acquireLock: acquireLock).ConfigureAwait(false);
            // Tag the outcome as coming from the local pick (island already
            // logged the inner click as "Clicking <label>"; the pick entry
            // below additionally records "Picking <label> (local)").
            clickResp.Data ??= new Dictionary<string, object?>();
            clickResp.Data["local_pick_id"] = pickedId;
            clickResp.Data["local_pick"] = true;
            if (pickResp.Data.TryGetValue("local_model", out var lm)) clickResp.Data["local_model"] = lm;
            return Done(clickResp, gate: telem.Gate,
                executeMs: RoundMs(MsSince(sw) - (telem.GateMs ?? 0) - (telem.ResolveMs ?? 0)));
        }

        if (acquireLock)
            await _actionLock.WaitAsync().ConfigureAwait(false);
        var executeStartMs = MsSince(sw);
        try
        {
            // Finding 2 (TOCTOU): the verdict above was computed BEFORE the
            // lock, on facts that can change while this request waits for
            // the lock (a concurrent action can move focus, swap windows,
            // rename elements). Re-enrich + RE-CLASSIFY inside the lock,
            // immediately before execution, and refuse when the fresh
            // verdict escalated beyond what was approved/allowed outside:
            // a Safe-at-gate action that is Confirm/Block now must NOT run
            // (fail-closed — re-submit it as a new request so the user
            // approves the fresh facts). Approved pendings carry the
            // internal marker and are exempt (the user approved them; the
            // batch per-step gate + target-fingerprint re-verification
            // guard those paths).
            if (req.PendingExecutionMarker != "imperium-daemon-approved")
            {
                var reVerdict = ReclassifyUnderLock(req, cmd);
                if (reVerdict != null)
                    return Done(new ImperiumResponse
                    {
                        Ok = false,
                        Code = reVerdict.Level == RiskLevel.Block ? "blocked" : "confirmation_required",
                        Error = $"Re-classification under lock escalated: {reVerdict.Summary}. {reVerdict.Reason} " +
                                "Fakta target/fokus berubah sejak klasifikasi awal (TOCTOU); aksi tidak dijalankan (fail-closed). " +
                                "Kirim ulang request sebagai request baru untuk konfirmasi user atas fakta terbaru.",
                        Message = reVerdict.Summary,
                        Data = new Dictionary<string, object?>
                        {
                            ["risk_level"] = reVerdict.Level.ToString().ToLowerInvariant(),
                            ["risk_reason"] = reVerdict.Reason,
                            ["action_summary"] = reVerdict.Summary,
                            ["reclassified_under_lock"] = true,
                            ["requires"] = reVerdict.Level == RiskLevel.Block ? "never_for_agent" : "physical_confirmation"
                        }
                    }, executeMs: RoundMs(MsSince(sw) - executeStartMs));
            }
            // Fast-sequence batch (Round 4, design-corrected): one batch call
            // whose steps compile selectors once and resolve each FRESH just
            // before dispatch (never pre-bound across steps), wait on state
            // predicates woken by UIA events / ~50 ms poll fallback, verify
            // canvas geometry+pixels before/after drags, bind approval to the
            // exact action list + window/rect/DPI hash, and report spans /
            // last-verified step / in-flight-unknown on failure. Same gate and
            // destination-proof checks as every other path (it calls the same
            // GateStepAtExecution + ExecuteCore).
            if ((cmd is "batch" or "run") && req.Fast == true && req.Steps is { Count: > 0 })
            {
                return Done(RunFastBatch(req),
                    executeMs: RoundMs(MsSince(sw) - executeStartMs));
            }
            // In-daemon batch fast path (recipes/next-task-batch.md): a
            // batch whose FIRST step is 'find' runs entirely under
            // RunDaemonBatch semantics and NEVER reaches the legacy
            // ExecuteCore batch loop (which would deliver input twice:
            // once per pass, opening duplicate composes). Intercept here,
            // still under the action lock and after reclassification.
            // Everything else (legacy batches, nested, approved pendings)
            // keeps its exact previous path.
            if ((cmd is "batch" or "run") && req.Steps is { Count: > 0 }
                && string.Equals((req.Steps[0].Command ?? "").Trim(), "find", StringComparison.OrdinalIgnoreCase))
            {
                return Done(RunDaemonBatch(req),
                    executeMs: RoundMs(MsSince(sw) - executeStartMs));
            }
            var resp = ExecuteCore(req, cmd);
            // (fast-path batch intercept lives BEFORE ExecuteCore above)
            // Feature 3 (opt-in --diff-after): after a successful action,
            // wait briefly for the UI to settle, take ONE fresh wide
            // snapshot, and hand back changed/appeared/gone lines instead
            // of forcing a separate snapshot round trip. The "before"
            // side is the acting request's own bound frame (FrameNodes),
            // so no cross-call state is kept. Best-effort: any failure
            // here leaves the action response untouched (never fails an
            // action that already succeeded). Read-only and pre-action
            // commands skip it; a frame token from another window skips
            // it too (a diff across windows would be noise).
            if (resp.Ok && (req.DiffAfter ?? false) && IsDiffAfterCommand(cmd))
            {
                try { AttachPostActionDiff(req, resp); } catch { }
            }
            return Done(resp, executeMs: RoundMs(MsSince(sw) - executeStartMs));
        }
        catch (OperationCanceledException)
        {
            return Done(new ImperiumResponse { Ok = false, Code = "cancelled", Error = "Action cancelled by kill-switch." },
                executeMs: RoundMs(MsSince(sw) - executeStartMs));
        }
        catch (Exception ex)
        {
            return Done(new ImperiumResponse { Ok = false, Code = "error", Error = ex.Message },
                executeMs: RoundMs(MsSince(sw) - executeStartMs));
        }
        finally
        {
            if (acquireLock) _actionLock.Release();
        }
    }

    // Test seam: the Loop suite compiles this file; a fake transport lets
    // pick tests run without a real llama-server. Null in production.
    internal ILocalModelTransport? PickTransportOverride { get; set; }

    /// <summary>Fresh-snapshot stale check for a Tier-1 picked click:
    /// re-snapshots the bound window (forced refresh) and requires the
    /// bound id to still carry the same sanitized role/name. Returns the
    /// stale_snapshot error response, or null when the binding still holds.</summary>
    private ImperiumResponse? VerifyPickBinding(ImperiumRequest req, long windowHwnd)
    {
        if (!req.PickBindingHwnd.HasValue || !req.PickBindingId.HasValue) return null;
        var binding = new PickPrompt.SnapshotBinding(
            req.PickBindingHwnd.Value, req.PickBindingId.Value,
            req.PickBindingRole ?? string.Empty, req.PickBindingName ?? string.Empty);
        UiaEngine.WindowCache fresh;
        try
        {
            (fresh, _, _) = _uia.Snapshot(windowHwnd, maxNodes: 250, maxDepth: 22, timeoutMs: 2500, forceRefresh: true);
        }
        catch (Exception ex)
        {
            return Error("stale_snapshot", $"Fresh snapshot failed before picked click ({ex.Message}); nothing clicked.");
        }
        var check = PickPrompt.VerifyBinding(binding, fresh.Hwnd, PickPrompt.ToCandidates(fresh.Nodes));
        return check.Ok ? null : Error(check.Code ?? "stale_snapshot", check.Error ?? "Stale pick snapshot; nothing clicked.");
    }

    private ImperiumResponse ExecuteCore(ImperiumRequest req, string cmd)
    {
        // Central kill-switch gate: while stopped, no state-changing command
        // runs (batch steps call ExecuteCore too). Read-only commands stay allowed.
        if (_policy.IsStopped && StateChangingCommands.Contains(cmd))
            return Error("stopped", "Imperium is stopped by the kill-switch. Resume via the tray menu (physical user action); agents cannot resume.");

        // Freeze gate (second line for batch steps, which reach ExecuteCore
        // directly and bypass DispatchAsync's gate). The daemon's own approved
        // pending execution is exempt (it carries the internal marker) — the
        // record is in Executing right now and must never freeze itself
        // (finding 9). Per-step re-gating at execution time happens in the
        // batch case; this gate only stops non-marker steps while a pending
        // is active.
        if (_pending.EvaluateGateForApprovedExecution(cmd, RiskLevel.Safe,
                req.PendingExecutionMarker == "imperium-daemon-approved", DateTimeOffset.UtcNow)
            == PendingGateDecision.RejectFrozen)
            return Error("pending_active", "Frozen: konfirmasi pending harus diselesaikan user dulu.");

        switch (cmd)
        {
            case "apps" or "windows" or "list_windows":
            {
                var wins = WindowManager.ListWindows();
                return new ImperiumResponse { Ok = true, Windows = wins, Message = $"Found {wins.Count} windows." };
            }

            case "launch":
            {
                if (string.IsNullOrWhiteSpace(req.App))
                    return Error("missing_app", "Specify 'app' to launch.");
                // Validate expect criteria before launching anything.
                if (req.Expect != null && !TargetWaiter.HasCriteria(req.Expect))
                    return Error("invalid_expect", "'expect' must specify at least one of name, role, automation_id, value_contains.");
                // Policy for the launched process image (QC Round 3): a clean
                // exe path/name maps to its process-name key. Shell verbs,
                // URIs and argument strings do NOT resolve to a process and
                // must not pass a supplied string through policy; they fail
                // closed as policy_blocked before anything starts.
                var launchKey = LaunchHandoff.ProcessKey(req.App);
                if (launchKey == null)
                    return Error("policy_blocked", "Launch target does not resolve to a process image name; refusing (fail-closed policy).");
                var launchCheck = _policy.CheckApp(launchKey, isTextOrKeyInput: true);
                if (!launchCheck.Allowed) return Error("policy_blocked", launchCheck.Reason!);
                var win = WindowManager.LaunchAndFind(req.App, req.Args, req.TimeoutMs ?? 8000);
                if (win == null)
                    return Error("launch_window_not_found", $"Launched '{req.App}' but no visible window appeared in time.");
                _overlay.SetTargetWindow(win.Bounds);
                _overlay.SetStatus("READY", $"Opened {win.Process}");
                var launched = new ImperiumResponse { Ok = true, Window = win, Message = $"Launched {win.Process} (hwnd={win.Hwnd})." };
                if (req.Expect == null) return launched;
                var launchCt = _policy.BeginAction("Expect after launch");
                try { return ApplyExpect(req, win, launchCt, launched); }
                finally { _policy.EndAction(); }
            }

            case "focus":
            {
                if (!IsWindowValid(req.Hwnd, req.App)) return Error("window_not_found", "Window not found.");
                var win = ResolveWindow(req.Hwnd, req.App);
                if (win == null) return Error("window_not_found", "Window not found.");
                var focusCheck = _policy.CheckApp(win.Process, isTextOrKeyInput: false);
                if (!focusCheck.Allowed) return Error("policy_blocked", focusCheck.Reason!);
                bool focused = WindowManager.FocusWindow(win.Hwnd);
                _overlay.SetTargetWindow(win.Bounds);
                return new ImperiumResponse { Ok = focused, Window = WindowManager.GetWindowInfo(win.Hwnd), Message = focused ? "Focused." : "Focus attempt sent." };
            }

            case "close" or "close_window":
            {
                var win = ResolveWindow(req.Hwnd, req.App);
                if (win == null) return Error("window_not_found", "Window not found.");
                // Policy on the window's real process (adversarial B6): a
                // BlockedApps/RequireApproval/ClickOnlyApps process must not be
                // closed (no close signal is posted).
                var closeCheck = _policy.CheckApp(win.Process, isTextOrKeyInput: false);
                if (!closeCheck.Allowed) return Error("policy_blocked", closeCheck.Reason!);
                bool ok = WindowManager.CloseWindow(win.Hwnd);
                _uia.Invalidate(win.Hwnd);
                _overlay.SetTargetWindow(null);
                return new ImperiumResponse { Ok = ok, Window = win, Message = ok ? "Close signal sent." : "Failed to close window." };
            }

            case "window_state":
            {
                if (!IsWindowValid(req.Hwnd, req.App)) return Error("window_not_found", "Window not found.");
                var win = ResolveWindow(req.Hwnd, req.App);
                if (win == null) return Error("window_not_found", "Window not found.");
                var stateCheck = _policy.CheckApp(win.Process, isTextOrKeyInput: false);
                if (!stateCheck.Allowed) return Error("policy_blocked", stateCheck.Reason!);
                bool ok = WindowManager.SetWindowState(win.Hwnd, req.State ?? "restore");
                Thread.Sleep(60);
                var updated = WindowManager.GetWindowInfo(win.Hwnd);
                _overlay.SetTargetWindow(updated?.Bounds);
                return new ImperiumResponse { Ok = ok, Window = updated };
            }

            case "resize" or "resize_window":
            {
                if (!IsWindowValid(req.Hwnd, req.App)) return Error("window_not_found", "Window not found.");
                var win = ResolveWindow(req.Hwnd, req.App);
                if (win == null) return Error("window_not_found", "Window not found.");
                var resizeCheck = _policy.CheckApp(win.Process, isTextOrKeyInput: false);
                if (!resizeCheck.Allowed) return Error("policy_blocked", resizeCheck.Reason!);
                if (!req.Width.HasValue || !req.Height.HasValue)
                    return Error("missing_size", "Specify width and height.");
                bool ok = WindowManager.ResizeClient(win.Hwnd, req.Width.Value, req.Height.Value);
                Thread.Sleep(60);
                var updated = WindowManager.GetWindowInfo(win.Hwnd);
                _overlay.SetTargetWindow(updated?.Bounds);
                return new ImperiumResponse { Ok = ok, Window = updated };
            }

            case "snapshot" or "observe":
            {
                var win = ResolveWindow(req.Hwnd, req.App);
                if (win == null) return Error("window_not_found", "No target window found.");
                _overlay.SetTargetWindow(win.Bounds);

                bool wantTree = req.ReturnTree ?? true;
                UiaEngine.WindowCache? cache = null;
                bool cached = false;
                // Compact/find modes (view flags; see Models.cs)
                // always snapshot: they replace the tree with filtered lines.
                bool compactMode = req.Compact ?? false;
                if (wantTree || compactMode)
                {
                    (cache, cached, _) = _uia.Snapshot(
                        win.Hwnd,
                        query: req.Query,
                        maxNodes: req.MaxNodes ?? 250,
                        maxDepth: req.MaxDepth ?? (!string.IsNullOrEmpty(req.Query) ? 24 : 22),
                        timeoutMs: req.TimeoutMs ?? 2500,
                        forceRefresh: req.ForceRefresh ?? false);
                    if (_policy.Policy.OverlayShowSom || (req.DrawSom ?? false))
                        _overlay.SetSomNodes(cache.Nodes);
                }

                ImagePayload? img = null;
                DiffInfo? diff = null;
                if ((req.IncludeImage ?? false) || (req.SaveImage ?? false) || !string.IsNullOrEmpty(req.OutPath))
                {
                    var region = req.Region ?? win.Bounds;
                    var frame = _capture.CaptureRegion(region, computeDiff: true);
                    diff = frame.Diff;
                    var somNodes = (req.DrawSom ?? false) ? cache?.Nodes : null;
                    var (_, meta) = FastCapture.EncodeFrame(
                        frame,
                        format: req.Format ?? "jpeg",
                        quality: req.Quality ?? _policy.Policy.DefaultJpegQuality,
                        maxWidth: req.MaxWidth ?? 1280,
                        somNodes: somNodes,
                        includeBase64: req.IncludeImage ?? false,
                        savePath: req.OutPath);
                    img = meta;
                }

                return new ImperiumResponse
                {
                    Ok = true,
                    Window = win,
                    FrameToken = cache?.FrameToken,
                    FrameId = img?.FrameId ?? _capture.CurrentFrameId,
                    // Compact mode: Tree stays null and Compact carries
                    // interactive+visible lines instead (find filtering
                    // applied here so CLI find and snapshot --compact share
                    // one path). FrameToken still binds ids for actions.
                    Tree = compactMode ? null : cache?.Nodes,
                    Compact = compactMode && cache != null
                        ? CompactView.FormatLines(
                            req.Role != null || req.Name != null || req.AutomationId != null
                                ? CompactView.InteractiveVisible(
                                    CompactView.Find(cache.Nodes, req.Role, req.Name, req.AutomationId))
                                : CompactView.InteractiveVisible(cache.Nodes))
                        : null,
                    NodeCount = cache?.Nodes.Count,
                    TreeCached = cached,
                    Image = img,
                    Diff = diff
                };
            }

            // ---- In-daemon batch vocabulary (steps of a batch request) ----
            // find: wide compact snapshot (same path as snapshot --compact
            // with role/name/aid filtering). Usable standalone AND as a
            // batch step; the batch runner binds its frame_token for the
            // steps that follow.
            case "find":
            {
                var fw = ResolveWindow(req.Hwnd, req.App);
                if (fw == null) return Error("window_not_found", "No target window found.");
                var (fcache, fcached, _) = _uia.Snapshot(
                    fw.Hwnd, query: req.Query,
                    maxNodes: req.MaxNodes ?? 3000,
                    maxDepth: req.MaxDepth ?? 24,
                    timeoutMs: req.TimeoutMs ?? 2500,
                    forceRefresh: req.ForceRefresh ?? true);
                var filtered = CompactView.Find(fcache.Nodes, req.Role, req.Name, req.AutomationId);
                return new ImperiumResponse
                {
                    Ok = true, Window = fw, FrameToken = fcache.FrameToken,
                    Tree = null,
                    Compact = CompactView.FormatLines(CompactView.InteractiveVisible(filtered)),
                    NodeCount = fcache.Nodes.Count, TreeCached = fcached
                };
            }

            // expect (standalone step): assert a condition on the current UI
            // via the same in-daemon waiter. Presence is proven on a fresh
            // snapshot; absence (gone) is never concluded from a truncated
            // one (TargetWaiter.IsConclusive).
            case "expect":
            {
                var ew = ResolveWindow(req.Hwnd, req.App);
                if (ew == null) return Error("window_not_found", "Window not found.");
                var cond = req.WaitFor ?? req.Expect;
                if (cond == null || !TargetWaiter.HasCriteria(cond))
                    return Error("invalid_expect", "expect step needs 'wait_for' (or 'expect') with name/role/automation_id/value_contains.");
                var ect = _policy.BeginAction("Expect check");
                try
                {
                    bool ok = TargetWaiter.IsConclusivePrefixCheck(_uia, ew.Hwnd, cond)
                        && _waiter.WaitForExpectWide(ew.Hwnd, cond, cond.TimeoutMs ?? 0, ect);
                    var (ecache, _, _) = _uia.Snapshot(ew.Hwnd, maxNodes: 3000, maxDepth: 24, timeoutMs: 2500, forceRefresh: true);
                    return new ImperiumResponse
                    {
                        Ok = ok,
                        Code = ok ? null : "expect_failed",
                        Error = ok ? null : "Expect condition never held (see step timeout).",
                        Window = ew,
                        FrameToken = ecache.FrameToken,
                        NodeCount = ecache.Nodes.Count,
                        Data = new Dictionary<string, object?> { ["expect_matched"] = ok }
                    };
                }
                finally { _policy.EndAction(); }
            }

            // wait_for: in-daemon poll until the condition holds (replaces
            // outer LLM polling of Message sent etc.). Same waiter as
            // expect; the step timeout defaults to 15000 ms.
            case "wait_for":
            {
                var ww = ResolveWindow(req.Hwnd, req.App);
                if (ww == null) return Error("window_not_found", "Window not found.");
                var cond = req.WaitFor ?? req.Expect;
                if (cond == null || !TargetWaiter.HasCriteria(cond))
                    return Error("invalid_expect", "wait_for step needs 'wait_for' with name/role/automation_id/value_contains.");
                int timeoutMs = TargetWaiter.ClampWaitTargetMs(cond.TimeoutMs ?? req.TimeoutMs ?? 15000);
                var wct = _policy.BeginAction("Waiting for condition");
                try
                {
                    bool ok = _waiter.WaitForExpectWide(ww.Hwnd, cond, timeoutMs, wct);
                    var (wcache, _, _) = _uia.Snapshot(ww.Hwnd, maxNodes: 3000, maxDepth: 24, timeoutMs: 2500, forceRefresh: true);
                    return new ImperiumResponse
                    {
                        Ok = ok,
                        Code = ok ? null : "expect_failed",
                        Error = ok ? null : $"Condition never held within {timeoutMs} ms.",
                        Window = ww,
                        FrameToken = wcache.FrameToken,
                        NodeCount = wcache.Nodes.Count,
                        Data = new Dictionary<string, object?> { ["expect_matched"] = ok }
                    };
                }
                finally { _policy.EndAction(); }
            }

            case "screenshot" or "capture":
            {
                var win = req.Hwnd.HasValue || !string.IsNullOrEmpty(req.App) ? ResolveWindow(req.Hwnd, req.App) : null;
                var region = req.Region ?? win?.Bounds ?? FastCapture.GetVirtualScreenBounds();
                if (win != null) _overlay.SetTargetWindow(win.Bounds);

                List<UiNode>? somNodes = null;
                if ((req.DrawSom ?? false) && win != null)
                {
                    var (c, _, _) = _uia.Snapshot(win.Hwnd, maxNodes: req.MaxNodes ?? 180, forceRefresh: req.ForceRefresh ?? false);
                    somNodes = c.Nodes;
                }

                var frame = _capture.CaptureRegion(region, computeDiff: true);
                var (_, meta) = FastCapture.EncodeFrame(
                    frame,
                    format: req.Format ?? "jpeg",
                    quality: req.Quality ?? _policy.Policy.DefaultJpegQuality,
                    maxWidth: req.MaxWidth ?? 1280,
                    somNodes: somNodes,
                    includeBase64: req.IncludeImage ?? string.IsNullOrEmpty(req.OutPath),
                    savePath: req.OutPath);

                return new ImperiumResponse
                {
                    Ok = true,
                    Window = win,
                    FrameId = frame.FrameId,
                    Image = meta,
                    Diff = frame.Diff
                };
            }

            case "diff":
            {
                var win = req.Hwnd.HasValue || !string.IsNullOrEmpty(req.App) ? ResolveWindow(req.Hwnd, req.App) : null;
                var region = req.Region ?? win?.Bounds ?? FastCapture.GetVirtualScreenBounds();
                var diff = _capture.QuickDiff(region);
                return new ImperiumResponse { Ok = true, Changed = diff.Changed, Diff = diff, FrameId = diff.FrameId };
            }

            case "ocr":
            {
                var win = req.Hwnd.HasValue || !string.IsNullOrEmpty(req.App) ? ResolveWindow(req.Hwnd, req.App) : null;
                var region = req.Region ?? win?.Bounds ?? FastCapture.GetVirtualScreenBounds();
                var frame = _capture.CaptureRegion(region, computeDiff: false);
                var tmp = Path.Combine(Path.GetTempPath(), $"imperium-ocr-{Guid.NewGuid():N}.png");
                try
                {
                    FastCapture.EncodeFrame(frame, format: "png", includeBase64: false, savePath: tmp);
                    var (text, lines) = LocalOcr.RecognizeFile(tmp, frame.OriginX, frame.OriginY);
                    return new ImperiumResponse { Ok = true, OcrText = text, OcrLines = lines, Window = win };
                }
                finally
                {
                    try { File.Delete(tmp); } catch { }
                }
            }

            case "click":
            case "double_click":
            case "right_click":
            {
                var win = req.Hwnd.HasValue || !string.IsNullOrEmpty(req.App) ? ResolveWindow(req.Hwnd, req.App) : null;
                // Expect validation runs BEFORE the policy check: an
                // unresolvable expect window is expect_window_not_found,
                // not policy_blocked (policy judges a null process as
                // unknown and would mask the real expect error).
                var expectWindow = win ?? ResolveWindow(req.Hwnd, req.App);
                var expectError = ExpectPrecheckError(req, expectWindow);
                if (expectError != null) return expectError;
                // Policy is judged on the REAL target process (window /
                // element / point), never a "desktop" placeholder: omitting
                // hwnd/app must not dodge BlockedApps (finding 10).
                var check = _policy.CheckApp(TargetProcessName(req, win), isTextOrKeyInput: false);
                if (!check.Allowed) return Error("policy_blocked", check.Reason!);

                var ct = _policy.BeginAction(req.Reason ?? cmd);
                try
                {
                    int clicks = req.Double == true || cmd == "double_click" ? 2 : (req.Clicks ?? 1);
                    string button = cmd == "right_click" ? "right" : (req.Button ?? "left");
                    int tx, ty;
                    UiNode? targetNode = null;
                    UiaEngine.CachedEntry? clickEntry = null;

                    if (req.X.HasValue && req.Y.HasValue)
                    {
                        // Policy at the CLICK POINT (finding 5): a coordinate
                        // click's real target is whatever window is under
                        // the pixel, so an agent-declared app/hwnd must not
                        // dodge BlockedApps. Unknown process at the point
                        // fails closed via CheckApp(null).
                        var pointCheck = _policy.CheckApp(TargetProcessNameAtPoint(req.X.Value, req.Y.Value), isTextOrKeyInput: false);
                        if (!pointCheck.Allowed) return Error("policy_blocked", pointCheck.Reason!);
                        tx = req.X.Value;
                        ty = req.Y.Value;
                    }
                    else
                    {
                        if (win == null) return Error("window_not_found", "Specify hwnd/app or x,y coordinates.");
                        UiaEngine.CachedEntry? entry;
                        int waitTargetMs = TargetWaiter.ClampWaitTargetMs(req.WaitTargetMs);
                        if (waitTargetMs > 0 && !req.Id.HasValue && TargetedByNameRoleAutomationId(req))
                        {
                            // Poll locally, then act on the exact matched node:
                            // no second, looser lookup after waiting.
                            var (outcome, waited) = _waiter.WaitForTarget(win.Hwnd, req.Name, req.Role, req.AutomationId, waitTargetMs, ct);
                            if (outcome == TargetWaiter.WaitOutcome.Ambiguous)
                                return Error("ambiguous_target", "More than one actionable element matches the wait target; refusing to click.");
                            if (outcome != TargetWaiter.WaitOutcome.Found || waited == null)
                                return Error("target_not_found", $"Target element did not become actionable within {waitTargetMs} ms.");
                            // Execution-time re-gate (DS-3 exception path):
                            // the waited element's OWN UIA label must prove
                            // safety before it is clicked — the classification
                            // shortcut for wait_target_ms only applies when
                            // the element was not yet resolvable.
                            var waitedVerify = VerifyWaitedElementSafe(waited, "click", win.Hwnd);
                            if (waitedVerify != null) return waitedVerify;
                            entry = waited;
                        }
                        else
                        {
                            entry = _uia.Resolve(win.Hwnd, req.Id, req.Name, req.Role, req.AutomationId, req.FrameToken);
                            if (entry == null) return Error("target_not_found", "UI element not found in cache or window.");
                        }
                        targetNode = entry.Node;
                        clickEntry = entry;
                        ct.ThrowIfCancellationRequested();
                        // Policy on the resolved ELEMENT's own process
                        // (finding 5): an agent-supplied hwnd/app that does
                        // not match the element under the click must not
                        // dodge BlockedApps — the element's process decides.
                        var elementCheck = _policy.CheckApp(GetElementProcessName(entry), isTextOrKeyInput: false);
                        if (!elementCheck.Allowed) return Error("policy_blocked", elementCheck.Reason!);

                        // Tier-1 pick binding: a model-picked click may only
                        // run while a FRESH snapshot still shows the bound id
                        // with the same role/name in the same window. Any
                        // drift (element reused for a different label, window
                        // swapped) fails stale_snapshot — nothing is clicked
                        // and no semantic invoke happens either.
                        if (req.PickBindingHwnd.HasValue && req.PickBindingId.HasValue)
                        {
                            var stale = VerifyPickBinding(req, win.Hwnd);
                            if (stale != null) return stale;
                        }

                        if (req.Semantic == true && clicks == 1 && button == "left")
                        {
                            bool invoked = UiaEngine.TryInvoke(entry.Element);
                            if (invoked)
                            {
                                _overlay.MoveGhostCursor(targetNode.Bounds.CenterX, targetNode.Bounds.CenterY, ripple: true, rippleColor: "#34D399");
                                _overlay.SetStatus("READY", $"Invoked {targetNode.Name}");
                                _uia.Invalidate(win.Hwnd);
                                return ApplyExpect(req, expectWindow, ct, PostActionResponse(win, req, $"Semantically invoked [{targetNode.Id}] {targetNode.Name}"));
                            }
                        }
                        tx = targetNode.Bounds.CenterX;
                        ty = targetNode.Bounds.CenterY;
                    }

                    ct.ThrowIfCancellationRequested();
                    if (win != null) WindowManager.FocusWindow(win.Hwnd);
                    _overlay.SetStatus("ACTING", $"Click ({tx},{ty})");
                    _overlay.MoveGhostCursor(tx, ty, ripple: true);
                    InputEngine.Click(tx, ty, button, clicks, animate: req.Animate ?? false);
                    if (win != null) _uia.Invalidate(win.Hwnd);
                    // Clicking an input control moves keyboard focus to it
                    // asynchronously. Wait (bounded) for the focus move to
                    // land before the next batch step's per-step re-gate reads
                    // focus, so an untargeted write cannot race the click and
                    // land in the wrong (e.g. password) field (adversarial B7).
                    if (clickEntry != null && button == "left" && clicks == 1
                        && IsInputRole(clickEntry.Node.Role))
                        WaitForFocusOnElement(clickEntry.Element, 300);
                    if (req.SettleMs is > 0) Thread.Sleep(Math.Min(req.SettleMs.Value, 3000));
                    _overlay.SetStatus("READY", targetNode != null ? $"Clicked [{targetNode.Id}] {targetNode.Name}" : $"Clicked ({tx},{ty})");
                    return ApplyExpect(req, expectWindow, ct, PostActionResponse(win, req, $"Clicked ({tx},{ty})"));
                }
                finally { _policy.EndAction(); }
            }

            case "move":
            {
                if (!req.X.HasValue || !req.Y.HasValue) return Error("missing_coords", "Specify x and y.");
                var check = _policy.CheckApp(TargetProcessNameAtPoint(req.X.Value, req.Y.Value), isTextOrKeyInput: false);
                if (!check.Allowed) return Error("policy_blocked", check.Reason!);
                _overlay.MoveGhostCursor(req.X.Value, req.Y.Value, ripple: false);
                InputEngine.Move(req.X.Value, req.Y.Value, animate: req.Animate ?? false);
                return new ImperiumResponse { Ok = true, Message = $"Moved to ({req.X},{req.Y})." };
            }

            case "drag":
            {
                var check = _policy.CheckApp(TargetProcessName(req, null), isTextOrKeyInput: false);
                if (!check.Allowed) return Error("policy_blocked", check.Reason!);
                var pts = new List<(int X, int Y)>();
                if (req.Points != null && req.Points.Count >= 2)
                {
                    foreach (var p in req.Points)
                        if (p.Length >= 2) pts.Add((p[0], p[1]));
                }
                else if (req.X.HasValue && req.Y.HasValue && req.ToX.HasValue && req.ToY.HasValue)
                {
                    pts.Add((req.X.Value, req.Y.Value));
                    pts.Add((req.ToX.Value, req.ToY.Value));
                }
                else
                {
                    return Error("missing_points", "Specify points[] or x,y,to_x,to_y.");
                }

                var ct = _policy.BeginAction("Dragging");
                try
                {
                    _overlay.SetStatus("ACTING", $"Drag ({pts.Count} pts)");
                    _overlay.MoveGhostCursor(pts[0].X, pts[0].Y, ripple: true);
                    InputEngine.Drag(pts, stepDelayMs: req.IntervalMs ?? 4, ct: ct);
                    _overlay.MoveGhostCursor(pts[^1].X, pts[^1].Y, ripple: true);
                    _overlay.SetStatus("READY", "Drag done");
                    return PostActionResponse(req.Hwnd.HasValue ? WindowManager.GetWindowInfo(req.Hwnd.Value) : null, req, $"Dragged {pts.Count} points.");
                }
                finally { _policy.EndAction(); }
            }

            case "scroll":
            {
                // Policy judged on the process AT THE SCROLL POINT (finding
                // 5): the wheel lands on whatever window is under (tx,ty),
                // so that window's process — never a declared hwnd/app and
                // never the focused window — decides BlockedApps. Unknown
                // process at the point fails closed via CheckApp(null).
                var (cx, cy) = InputEngine.GetCursorPos();
                int tx = req.X ?? cx;
                int ty = req.Y ?? cy;
                var check = _policy.CheckApp(TargetProcessNameAtPoint(tx, ty), isTextOrKeyInput: false);
                if (!check.Allowed) return Error("policy_blocked", check.Reason!);
                _overlay.MoveGhostCursor(tx, ty);
                InputEngine.Scroll(tx, ty, req.Delta ?? -3, req.DeltaX ?? 0);
                return new ImperiumResponse { Ok = true, Message = $"Scrolled at ({tx},{ty})." };
            }

            case "key" or "keys" or "hotkey":
            {
                var win = req.Hwnd.HasValue || !string.IsNullOrEmpty(req.App) ? ResolveWindow(req.Hwnd, req.App) : null;
                var expectWindow = win ?? ResolveWindow(req.Hwnd, req.App);
                var expectError = ExpectPrecheckError(req, expectWindow);
                if (expectError != null) return expectError;
                var check = _policy.CheckApp(TargetProcessName(req, win), isTextOrKeyInput: true);
                if (!check.Allowed) return Error("policy_blocked", check.Reason!);
                if (string.IsNullOrWhiteSpace(req.Keys)) return Error("missing_keys", "Specify 'keys'.");

                var ct = _policy.BeginAction($"Key {req.Keys}");
                try
                {
                    if (req.InternalFocusVerified)
                    {
                        // Internal search-submit handoff: DO NOT refocus the
                        // window here — that could move focus after the bound
                        // element was verified. Re-verify the exact expected
                        // runtime id and foreground window, then send keys.
                        bool ok = false;
                        try
                        {
                            var f = UiaEngine.FocusedElement();
                            ok = win != null && f != null
                                && NativeMethods.GetForegroundWindow().ToInt64() == win.Hwnd
                                && !string.IsNullOrEmpty(req.InternalExpectedFocusRuntimeId)
                                && UiaEngine.RuntimeIdOf(f) == req.InternalExpectedFocusRuntimeId;
                        }
                        catch { ok = false; }
                        if (!ok)
                            return Error("target_not_focused",
                                "Focus or foreground changed before keys were sent; nothing was sent.");
                    }
                    else
                    {
                        if (win != null) WindowManager.FocusWindow(win.Hwnd);
                        var approvalFocus = VerifyApprovalFocusUnchanged(req);
                        if (approvalFocus != null) return approvalFocus;
                    }
                    _overlay.SetStatus("ACTING", $"Key: {req.Keys}");
                    InputEngine.SendKeysChord(req.Keys, ct);
                    if (win != null) _uia.Invalidate(win.Hwnd);
                    if (req.SettleMs is > 0) Thread.Sleep(Math.Min(req.SettleMs.Value, 3000));
                    _overlay.SetStatus("READY", $"Sent {req.Keys}");
                    return ApplyExpect(req, expectWindow, ct, PostActionResponse(win, req, $"Sent keys: {req.Keys}"));
                }
                finally { _policy.EndAction(); }
            }

            case "type":
            {
                var win = req.Hwnd.HasValue || !string.IsNullOrEmpty(req.App) ? ResolveWindow(req.Hwnd, req.App) : null;
                var expectWindow = win ?? ResolveWindow(req.Hwnd, req.App);
                var expectError = ExpectPrecheckError(req, expectWindow);
                if (expectError != null) return expectError;
                var check = _policy.CheckApp(TargetProcessName(req, win), isTextOrKeyInput: true);
                if (!check.Allowed) return Error("policy_blocked", check.Reason!);
                if (req.Text == null) return Error("missing_text", "Specify 'text'.");

                var ct = _policy.BeginAction("Typing");
                try
                {
                    if (win != null) WindowManager.FocusWindow(win.Hwnd);
                    // B5: an approved untargeted write is bound to the focused
                    // element that existed when the pending was created. If
                    // focus moved while the panel waited (adjacent app, tray,
                    // another element), refuse instead of typing into it.
                    var approvalFocus = VerifyApprovalFocusUnchanged(req);
                    if (approvalFocus != null) return approvalFocus;
                    bool targeted = req.Id.HasValue || TargetedByNameRoleAutomationId(req);
                    if (targeted)
                    {
                        // A specified target that cannot be found must fail
                        // without typing into whatever happens to have focus.
                        UiaEngine.CachedEntry? entry;
                        int waitTargetMs = TargetWaiter.ClampWaitTargetMs(req.WaitTargetMs);
                        if (waitTargetMs > 0 && !req.Id.HasValue && TargetedByNameRoleAutomationId(req))
                        {
                            if (win == null) return Error("target_not_found", "Target window not found.");
                            var (outcome, waited) = _waiter.WaitForTarget(win.Hwnd, req.Name, req.Role, req.AutomationId, waitTargetMs, ct);
                            if (outcome == TargetWaiter.WaitOutcome.Ambiguous)
                                return Error("ambiguous_target", "More than one actionable element matches the wait target; refusing to type.");
                            if (outcome != TargetWaiter.WaitOutcome.Found || waited == null)
                                return Error("target_not_found", $"Target element did not become actionable within {waitTargetMs} ms; nothing typed.");
                            // Execution-time re-gate: the waited element must
                            // be a verified non-password input before typing.
                            var waitedVerify = VerifyWaitedElementSafe(waited, "type");
                            if (waitedVerify != null) return waitedVerify;
                            entry = waited;
                        }
                        else
                        {
                            entry = win != null
                                ? _uia.Resolve(win.Hwnd, req.Id, req.Name, req.Role, req.AutomationId, req.FrameToken)
                                : null;
                            if (entry == null)
                                return Error("target_not_found", "Target element not found; nothing typed.");
                        }
                        _overlay.MoveGhostCursor(entry.Node.Bounds.CenterX, entry.Node.Bounds.CenterY, ripple: true);
                        InputEngine.Click(entry.Node.Bounds.CenterX, entry.Node.Bounds.CenterY);
                        // Click-to-focus happens asynchronously: wait for the
                        // clicked input to actually hold focus (runtime-id
                        // identity) before typing; fail closed on timeout.
                        // Web content in a just-activated browser tab can
                        // consume the first activation click; no text has been
                        // typed yet, so retry the SAME bound element's click
                        // once and re-prove focus before failing closed.
                        if (entry.Node.Focusable && IsInputRole(entry.Node.Role))
                        {
                            bool inputFocused = WaitForFocusOnElement(entry.Element, 300);
                            if (!inputFocused)
                            {
                                ct.ThrowIfCancellationRequested();
                                InputEngine.Click(entry.Node.Bounds.CenterX, entry.Node.Bounds.CenterY);
                                inputFocused = WaitForFocusOnElement(entry.Element, 500);
                            }
                            if (!inputFocused)
                                return Error("target_not_focused",
                                    $"Target field '{entry.Node.Name}' did not take keyboard focus; nothing typed.");
                        }
                    }
                    else
                    {
                        // Untargeted text lands in the focused element. Wait
                        // for any click-queued focus change to settle, then
                        // re-gate the ACTUAL focused element immediately
                        // before typing (adversarial B7: batch per-step gate
                        // could race the previous click's focus change).
                        var focusRefusal = RecheckFocusedWriteSafe(req, "type");
                        if (focusRefusal != null) return focusRefusal;
                    }
                    ct.ThrowIfCancellationRequested();
                    _overlay.SetStatus("ACTING", $"Typing ({req.Text.Length} chars)");
                    // Kill-switch token: a stop mid-typing halts between
                    // chunks instead of finishing the burst (finding 11).
                    InputEngine.TypeUnicode(req.Text, ct);
                    if (win != null) _uia.Invalidate(win.Hwnd);
                    if (req.SettleMs is > 0) Thread.Sleep(Math.Min(req.SettleMs.Value, 3000));
                    _overlay.SetStatus("READY", $"Typed {req.Text.Length} chars");
                    return ApplyExpect(req, expectWindow, ct, PostActionResponse(win, req, $"Typed {req.Text.Length} chars."));
                }
                finally { _policy.EndAction(); }
            }

            case "paste":
            {
                var win = req.Hwnd.HasValue || !string.IsNullOrEmpty(req.App) ? ResolveWindow(req.Hwnd, req.App) : null;
                var expectWindow = win ?? ResolveWindow(req.Hwnd, req.App);
                var expectError = ExpectPrecheckError(req, expectWindow);
                if (expectError != null) return expectError;
                var check = _policy.CheckApp(TargetProcessName(req, win), isTextOrKeyInput: true);
                if (!check.Allowed) return Error("policy_blocked", check.Reason!);
                if (req.Text == null) return Error("missing_text", "Specify 'text'.");
                var ct = _policy.BeginAction("Pasting");
                try
                {
                    ct.ThrowIfCancellationRequested();
                    if (win != null) WindowManager.FocusWindow(win.Hwnd);
                    var approvalFocus = VerifyApprovalFocusUnchanged(req);
                    if (approvalFocus != null) return approvalFocus;
                    // Paste always writes to the focused element: settle any
                    // click-queued focus change and re-gate the actual focused
                    // control before pasting (same race as untargeted type).
                    var focusRefusal = RecheckFocusedWriteSafe(req, "paste");
                    if (focusRefusal != null) return focusRefusal;
                    bool usedClipboard = InputEngine.PasteClipboard(req.Text, req.SettleMs ?? 140, ct);
                    if (win != null) _uia.Invalidate(win.Hwnd);
                    _overlay.SetStatus("READY", $"Pasted {req.Text.Length} chars");
                    return ApplyExpect(req, expectWindow, ct, PostActionResponse(win, req, usedClipboard ? $"Pasted {req.Text.Length} chars." : $"Clipboard busy; typed {req.Text.Length} chars via Unicode."));
                }
                finally { _policy.EndAction(); }
            }

            case "set_value":
            {
                var win = ResolveWindow(req.Hwnd, req.App);
                if (win == null) return Error("window_not_found", "Window not found.");
                var check = _policy.CheckApp(win.Process, isTextOrKeyInput: true);
                if (!check.Allowed) return Error("policy_blocked", check.Reason!);
                if (req.Text == null) return Error("missing_text", "Specify 'text'.");
                var expectError = ExpectPrecheckError(req, win);
                if (expectError != null) return expectError;

                var ct = _policy.BeginAction("Set value");
                try
                {
                    UiaEngine.CachedEntry? entry;
                    int waitTargetMs = TargetWaiter.ClampWaitTargetMs(req.WaitTargetMs);
                    if (waitTargetMs > 0 && !req.Id.HasValue && TargetedByNameRoleAutomationId(req))
                    {
                        var (outcome, waited) = _waiter.WaitForTarget(win.Hwnd, req.Name, req.Role, req.AutomationId, waitTargetMs, ct);
                        if (outcome == TargetWaiter.WaitOutcome.Ambiguous)
                            return Error("ambiguous_target", "More than one actionable element matches the wait target; refusing to set a value.");
                        if (outcome != TargetWaiter.WaitOutcome.Found || waited == null)
                            return Error("target_not_found", $"Target element did not become actionable within {waitTargetMs} ms.");
                        // Execution-time re-gate: verified non-password input.
                        var waitedVerify = VerifyWaitedElementSafe(waited, "set_value");
                        if (waitedVerify != null) return waitedVerify;
                        entry = waited;
                    }
                    else
                    {
                        entry = _uia.Resolve(win.Hwnd, req.Id, req.Name, req.Role, req.AutomationId, req.FrameToken);
                        if (entry == null) return Error("target_not_found", "Target element not found.");
                    }

                    ct.ThrowIfCancellationRequested();
                    bool ok = UiaEngine.TrySetValue(entry.Element, req.Text);
                    if (!ok)
                    {
                        WindowManager.FocusWindow(win.Hwnd);
                        InputEngine.Click(entry.Node.Bounds.CenterX, entry.Node.Bounds.CenterY);
                        InputEngine.SendKeysChord("ctrl+a");
                        InputEngine.TypeUnicode(req.Text, ct);
                        ok = true;
                    }
                    _overlay.MoveGhostCursor(entry.Node.Bounds.CenterX, entry.Node.Bounds.CenterY, ripple: true, rippleColor: "#34D399");
                    _uia.Invalidate(win.Hwnd);
                    _overlay.SetStatus("READY", $"Set value on [{entry.Node.Id}]");
                    return ApplyExpect(req, win, ct, PostActionResponse(win, req, $"Set value on [{entry.Node.Id}] {entry.Node.Name}."));
                }
                finally { _policy.EndAction(); }
            }

            case "wait_change":
            {
                var win = req.Hwnd.HasValue || !string.IsNullOrEmpty(req.App) ? ResolveWindow(req.Hwnd, req.App) : null;
                var region = req.Region ?? win?.Bounds ?? FastCapture.GetVirtualScreenBounds();
                var ct = _policy.BeginAction("Waiting for screen change");
                try
                {
                    var (changed, timedOut, diff) = _watch.WaitChange(region, req.MinChangeRatio ?? 0.005, req.TimeoutMs ?? 10000, req.IntervalMs ?? 20, ct);
                    return new ImperiumResponse { Ok = true, Changed = changed, TimedOut = timedOut, Diff = diff, Window = win };
                }
                finally { _policy.EndAction(); }
            }

            case "wait_stable":
            {
                var win = req.Hwnd.HasValue || !string.IsNullOrEmpty(req.App) ? ResolveWindow(req.Hwnd, req.App) : null;
                var region = req.Region ?? win?.Bounds ?? FastCapture.GetVirtualScreenBounds();
                var ct = _policy.BeginAction("Waiting for UI settle");
                try
                {
                    var (stable, timedOut, diff) = _watch.WaitStable(region, req.SettleMs ?? 300, req.TimeoutMs ?? 10000, req.IntervalMs ?? 25, ct: ct);
                    return new ImperiumResponse { Ok = true, Changed = !stable, TimedOut = timedOut, Diff = diff, Window = win };
                }
                finally { _policy.EndAction(); }
            }

            case "wait_pixel":
            {
                if (!req.X.HasValue || !req.Y.HasValue || string.IsNullOrEmpty(req.Color))
                    return Error("missing_args", "Specify x, y, and color hex.");
                var ct = _policy.BeginAction("Waiting for pixel");
                try
                {
                    var (matched, timedOut, actual) = _watch.WaitPixel(req.X.Value, req.Y.Value, req.Color, req.ColorTolerance ?? 18, req.TimeoutMs ?? 10000, req.IntervalMs ?? 20, ct);
                    return new ImperiumResponse { Ok = matched, TimedOut = timedOut, Message = $"Actual pixel: {actual}", Data = new() { ["actual_color"] = actual } };
                }
                finally { _policy.EndAction(); }
            }

            case "wait_text":
            {
                var win = ResolveWindow(req.Hwnd, req.App);
                if (win == null) return Error("window_not_found", "Window not found.");
                var ct = _policy.BeginAction("Waiting for text");
                try
                {
                    var (matched, timedOut, cache) = _watch.WaitText(win.Hwnd, req.UntilText, req.UntilGoneText, req.TimeoutMs ?? 15000, req.IntervalMs ?? 120, ct);
                    return new ImperiumResponse { Ok = matched, TimedOut = timedOut, Window = win, FrameToken = cache.FrameToken, Tree = cache.Nodes, NodeCount = cache.Nodes.Count };
                }
                finally { _policy.EndAction(); }
            }

            case "burst":
            {
                var win = req.Hwnd.HasValue || !string.IsNullOrEmpty(req.App) ? ResolveWindow(req.Hwnd, req.App) : null;
                var region = req.Region ?? win?.Bounds ?? FastCapture.GetVirtualScreenBounds();
                int count = Math.Clamp(req.Frames ?? 6, 2, 12);
                int interval = Math.Clamp(req.IntervalMs ?? 120, 20, 2000);
                var frames = new List<FastCapture.CapturedFrame>(count);
                for (int i = 0; i < count; i++)
                {
                    frames.Add(_capture.CaptureRegion(region, computeDiff: false));
                    if (i + 1 < count) Thread.Sleep(interval);
                }
                var bytes = FastCapture.BuildContactSheet(frames, req.MaxWidth ?? 1400, req.Quality ?? 76);
                string? saved = null;
                if (!string.IsNullOrEmpty(req.OutPath))
                {
                    var dir = Path.GetDirectoryName(req.OutPath);
                    if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                    File.WriteAllBytes(req.OutPath, bytes);
                    saved = req.OutPath;
                }
                return new ImperiumResponse
                {
                    Ok = true,
                    Window = win,
                    Message = $"Captured {count}-frame contact sheet.",
                    Image = new ImagePayload
                    {
                        Format = "jpeg",
                        Bytes = bytes.Length,
                        Base64 = (req.IncludeImage ?? string.IsNullOrEmpty(saved)) ? Convert.ToBase64String(bytes) : null,
                        Path = saved
                    }
                };
            }

            case "do":
            {
                var ct = _policy.BeginAction($"Do: {req.Text}");
                try
                {
                    ct.ThrowIfCancellationRequested();
                    // FastIntentRunner now consults PolicyGuard itself before
                    // every launch/open/click; a refusal comes back as
                    // policy_blocked with zero side effects.
                    return _intent.Execute(req.Text ?? string.Empty, req.App, ct);
                }
                finally { _policy.EndAction(); }
            }

            case "batch" or "run":
            {
                if (req.Steps == null || req.Steps.Count == 0)
                    return Error("empty_batch", "Provide non-empty 'steps' list.");
                int limit = _policy.Policy.MaxBatchSteps;
                if (req.Steps.Count > limit)
                    return Error("batch_too_large", $"Batch exceeds max_batch_steps ({limit}).");

                var results = new List<ImperiumResponse>(req.Steps.Count);
                bool stopOnError = req.StopOnError ?? true;
                int completed = 0;

                var ct = _policy.BeginAction($"Batch ({req.Steps.Count} steps)");
                try
                {
                    for (int stepIndex = 0; stepIndex < req.Steps.Count; stepIndex++)
                    {
                        var step = req.Steps[stepIndex];
                        if (_policy.IsStopped || ct.IsCancellationRequested)
                        {
                            results.Add(Error("stopped", "Stopped by kill-switch."));
                            break;
                        }
                        step.Hwnd ??= req.Hwnd;
                        step.App ??= req.App;
                        step.FrameToken ??= req.FrameToken;
                        // Finding 8: the creation-time baselines bind to each
                        // step's IDENTITY (stamped onto the stored clone and
                        // re-stamped on the approved re-entry) — never to
                        // this loop's index. Nothing is propagated by index
                        // here; GateStepAtExecution resolves approval by
                        // the step's own identity.
                        // Approved-batch exemption (finding 9): the stored
                        // batch re-enters ExecuteCore with the marker ON THE
                        // BATCH REQUEST only. Every step runs through
                        // ExecuteCore's freeze gate, which checks the STEP's
                        // own marker — without propagating it here the first
                        // step freezes itself against the still-Executing
                        // pending (pending_active, nothing runs). Propagate
                        // to each step before it executes.
                        if (req.PendingExecutionMarker != null)
                            step.PendingExecutionMarker = req.PendingExecutionMarker;

                        // Per-step execution-time gate (finding 5): re-resolve
                        // the step's LIVE targets/focus and re-classify the
                        // step itself right before it runs. A step that was
                        // Safe at batch-start time can become dangerous
                        // after earlier steps move focus (click Password
                        // field -> untargeted type must Confirm, and since
                        // this batch already runs approved-by-Safe, a newly
                        // Confirm/Block step HALTS the batch fail-closed
                        // instead of executing). A stale id from an earlier
                        // frame fails resolution here and halts the same way.
                        var stepVerdict = GateStepAtExecution(step, stepIndex);
                        if (stepVerdict != null)
                        {
                            results.Add(new ImperiumResponse
                            {
                                Ok = false,
                                // A dead targeted write halts as
                                // target_not_found (it can never run);
                                // escalation halts keep their gate code.
                                Code = stepVerdict.Summary.Contains("target_not_found", StringComparison.Ordinal)
                                    ? "target_not_found"
                                    : stepVerdict.Level == RiskLevel.Block ? "blocked" : "confirmation_required",
                                Error = $"Batch halted at step {stepIndex + 1}/{req.Steps.Count}: {stepVerdict.Summary} — {stepVerdict.Reason} " +
                                        "Step tidak dijalankan (fail-closed: perubahan fokus/target antar step terdeteksi). " +
                                        "Jalankan step ini sebagai request terpisah agar bisa dikonfirmasi user.",
                                Message = stepVerdict.Summary,
                                Data = new Dictionary<string, object?>
                                {
                                    ["risk_level"] = stepVerdict.Level.ToString().ToLowerInvariant(),
                                    ["risk_reason"] = stepVerdict.Reason,
                                    ["action_summary"] = stepVerdict.Summary,
                                    ["action_detail"] = RiskClassifier.BuildConfirmDetail(step, stepVerdict.Summary),
                                    ["batch_step"] = stepIndex + 1,
                                    ["halted"] = true
                                }
                            });
                            break;
                        }

                        var stepSw = Stopwatch.StartNew();
                        var res = ExecuteCore(step, (step.Command ?? "").Trim().ToLowerInvariant());
                        stepSw.Stop();
                        res.ElapsedMs = Math.Round(stepSw.Elapsed.TotalMilliseconds, 2);
                        res.State = _policy.State;
                        results.Add(res);
                        if (res.Ok) completed++;
                        else if (stopOnError) break;
                    }
                }
                finally { _policy.EndAction(); }

                var batchResp = new ImperiumResponse
                {
                    Ok = completed == req.Steps.Count,
                    CompletedSteps = completed,
                    StepResults = results,
                    Message = $"Completed {completed}/{req.Steps.Count} batch steps."
                };
                // Surface the halting step's failure at the top level too
                // (same shape as RunDaemonBatch): a gate-halted batch must not
                // look like a plain ok=false with no code.
                if (completed < req.Steps.Count && results.Count > 0 && !string.IsNullOrEmpty(results[^1].Code))
                {
                    batchResp.Code = results[^1].Code;
                    batchResp.Error = results[^1].Error;
                }
                return batchResp;
            }

            case "pick":
            {
                // Reached only via an approved pending (daemon-internal
                // marker): agent 'pick' requests are Confirm-classified and
                // stored, never executed directly. Re-run the pick NOW (the
                // model re-chooses on a fresh snapshot) and dispatch the
                // ordinary by-id click through this same ExecuteCore — the
                // click case above re-verifies the snapshot binding before
                // clicking, and its own policy check still applies.
                if (req.PendingExecutionMarker != "imperium-daemon-approved")
                    return Error("pick_not_approved",
                        "Pick execution requires a physically approved pending; nothing clicked.");
                var pickResp = HandlePickAsync(req).GetAwaiter().GetResult();
                if (!pickResp.Ok || pickResp.Data == null
                    || !pickResp.Data.TryGetValue("local_pick_id", out var pidObj) || pidObj == null)
                    return pickResp;
                var pickedId = Convert.ToInt32(pidObj);
                long? bh = pickResp.Data.TryGetValue("local_binding_hwnd", out var bho) && bho != null
                    ? Convert.ToInt64(bho) : null;
                var clickStep = new ImperiumRequest
                {
                    Command = "click",
                    Hwnd = bh ?? req.Hwnd,
                    App = req.App,
                    Id = pickedId,
                    FrameToken = pickResp.FrameToken ?? req.FrameToken,
                    PickBindingHwnd = bh,
                    PickBindingId = pickedId,
                    PickBindingRole = pickResp.Data.TryGetValue("local_binding_role", out var bro) ? bro as string : null,
                    PickBindingName = pickResp.Data.TryGetValue("local_binding_name", out var bno) ? bno as string : null,
                    Semantic = req.Semantic,
                    Animate = req.Animate,
                    SettleMs = req.SettleMs,
                    IncludeImage = req.IncludeImage,
                    ReturnDiff = req.ReturnDiff,
                    ReturnTree = req.ReturnTree,
                    OutPath = req.OutPath,
                    Reason = "pick (local)"
                };
                // The approved 'pick' pending approved the INSTRUCTION, not
                // the element the model happens to choose now. The picked
                // click is therefore judged on its own label: a destructive
                // pick must NOT ride the pick approval — it stops here as
                // confirmation_required (a fresh pending for the click
                // itself, so the user approves the actual element).
                EnrichResolvedTargets(clickStep, null, null);
                var clickVerdict = ConfirmationGate.Apply(RiskClassifier.Classify(clickStep), _policy.Policy);
                if (clickVerdict.Level != RiskLevel.Safe)
                {
                    var denied = new ImperiumResponse
                    {
                        Ok = false,
                        Code = clickVerdict.Level == RiskLevel.Block ? "blocked" : "confirmation_required",
                        Error = $"Picked click '{clickStep.ResolvedName ?? pickedId.ToString()}' is {clickVerdict.Level.ToString().ToLowerInvariant()} by its own label ({clickVerdict.Reason}); " +
                                "the pick approval covers the instruction only, not this element. Nothing clicked.",
                        Message = clickVerdict.Summary,
                        Data = new Dictionary<string, object?>
                        {
                            ["risk_level"] = clickVerdict.Level.ToString().ToLowerInvariant(),
                            ["risk_reason"] = clickVerdict.Reason,
                            ["action_summary"] = clickVerdict.Summary,
                            ["local_pick_id"] = pickedId,
                            ["local_pick"] = true
                        }
                    };
                    if (pickResp.Data.TryGetValue("local_model", out var lm0)) denied.Data["local_model"] = lm0;
                    return denied;
                }
                var clickResp = ExecuteCore(clickStep, "click");
                clickResp.Data ??= new Dictionary<string, object?>();
                clickResp.Data["local_pick_id"] = pickedId;
                clickResp.Data["local_pick"] = true;
                if (pickResp.Data.TryGetValue("local_model", out var lm)) clickResp.Data["local_model"] = lm;
                return clickResp;
            }

            case "search":
            {
                // Standalone, approved-pending re-entry, and legacy batch step
                // all reach the same composite the daemon batch runner uses.
                return ExecuteSearch(req, req.FrameToken, out _, out _);
            }

            case "attach_file":
            {
                return ExecuteAttachFile(req, req.FrameToken, out _, out _);
            }

            case "voice":
            {
                var mode = (req.Mode ?? "say").ToLowerInvariant();
                if (mode == "listen")
                {
                    var heard = LocalVoice.ListenOnce(req.TimeoutMs ?? 8000);
                    return new ImperiumResponse { Ok = heard != null, Message = heard ?? "No speech detected.", Data = new() { ["transcript"] = heard } };
                }
                if (string.IsNullOrWhiteSpace(req.Text))
                    return Error("missing_text", "Specify 'text' for voice say.");
                bool spoke = LocalVoice.Speak(req.Text, wait: false);
                _overlay.SetStatus("READY", req.Text);
                return new ImperiumResponse { Ok = spoke, Message = spoke ? "Speaking locally (Rp 0/min)." : "Local SAPI voice unavailable." };
            }

            default:
                return Error("unknown_command", $"Unknown command '{cmd}'.");
        }
    }

    /// <summary>Re-enrich targets and re-classify a request under the action
    /// lock, immediately before execution (finding 2). Returns the fresh
    /// verdict when execution must be refused (it escalated beyond the
    /// pre-lock verdict); null when the fresh verdict permits execution —
    /// same level, or a step back down to Safe (facts improved; nothing to
    /// refuse). The pre-lock verdict is recomputed from the ORIGINAL
    /// supplied facts first (enrichment is idempotent — the same cache
    /// read now — so comparing fresh-vs-prelock directly would always be
    /// equal and the escalate check meaningless).</summary>
    private RiskVerdict? ReclassifyUnderLock(ImperiumRequest req, string cmd)
    {
        try
        {
            var original = ConfirmationGate.Apply(RiskClassifier.Classify(req), _policy.Policy);
            EnrichResolvedTargets(req, inheritedHwnd: null, inheritedFrameToken: null);
            var fresh = ConfirmationGate.Apply(RiskClassifier.Classify(req), _policy.Policy);
            if (fresh.Level <= original.Level) return null;
            return fresh;
        }
        catch
        {
            // Re-classification must never break dispatch; a failure here
            // leaves the pre-lock verdict standing (the action lock itself
            // removed the concurrent-mutation window it guards).
            return null;
        }
    }

    // Execution-time per-step gate for batch steps (finding 5): re-resolve
    // the step's live target/focus facts and re-classify the step right
    // before it runs. Returns a non-Safe verdict when the step must NOT
    // run (the batch halts fail-closed); null when the step may run.
    //
    // Approved batches: the user approved the batch AS CLASSIFIED at
    // creation. The InternalBatchBaseline captured then is injected onto
    // the stored clone, so a step runs at exactly its approved level and
    // halts only when its LIVE level escalated beyond baseline (focus
    // moved onto a password field by an earlier step, stale id, ...).
    // Without baselines (a plain Safe batch never stored as pending) any
    // Confirm/Block halts — the fail-closed default.
    private RiskVerdict? GateStepAtExecution(ImperiumRequest step, int stepIndex)
    {
        EnrichResolvedTargets(step, step.Hwnd, step.FrameToken);
        // Stale/dead targeted write (id never in cache, name gone): the
        // step CANNOT run, approved or not. Halt as target_not_found
        // (the batch loop maps this flag to that code) instead of a
        // confirmation_required the user already approved around — same
        // rule as the top-level type/set_value early return.
        var stepCmd = (step.Command ?? string.Empty).Trim().ToLowerInvariant();
        if ((stepCmd is "type" or "set_value") && step.ResolvedTargetFound == false)
            return new RiskVerdict(RiskLevel.Confirm,
                "Target tulis step tidak ter-resolve (stale/tidak ditemukan); tidak ada teks yang ditulis.",
                $"{stepCmd} target_not_found");
        var verdict = ConfirmationGate.Apply(RiskClassifier.Classify(step), _policy.Policy);
        // Finding 8: the approved baseline is bound to THIS step object's
        // identity, never to its index in the parent batch. A nested batch
        // step re-gates against its own identity; an identity with no
        // baseline (step changed since approval, or a Safe batch that was
        // never stored as a pending) falls back to the fail-closed rule:
        // only Safe runs.
        var baselines = step.InternalBatchBaselinesByIdentity;
        if (baselines != null && baselines.Count > 0)
        {
            // Fast-batch fresh resolution stamps an id/frame token, but the
            // approved baseline was captured under the ORIGINAL selector
            // identity; use that override when present (never for wire input).
            var identity = step.InternalBaselineIdentity ?? RiskClassifier.StepIdentity(step);
            if (baselines.TryGetValue(identity, out var approvedName))
            {
                var approvedLevel = ParseLevel(approvedName);
                if (verdict.Level <= approvedLevel) return null;
                return verdict;
            }
            return verdict.Level == RiskLevel.Safe ? null : verdict;
        }
        return verdict.Level == RiskLevel.Safe ? null : verdict;
    }

    /// <summary>Stamps the approval-time baseline map onto every step of a
    /// (possibly nested) batch request (finding 8), so each step carries
    /// ITS OWN approved level by identity through execution — no parent
    /// index is involved anywhere.</summary>
    private static void StampStepIdentities(ImperiumRequest req, IReadOnlyDictionary<string, string> baselines)
    {
        if (req.Steps == null) return;
        var map = baselines is Dictionary<string, string> d
            ? d
            : baselines.ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.Ordinal);
        foreach (var step in req.Steps)
        {
            step.InternalBatchBaselinesByIdentity = map;
            StampStepIdentities(step, baselines);
        }
    }

    private static RiskLevel ParseLevel(string? name) => (name ?? string.Empty).Trim().ToLowerInvariant() switch
    {
        "block" => RiskLevel.Block,
        "confirm" => RiskLevel.Confirm,
        "busy" => RiskLevel.Confirm,
        _ => RiskLevel.Safe
    };

    // Physical island Stop: same effect as the tray Stop (kill-switch, drop
    // any pending panel). The hook fires this only for a verified physical
    // click on the expanded panel's Stop button.
    private void PhysicalIslandStop()
    {
        try
        {
            if (_pending.CancelActive(DateTimeOffset.UtcNow, "stopped_by_island"))
                _overlay.HideConfirmation();
        }
        catch { }
        _overlay.RequestStopFromIsland("Stopped from island panel");
        try { _onEvent?.Invoke("stopped"); } catch { }
    }

    // Physical island Resume: the ONLY resume path besides the tray menu.
    // PolicyGuard.Resume() directly — never an agent request (Blocked).
    private void PhysicalIslandResume()
    {
        _overlay.RequestResumeFromIsland();
        try { _onEvent?.Invoke("resumed"); } catch { }
    }

    /// <summary>Idle release (100 MB budget): drops UIA caches and the
    /// retained capture frame so the daemon holds no large buffers between
    /// commands. Called by the dispatcher after each Done (see Finish).</summary>
    private void ReleaseIdleCaches()
    {
        try { _uia.ReleaseIdleCaches(); } catch { }
        try { _capture.ReleaseRetainedFrame(); } catch { }
    }

    // These are the same defaults ExecuteCore uses. Bind them before
    // classifying and cloning so inherited selectors don't change a step's
    // approval identity between storage and execution (including nested steps).
    private static void BindBatchScope(ImperiumRequest req)
    {
        if (req.Steps == null) return;
        foreach (var step in req.Steps)
        {
            step.Hwnd ??= req.Hwnd;
            step.App ??= req.App;
            step.FrameToken ??= req.FrameToken;
            BindBatchScope(step);
        }
    }

    // Captured at pending-creation time (findings 5/9, identity per finding
    // 8): identity -> named level for every (nested) step. At approved
    // execution a step runs at exactly its approved level and halts only
    // when its live risk escalated beyond it — bound to the step identity,
    // never to a parent index.
    private static Dictionary<string, string> StampBatchBaselines(ImperiumRequest req)
    {
        var baselines = RiskClassifier.CaptureStepBaselines(req);
        StampStepIdentities(req, baselines);
        return baselines;
    }

    // Fills Focused* from the currently focused element (untargeted
    // type/paste land there). Best-effort: unknown focus leaves facts null.
    private static void FillFocusedFacts(ImperiumRequest req)
    {
        try
        {
            var focused = UiaEngine.FocusedElement();
            if (focused != null)
            {
                req.FocusedIsPassword = UiaEngine.ReadIsPassword(focused);
                req.FocusedIsInput = IsInputRole(UiaEngine.RoleOf(focused));
                // The focused element's NAME too: classifying an untargeted
                // write from IsPassword alone misses a focused box merely
                // NAMED like a password field (F5: IsPassword=false on a
                // plain WinForms TextBox named PasswordBox).
                req.FocusedName = UiaEngine.NameOf(focused);
                req.FocusedAutomationId = UiaEngine.AutomationIdOf(focused);
            }
        }
        catch
        {
            // Unknown focus stays unknown.
        }
    }

    // The REAL process a request will act on (finding 10): an explicit
    // VALID hwnd/app window wins; otherwise the window owning the target
    // element by id/name (ExecuteCore resolves the same way); otherwise
    // the foreground/focused window's process; coordinate clicks/moves
    // judge the foreground window at the point. Returns null (fail-closed
    // in PolicyGuard.CheckApp) when no process can be determined — an
    // agent omitting hwnd/app must never dodge BlockedApps/ClickOnlyApps.
    // A FAKE hwnd (finding 5: GetWindowInfo returns null for one) is never
    // trusted as a process source: ProcessOfHwnd returns null and the
    // fallthroughs below decide — an invalid hwnd cannot launder a
    // blocked app's process into a cleared one.
    private string? TargetProcessName(ImperiumRequest req, WindowInfo? win)
    {
        if (win != null && !string.IsNullOrWhiteSpace(win.Process)) return win.Process;
        try
        {
            if (req.Hwnd.HasValue && req.Hwnd.Value != 0 && IsWindowValid(req.Hwnd, req.App))
            {
                var p = ProcessOfHwnd(req.Hwnd.Value);
                if (!string.IsNullOrWhiteSpace(p)) return p;
            }
            if (!string.IsNullOrWhiteSpace(req.App))
            {
                var byApp = ResolveWindow(null, req.App);
                if (byApp != null && !string.IsNullOrWhiteSpace(byApp.Process)) return byApp.Process;
            }
            if (req.Id.HasValue || TargetedByNameRoleAutomationId(req))
            {
                var fh = req.Hwnd ?? NativeMethods.GetForegroundWindow().ToInt64();
                if (fh != 0)
                {
                    var entry = _uia.Resolve(fh, req.Id, req.Name, req.Role, req.AutomationId, req.FrameToken);
                    if (entry != null)
                    {
                        var p = ProcessOfElement(entry.Element) ?? ProcessOfHwnd(fh);
                        if (!string.IsNullOrWhiteSpace(p)) return p;
                    }
                }
            }
            if (req.X.HasValue && req.Y.HasValue)
            {
                var p = TargetProcessNameAtPoint(req.X.Value, req.Y.Value);
                if (!string.IsNullOrWhiteSpace(p)) return p;
            }
            var fp = FocusedProcessName();
            if (!string.IsNullOrWhiteSpace(fp)) return fp;
            var fg = ResolveWindow(null, null);
            if (fg != null && !string.IsNullOrWhiteSpace(fg.Process)) return fg.Process;
        }
        catch { }
        return null;
    }

    private static string? ProcessOfHwnd(long hwnd)
    {
        try
        {
            return WindowManager.GetWindowInfo(hwnd)?.Process;
        }
        catch { return null; }
    }

    private static string? ProcessOfElement(System.Windows.Automation.AutomationElement el)
    {
        try
        {
            var pidObj = el.GetCurrentPropertyValue(System.Windows.Automation.AutomationElement.ProcessIdProperty);
            if (pidObj is not int pid || pid <= 0) return null;
            using var proc = System.Diagnostics.Process.GetProcessById(pid);
            return proc.ProcessName;
        }
        catch { return null; }
    }

    private static string? FocusedProcessName()
    {
        try
        {
            var focused = UiaEngine.FocusedElement();
            if (focused != null)
            {
                var p = ProcessOfElement(focused);
                if (!string.IsNullOrWhiteSpace(p)) return p;
            }
        }
        catch { }
        return null;
    }

    // Window/element/point process helpers (finding 5): policy is judged
    // on the REAL target — the element actually clicked, or the window
    // under the exact point — never on agent-declared metadata.
    // IsWindowValid: an explicit hwnd must be a real top-level window
    // (GetWindowInfo non-null); a fake hwnd fails every policy path that
    // routes through it.

    /// <summary>True when the request names a real window: an explicit hwnd
    /// that resolves to a live top-level window, or an app that matches a
    /// live window. A fake/stale hwnd is never valid — policy paths that
    /// trust it would launder BlockedApps (finding 5).</summary>
    internal static bool IsWindowValid(long? hwnd, string? app) =>
        (hwnd.HasValue && hwnd.Value != 0 && WindowManager.GetWindowInfo(hwnd.Value) != null)
        || (!string.IsNullOrWhiteSpace(app) && ResolveWindow(null, app) != null);

    /// <summary>Process of the window under an exact screen point
    /// (WindowFromPoint), walking up to the top-level owner. Null when no
    /// window owns the point — CheckApp then fail-closes.</summary>
    private static string? TargetProcessNameAtPoint(int x, int y) => ProcessOfPoint(x, y);

    /// <summary>Process of a resolved UIA element: the element's own
    /// ProcessId, falling back to its native window's process. Null when
    /// neither can be read (fail-closed in CheckApp).</summary>
    private static string? GetElementProcessName(UiaEngine.CachedEntry entry)
    {
        var p = ProcessOfElement(entry.Element);
        if (!string.IsNullOrWhiteSpace(p)) return p;
        try
        {
            var hObj = entry.Element.GetCurrentPropertyValue(System.Windows.Automation.AutomationElement.NativeWindowHandleProperty);
            if (hObj is int h && h != 0) return ProcessOfHwnd(h);
        }
        catch { }
        return null;
    }

    private static string? ProcessOfPoint(int x, int y)
    {
        try
        {
            var pt = new NativeMethods.POINT { X = x, Y = y };
            var h = NativeMethods.WindowFromPoint(pt);
            if (h == nint.Zero) return null;
            return ProcessOfHwnd(h.ToInt64());
        }
        catch { return null; }
    }

    // Resolve the target element BEFORE risk classification (fail-closed):
    // for click/type/paste/set_value fill Resolved* — label, role and UIA
    // IsPassword — from the UIA cache. A click by id that cannot be resolved
    // (no hwnd/app/foreground window, id not in cache, resolve throws) keeps
    // Resolved* blank, and RiskClassifier Confirms it instead of guessing
    // Safe from an absent label. For untargeted type/paste (text goes to
    // whatever has focus) fill Focused* from the focused element — paste
    // with an explicit target ALSO fills Focused* because ExecuteCore's
    // paste always writes to the focused element, so the focused element
    // is what must be judged (finding 11).
    // Best-effort: any failure leaves facts null (unknown). Recurses into
    // batch steps, propagating hwnd/frame_token like ExecuteCore does.
    private void EnrichResolvedTargets(ImperiumRequest req, long? inheritedHwnd, string? inheritedFrameToken)
    {
        // Fast batch with the panel OFF: steps resolve fresh right before
        // their own dispatch; pre-enriching every step here would scan the UI
        // per step for a classification that is downgraded to safe anyway.
        // With the panel ON, keep the full pre-classification so the pending
        // detail and per-step baselines reflect resolved labels.
        if (req.Fast == true && !_policy.Policy.RequireConfirmation) return;
        var cmd = (req.Command ?? string.Empty).Trim().ToLowerInvariant();
        long? hwnd = req.Hwnd ?? inheritedHwnd;
        string? frameToken = req.FrameToken ?? inheritedFrameToken;

        if (cmd is "click" or "double_click" or "right_click" or "type" or "paste" or "set_value" or "search")
        {
            bool targeted = req.Id.HasValue || TargetedByNameRoleAutomationId(req);
            req.ResolvedTargetFound = req.ResolvedIsPassword = req.ResolvedIsInput = null;
            req.ResolvedIsInDialog = req.ResolvedIsTopLevelWindow = null;
            req.ResolvedName = req.ResolvedRole = req.ResolvedAutomationId = null;
            req.ResolvedContainerRole = req.ResolvedContainerName = null;
            bool coordinateClick = cmd is "click" or "double_click" or "right_click"
                && (req.X.HasValue || req.Y.HasValue);
            if (targeted && !coordinateClick)
            {
                try
                {
                    // ExecuteCore resolves the window the same way (explicit
                    // hwnd/app, else foreground), so mirror that here: an
                    // id-only click without hwnd must still be resolved
                    // before classification, not waved through Safe.
                    var winHwnd = hwnd ?? ResolveWindow(null, req.App)?.Hwnd;
                    if (winHwnd.HasValue)
                    {
                        var entry = _uia.Resolve(winHwnd.Value, req.Id, req.Name, req.Role, req.AutomationId, frameToken);
                        // With wait_target_ms, a name target may still appear.
                        // Leave that miss unknown for the execution-time waiter;
                        // an unresolved frame-bound ID must never fall back.
                        bool waitMayFind = TargetWaiter.ClampWaitTargetMs(req.WaitTargetMs) > 0
                            && !req.Id.HasValue && TargetedByNameRoleAutomationId(req);
                        req.ResolvedTargetFound = entry != null ? true : (waitMayFind ? null : false);
                        if (entry != null)
                        {
                            req.ResolvedName = entry.Node.Name;
                            req.ResolvedRole = entry.Node.Role;
                            req.ResolvedAutomationId = entry.Node.AutomationId;
                            req.ResolvedIsPassword = entry.Node.IsPassword ?? UiaEngine.ReadIsPassword(entry.Element);
                            req.ResolvedIsInput = IsInputRole(entry.Node.Role);
                            FillDialogContext(req, entry, winHwnd);
                        }
                    }
                    else
                    {
                        req.ResolvedTargetFound = false; // no window in which to find this target
                    }
                }
                catch
                {
                    // Enrichment must never break dispatch; facts stay null
                    // (unknown) and the classifier fails closed.
                }
            }
            else if (cmd is "type" or "paste" && !targeted)
            {
                // Untargeted text input lands in the focused element.
                FillFocusedFacts(req);
            }
            else if (cmd == "paste" && targeted)
            {
                // Paste ignores its declared target and always writes to
                // the focused element (ExecuteCore): judge the ACTUAL
                // focused element too, so a targeted paste into a focused
                // password field Confirms even when the declared target
                // resolved to a harmless label.
                try
                {
                    var focused = UiaEngine.FocusedElement();
                    if (focused != null)
                    {
                        req.FocusedIsPassword = UiaEngine.ReadIsPassword(focused);
                        req.FocusedIsInput = IsInputRole(UiaEngine.RoleOf(focused));
                        req.FocusedName = UiaEngine.NameOf(focused);
                        req.FocusedAutomationId = UiaEngine.AutomationIdOf(focused);
                    }
                }
                catch
                {
                    // Unknown focus stays unknown; targeted-paste resolve
                    // failure already fails closed in the classifier.
                }
            }
        }
        if (req.Steps != null)
            foreach (var step in req.Steps)
                EnrichResolvedTargets(step, hwnd, frameToken);
    }

    private static bool IsInputRole(string? role) => role switch
    {
        "Edit" or "ComboBox" or "Document" or "Slider" or "Spinner" or "SearchBox"
            or "DatePicker" or "TimePicker" or "Calendar" => true,
        _ => false
    };

    private ImperiumResponse HandleOverlay(ImperiumRequest req)
    {
        var mode = (req.Mode ?? "status").ToLowerInvariant();
        switch (mode)
        {
            case "annotate":
                if (req.Items != null && req.Items.Count > 0)
                    _overlay.AddAnnotations(req.Items);
                return new ImperiumResponse { Ok = true, Message = $"Added {req.Items?.Count ?? 0} annotations." };

            case "highlight":
                var targetRect = req.Region;
                if (targetRect == null && req.Hwnd.HasValue)
                {
                    if (req.Id.HasValue || !string.IsNullOrEmpty(req.Name))
                    {
                        var el = _uia.Resolve(req.Hwnd.Value, req.Id, req.Name, req.Role, req.AutomationId, req.FrameToken);
                        targetRect = el?.Node.Bounds;
                    }
                    else
                    {
                        targetRect = WindowManager.GetWindowInfo(req.Hwnd.Value)?.Bounds;
                    }
                }
                if (targetRect == null) return Error("missing_region", "Provide region or hwnd.");
                _overlay.AddAnnotations(new[]
                {
                    new OverlayItem
                    {
                        Kind = "spotlight",
                        X = targetRect.X,
                        Y = targetRect.Y,
                        Width = targetRect.Width,
                        Height = targetRect.Height,
                        Text = req.Text,
                        Color = req.Color ?? "#38BDF8",
                        TtlMs = req.TimeoutMs ?? 3000
                    }
                });
                return new ImperiumResponse { Ok = true, Message = "Highlight displayed." };

            case "point":
                if (!req.X.HasValue || !req.Y.HasValue) return Error("missing_coords", "Specify x and y.");
                _overlay.MoveGhostCursor(req.X.Value, req.Y.Value, ripple: true, rippleColor: req.Color);
                if (!string.IsNullOrEmpty(req.Text))
                    _overlay.SetStatus("READY", req.Text);
                return new ImperiumResponse { Ok = true, Message = $"Pointed at ({req.X},{req.Y})." };

            case "caption":
                _overlay.SetStatus(_policy.State.ToUpperInvariant(), req.Text ?? "Ready");
                return new ImperiumResponse { Ok = true, Message = "Caption updated." };

            case "clear":
                _overlay.ClearAnnotations();
                return new ImperiumResponse { Ok = true, Message = "Overlay cleared." };

            case "som":
                _overlay.SetOptions(som: req.Enabled ?? true);
                return new ImperiumResponse { Ok = true, Message = $"Live SoM badges {(req.Enabled ?? true ? "ON" : "OFF")}." };

            case "show":
                _overlay.SetOptions(enabled: true);
                return new ImperiumResponse { Ok = true, Message = "Overlay visible." };

            case "hide":
                _overlay.SetOptions(enabled: false);
                return new ImperiumResponse { Ok = true, Message = "Overlay hidden." };

            case "exclude_capture":
                _overlay.SetOptions(excludeFromCapture: req.Enabled ?? true);
                return new ImperiumResponse { Ok = true, Message = $"Exclude-from-capture {(req.Enabled ?? true ? "ON" : "OFF")}." };

            case "snapshot":
                var path = req.OutPath ?? Path.Combine(Path.GetTempPath(), $"imperium-overlay-{Guid.NewGuid():N}.png");
                bool ok = _overlay.CaptureOverlaySnapshot(path);
                return new ImperiumResponse { Ok = ok, Message = ok ? $"Overlay PNG saved to {path}" : "Overlay capture failed.", Image = ok ? new ImagePayload { Format = "png", Path = path } : null };

            default:
                return Error("unknown_overlay_mode", $"Unknown overlay mode '{mode}'.");
        }
    }

    // Tier-1 local pick resolution (daemon side only): snapshot the target
    // window, offer the compact numbered list to the local model, strictly
    // parse + validate the id against that snapshot, and hand the id back to
    // the caller — which re-dispatches it as an ordinary click through the
    // full gate. This method NEVER clicks. Every failure is honest
    // (local_model_unavailable / local_model_invalid / invalid_target) and
    // dispatches nothing: no guessed fallback, ever.
    private async Task<ImperiumResponse> HandlePickAsync(ImperiumRequest req)
    {
        if (string.IsNullOrWhiteSpace(req.Text))
            return Error("missing_instruction", "Specify 'text' (the instruction, e.g. --instruction \"Save button\"). Nothing clicked.");

        LocalModelConfig config;
        if (LocalModelConfigOverride != null) config = LocalModelConfigOverride;
        else
        {
            try { config = LocalModelConfig.Load(); }
            catch { config = LocalModelConfig.Defaults(); }
        }
        if (!config.Enabled)
            return Error("local_model_unavailable",
                "Tier-1 local model is disabled (imperium local on to enable). Nothing clicked.");

        var win = ResolveWindow(req.Hwnd, req.App);
        if (win == null)
            return Error("window_not_found", "No target window found for pick. Nothing clicked.");

        UiaEngine.WindowCache cache;
        try
        {
            (cache, _, _) = _uia.Snapshot(
                win.Hwnd,
                maxNodes: req.MaxNodes ?? 250,
                maxDepth: req.MaxDepth ?? 22,
                timeoutMs: req.TimeoutMs ?? 2500,
                forceRefresh: req.ForceRefresh ?? false);
        }
        catch (Exception ex)
        {
            return Error("invalid_target", $"Snapshot failed for pick ({ex.Message}). Nothing clicked.");
        }

        var candidates = PickPrompt.ToCandidates(cache.Nodes);
        if (candidates.Count == 0)
            return Error("invalid_target", "Snapshot has no elements to pick from. Nothing clicked.");

        // Island: show the pick in progress with the picked label once known.
        try { _overlay.SetStatus("ACTING", "Picking element (local)"); } catch { }

        ILocalModelTransport transport = PickTransportOverride ?? new LocalModelClient();
        var result = await LocalPicker.PickAsync(config, req.Text, candidates, transport).ConfigureAwait(false);
        if (!result.Ok || !result.Id.HasValue)
            return Error(result.Code ?? "local_model_invalid", result.Error ?? "Local pick failed. Nothing clicked.");

        var node = cache.Nodes.FirstOrDefault(n => n.Id == result.Id.Value);
        var label = node != null ? IslandText.Describe(new ImperiumRequest
        {
            Command = "click", ResolvedName = node.Name, ResolvedAutomationId = node.AutomationId
        }) : "a button";
        try { _overlay.SetStatus("ACTING", label.Replace("Clicking", "Picking") + " (local)"); } catch { }

        // Snapshot binding: remember the exact identity (window + sanitized
        // role/name) the model picked. The click may only run when a FRESH
        // snapshot still shows that id with the same role/name — see
        // VerifyPickBindingBeforeClick, enforced on the execution path.
        var picked = PickPrompt.ToCandidate(node!);
        var binding = PickPrompt.Bind(win.Hwnd, picked);

        return new ImperiumResponse
        {
            Ok = true,
            Window = win,
            FrameToken = cache.FrameToken,
            Message = $"Local model picked id {result.Id.Value} ({label}). Dispatching click through the gate.",
            Data = new Dictionary<string, object?>
            {
                ["local_pick_id"] = result.Id.Value,
                ["local_pick"] = true,
                ["local_model"] = config.Model,
                ["local_base_url"] = config.NormalizedBaseUrl,
                ["local_label"] = node?.Name,
                ["local_binding_hwnd"] = binding.Hwnd,
                ["local_binding_role"] = binding.Role,
                ["local_binding_name"] = binding.Name
            }
        };
    }

    private ImperiumResponse HandlePolicy(ImperiumRequest req)
    {
        var mode = (req.Mode ?? "get").ToLowerInvariant();
        switch (mode)
        {
            case "approve":
                if (string.IsNullOrWhiteSpace(req.App)) return Error("missing_app", "Specify 'app'.");
                _policy.ApproveApp(req.App);
                return new ImperiumResponse { Ok = true, Policy = _policy.Policy, Message = $"Approved '{req.App}'." };
            case "revoke":
                if (string.IsNullOrWhiteSpace(req.App)) return Error("missing_app", "Specify 'app'.");
                _policy.RevokeApp(req.App);
                return new ImperiumResponse { Ok = true, Policy = _policy.Policy, Message = $"Revoked '{req.App}'." };
            case "set":
                if (req.Policy == null) return Error("missing_policy", "Provide 'policy' object.");
                _policy.UpdatePolicy(req.Policy);
                _overlay.SetOptions(
                    enabled: req.Policy.OverlayEnabled,
                    ghost: req.Policy.OverlayGhostCursor,
                    glow: req.Policy.OverlayWindowGlow,
                    som: req.Policy.OverlayShowSom,
                    hud: req.Policy.OverlayHudVisible,
                    excludeFromCapture: req.Policy.ExcludeOverlayFromCapture);
                return new ImperiumResponse { Ok = true, Policy = _policy.Policy, Message = "Policy updated." };
            default:
                return new ImperiumResponse { Ok = true, Policy = _policy.Policy };
        }
    }

    // Validates 'expect' before any action runs: it needs at least one node
    // criterion and a resolvable window to poll. Returns null when usable.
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
            ["requires"] = "never_for_agent"
        }
    };

    // --- Confirmation pendings (physical approve only; see ConfirmHook) ---

    private ImperiumResponse HandlePendingStatus(ImperiumRequest req, DateTimeOffset now)
    {
        // Lookup only: this command can never approve (RiskClassifier: Safe,
        // and the freeze gate lets it through expressly).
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
        // Terminal statuses are reported Ok=true (the query succeeded and the
        // outcome is in pending_status/execution_*); the stored action's own
        // Ok lives in execution_ok. Only unknown ids / no active pending fail.
        return new ImperiumResponse
        {
            Ok = true,
            Message = rec.Status == PendingStatus.Pending
                ? $"Pending confirmation: {rec.Summary} (approve via overlay fisik)."
                : $"Confirmation {rec.StatusName}: {rec.Summary}" + (rec.ExecutionMessage != null ? $" — {rec.ExecutionMessage}" : string.Empty),
            PendingId = rec.Id,
            PendingStatus = rec.StatusName,
            ApproveReadyInMs = approveInMs,
            ExpiresInMs = expiresInMs,
            Data = data
        };
    }

    /// <summary>Agent-cancel of its OWN pending (UX fix): delegates the
    /// ownership/state decision to the store (<see cref="PendingConfirmationStore.TryCancelOwn"/>),
    /// hides the panel on success, and never executes anything. Approve
    /// stays physical-only — this path cannot approve.</summary>
    private ImperiumResponse HandleCancelPending(ImperiumRequest req, DateTimeOffset now)
    {
        if (string.IsNullOrWhiteSpace(req.PendingId))
        {
            // No id: cancel the ACTIVE pending only if the caller proves
            // ownership against it (store decides). With no active pending
            // this is an honest pending_not_found.
            var active = _pending.Active(now);
            if (active == null)
                return new ImperiumResponse
                {
                    Ok = false,
                    Code = "pending_not_found",
                    Error = "No active confirmation pending to cancel."
                };
            if (!_pending.TryCancelOwn(active.Id, req.AgentId, now, out var rec, out var fail))
                return CancelPendingFailure(req, active, fail, rec);
            _overlay.HideConfirmation();
            _onEvent?.Invoke("confirmation_cancelled_by_owner");
            return CancelPendingSuccess(active);
        }
        if (!_pending.TryCancelOwn(req.PendingId, req.AgentId, now, out var record, out var failure))
            return CancelPendingFailure(req, record, failure, record);
        _overlay.HideConfirmation();
        _onEvent?.Invoke("confirmation_cancelled_by_owner");
        return CancelPendingSuccess(record!);
    }

    private static ImperiumResponse CancelPendingSuccess(PendingConfirmation rec) => new()
    {
        Ok = true,
        Code = "cancelled",
        Message = $"Pending '{rec.Summary}' dibatalkan oleh pemiliknya (tidak pernah dieksekusi; approve tetap fisik).",
        PendingId = rec.Id,
        PendingStatus = rec.StatusName,
        Data = new Dictionary<string, object?>
        {
            ["pending_id"] = rec.Id,
            ["pending_status"] = rec.StatusName,
            ["resolution_reason"] = rec.ResolutionReason,
            ["action_summary"] = rec.Summary
        }
    };

    private static ImperiumResponse CancelPendingFailure(ImperiumRequest req,
        PendingConfirmation? rec, string? failure, PendingConfirmation? record)
    {
        // Fail-closed mapping: unknown id, non-active/terminal, or other
        // owner's pending — nothing is cancelled, nothing executes.
        string code = failure switch
        {
            "pending_not_found" => "pending_not_found",
            "not_owner" => "not_owner",
            _ => "not_pending"
        };
        string err = code switch
        {
            "pending_not_found" => $"Konfirmasi '{req.PendingId}' tidak ditemukan atau sudah kedaluwarsa.",
            "not_owner" => "Pending ini milik agent lain (agent_id tidak cocok); cancel ditolak. Approve tetap fisik.",
            _ => "Pending tidak lagi aktif (sudah resolved/expired/executing); cancel ditolak, tidak ada yang dijalankan."
        };
        return new ImperiumResponse
        {
            Ok = false,
            Code = code,
            Error = err,
            PendingId = rec?.Id ?? req.PendingId,
            PendingStatus = (rec ?? record)?.StatusName,
            Data = new Dictionary<string, object?>
            {
                ["pending_id"] = (rec ?? record)?.Id ?? req.PendingId,
                ["pending_status"] = (rec ?? record)?.StatusName
            }
        };
    }

    private (long? TargetHwnd, string? Fingerprint) CaptureTargetIdentity(ImperiumRequest req, bool includeFocus = false)
    {
        try
        {
            var win = ResolveWindow(req.Hwnd, req.App);
            string? fp = null;
            if (win != null)
            {
                // Identity at creation: hwnd + process/title, plus the element
                // identity when the request targets one (name/role/automation).
                fp = $"hwnd={win.Hwnd};proc={win.Process};title={win.Title}";
                if (req.Id.HasValue || TargetedByNameRoleAutomationId(req))
                {
                    var entry = _uia.Resolve(win.Hwnd, req.Id, req.Name, req.Role, req.AutomationId, req.FrameToken);
                    if (entry != null)
                        fp += $";elem={entry.Node.Name}|{entry.Node.Role}|{entry.Node.AutomationId}";
                }
            }
            // Fast batch approval binding: hash of the exact action list plus
            // the bound canvas window hwnd/process/rect/DPI. Recomputed fresh
            // here at creation and again before approved execution; any change
            // (step list, selector, coord, window rect, DPI) voids approval.
            if (req.Fast == true)
                fp = (fp ?? "no-window") + ";fastplan=" + FastPlanHash.Compute(req, win);
            // B5: focus-dependent writes bind the exact focused element into
            // the approval fingerprint, so a focus move during the pending
            // cancels approval (target_changed) instead of redirecting text.
            // Unknown focus identity is recorded as "unknown" (never matches a
            // valid runtime-id identity).
            if (includeFocus && BindsFocusedDestination(req))
                fp = (fp ?? "no-window") + ";focus=" + (FocusIdentitySignature() ?? "unknown");
            return (win?.Hwnd, fp);
        }
        catch
        {
            return (req.Hwnd, null);
        }
    }

    private string? BuildTargetFingerprint(ImperiumRequest req, long? expectedHwnd)
    {
        try
        {
            if (expectedHwnd.HasValue)
            {
                var cur = NativeMethods.GetForegroundWindow();
                if (cur.ToInt64() != expectedHwnd.Value)
                    return null; // focus could not be restored: target differs
            }
            return CaptureTargetIdentity(req, includeFocus: true).Fingerprint;
        }
        catch { return null; }
    }

    // ---- Approval binding for focus-dependent keyboard writes (adversarial
    // B5): an approved untargeted type/key/paste is tied to the focused
    // element that existed when the pending was created. If focus moves to a
    // different element while the panel waits, approval cancels the action
    // instead of typing into the new (possibly password) field. Binding the
    // concrete element id (not a human label) leaves the panel text unchanged.
    // ---- Focus-proof policy: pure rules about whether a live focus check
    // proves the bound target. These fail closed on unknown identity. ----
    internal static bool IsValidFocusIdentity(string? signature) =>
        FocusProofPolicy.IsValidFocusIdentity(signature);

    internal static bool FocusIdentityProvesTarget(bool runtimeIdsComparable, bool exactRuntimeIdMatch,
        bool provenComboBoxAncestor) =>
        FocusProofPolicy.ProvesTarget(runtimeIdsComparable, exactRuntimeIdMatch, provenComboBoxAncestor);

    private static string? FocusIdentitySignature()
    {
        try
        {
            var f = UiaEngine.FocusedElement();
            if (f == null) return null;
            var rid = UiaEngine.RuntimeIdOf(f);
            if (string.IsNullOrEmpty(rid)) return null;
            return FocusProofPolicy.ValidFocusSignature(rid, UiaEngine.NameOf(f), UiaEngine.AutomationIdOf(f), UiaEngine.RoleOf(f));
        }
        catch { return null; }
    }

    // Commands whose destination is the currently focused element (type
    // untargeted, paste always, key/hotkey untargeted). Their approval is
    // bound to the focused element that existed when the pending was created.
    private static bool BindsFocusedDestination(ImperiumRequest req)
    {
        var cmd = (req.Command ?? string.Empty).Trim().ToLowerInvariant();
        if (cmd == "paste") return true;
        bool targeted = req.Id.HasValue || !string.IsNullOrWhiteSpace(req.Name)
            || !string.IsNullOrWhiteSpace(req.Role) || !string.IsNullOrWhiteSpace(req.AutomationId);
        return !targeted && cmd is "type" or "key" or "keys" or "hotkey";
    }

    private static void StampApprovalFocusIdentity(ImperiumRequest req)
    {
        // Top-level focus-dependent writes only. A batch's untargeted write
        // legitimately follows focus from an earlier click in the same batch;
        // its per-step gate + execution re-check (identity-bound baseline)
        // decide whether that live focus is allowed.
        if (req.Steps != null) return;
        if (BindsFocusedDestination(req))
            req.ApprovedFocusIdentity = FocusIdentitySignature() ?? "unknown";
    }

    private ImperiumResponse? VerifyApprovalFocusUnchanged(ImperiumRequest req)
    {
        if (!BindsFocusedDestination(req)) return null;
        var expected = req.ApprovedFocusIdentity;
        if (expected == null)
        {
            // Approved top-level focus write without any bound identity must
            // fail closed; batch steps are checked by the per-step re-gate.
            if (req.PendingExecutionMarker == "imperium-daemon-approved"
                && req.InternalBatchBaselinesByIdentity == null)
                return Error("target_changed",
                    "Approval has no verified focus identity; the write was cancelled without input (request a new confirmation).");
            return null;
        }
        // Reject "unknown"/label-only identities and any actual focus change.
        if (!FocusProofPolicy.IsValidFocusIdentity(expected) || FocusIdentitySignature() != expected)
            return Error("target_changed",
                "Focused element changed while waiting for approval; the approved write was cancelled without typing (request a new confirmation for the current focus).");
        return null;
    }

    private void ShowPendingOverlay(PendingConfirmation rec, string detail)
    {
        try
        {
            var nowMs = Environment.TickCount64;
            // Panel detail is built ONLY from classifier/daemon facts
            // (BuildConfirmDetail): launch args, every risky batch step,
            // out_path writes. The agent-supplied Reason is deliberately
            // NOT shown as panel text — an agent could write "aman, sudah
            // disetujui user" there to mislead the approver (finding 7).
            _overlay.ShowConfirmation(
                "Konfirmasi diperlukan",
                detail,
                rec.Summary, rec.Reason,
                nowMs,
                (long)PendingConfirmationStore.ApproveDelay.TotalMilliseconds,
                (long)PendingConfirmationStore.TimeToLive.TotalMilliseconds);
            _onEvent?.Invoke("confirmation_pending");
        }
        catch { }
    }

    // Physical approve (WH_MOUSE_LL hook thread). The only execution path for a
    // Confirm action: approve in the store (1 s delay + 30 s expiry enforced
    // there), refocus the target window, verify identity, then execute once.
    private void OnPhysicalApprove(int x, int y)
    {
        var now = DateTimeOffset.UtcNow;
        var active = _pending.Active(now);
        if (active == null || active.Status != PendingStatus.Pending) return;
        _ = Task.Run(async () =>
        {
            try { await ApproveAndExecuteAsync(active.Id).ConfigureAwait(false); }
            catch { }
        });
    }

    private void OnPhysicalReject(int x, int y)
    {
        var now = DateTimeOffset.UtcNow;
        var active = _pending.Active(now);
        if (active == null) return;
        if (_pending.TryReject(active.Id, now, "rejected_by_user"))
        {
            _overlay.HideConfirmation();
            _onEvent?.Invoke("confirmation_rejected");
        }
    }

    internal async Task<ImperiumResponse?> ApproveAndExecuteAsync(string pendingId)
    {
        var now = DateTimeOffset.UtcNow;
        if (!_pending.TryApprove(pendingId, now, out var rec, out var failureCode) || rec == null)
        {
            if (rec != null && rec.Status == PendingStatus.Expired)
                _overlay.HideConfirmation();
            return new ImperiumResponse
            {
                Ok = false,
                Code = failureCode ?? "approve_failed",
                Error = "Approval fisik ditolak/tidak valid (terlalu cepat, sudah lewat, atau sudah diproses). " +
                        "Aksi tidak dijalankan.",
                PendingId = pendingId,
                PendingStatus = rec?.StatusName
            };
        }

        _overlay.HideConfirmation();
        try
        {
            // Refocus target window, then re-verify identity before executing.
            // Any mismatch cancels: the user may have switched windows while
            // the confirmation sat on screen.
            string? cancelReason = null;
            ImperiumResponse? result = null;
            var stored = rec.Request;
            if (rec.TargetHwnd.HasValue && rec.TargetHwnd.Value != 0)
            {
                bool focused;
                try { focused = WindowManager.FocusWindow(rec.TargetHwnd.Value); }
                catch { focused = false; }
                if (!focused)
                    cancelReason = "target_refocus_failed";
                else
                {
                    var freshFp = BuildTargetFingerprint(stored, rec.TargetHwnd);
                    if (freshFp == null || (rec.TargetFingerprint != null && freshFp != rec.TargetFingerprint))
                        cancelReason = "target_changed";
                }
            }
            else if (rec.TargetFingerprint != null)
            {
                var freshFp = BuildTargetFingerprint(stored, null);
                if (freshFp == null || freshFp != rec.TargetFingerprint)
                    cancelReason = "target_changed";
            }

            if (cancelReason != null)
            {
                _pending.CancelExecuting(rec.Id, DateTimeOffset.UtcNow, cancelReason);
                result = new ImperiumResponse
                {
                    Ok = false,
                    Code = cancelReason == "target_changed" ? "target_changed" : "target_refocus_failed",
                    Error = cancelReason == "target_changed"
                        ? "Target berubah sejak konfirmasi dibuat; aksi dibatalkan tanpa eksekusi."
                        : "Fokus ke window target gagal dipulihkan; aksi dibatalkan tanpa eksekusi.",
                    PendingId = rec.Id,
                    PendingStatus = PendingStatus.Cancelled.ToString().ToLowerInvariant()
                };
            }
            else
            {
                stored.PendingExecutionMarker = "imperium-daemon-approved";
                // B5: bind every focus-dependent untargeted keyboard step to
                // the focused element that exists at approval time (after the
                // window was refocused above); ExecuteCore verifies it again
                // immediately before typing/keying/pasting.
                StampApprovalFocusIdentity(stored);
                // Re-inject the creation-time per-step baselines (finding
                // 5/9) BY IDENTITY (finding 8): each stored step already
                // carries the map (stamped at creation, deep-cloned with
                // the pending); re-stamp from the record's snapshot so the
                // executor compares against exactly the approved levels.
                if (rec.BatchStepBaselines is Dictionary<string, string> map && map.Count > 0)
                {
                    stored.InternalBatchBaselinesByIdentity = map;
                    StampStepIdentities(stored, map);
                }
                result = await DispatchAsync(stored, acquireLock: true).ConfigureAwait(false);
                _overlay.SetStatus("READY", $"Pending executed: {rec.Summary}");
            }

            _pending.Complete(rec.Id, result.Ok, result.Code, result.Error, result.Message, DateTimeOffset.UtcNow);
            _onEvent?.Invoke("confirmation_executed");
            return result;
        }
        catch (Exception ex)
        {
            _pending.CancelExecuting(rec.Id, DateTimeOffset.UtcNow, "execution_error");
            _onEvent?.Invoke("confirmation_cancelled");
            return new ImperiumResponse
            {
                Ok = false,
                Code = "execution_error",
                Error = ex.Message,
                PendingId = rec.Id,
                PendingStatus = PendingStatus.Cancelled.ToString().ToLowerInvariant()
            };
        }
    }

    // DispatchAsync entry for the daemon's own approved execution. Runs the
    // stored request through ExecuteCore under the action lock; never goes
    // through the risk/freeze gate again (approval already happened).
    private ImperiumResponse ExecuteApprovedPending(ImperiumRequest req)
    {
        var cmd = (req.Command ?? string.Empty).Trim().ToLowerInvariant();
        if (_policy.IsStopped && StateChangingCommands.Contains(cmd))
            return Error("stopped", "Imperium is stopped by the kill-switch; approved pending tidak dijalankan.");
        if ((cmd is "batch" or "run") && req.Fast == true && req.Steps is { Count: > 0 })
            return RunFastBatch(req);
        return ExecuteCore(req, cmd);
    }

    private ImperiumResponse? ExpectPrecheckError(ImperiumRequest req, WindowInfo? expectWindow)
    {
        if (req.Expect == null) return null;
        var invalid = ValidateExpect(req.Expect, expectWindow);
        if (invalid != null) return invalid;
        req.Expect.AlreadyMet = _waiter.IsAlreadyMet(expectWindow!.Hwnd, req.Expect);
        return null;
    }

    private static ImperiumResponse? ValidateExpect(ExpectSpec expect, WindowInfo? window)
    {
        if (!TargetWaiter.HasCriteria(expect))
            return Error("invalid_expect", "'expect' must specify at least one of name, role, automation_id, value_contains.");
        return window == null
            ? Error("expect_window_not_found", "'expect' requires a resolvable target window; specify hwnd or app.")
            : null;
    }

    // Post-action verification: polls fresh snapshots of the target window
    // until the expect condition holds. Never retries the action itself.
    private ImperiumResponse ApplyExpect(ImperiumRequest req, WindowInfo? expectWindow, CancellationToken ct, ImperiumResponse success)
    {
        if (req.Expect == null) return success;
        if (expectWindow == null)
            return Error("expect_window_not_found", "'expect' requires a resolvable target window; specify hwnd or app.");
        bool satisfied = _waiter.WaitForExpect(expectWindow.Hwnd, req.Expect, ct);
        // Wide retry: the legacy waiter caps at 400 nodes, which cannot see
        // Gmail's compose (nodes ~250+) — an expect on it would time out
        // even though the node exists. One wide pass with the same timeout
        // so action expects stop being blind past the cap. The narrow
        // pass runs first (cheaper when the target is early in the tree).
        if (!satisfied)
        {
            int wideTimeout = TargetWaiter.ClampExpectTimeoutMs(req.Expect.TimeoutMs);
            satisfied = _waiter.WaitForExpectWide(expectWindow.Hwnd, req.Expect, wideTimeout, ct);
        }
        if (satisfied)
        {
            // The condition held before the action too, so it proves nothing about it.
            if (req.Expect.AlreadyMet)
                (success.Data ??= new())["expect_already_met"] = true;
            return success;
        }
        int timeoutMs = TargetWaiter.ClampExpectTimeoutMs(req.Expect.TimeoutMs);
        return Error("expect_failed", $"Expected condition was not met within {timeoutMs} ms after the action.");
    }

    /// <summary>Re-gate for a just-waited element (wait_target_ms paths):
    /// the element's OWN freshest UIA facts must pass the same rules the
    /// classifier applied at dispatch — dangerous/password labels Confirm,
    /// writes require a verified non-password input. Returns the refusal
    /// response, or null when the waited element is provably safe to act
    /// on. This is what makes the classification-time wait shortcut safe:
    /// safety is proven here, on the element actually acted upon.</summary>
    // Focus settling for writes that land in the focused element (adversarial
    // B7): SendInput clicks are processed asynchronously by the target window,
    // so the per-step gate can read the OLD focus while the type/paste input
    // is delivered to the NEW focus. Before typing/pasting untargeted text we
    // wait for focus to sit still for a minimum window; if focus does not
    // settle (still changing, unknown, or never stable within the deadline)
    // the write is REFUSED with zero input — no fail-open on timeout.
    private const int FocusSettleMinMs = 90;
    private const int FocusSettleMaxMs = 340;

    // Returns the settled runtime-id signature, or null when focus did not
    // settle (unknown/still changing/timeout).
    private static string? WaitForFocusSettle()
    {
        var tracker = new FocusProofPolicy.SettleTracker();
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < FocusSettleMaxMs)
        {
            Thread.Sleep(15);
            var sig = FocusIdentitySignature();
            if (tracker.Observe(sig, sw.ElapsedMilliseconds)) return sig;
        }
        return null;
    }

    private ImperiumResponse? RecheckFocusedWriteSafe(ImperiumRequest req, string action)
    {
        var settled = WaitForFocusSettle();
        if (settled == null)
            return Error("target_not_focused",
                $"Focused {action} target did not settle to a known element within {FocusSettleMaxMs} ms; nothing was written (fail-closed).");
        // An approved pending whose creation-time fingerprint (including this
        // exact focused element) already matched at approval: the user
        // approved writing into THIS focus, even if its label is risky
        // (e.g. typing "XYZ" into a field named "Delete filter").
        if (req.ApprovedFocusIdentity != null && BindsFocusedDestination(req))
        {
            if (FocusProofPolicy.IsValidFocusIdentity(req.ApprovedFocusIdentity) && settled == req.ApprovedFocusIdentity) return null;
            return Error("target_changed",
                "Focused element changed after approval; nothing was written. Request a new confirmation for the current focus.");
        }
        var probe = new ImperiumRequest
        {
            Command = action == "paste" ? "paste" : "type",
            Hwnd = req.Hwnd,
            App = req.App,
            Text = req.Text ?? string.Empty
        };
        FillFocusedFacts(probe);
        var verdict = ConfirmationGate.Apply(RiskClassifier.Classify(probe), _policy.Policy);
        if (verdict.Level == RiskLevel.Safe) return null;
        // Approved batch step whose user-approved level for THIS identity
        // covers the live focus verdict (same identity-bound baseline rule as
        // GateStepAtExecution; never allows an escalation).
        if (req.PendingExecutionMarker == "imperium-daemon-approved"
            && req.InternalBatchBaselinesByIdentity is { Count: > 0 } baselines
            && baselines.TryGetValue(RiskClassifier.StepIdentity(req), out var approvedName)
            && verdict.Level <= ParseLevel(approvedName))
            return null;
        var focusDesc = $"name='{probe.FocusedName}' aid='{probe.FocusedAutomationId}' pw={probe.FocusedIsPassword?.ToString() ?? "null"} input={probe.FocusedIsInput?.ToString() ?? "null"}";
        return Error(verdict.Level == RiskLevel.Block ? "blocked" : "confirmation_required",
            $"Execution re-gate for focused {action} ({focusDesc}): {verdict.Reason} Nothing was written. " +
            "Submit a new request so the user approves the fresh focus/target.");
    }

    // Strict focus proof (QC Round 3): the focused element must be the bound
    // control by UIA runtime id, or (only for a ComboBox bound element) its
    // proven inner Edit descendant found by walking the UIA parent chain.
    // Labels/role/aid alone and unknown runtime ids never match.
    private static bool FocusMatchesElement(System.Windows.Automation.AutomationElement expected)
    {
        try
        {
            var focused = UiaEngine.FocusedElement();
            if (focused == null) return false;
            var expRid = UiaEngine.RuntimeIdOf(expected);
            var gotRid = UiaEngine.RuntimeIdOf(focused);
            bool comparable = !string.IsNullOrEmpty(expRid) && !string.IsNullOrEmpty(gotRid);
            bool exact = comparable && expRid == gotRid;
            bool comboAncestor = false;
            if (comparable && !exact)
            {
                var er = UiaEngine.RoleOf(expected);
                var fr = UiaEngine.RoleOf(focused);
                if (string.Equals(er, "ComboBox", StringComparison.OrdinalIgnoreCase)
                    && string.Equals(fr, "Edit", StringComparison.OrdinalIgnoreCase)
                    && UiaEngine.ReadIsPassword(focused) != true)
                {
                    try
                    {
                        var walker = System.Windows.Automation.TreeWalker.ControlViewWalker;
                        var cur = walker.GetParent(focused);
                        for (int i = 0; i < 4 && cur != null; i++)
                        {
                            if (UiaEngine.RuntimeIdOf(cur) == expRid) { comboAncestor = true; break; }
                            cur = walker.GetParent(cur);
                        }
                    }
                    catch { comboAncestor = false; }
                }
            }
            return FocusProofPolicy.ProvesTarget(comparable, exact, comboAncestor);
        }
        catch { return false; }
    }

    private static bool WaitForFocusOnElement(System.Windows.Automation.AutomationElement expected, int timeoutMs = 300)
    {
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < timeoutMs)
        {
            if (FocusMatchesElement(expected)) return true;
            Thread.Sleep(15);
        }
        return FocusMatchesElement(expected);
    }

    // Stronger check for the search composite before Enter: the CONCRETE
    // bound search input must hold live keyboard focus by UIA runtime id
    // (or proven ComboBox descendant); labels/unknown ids never match.
    private static bool SearchInputIsFocused(UiNode input, System.Windows.Automation.AutomationElement boundElement) =>
        FocusMatchesElement(boundElement);

    private static bool WaitForSearchInputFocus(UiaEngine.CachedEntry entry, int timeoutMs = 300)
    {
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < timeoutMs)
        {
            if (SearchInputIsFocused(entry.Node, entry.Element)) return true;
            Thread.Sleep(15);
        }
        return SearchInputIsFocused(entry.Node, entry.Element);
    }

    private ImperiumResponse? VerifyWaitedElementSafe(UiaEngine.CachedEntry waited, string action, long? topHwnd = null)
    {
        var probe = new ImperiumRequest
        {
            Command = action == "set_value" ? "set_value" : action,
            Id = waited.Node.Id,
            ResolvedName = waited.Node.Name,
            ResolvedAutomationId = waited.Node.AutomationId,
            ResolvedRole = waited.Node.Role,
            ResolvedIsPassword = waited.Node.IsPassword ?? UiaEngine.ReadIsPassword(waited.Element),
            ResolvedIsInput = IsInputRole(waited.Node.Role),
            Text = action == "click" ? null : string.Empty
        };
        FillDialogContext(probe, waited, topHwnd);
        var verdict = ConfirmationGate.Apply(RiskClassifier.Classify(probe), _policy.Policy);
        if (verdict.Level == RiskLevel.Safe) return null;
        return Error(verdict.Level == RiskLevel.Block ? "blocked" : "confirmation_required",
            $"Waited element '{waited.Node.Name}' did not pass re-gate ({verdict.Reason}); nothing acted on. " +
            "Submit as a new request so the user approves the fresh facts.");
    }

    private static void FillDialogContext(ImperiumRequest req, UiaEngine.CachedEntry entry, long? topHwnd)
    {
        // Walking ancestors is expensive on Chromium. Only a click whose
        // label could qualify for the existing exception needs that proof.
        if (req.Command?.Trim().ToLowerInvariant() is not ("click" or "double_click" or "right_click")
            || !RiskClassifier.IsDialogCloseCandidate(entry.Node.Name, entry.Node.AutomationId)) return;
        (req.ResolvedIsInDialog, req.ResolvedIsTopLevelWindow, req.ResolvedContainerRole, req.ResolvedContainerName)
            = UiaEngine.ContainerContext(entry.Element, topHwnd);
    }

    private static bool TargetedByNameRoleAutomationId(ImperiumRequest req) =>
        !string.IsNullOrEmpty(req.Name) || !string.IsNullOrEmpty(req.Role) || !string.IsNullOrEmpty(req.AutomationId);

    /// <summary>
    /// search composite (standalone command, daemon batch step, legacy or
    /// approved-pending batch step): fill the page's own search box with
    /// step.Text and, unless Mode="fill", submit it. Resolution runs entirely
    /// in-daemon on a fresh wide snapshot (3000 nodes, depth 24):
    ///   1. a unique actionable input (Edit/ComboBox/SearchBox) whose OWN UIA
    ///      name/automation-id proves search semantics, not password-labelled,
    ///      not browser omnibox/tab-search chrome; explicit automation_id/name
    ///      selectors narrow the search-semantics pool only (an arbitrary
    ///      "Message"/"Notes" Edit can never match);
    ///   2. else click a unique page search-opener button (browser tab-search
    ///      chrome, "Clear search", "Search history" etc. excluded) and poll
    ///      bounded for the input it opens; ambiguity refuses, a missing box
    ///      refuses honestly (search_box_not_found) instead of typing blind.
    /// The chosen element is re-resolved live and re-gated on its own facts
    /// (VerifyWaitedElementSafe) before any input. Submit mode (default) is
    /// classified Confirm because it presses Enter: it physically focuses the
    /// verified box, writes the query through ExecuteCore set_value, then
    /// presses Enter through ExecuteCore key (policy, kill-switch and expect
    /// machinery unchanged); Mode="fill" writes only. Internal requests carry
    /// the approved-pending marker so an approved batch never freezes itself.
    /// </summary>
    private ImperiumResponse ExecuteSearch(ImperiumRequest step, string? boundFrame,
        out string? newBoundFrame, out string? note)
    {
        newBoundFrame = null;
        note = null;
        _ = boundFrame; // search always re-snapshots the live page itself
        var textError = SearchPlanner.QueryTextError(step.Text);
        if (textError == "missing_text")
            return Error("missing_text", "search needs a non-empty query in 'text'.");
        if (textError != null)
            return Error(textError, "search query must be a single line (no CR/LF); nothing typed or submitted.");
        var query = step.Text!;
        bool fillOnly = SearchPlanner.IsFillOnlyMode(step.Mode);
        if (!step.Hwnd.HasValue && string.IsNullOrWhiteSpace(step.App))
            return Error("window_not_found", "search requires an explicit hwnd or app; nothing typed or submitted.");
        var win = ResolveWindow(step.Hwnd, step.App);
        if (win == null) return Error("window_not_found", "Window not found.");
        if (_policy.IsStopped)
            return Error("stopped", "Imperium is stopped by the kill-switch; search not started.");
        var marker = step.PendingExecutionMarker;

        // Policy for the real window process before any snapshot-driven
        // action: a ClickOnly app can open a search box but may not receive
        // text, so refuse the whole composite up front instead of clicking an
        // opener and failing afterwards.
        var policyCheck = _policy.CheckApp(win.Process, isTextOrKeyInput: true);
        if (!policyCheck.Allowed) return Error("policy_blocked", policyCheck.Reason!);

        if (win.IsMinimized)
        {
            var restoreResp = ExecuteCore(new ImperiumRequest
            {
                Command = "window_state", Hwnd = win.Hwnd, State = "restore", PendingExecutionMarker = marker
            }, "window_state");
            if (!restoreResp.Ok) return restoreResp;
            Thread.Sleep(250);
            win = ResolveWindow(step.Hwnd, step.App) ?? win;
        }

        UiaEngine.WindowCache Snap(long hwnd)
        {
            // Round 4 design correction: when the step carries a scope/ancestor
            // selector, the subtree CacheRequest walk is scoped to that
            // ancestor instead of the whole window.
            if (!string.IsNullOrWhiteSpace(step.ScopeRole) || !string.IsNullOrWhiteSpace(step.ScopeName)
                || !string.IsNullOrWhiteSpace(step.ScopeAutomationId))
                return _uia.SnapshotScoped(hwnd, step.ScopeRole, step.ScopeName, step.ScopeAutomationId,
                    maxNodes: 3000, maxDepth: 24, timeoutMs: 2500).Cache;
            var (c, _, _) = _uia.Snapshot(hwnd, maxNodes: 3000, maxDepth: 24, timeoutMs: 2500, forceRefresh: true);
            return c;
        }

        var resolveSw = Stopwatch.StartNew();
        UiaEngine.WindowCache? cache = null;
        UiNode? input = null;
        bool openerClicked = false;
        while (true)
        {
            if (_policy.IsStopped)
                return Error("stopped", "Imperium is stopped by the kill-switch; search halted.");
            cache = Snap(win.Hwnd);
            newBoundFrame = cache.FrameToken;
            input = SearchPlanner.FindInput(cache.Nodes, step.AutomationId, step.Name, out bool ambInput);
            if (ambInput)
                return Error("ambiguous_target", "Several search boxes match; specify name/automation_id to disambiguate.");
            if (input != null) break;

            var opener = SearchPlanner.FindOpener(cache.Nodes, out bool ambOpener);
            if (ambOpener)
                return Error("ambiguous_target", "Several search opener buttons match; open the search box and target it by name/automation_id.");
            if (opener != null && !openerClicked)
            {
                var openerEntry = _uia.Resolve(win.Hwnd, id: opener.Id, frameToken: cache.FrameToken);
                if (openerEntry == null)
                    return Error("target_not_found", $"Search opener '{opener.Name}' could not be re-resolved live; refusing.");
                if (!RiskClassifier.IsSearchBoxLabel(openerEntry.Node.Name, openerEntry.Node.AutomationId)
                    || SearchPlanner.IsBrowserChromeLabel(openerEntry.Node.Name))
                    return Error("target_not_found", $"Element '{openerEntry.Node.Name}' is not a verified search opener; refusing.");
                var openerRefused = VerifyWaitedElementSafe(openerEntry, "click", win.Hwnd);
                if (openerRefused != null) return openerRefused;
                var openStep = new ImperiumRequest
                {
                    Command = "click", Hwnd = win.Hwnd, Id = opener.Id, FrameToken = cache.FrameToken,
                    Semantic = true, PendingExecutionMarker = marker, Reason = "search: open search box"
                };
                var openResp = ExecuteCore(openStep, "click");
                if (!openResp.Ok) return openResp;
                note = $"opened_via:{opener.Name}";
                openerClicked = true;
                // Dialogs render asynchronously (GitHub quick search needs
                // ~1-2 s): poll fresh snapshots within a bounded budget
                // instead of one instant look; never type blind.
                var pollSw = Stopwatch.StartNew();
                while (pollSw.ElapsedMilliseconds < 2500)
                {
                    Thread.Sleep(25);
                    if (_policy.IsStopped)
                        return Error("stopped", "Imperium is stopped by the kill-switch; search halted.");
                    cache = Snap(win.Hwnd);
                    newBoundFrame = cache.FrameToken;
                    input = SearchPlanner.FindInput(cache.Nodes, step.AutomationId, step.Name, out bool ambAfter);
                    if (ambAfter)
                        return Error("ambiguous_target", "Several search boxes appeared; specify name/automation_id to disambiguate.");
                    if (input != null) break;
                }
                if (input == null)
                    return Error("search_box_not_found", "Search opener clicked but no search input appeared within 2500 ms.");
                break;
            }
            // Page may still be rendering (launch/find just returned): poll
            // briefly for either the input or an opener to appear.
            if (resolveSw.ElapsedMilliseconds >= 1200) break;
            Thread.Sleep(25);
        }
        if (input == null)
            return Error("search_box_not_found", "No search input and no search opener button on this page.");

        // Re-resolve the chosen node LIVE from its bound frame and re-gate on
        // the element's own fresh UIA facts before any input is delivered.
        var entry = _uia.Resolve(win.Hwnd, id: input.Id, frameToken: cache!.FrameToken);
        if (entry == null)
            return Error("target_not_found", $"Search input '{input.Name}' could not be re-resolved live; refusing.");
        if (!RiskClassifier.IsSearchBoxLabel(entry.Node.Name, entry.Node.AutomationId)
            || RiskClassifier.IsBrowserOmniboxLabel(entry.Node.Name, entry.Node.AutomationId)
            || !SearchPlanner.IsInputRole(entry.Node.Role)
            || SearchPlanner.IsBrowserChromeLabel(entry.Node.Name))
            return Error("target_not_found", $"Element '{entry.Node.Name}' is not a verified search input; refusing.");
        var refused = VerifyWaitedElementSafe(entry, "set_value", win.Hwnd);
        if (refused != null) return refused;

        if (!fillOnly)
        {
            // Physically click the verified search box first so keyboard focus
            // is in it before Enter: ValuePattern.SetValue does not move focus,
            // and a blind Enter would go to whatever previously held focus.
            // Refuse when the target window cannot be brought to the
            // foreground: a coordinate click on an unfocused/covered window
            // could land on a different window above it.
            bool foreground = WindowManager.FocusWindow(win.Hwnd);
            try { foreground = foreground && NativeMethods.GetForegroundWindow().ToInt64() == win.Hwnd; }
            catch { foreground = false; }
            if (!foreground)
                return Error("target_not_focused",
                    "Target window could not be brought to the foreground; no focus click or Enter was sent (nothing typed).");
            var focusStep = new ImperiumRequest
            {
                Command = "click", Hwnd = win.Hwnd, Id = entry.Node.Id, FrameToken = cache.FrameToken,
                PendingExecutionMarker = marker, Reason = "search: focus input"
            };
            var focusResp = ExecuteCore(focusStep, "click");
            if (!focusResp.Ok) return focusResp;
            // Prove the concrete bound input now holds focus before typing.
            if (!WaitForSearchInputFocus(entry, 300))
                return Error("target_not_focused",
                    $"Search input '{entry.Node.Name}' did not take keyboard focus; nothing typed and Enter not sent.");
        }

        var setStep = new ImperiumRequest
        {
            Command = "set_value", Hwnd = win.Hwnd, Id = entry.Node.Id, FrameToken = cache.FrameToken,
            Name = entry.Node.Name, Role = entry.Node.Role, AutomationId = entry.Node.AutomationId,
            Text = query, Expect = fillOnly ? step.Expect : null,
            PendingExecutionMarker = marker, Reason = "search: fill query"
        };
        var setResp = ExecuteCore(setStep, "set_value");
        if (!setResp.Ok) return setResp;
        if (!string.IsNullOrEmpty(setResp.FrameToken)) newBoundFrame = setResp.FrameToken;

        if (fillOnly)
            return new ImperiumResponse
            {
                Ok = true, Window = win, FrameToken = newBoundFrame, NodeCount = cache.Nodes.Count,
                Message = $"Filled search '{entry.Node.Name}' without submitting."
            };

        // QC: a focus click + set_value do not prove which control receives
        // Enter. Verify the bound search input itself holds LIVE keyboard
        // focus (runtime-id identity) immediately before sending Enter. If
        // focus slipped, refuse WITHOUT clicking stale coordinates and
        // WITHOUT sending Enter — the query stays filled but unsubmitted.
        if (!SearchInputIsFocused(entry.Node, entry.Element))
            return Error("target_not_focused",
                $"Search input '{entry.Node.Name}' does not hold keyboard focus before Enter; no click or Enter was sent (query filled, not submitted).");
        try
        {
            if (NativeMethods.GetForegroundWindow().ToInt64() != win.Hwnd)
                return Error("target_not_focused",
                    "Target window is not foreground before Enter; Enter was not sent (query filled, not submitted).");
        }
        catch { }

        var expectedFocusRid = UiaEngine.RuntimeIdOf(entry.Element);
        if (string.IsNullOrEmpty(expectedFocusRid))
            return Error("target_not_focused",
                "Search input has no UIA runtime id; Enter was not sent (query filled, not submitted).");
        var keyStep = new ImperiumRequest
        {
            Command = "key", Hwnd = win.Hwnd, Keys = "enter", Expect = step.Expect,
            PendingExecutionMarker = marker, Reason = "search: submit query",
            InternalFocusVerified = true,
            InternalExpectedFocusRuntimeId = expectedFocusRid
        };
        var keyResp = ExecuteCore(keyStep, "key");
        if (!keyResp.Ok) return keyResp;
        if (!string.IsNullOrEmpty(keyResp.FrameToken)) newBoundFrame = keyResp.FrameToken;
        return new ImperiumResponse
        {
            Ok = true, Window = win, FrameToken = newBoundFrame, NodeCount = cache.Nodes.Count,
            Message = $"Searched via '{entry.Node.Name}'."
        };
    }


    /// <summary>
    /// attach_file composite (batch step, in-daemon picker drive):
    /// click Attach files in the compose window, wait IN-DAEMON for the
    /// Windows file picker to appear, focus it, set the File name: field to
    /// step.Text (absolute path, backslash form), click Open, then wait
    /// IN-DAEMON for the attachment chip in the compose. Replaces the old
    /// outer recipe's locate-picker + batch B calls (one spawn + one apps
    /// round trip). File validation: the picker itself rejects invalid
    /// names (its controls disable and an error text appears); the
    /// wait_for chip step then times out honestly instead of pretending.
    /// The Attach click is name-resolved + re-gated like any named step;
    /// filename/Open steps run through ExecuteCore on the picker window
    /// (their own policy/expect machinery unchanged).
    /// </summary>
    private ImperiumResponse ExecuteAttachFile(ImperiumRequest step, string? boundFrame,
        out string? newBoundFrame, out string? note)
    {
        newBoundFrame = null;
        note = null;
        var path = (step.Text ?? string.Empty).Trim();
        if (path.Length == 0)
            return Error("missing_text", "attach_file needs the absolute file path in 'text'.");
        var leaf = System.IO.Path.GetFileName(path);
        var win = ResolveWindow(step.Hwnd, step.App);
        if (win == null) return Error("window_not_found", "Window not found.");

        // QC-E (Round 3): capture the picker windows that ALREADY exist and
        // the pre-attach chips in this compose window BEFORE clicking Attach.
        // A stale already-open picker must never satisfy picker_not_found, and
        // a pre-existing same-leaf chip must never prove the new attach.
        var preSnap = _uia.Snapshot(win.Hwnd, maxNodes: 3000, maxDepth: 24, timeoutMs: 2500, forceRefresh: true).Cache;
        int preChips = AttachEvidence.CountSameDraftAttachmentChips(preSnap?.Nodes ?? new List<UiNode>(), leaf);
        var stalePickers = WindowManager.ListWindows()
            .Where(w => w.Title != null && w.Title.Contains("wants to open", StringComparison.OrdinalIgnoreCase))
            .Select(w => w.Hwnd).ToHashSet();

        // 1) Click Attach files (named resolution + re-gate, same as batch).
        var attachStep = new ImperiumRequest
        {
            Command = "click", Hwnd = win.Hwnd, Role = "Button", Name = "Attach files",
            Semantic = true, PickLast = step.PickLast ?? true,
            PendingExecutionMarker = step.PendingExecutionMarker
        };
        var refusal = ResolveNamedStepTarget(attachStep, boundFrame, out var f1, out var n1);
        if (!string.IsNullOrEmpty(f1)) newBoundFrame = f1;
        if (refusal != null) return refusal;
        note = n1;
        long attachClickedMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var clickResp = ExecuteCore(attachStep, "click");
        if (!clickResp.Ok) return clickResp;

        // 2) Wait in-daemon for a NEWLY OPENED, owner-bound picker top-level
        // window. A picker that was already open before the click (stale from
        // an earlier run) or a dialog belonging to an unrelated process is
        // skipped; only a fresh window of the compose process (or a known
        // shell host for Open-with dialogs) is accepted.
        long pickerHwnd = 0;
        string? pickerProc = null;
        var pickerSw = Stopwatch.StartNew();
        int skippedStale = 0;
        while (pickerSw.ElapsedMilliseconds < 12000)
        {
            var wins = WindowManager.ListWindows();
            foreach (var w in wins)
            {
                if (w.Title == null || !w.Title.Contains("wants to open", StringComparison.OrdinalIgnoreCase)) continue;
                long appearedAfterClickMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - attachClickedMs;
                bool freshBound = AttachEvidence.IsFreshOwnerBoundPicker(
                    w.Hwnd, stalePickers, appearedAfterClickMs, w.Process, win.Process, allowShellHost: true);
                if (!freshBound) { if (stalePickers.Contains(w.Hwnd)) skippedStale++; continue; }
                pickerHwnd = w.Hwnd;
                pickerProc = w.Process;
                break;
            }
            if (pickerHwnd != 0) break;
            Thread.Sleep(50);
        }
        if (pickerHwnd == 0)
            return Error("picker_not_found", skippedStale > 0
                ? "No NEW file picker appeared within 12000 ms after Attach click (only stale picker(s) already open before the click were present; refusing to drive them)."
                : "File picker window did not appear within 12000 ms after Attach click.");
        note = (note == null ? string.Empty : note + ";") + $"picker_hwnd={pickerHwnd}";
        if (!string.IsNullOrEmpty(pickerProc)) note += $";picker_proc={pickerProc}";
        if (skippedStale > 0) note += $";stale_pickers_skipped={skippedStale}";
        WindowManager.FocusWindow(pickerHwnd);

        // 3) Set File name: by name resolution on the picker frame.
        var setStep = new ImperiumRequest
        {
            Command = "set_value", Hwnd = pickerHwnd, Role = "Edit", Name = "File name:",
            Text = path,
            PendingExecutionMarker = step.PendingExecutionMarker,
            Expect = new ExpectSpec { Name = "File name:", Role = "Edit", ValueContains = leaf, TimeoutMs = 4000 }
        };
        var setRefusal = ResolveNamedStepTarget(setStep, null, out var f2, out _);
        if (setRefusal != null) return setRefusal;
        var setResp = ExecuteCore(setStep, "set_value");
        if (!setResp.Ok) return setResp;
        if (!string.IsNullOrEmpty(f2)) newBoundFrame = f2;

        // 4) Click Open (named, re-gated).
        var openStep = new ImperiumRequest
        {
            Command = "click", Hwnd = pickerHwnd, Role = "Button", Name = "Open", Semantic = true,
            PendingExecutionMarker = step.PendingExecutionMarker
        };
        var openRefusal = ResolveNamedStepTarget(openStep, newBoundFrame, out var f3, out _);
        if (openRefusal != null) return openRefusal;
        long openClickedMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var openResp = ExecuteCore(openStep, "click");
        if (!openResp.Ok) return openResp;

        // 5) Wait in-daemon for a FRESH attachment chip in the SAME compose
        // draft (QC-E Round 3): the chip must appear in win.Hwnd after the
        // Open click, match the exact leaf token, and the count must exceed
        // the pre-attach count in this same window. A chip that was already
        // there before, or a node from another window, never proves attach.
        var ct = _policy.BeginAction("Attach verify");
        try
        {
            bool ok = false;
            ImperiumResponse? last = null;
            var verifySw = Stopwatch.StartNew();
            while (verifySw.ElapsedMilliseconds < 10000)
            {
                ct.ThrowIfCancellationRequested();
                var cap = _uia.Snapshot(win.Hwnd, maxNodes: 3000, maxDepth: 24, timeoutMs: 2500, forceRefresh: true);
                long capturedMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                if (AttachEvidence.HasFreshSameDraftAttachmentChip(cap.Cache.Nodes, cap.Cache.Hwnd, win.Hwnd, leaf,
                        capturedMs, openClickedMs, preChips))
                {
                    newBoundFrame = cap.Cache.FrameToken;
                    ok = true;
                    last = new ImperiumResponse
                    {
                        Ok = true, Window = win, FrameToken = cap.Cache.FrameToken,
                        NodeCount = cap.Cache.Nodes.Count,
                        Message = $"Attached '{leaf}' via in-daemon picker (fresh same-draft chip verified)."
                    };
                    break;
                }
                Thread.Sleep(200);
            }
            if (!ok || last == null)
                return Error("expect_failed", $"Fresh attachment chip '{leaf}' did not appear in this compose draft within 10000 ms after Open (file rejected, stale chip, or wrong path?).");
            return last;
        }
        finally { _policy.EndAction(); }
    }


    /// <summary>
    /// In-daemon batch runner (recipes/next-task-batch.md). One HTTP call
    /// executes the whole step list inside the daemon — no CLI spawn, no
    /// LLM round trip between steps. The legacy ExecuteCore batch also ran
    /// in-process, but its per-step gate needs facts enriched per frame;
    /// this runner keeps the interactive recipe semantics without process
    /// churn: find refreshes the bound frame; name-targeted actions resolve
    /// on the current frame in-process and are re-gated on the exact element
    /// (VerifyWaitedElementSafe, the wait_target_ms pattern); id steps go
    /// through ordinary ExecuteCore; expect/wait_for poll in-daemon;
    /// diff-after attaches a diff to action steps. Stops at the first
    /// failed step. Reached only when step 1 is 'find' (DispatchAsync
    /// hook): the legacy pass that ran before it delivered no input,
    /// because a leading find step is a read-only snapshot there.
    /// </summary>
    private ImperiumResponse RunDaemonBatch(ImperiumRequest req)
    {
        var batchSw = Stopwatch.StartNew();
        var steps = req.Steps!;
        // Same policy cap as the legacy ExecuteCore batch loop: the find-first
        // fast path must not become a way around max_batch_steps.
        int batchLimit = _policy.Policy.MaxBatchSteps;
        if (steps.Count > batchLimit)
            return Error("batch_too_large", $"Batch exceeds max_batch_steps ({batchLimit}).");
        var results = new List<ImperiumResponse>(steps.Count);
        var ledger = new List<Dictionary<string, object?>>();
        string? boundFrame = null;
        string? lastDiff = null;
        int completed = 0;
        bool halted = false;

        for (int i = 0; i < steps.Count; i++)
        {
            var raw = steps[i];
            var scmd = (raw.Command ?? "").Trim().ToLowerInvariant();
            var step = CloneStepForBatch(raw, req);
            if (step.FrameToken == null && boundFrame != null && scmd != "find" && !step.Id.HasValue)
                step.FrameToken = boundFrame;
            if (req.PendingExecutionMarker != null)
                step.PendingExecutionMarker = req.PendingExecutionMarker;

            double startMs = Math.Round(batchSw.Elapsed.TotalMilliseconds, 2);
            var stepSw = Stopwatch.StartNew();
            ImperiumResponse sresp;
            string? resolveNote = null;
            var stepVerdict = GateStepAtExecution(step, i);
            if (stepVerdict != null)
            {
                sresp = new ImperiumResponse
                {
                    Ok = false,
                    Code = stepVerdict.Level == RiskLevel.Block ? "blocked" : "confirmation_required",
                    Error = $"Batch halted at step {i + 1}/{steps.Count}: {stepVerdict.Summary} \u2014 {stepVerdict.Reason}",
                    Message = stepVerdict.Summary
                };
            }
            else if (scmd == "attach_file" && stepVerdict == null)
            {
                sresp = ExecuteAttachFile(step, boundFrame, out var af, out resolveNote);
                if (!string.IsNullOrEmpty(af)) boundFrame = af;
            }
            else if (scmd == "search" && stepVerdict == null)
            {
                sresp = ExecuteSearch(step, boundFrame, out var sf, out resolveNote);
                if (!string.IsNullOrEmpty(sf)) boundFrame = sf;
            }
            else if (scmd is "click" or "double_click" or "right_click" or "set_value" or "type" or "paste"
                && TargetedByNameRoleAutomationId(step) && !step.Id.HasValue)
            {
                sresp = ResolveNamedStepTarget(step, boundFrame, out var newFrame, out resolveNote)
                    ?? ExecuteCore(step, scmd);
                if (!string.IsNullOrEmpty(newFrame)) boundFrame = newFrame;
                if (sresp.Ok && step.DiffAfter == true)
                {
                    try { AttachPostActionDiff(step, sresp); } catch { }
                }
            }
            else if (scmd == "attach_file")
            {
                // In-daemon picker composite (see ExecuteAttachFile).
                sresp = ExecuteAttachFile(step, boundFrame, out var attachFrame, out resolveNote);
                if (!string.IsNullOrEmpty(attachFrame)) boundFrame = attachFrame;
            }
            else
            {
                sresp = ExecuteCore(step, scmd);
                if (sresp.Ok && step.DiffAfter == true && IsDiffAfterCommand(scmd))
                {
                    try { AttachPostActionDiff(step, sresp); } catch { }
                }
            }
            stepSw.Stop();
            sresp.ElapsedMs = Math.Round(stepSw.Elapsed.TotalMilliseconds, 2);
            sresp.State = _policy.State;
            if (!string.IsNullOrEmpty(sresp.FrameToken)) boundFrame = sresp.FrameToken;
            if (!string.IsNullOrEmpty(sresp.DiffText)) lastDiff = sresp.DiffText;
            results.Add(sresp);
            ledger.Add(new Dictionary<string, object?>
            {
                ["step"] = i + 1, ["command"] = scmd, ["ok"] = sresp.Ok,
                ["code"] = sresp.Code, ["elapsed_ms"] = sresp.ElapsedMs,
                ["start_ms"] = startMs,
                ["end_ms"] = Math.Round(batchSw.Elapsed.TotalMilliseconds, 2),
                ["nodes"] = sresp.NodeCount, ["resolve"] = resolveNote
            });
            if (sresp.Ok) completed++;
            else { halted = true; break; }
        }

        var resp = new ImperiumResponse
        {
            Ok = !halted && completed == steps.Count,
            CompletedSteps = completed,
            StepResults = results,
            Message = $"Completed {completed}/{steps.Count} batch steps."
        };
        (resp.Data ??= new Dictionary<string, object?>())["ledger"] = ledger;
        if (lastDiff != null) resp.DiffText = lastDiff;
        if (boundFrame != null) resp.FrameToken = boundFrame;
        if (halted && results.Count > 0)
        {
            resp.Code = results[^1].Code;
            resp.Error = results[^1].Error;
        }
        return resp;
    }

    /// <summary>Clone one batch step with batch-level hwnd/app inherited, so
    /// per-step binding never mutates the caller's objects.</summary>
    internal static ImperiumRequest CloneStepForBatch(ImperiumRequest raw, ImperiumRequest parent)
    {
        var clone = new ImperiumRequest
        {
            Command = raw.Command, Hwnd = raw.Hwnd ?? parent.Hwnd, App = raw.App ?? parent.App,
            Id = raw.Id, FrameToken = raw.FrameToken, Name = raw.Name, Role = raw.Role,
            AutomationId = raw.AutomationId, Text = raw.Text, Keys = raw.Keys, Query = raw.Query,
            Semantic = raw.Semantic, Double = raw.Double, Button = raw.Button, Clicks = raw.Clicks,
            X = raw.X, Y = raw.Y, ToX = raw.ToX, ToY = raw.ToY, Delta = raw.Delta, DeltaX = raw.DeltaX,
            MaxNodes = raw.MaxNodes, MaxDepth = raw.MaxDepth, TimeoutMs = raw.TimeoutMs, SettleMs = raw.SettleMs,
            IntervalMs = raw.IntervalMs, ForceRefresh = raw.ForceRefresh, ReturnTree = raw.ReturnTree,
            ReturnDiff = raw.ReturnDiff, IncludeImage = raw.IncludeImage, SaveImage = raw.SaveImage,
            OutPath = raw.OutPath, Format = raw.Format, Quality = raw.Quality, MaxWidth = raw.MaxWidth,
            Compact = raw.Compact, DiffAfter = raw.DiffAfter, Expect = raw.Expect, WaitFor = raw.WaitFor,
            ValueContains = raw.ValueContains,
            PickLast = raw.PickLast,
            ShowTiming = raw.ShowTiming ?? parent.ShowTiming,
            ScopeRole = raw.ScopeRole, ScopeName = raw.ScopeName, ScopeAutomationId = raw.ScopeAutomationId,
            ApprovedFocusIdentity = raw.ApprovedFocusIdentity,
            WaitTargetMs = raw.WaitTargetMs, Steps = raw.Steps, StopOnError = raw.StopOnError,
            Reason = raw.Reason, Mode = raw.Mode, Enabled = raw.Enabled, Animate = raw.Animate,
            State = raw.State, Width = raw.Width, Height = raw.Height, Region = raw.Region,
            MinChangeRatio = raw.MinChangeRatio, UntilText = raw.UntilText, UntilGoneText = raw.UntilGoneText,
            Color = raw.Color, ColorTolerance = raw.ColorTolerance, Source = raw.Source, Items = raw.Items,
            Points = raw.Points, Frames = raw.Frames, DrawSom = raw.DrawSom, RestoreFocus = raw.RestoreFocus,
            Policy = raw.Policy, PendingId = raw.PendingId, AgentId = raw.AgentId, Args = raw.Args
        };
        // A step whose parent batch is arriving through approved-pending
        // re-entry: inherit its InternalBatchBaselinesByIdentity (identity
        // bound, never parent index).
        if (raw.InternalBatchBaselinesByIdentity != null)
        {
            var map = raw.InternalBatchBaselinesByIdentity;
            void Stamp(ImperiumRequest s)
            {
                s.InternalBatchBaselinesByIdentity ??= map;
                if (s.Steps != null) foreach (var sub in s.Steps) Stamp(sub);
            }
            Stamp(clone);
        }
        return clone;
    }

    /// <summary>Resolve a name/role/automation-id action step against the
    /// batch's bound frame (fresh wide snapshot if unbound), re-gate the
    /// exact element, stamp id+frame_token. Returns a refusal response, or
    /// null when resolution passed. Ambiguity refuses: acting on a guess is
    /// worse than halting (wait_target semantics).</summary>
    private ImperiumResponse? ResolveNamedStepTarget(ImperiumRequest step, string? boundFrame,
        out string? newBoundFrame, out string? note)
    {
        newBoundFrame = null;
        note = null;
        var win = ResolveWindow(step.Hwnd, step.App);
        if (win == null) return Error("window_not_found", "Window not found.");
        var nodes = boundFrame != null ? _uia.FrameNodes(boundFrame, win.Hwnd) : null;
        string frameUsed = boundFrame ?? string.Empty;
        if (nodes == null)
        {
            var (cache, _, _) = _uia.Snapshot(win.Hwnd, maxNodes: 3000, maxDepth: 24, timeoutMs: 2500, forceRefresh: true);
            nodes = cache.Nodes;
            frameUsed = cache.FrameToken;
            newBoundFrame = frameUsed;
            note = "fresh_snapshot";
        }
        var matches = CompactView.Find(nodes, step.Role, step.Name, step.AutomationId, step.ValueContains);
        bool soleNotActionable = matches.Count == 1
            && !(matches[0].Enabled && matches[0].Bounds.Width > 0 && matches[0].Bounds.Height > 0);
        if ((matches.Count == 0 || soleNotActionable) && boundFrame != null)
        {
            // Gmail rebuilds the compose subtree when the draft autosaves
            // (label flips to 'Draft saved', the body Edit is recreated),
            // so the bound frame can legitimately contain no match while
            // the live UI does. One fresh wide snapshot retry is honest;
            // a still-empty result below refuses as target_not_found.
            // Same for a sole disabled container (the picker's File name:
            // ComboBox before its inner Edit renders into the frame).
            var (freshCache, _, _) = _uia.Snapshot(win.Hwnd, maxNodes: 3000, maxDepth: 24, timeoutMs: 2500, forceRefresh: true);
            var freshMatches = CompactView.Find(freshCache.Nodes, step.Role, step.Name, step.AutomationId, step.ValueContains);
            var freshActionable = freshMatches.Where(m => m.Enabled && m.Bounds.Width > 0 && m.Bounds.Height > 0).ToList();
            if (freshMatches.Count == 1 || freshActionable.Count == 1)
            {
                matches = freshActionable.Count == 1 ? freshActionable : freshMatches;
                nodes = freshCache.Nodes;
                frameUsed = freshCache.FrameToken;
                newBoundFrame = frameUsed;
                note = "fresh_snapshot_after_miss";
            }
        }
        if (matches.Count == 0)
            return Error("target_not_found", $"No element matches role={step.Role} name={step.Name} aid={step.AutomationId} on the bound frame.");
        if (matches.Count > 1)
        {
            if (step.PickLast == true)
            {
                note = $"pick_last_of_{matches.Count}";
                matches = new List<UiNode> { matches[^1] };
            }
            else
                return Error("ambiguous_target", $"{matches.Count} elements match role={step.Role} name={step.Name} aid={step.AutomationId}; refusing to guess.");
        }
        var node = matches[0];
        // Actionability disambiguation: several nodes can share a name
        // (a ComboBox and its inner Edit both read 'File name:'); the
        // disabled container must not mask the enabled editor. Narrow to
        // actionable candidates when that leaves exactly one.
        var actionable = matches.Where(m => m.Enabled && m.Bounds.Width > 0 && m.Bounds.Height > 0).ToList();
        if (actionable.Count == 1 && matches.Count > 1)
            note = (note == null ? string.Empty : note + ";") + $"actionable_of_{matches.Count}";
        if (actionable.Count >= 1) matches = actionable;
        if (matches.Count > 1 && step.PickLast == true)
        {
            note = $"pick_last_of_{matches.Count}";
            matches = new List<UiNode> { matches[^1] };
        }
        node = matches[0];
        if (!node.Enabled || node.Bounds.Width <= 0 || node.Bounds.Height <= 0)
            return Error("target_not_found", $"Matched element '{node.Name}' is not actionable (enabled={node.Enabled}).");
        var entry = _uia.Resolve(win.Hwnd, id: node.Id, frameToken: frameUsed);
        if (entry == null)
            return Error("target_not_found", $"Matched element '{node.Name}' could not be re-resolved live; refusing.");
        var refused = VerifyWaitedElementSafe(entry, step.Command ?? "click", win.Hwnd);
        if (refused != null) return refused;
        step.Id = node.Id;
        step.FrameToken = frameUsed;
        return null;
    }


    /// <summary>Commands whose effect is a UI change worth diffing. Read-only
    /// commands (snapshot/status/apps/...) never attach a diff.</summary>
    private static bool IsDiffAfterCommand(string cmd) => cmd is
        "click" or "double_click" or "right_click" or "type" or "paste"
        or "set_value" or "key" or "keys" or "hotkey" or "drag" or "scroll"
        or "launch";

    /// <summary>Feature 3 helper: settle briefly (the app needs a beat to
    /// react; Gmail compose appears in ~100-300 ms), snapshot the acted
    /// window wide+fresh, and diff against the request's bound frame.
    /// Writes resp.DiffText + a fresh FrameToken (the post-action frame, so
    /// chained actions can bind to the NEW ids without a snapshot trip).
    /// No-op when there is no usable before-frame.</summary>
    private void AttachPostActionDiff(ImperiumRequest req, ImperiumResponse resp)
    {
        var win = ResolveWindow(req.Hwnd, req.App);
        if (win == null) return;
        var before = _uia.FrameNodes(req.FrameToken, win.Hwnd);
        if (before == null || before.Count == 0) return;
        Thread.Sleep(250);
        var (afterCache, _, _) = _uia.Snapshot(
            win.Hwnd, maxNodes: req.MaxNodes ?? 3000, maxDepth: req.MaxDepth ?? 24,
            timeoutMs: req.TimeoutMs ?? 2500, forceRefresh: true);
        resp.DiffText = CompactView.DiffLines(before, afterCache.Nodes);
        resp.FrameToken = afterCache.FrameToken;
        resp.NodeCount = afterCache.Nodes.Count;
    }

    private ImperiumResponse PostActionResponse(WindowInfo? win, ImperiumRequest req, string message)
    {
        var resp = new ImperiumResponse { Ok = true, Window = win, Message = message };
        if (req.ReturnDiff ?? false)
        {
            var region = req.Region ?? win?.Bounds ?? FastCapture.GetVirtualScreenBounds();
            resp.Diff = _capture.QuickDiff(region);
            resp.Changed = resp.Diff.Changed;
        }
        if ((req.IncludeImage ?? false) || !string.IsNullOrEmpty(req.OutPath))
        {
            var region = req.Region ?? win?.Bounds ?? FastCapture.GetVirtualScreenBounds();
            var frame = _capture.CaptureRegion(region, computeDiff: true);
            var (_, meta) = FastCapture.EncodeFrame(
                frame,
                format: req.Format ?? "jpeg",
                quality: req.Quality ?? _policy.Policy.DefaultJpegQuality,
                maxWidth: req.MaxWidth ?? 1280,
                includeBase64: req.IncludeImage ?? false,
                savePath: req.OutPath);
            resp.Image = meta;
            resp.Diff = frame.Diff;
            resp.FrameId = frame.FrameId;
        }
        if ((req.ReturnTree ?? false) && win != null)
        {
            var (cache, _, _) = _uia.Snapshot(win.Hwnd, maxNodes: req.MaxNodes ?? 200, forceRefresh: true);
            resp.Tree = cache.Nodes;
            resp.NodeCount = cache.Nodes.Count;
            resp.FrameToken = cache.FrameToken;
        }
        return resp;
    }

    private static WindowInfo? ResolveWindow(long? hwnd, string? app)
    {
        if (hwnd.HasValue && hwnd.Value != 0)
            return WindowManager.GetWindowInfo(hwnd.Value);
        if (!string.IsNullOrWhiteSpace(app))
        {
            var wins = WindowManager.ListWindows();
            return wins.FirstOrDefault(w =>
                w.Process.Contains(app, StringComparison.OrdinalIgnoreCase)
                || w.Title.Contains(app, StringComparison.OrdinalIgnoreCase));
        }
        var fg = NativeMethods.GetForegroundWindow();
        return fg != nint.Zero ? WindowManager.GetWindowInfo(fg.ToInt64()) : WindowManager.ListWindows().FirstOrDefault();
    }

    private static double MsSince(Stopwatch sw) => sw.Elapsed.TotalMilliseconds;

    private static double RoundMs(double ms) => Math.Round(Math.Max(0, ms), 2);

    private static string GateName(RiskLevel level) => level switch
    {
        RiskLevel.Safe => TelemetryPolicy.GateSafe,
        RiskLevel.Confirm => TelemetryPolicy.GateConfirm,
        RiskLevel.Block => TelemetryPolicy.GateBlock,
        _ => TelemetryPolicy.GateNone
    };

    private ImperiumResponse Finish(ImperiumResponse resp, Stopwatch sw, bool wakeOverlay = true)
    {
        sw.Stop();
        resp.ElapsedMs = Math.Round(sw.Elapsed.TotalMilliseconds, 2);
        resp.State = _policy.State;
        if (wakeOverlay && resp.Ok && _overlay != null && resp.ElapsedMs > 0)
            _overlay.SetStatus(_policy.State.ToUpperInvariant(), _policy.StatusMessage, resp.ElapsedMs);
        // Release discovery and capture buffers; recent frame bindings have
        // their own bounded lifetime for snapshot → action round trips.
        ReleaseIdleCaches();
        return resp;
    }

    private static ImperiumResponse Error(string code, string msg) =>
        new() { Ok = false, Code = code, Error = msg };
}
