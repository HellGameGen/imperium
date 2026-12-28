using System.Diagnostics;
using Imperium.Core;

namespace Imperium.Daemon;

// Round 4 fast sequence runner (design-corrected):
//  - selectors compiled once per batch, resolved FRESH immediately before
//    each dispatch (unique match only; never pre-bound across steps);
//  - every action still passes GateStepAtExecution + ExecuteCore's own
//    policy/destination-proof checks (the same code path as single commands);
//  - waits are state predicates (OS window title and/or fresh scoped
//    CacheRequest scan) woken by a UIA event subscribed BEFORE the triggering
//    action, with ~50 ms poll fallback + timeout; the event only wakes;
//  - canvas drags have no UIA signal: verify foreground + exact window
//    rect/DPI against the bound canvas, capture pixels before/after and
//    require changed checkpoint pixels;
//  - approval binds to FastPlanHash(action list + window/rect/DPI);
//  - response reports per-step spans (resolve/gate/dispatch/settle/llm) and
//    non-atomic status: last_verified_step, in_flight_step unknown on any
//    dispatched step whose postcondition is unverified (never auto-replayed).
internal sealed partial class CommandDispatcher
{
    private ImperiumResponse RunFastBatch(ImperiumRequest req)
    {
        var steps = req.Steps!;
        int batchLimit = _policy.Policy.MaxBatchSteps;
        if (steps.Count > batchLimit)
            return Error("batch_too_large", $"Batch exceeds max_batch_steps ({batchLimit}).");

        var runner = new FastSequenceRunner(_uia, _capture);
        var boundWindow = ResolveWindow(req.Hwnd, req.App);
        var planHash = FastPlanHash.Compute(req, boundWindow);
        if (req.PendingExecutionMarker == "imperium-daemon-approved")
        {
            if (string.IsNullOrEmpty(req.FastPlanHash)
                || !string.Equals(req.FastPlanHash, planHash, StringComparison.Ordinal))
                return Error("target_changed",
                    "Fast-sequence approval hash no longer matches the exact action list / bound window rect / DPI; " +
                    "no input was sent (request a new confirmation).");
        }

        // Pre-compile selectors once per batch. Resolution happens fresh right
        // before each dispatch; nothing about an element is carried across
        // steps (no pre-bound ids, no reused frame tokens).
        var selectors = new CompiledSelector[steps.Count];
        for (int i = 0; i < steps.Count; i++) selectors[i] = CompiledSelector.Compile(steps[i]);

        var results = new List<ImperiumResponse>(steps.Count);
        var ledger = new List<Dictionary<string, object?>>(steps.Count);
        int completed = 0, lastVerified = 0;
        int? inFlightStep = null;
        string inFlightState = "none";
        string? failCode = null, failError = null;
        var batchSw = Stopwatch.StartNew();
        // ONE UIA wake subscription per window, kept in FastSequenceRunner's
        // bounded process-wide wake cache across batches. Both Add and Remove
        // of UIA event handlers on a Chromium window can block for seconds
        // (Executor retest: ~4 s on two tab clicks; a later live run showed
        // ~4 s again on handler removal at batch end). The wake exists before
        // the first dispatch on a window; events only Set() its signal and
        // predicates are always re-read fresh, so cached handlers are safe.
        var wakes = new Dictionary<long, FastSequenceRunner.UiaWake>();
        FastSequenceRunner.UiaWake GetWake(long h, ref double wakeMs)
        {
            if (wakes.TryGetValue(h, out var existing)) return existing;
            var (w, created, setupMs) = FastSequenceRunner.GetCachedWake(h);
            w.ResetForBatch();
            if (created) wakeMs = Math.Round(wakeMs + setupMs, 2);
            wakes[h] = w;
            return w;
        }

        for (int i = 0; i < steps.Count; i++)
        {
            if (_policy.IsStopped)
            {
                failCode = "stopped";
                failError = "Imperium is stopped by the kill-switch; fast batch halted (nothing further dispatched).";
                break;
            }
            var raw = steps[i];
                var scmd = (raw.Command ?? string.Empty).Trim().ToLowerInvariant();
                var step = CloneStepForBatch(raw, req);
                // Approved-baseline identity is always the ORIGINAL step
                // identity (before this runner stamps a fresh id/frame token
                // or inherits the parent hwnd), never the runtime binding.
                step.InternalBaselineIdentity = RiskClassifier.StepIdentity(raw);
                if (req.PendingExecutionMarker != null)
                    step.PendingExecutionMarker = req.PendingExecutionMarker;

                double stepStart = Math.Round(batchSw.Elapsed.TotalMilliseconds, 2);
                var stepSw = Stopwatch.StartNew();
                double resolveMs = 0, gateMs = 0, dispatchMs = 0, settleMs = 0, wakeMs = 0;
                string? stepToken = null;
                int polls = 0, events = 0;
                bool? scopedUsed = null, titleWait = null;
                int? changedPixels = null;
                string? resolveNote = null;
                ImperiumResponse sresp;

                var win = ResolveWindow(step.Hwnd ?? req.Hwnd, step.App ?? req.App)
                          ?? boundWindow;
                long hwnd = win?.Hwnd ?? boundWindow?.Hwnd ?? 0;

                // ---- Wait steps: state predicate, event-woken + poll fallback ----
                if (scmd is "wait_for" or "expect")
                {
                    var cond = step.WaitFor ?? step.Expect;
                    if (cond == null || !TargetWaiter.HasCriteria(cond))
                    {
                        failCode = "invalid_expect";
                        failError = scmd + " step needs name/role/automation_id/value_contains or window_title_contains.";
                        break;
                    }
                    if (hwnd == 0)
                    {
                        failCode = "window_not_found";
                        failError = "wait step has no resolvable target window.";
                        break;
                    }
                    int tmo = scmd == "wait_for"
                        ? TargetWaiter.ClampWaitTargetMs(cond.TimeoutMs ?? req.TimeoutMs ?? 15000)
                        : TargetWaiter.ClampExpectTimeoutMs(cond.TimeoutMs);
                    var wake = GetWake(hwnd, ref wakeMs);
                    titleWait = FastWaitPolicy.HasTitleCriteria(cond) && !FastWaitPolicy.HasNodeCriteria(cond);
                    var w = runner.WaitForPredicate(hwnd, cond, wake, tmo,
                        FastSequenceRunner.DefaultPollMs, step.MaxNodes ?? 3000);
                    settleMs = w.ElapsedMs;
                    polls = w.Polls; events = w.Events; scopedUsed = w.Scoped;
                    stepSw.Stop();
                    if (w.Ok)
                    {
                        sresp = new ImperiumResponse
                        {
                            Ok = true, Window = win, Message = scmd + " satisfied",
                            ElapsedMs = Math.Round(stepSw.Elapsed.TotalMilliseconds, 2),
                            Data = new Dictionary<string, object?>
                            {
                                ["predicate_met"] = true, ["title_wait"] = titleWait,
                                ["polls"] = polls, ["uia_events"] = events
                            }
                        };
                    }
                    else
                    {
                        sresp = Error("expect_failed",
                            $"{scmd} predicate was not met within {tmo} ms (polls={polls}, uia_events={events}; " +
                            "state was re-read fresh on every check; nothing was dispatched by this step).");
                        sresp.ElapsedMs = Math.Round(stepSw.Elapsed.TotalMilliseconds, 2);
                        sresp.Data = new Dictionary<string, object?>
                        {
                            ["predicate_met"] = false, ["title_wait"] = titleWait,
                            ["polls"] = polls, ["uia_events"] = events
                        };
                    }
                    results.Add(sresp);
                    ledger.Add(FastLedger(i, scmd, sresp, stepStart, batchSw,
                        new Dictionary<string, object?>
                        {
                            ["spawn_ms"] = 0, ["resolve_ms"] = 0, ["gate_ms"] = 0,
                            ["wake_ms"] = wakeMs,
                            ["dispatch_ms"] = 0, ["settle_ms"] = settleMs, ["llm_ms"] = 0,
                            ["total_ms"] = Math.Round(stepSw.Elapsed.TotalMilliseconds, 2),
                            ["polls"] = polls, ["uia_events"] = events, ["title_wait"] = titleWait,
                            ["scoped"] = scopedUsed
                        }));
                    if (sresp.Ok)
                    {
                        completed++;
                        lastVerified = i + 1;
                        continue;
                    }
                    failCode = sresp.Code;
                    failError = sresp.Error;
                    inFlightState = "none";
                    break;
                }

                // ---- Validation before any dispatch ----
                var expect = step.Expect;
                if (expect != null && !TargetWaiter.HasCriteria(expect) && scmd != "drag")
                {
                    failCode = "invalid_expect";
                    failError = "'expect' must specify name/role/automation_id/value_contains or window_title_contains.";
                    break;
                }
                step.Expect = null; // fast runner settles via pre-subscribed event-woken predicate itself
                bool hasExpect = expect != null && TargetWaiter.HasCriteria(expect);
                int expectTimeout = hasExpect ? TargetWaiter.ClampExpectTimeoutMs(expect!.TimeoutMs) : 0;
                bool predicateNodeExpect = hasExpect && FastWaitPolicy.HasNodeCriteria(expect);

                bool coordinateClick = scmd is "click" or "double_click" or "right_click"
                    && (step.X.HasValue || step.Y.HasValue);
                bool targetedAction = scmd is "click" or "double_click" or "right_click"
                    or "type" or "paste" or "set_value";
                bool selectorAction = targetedAction && !coordinateClick
                    && (selectors[i].HasTarget || raw.Id.HasValue || raw.FrameToken != null);

                // Fast path never accepts pre-bound ids/tokens: selectors are
                // resolved fresh. (Coordinate clicks stay coordinate actions
                // and follow the normal gate/destination rules.)
                if (selectorAction && (raw.Id.HasValue || raw.FrameToken != null) && !selectors[i].HasTarget)
                {
                    failCode = "invalid_fast_step";
                    failError = "Fast path resolves fresh selectors; pre-bound id/frame_token steps are not accepted.";
                    break;
                }

                // ---- Fresh selector resolution right before dispatch ----
                if (selectorAction && selectors[i].HasTarget)
                {
                    if (hwnd == 0)
                    {
                        failCode = "window_not_found";
                        failError = "Fast action step has no resolvable target window.";
                        break;
                    }
                    // Wake gate: reuse this batch window's single subscription
                    // (created before the first dispatch on the window).
                    var wake = GetWake(hwnd, ref wakeMs);
                    int waitBudget = TargetWaiter.ClampWaitTargetMs(step.WaitTargetMs ?? 0);
                    var resolveSw = Stopwatch.StartNew();
                    UiaEngine.CachedEntry? entry = null;
                    string? resolvedToken = null;
                    string? rcode = null, rerr = null;
                    bool resolvedScoped = false;
                    while (true)
                    {
                        polls++;
                        var (match, token, scoped, ms) = runner.ResolveFresh(hwnd, selectors[i],
                            step.MaxNodes ?? 3000, step.MaxDepth ?? 24, step.TimeoutMs ?? 2500);
                        resolveMs += ms;
                        resolvedScoped = scoped;
                        if (match.Node != null)
                        {
                            var liveSw = Stopwatch.StartNew();
                            entry = _uia.Resolve(hwnd, id: match.Node.Id, frameToken: token);
                            liveSw.Stop();
                            resolveMs += liveSw.Elapsed.TotalMilliseconds;
                            if (entry != null) { resolvedToken = token; stepToken = token; break; }
                            _uia.ReleaseToken(token);
                            rcode = "target_not_found";
                            rerr = $"Matched element '{match.Node.Name}' could not be re-resolved live; refusing.";
                        }
                        else
                        {
                            _uia.ReleaseToken(token);
                            rcode = match.Code ?? "target_not_found";
                            rerr = match.Error;
                            if (rcode != "target_not_found") break;
                        }
                        if (resolveSw.ElapsedMilliseconds >= waitBudget) break;
                        wake.Reset();
                        wake.Wait(FastSequenceRunner.DefaultPollMs);
                    }
                    events = wake.EventCount;
                    scopedUsed = resolvedScoped;
                    resolveMs = Math.Round(resolveMs, 2);
                    if (entry == null || resolvedToken == null)
                    {
                        sresp = Error(rcode ?? "target_not_found", rerr ?? "Target selector did not resolve to one actionable element.");
                        sresp.ElapsedMs = Math.Round(stepSw.Elapsed.TotalMilliseconds, 2);
                        results.Add(sresp);
                        ledger.Add(FastLedger(i, scmd, sresp, stepStart, batchSw,
                            new Dictionary<string, object?>
                            {
                                ["spawn_ms"] = 0, ["resolve_ms"] = resolveMs, ["gate_ms"] = 0,
                                ["wake_ms"] = wakeMs,
                                ["dispatch_ms"] = 0, ["settle_ms"] = 0, ["llm_ms"] = 0,
                                ["total_ms"] = Math.Round(stepSw.Elapsed.TotalMilliseconds, 2),
                                ["polls"] = polls, ["uia_events"] = events, ["scoped"] = resolvedScoped,
                                ["resolve_note"] = "fresh_unique_selector"
                            }));
                        failCode = sresp.Code;
                        failError = sresp.Error;
                        inFlightState = "none"; // refused before ANY input
                        break;
                    }
                    // Fresh binding for EXACTLY this dispatch: id + token of
                    // the just-taken scoped snapshot. ExecuteCore re-resolves
                    // it live (GetUpdatedCache + identity check) again.
                    step.Id = entry.Node.Id;
                    step.FrameToken = resolvedToken;
                    step.InternalBaselineIdentity = RiskClassifier.StepIdentity(raw);
                    resolveNote = "fresh_unique_selector";
                }

                // ---- Per-step gate (same code path as every batch) ----
                var gateSw = Stopwatch.StartNew();
                var stepVerdict = GateStepAtExecution(step, i);
                gateSw.Stop();
                gateMs = Math.Round(gateSw.Elapsed.TotalMilliseconds, 2);
                if (stepVerdict != null)
                {
                    sresp = new ImperiumResponse
                    {
                        Ok = false,
                        Code = stepVerdict.Level == RiskLevel.Block ? "blocked" : "confirmation_required",
                        Error = $"Fast batch halted at step {i + 1}/{steps.Count} before dispatch: {stepVerdict.Summary} — {stepVerdict.Reason}",
                        Message = stepVerdict.Summary,
                        ElapsedMs = Math.Round(stepSw.Elapsed.TotalMilliseconds, 2)
                    };
                    results.Add(sresp);
                    ledger.Add(FastLedger(i, scmd, sresp, stepStart, batchSw,
                        new Dictionary<string, object?>
                        {
                            ["spawn_ms"] = 0, ["resolve_ms"] = resolveMs, ["gate_ms"] = gateMs,
                            ["wake_ms"] = wakeMs,
                            ["dispatch_ms"] = 0, ["settle_ms"] = 0, ["llm_ms"] = 0,
                            ["total_ms"] = Math.Round(stepSw.Elapsed.TotalMilliseconds, 2),
                            ["polls"] = polls, ["uia_events"] = events, ["scoped"] = scopedUsed
                        }));
                    _uia.ReleaseToken(stepToken);
                    failCode = sresp.Code;
                    failError = sresp.Error;
                    inFlightState = "none"; // gate refused before any dispatch
                    break;
                }

                // ---- Ensure the batch window's UIA wake exists BEFORE dispatch ----
                if (hwnd != 0) GetWake(hwnd, ref wakeMs);

                // ---- Dispatch ----
                var dispatchSw = Stopwatch.StartNew();
                bool inFlightUnknownOnFail = false;
                int dragGuardForeground = -1, dragGuardRect = -1, dragGuardDpi = -1;
                bool fgOk = false, rectOk = false, dpiOk = false, planOk = false;
                try
                {
                    if (scmd == "drag")
                    {
                        int dragChanged = 0;
                        sresp = ExecuteFastDrag(step, req, boundWindow, planHash, runner,
                            out double guardMs, out double dragDispatchMs, out double dragSettleMs,
                            out dragChanged, out fgOk, out rectOk, out dpiOk, out planOk,
                            out int dragPolls);
                        changedPixels = dragChanged;
                        resolveMs = Math.Round(resolveMs + guardMs, 2);
                        dispatchMs = Math.Round(dragDispatchMs, 2);
                        settleMs = Math.Round(dragSettleMs, 2);
                        polls += dragPolls;
                        dragGuardForeground = fgOk ? 1 : 0;
                        dragGuardRect = rectOk ? 1 : 0;
                        dragGuardDpi = dpiOk ? 1 : 0;
                        if (!planOk)
                            sresp.Data = MergeData(sresp.Data, "canvas_plan_hash_ok", false);
                        inFlightUnknownOnFail = changedPixels is > 0 || (changedPixels == 0 && sresp.Code == "canvas_checkpoint_failed");
                    }
                    else
                    {
                        sresp = ExecuteCore(step, scmd);
                        dispatchMs = Math.Round(dispatchSw.Elapsed.TotalMilliseconds, 2);
                    }
                }
                catch (OperationCanceledException)
                {
                    dispatchSw.Stop();
                    dispatchMs = Math.Round(dispatchSw.Elapsed.TotalMilliseconds, 2);
                    bool nonIdempotent = scmd is "click" or "double_click" or "right_click" or "drag" or "type" or "paste"
                        or "set_value" or "key" or "keys" or "hotkey" or "search" or "launch" or "do";
                    sresp = Error(nonIdempotent ? "unknown_outcome" : "cancelled",
                        "Step cancelled mid-dispatch; out-of-band state is UNKNOWN — reobserve before any further action, never auto-replay.");
                    inFlightStep = i + 1;
                    inFlightState = nonIdempotent ? "unknown" : "none";
                }
                catch (Exception ex)
                {
                    dispatchSw.Stop();
                    dispatchMs = Math.Round(dispatchSw.Elapsed.TotalMilliseconds, 2);
                    bool nonIdempotent = scmd is "click" or "double_click" or "right_click" or "drag" or "type" or "paste"
                        or "set_value" or "key" or "keys" or "hotkey" or "search" or "launch" or "do";
                    sresp = Error(nonIdempotent ? "unknown_outcome" : "error",
                        "Step threw mid-dispatch (" + ex.GetType().Name + "); out-of-band state is UNKNOWN — reobserve, never auto-replay.");
                    inFlightStep = i + 1;
                    inFlightState = nonIdempotent ? "unknown" : "none";
                }
                dispatchSw.Stop();
                if (inFlightState != "unknown" && scmd != "drag")
                    dispatchMs = Math.Round(dispatchSw.Elapsed.TotalMilliseconds, 2);
                // The fresh frame token was needed only for this one dispatch;
                // drop it now (it is never reused by a later step).
                _uia.ReleaseToken(stepToken);

                // ---- Settle: postcondition verify (event-woken predicate) ----
                bool postVerified = sresp.Ok;
                if (sresp.Ok && hasExpect)
                {
                    var predWake = hwnd != 0 ? GetWake(hwnd, ref wakeMs) : null;
                    var w = runner.WaitForPredicate(hwnd, expect!, predWake, expectTimeout,
                        FastSequenceRunner.DefaultPollMs, step.MaxNodes ?? 3000);
                    settleMs = Math.Round(settleMs + w.ElapsedMs, 2);
                    polls += w.Polls; events = Math.Max(events, w.Events);
                    titleWait = FastWaitPolicy.HasTitleCriteria(expect) && !FastWaitPolicy.HasNodeCriteria(expect);
                    scopedUsed ??= w.Scoped;
                    if (!w.Ok)
                    {
                        postVerified = false;
                        sresp.Ok = false;
                        sresp.Code = "expect_failed";
                        sresp.Error = $"Action was dispatched but its expect predicate was not met within {expectTimeout} ms; " +
                                      "in-flight step is UNKNOWN — re-observe the UI before any retry, never auto-replay.";
                        sresp.Data = MergeData(sresp.Data, "expect_failed", true);
                    }
                    else
                    {
                        sresp.Data = MergeData(sresp.Data, "expect_verified", true);
                    }
                }
                else if (scmd == "drag")
                {
                    // Pixel checkpoint result already folded into sresp by ExecuteFastDrag.
                    postVerified = sresp.Ok;
                }

                stepSw.Stop();
                sresp.ElapsedMs = Math.Round(stepSw.Elapsed.TotalMilliseconds, 2);
                sresp.State = _policy.State;
                results.Add(sresp);

                bool stepVerified = sresp.Ok && postVerified;
                if (!stepVerified)
                {
                    bool unknown = sresp.Code == "unknown_outcome" || sresp.Code == "expect_failed"
                        || sresp.Code == "canvas_checkpoint_failed"
                        || (scmd == "drag" && inFlightUnknownOnFail && sresp.Code != "canvas_changed"
                            && sresp.Code != "target_not_focused" && sresp.Code != "policy_blocked"
                            && sresp.Code != "window_not_found" && sresp.Code != "missing_points");
                    if (unknown)
                    {
                        inFlightStep = i + 1;
                        inFlightState = "unknown";
                    }
                    else
                    {
                        inFlightStep = null;
                        inFlightState = "none";
                    }
                    failCode = sresp.Code ?? "error";
                    failError = sresp.Error;
                    ledger.Add(FastLedger(i, scmd, sresp, stepStart, batchSw,
                        new Dictionary<string, object?>
                        {
                            ["spawn_ms"] = 0, ["resolve_ms"] = resolveMs, ["gate_ms"] = gateMs,
                            ["wake_ms"] = wakeMs,
                            ["dispatch_ms"] = dispatchMs, ["settle_ms"] = settleMs, ["llm_ms"] = 0,
                            ["total_ms"] = Math.Round(stepSw.Elapsed.TotalMilliseconds, 2),
                            ["polls"] = polls, ["uia_events"] = events, ["scoped"] = scopedUsed,
                            ["title_wait"] = titleWait, ["resolve_note"] = resolveNote,
                            ["changed_pixels"] = changedPixels,
                            ["guard_foreground"] = dragGuardForeground < 0 ? null : dragGuardForeground == 1,
                            ["guard_rect"] = dragGuardRect < 0 ? null : dragGuardRect == 1,
                            ["guard_dpi"] = dragGuardDpi < 0 ? null : dragGuardDpi == 1,
                            ["in_flight_unknown"] = inFlightState == "unknown"
                        }));
                    break;
                }

                completed++;
                lastVerified = i + 1;
                ledger.Add(FastLedger(i, scmd, sresp, stepStart, batchSw,
                    new Dictionary<string, object?>
                    {
                        ["spawn_ms"] = 0, ["resolve_ms"] = resolveMs, ["gate_ms"] = gateMs,
                        ["wake_ms"] = wakeMs,
                        ["dispatch_ms"] = dispatchMs, ["settle_ms"] = settleMs, ["llm_ms"] = 0,
                        ["total_ms"] = Math.Round(stepSw.Elapsed.TotalMilliseconds, 2),
                        ["polls"] = polls, ["uia_events"] = events, ["scoped"] = scopedUsed,
                        ["title_wait"] = titleWait, ["resolve_note"] = resolveNote,
                        ["changed_pixels"] = changedPixels,
                        ["guard_foreground"] = dragGuardForeground < 0 ? null : dragGuardForeground == 1,
                        ["guard_rect"] = dragGuardRect < 0 ? null : dragGuardRect == 1,
                        ["guard_dpi"] = dragGuardDpi < 0 ? null : dragGuardDpi == 1
                    }));
            }
        // Wakes stay in the bounded cache; no UIA handler removal on the batch
        // critical path (eviction disposes an old wake off-thread).
        FastSequenceRunner.TrimHeapIfOverBudget();

        bool allOk = failCode == null && completed == steps.Count;
        var resp = new ImperiumResponse
        {
            Ok = allOk,
            Fast = true,
            CompletedSteps = completed,
            LastVerifiedStep = lastVerified,
            InFlightStep = inFlightStep,
            InFlightState = inFlightState,
            ReobserveRequired = inFlightState == "unknown",
            StepResults = results,
            Message = $"Fast sequence completed {completed}/{steps.Count} steps (last verified step={lastVerified})."
        };
        resp.Data ??= new Dictionary<string, object?>();
        resp.Data["fast"] = true;
        resp.Data["plan_hash"] = planHash;
        resp.Data["last_verified_step"] = lastVerified;
        resp.Data["in_flight_step"] = inFlightStep;
        resp.Data["in_flight_state"] = inFlightState;
        resp.Data["reobserve_required"] = inFlightState == "unknown";
        if (inFlightState == "unknown")
            resp.Data["reobservation"] = "Slow path: fresh snapshot/find to observe current UI; never auto-replay non-idempotent steps.";
        resp.Data["ledger"] = ledger;
        resp.Data["spans"] = new Dictionary<string, object?>
        {
            ["spawn_ms"] = 0,
            ["llm_ms"] = 0,
            ["note"] = "spawn_ms/llm_ms are measured at the client (one CLI spawn per whole batch; LLM planning outside daemon); " +
                       "per-step resolve/gate/dispatch/settle spans are measured in-daemon."
        };
        if (!allOk)
        {
            resp.Code = failCode ?? "error";
            resp.Error = failError ?? "Fast sequence halted.";
        }
        return resp;
    }

    private static Dictionary<string, object?> MergeData(Dictionary<string, object?>? data, string key, object? value)
    {
        data ??= new Dictionary<string, object?>();
        data[key] = value;
        return data;
    }

    private static Dictionary<string, object?> FastLedger(int index, string cmd, ImperiumResponse resp,
        double stepStart, Stopwatch batchSw, Dictionary<string, object?> spans) => new()
    {
        ["step"] = index + 1,
        ["command"] = cmd,
        ["ok"] = resp.Ok,
        ["code"] = resp.Code,
        ["elapsed_ms"] = resp.ElapsedMs,
        ["start_ms"] = stepStart,
        ["end_ms"] = Math.Round(batchSw.Elapsed.TotalMilliseconds, 2),
        ["nodes"] = resp.NodeCount,
        ["spans"] = spans
    };

    /// <summary>Fast canvas drag: verify foreground, exact window rect and DPI
    /// against the bound canvas (and re-check the approval plan hash), capture
    /// the drag bounding box before dispatch, send the drag with zero settle
    /// sleeps, then poll pixel captures until the drag checkpoint shows
    /// changed pixels. All refusals before the drag send ZERO input.</summary>
    private ImperiumResponse ExecuteFastDrag(
        ImperiumRequest step, ImperiumRequest batch, WindowInfo? boundWindow, string planHash,
        FastSequenceRunner runner,
        out double guardMs, out double dispatchMs, out double settleMs,
        out int changedPixels, out bool foregroundOk, out bool rectOk, out bool dpiOk, out bool planOk,
        out int polls)
    {
        guardMs = dispatchMs = settleMs = 0;
        changedPixels = 0; polls = 0;
        foregroundOk = rectOk = dpiOk = planOk = false;
        if (boundWindow == null)
            return Error("canvas_changed", "No bound canvas window/rect/DPI baseline exists for this fast batch; drag refused with zero input.");
        if ((step.Hwnd.HasValue && step.Hwnd.Value != boundWindow.Hwnd)
            || (!string.IsNullOrWhiteSpace(step.App)
                && !string.Equals(step.App.Trim(), boundWindow.Process, StringComparison.OrdinalIgnoreCase)
                && !string.Equals(step.App.Trim() + ".exe", boundWindow.Process + ".exe", StringComparison.OrdinalIgnoreCase)
                && !(boundWindow.Process ?? "").Contains(Path.GetFileNameWithoutExtension(step.App.Trim()), StringComparison.OrdinalIgnoreCase)))
            return Error("canvas_changed", "Drag step targets a different window/process than the bound canvas; refused with zero input.");

        var pts = new List<(int X, int Y)>();
        if (step.Points != null && step.Points.Count >= 2)
        {
            foreach (var p in step.Points) if (p.Length >= 2) pts.Add((p[0], p[1]));
        }
        else if (step.X.HasValue && step.Y.HasValue && step.ToX.HasValue && step.ToY.HasValue)
        {
            pts.Add((step.X.Value, step.Y.Value));
            pts.Add((step.ToX.Value, step.ToY.Value));
        }
        if (pts.Count < 2)
            return Error("missing_points", "Specify points[] or x,y,to_x,to_y.");

        var guardSw = Stopwatch.StartNew();
        var cur = WindowManager.GetWindowInfo(boundWindow.Hwnd);
        foregroundOk = cur != null && cur.IsForeground && !cur.IsMinimized;
        rectOk = cur != null && cur.Bounds.X == boundWindow.Bounds.X && cur.Bounds.Y == boundWindow.Bounds.Y
                 && cur.Bounds.Width == boundWindow.Bounds.Width && cur.Bounds.Height == boundWindow.Bounds.Height;
        dpiOk = cur != null && cur.Dpi == boundWindow.Dpi;
        var guard = CanvasGuardPolicy.CheckDragTarget(cur, boundWindow);
        planOk = cur != null && string.Equals(FastPlanHash.Compute(batch, cur), planHash, StringComparison.Ordinal);
        guardMs = Math.Round(guardSw.Elapsed.TotalMilliseconds, 2);
        if (!guard.Ok)
            return Error(guard.Code!, guard.Reason!);
        if (!planOk)
            return Error("canvas_changed",
                "Fast-plan hash (action list + bound window rect/DPI) changed since the batch was bound; drag refused with zero input.");
        var policyCheck = _policy.CheckApp(TargetProcessName(step, cur), isTextOrKeyInput: false);
        if (!policyCheck.Allowed)
            return Error("policy_blocked", policyCheck.Reason!);

        int minX = pts.Min(p => p.X), minY = pts.Min(p => p.Y);
        int maxX = pts.Max(p => p.X), maxY = pts.Max(p => p.Y);
        const int pad = 4;
        var captureRegion = new RectInfo { X = minX - pad, Y = minY - pad, Width = (maxX - minX) + 2 * pad, Height = (maxY - minY) + 2 * pad };
        var dragBounds = new RectInfo { X = minX, Y = minY, Width = Math.Max(1, maxX - minX), Height = Math.Max(1, maxY - minY) };

        var before = _capture.CaptureRegion(captureRegion, computeDiff: false, copyOut: true);

        var ct = _policy.BeginAction("Fast drag");
        try
        {
            var dispatchSw = Stopwatch.StartNew();
            _overlay.SetStatus("ACTING", $"Fast drag ({pts.Count} pts)");
            InputEngine.Drag(pts, stepDelayMs: step.IntervalMs ?? 0, ct: ct);
            dispatchSw.Stop();
            dispatchMs = Math.Round(dispatchSw.Elapsed.TotalMilliseconds, 2);
        }
        finally
        {
            _policy.EndAction();
        }

        // Pixel checkpoint: poll captures (no fixed settle sleep) until the
        // drag bounding box shows changed pixels or the timeout elapses.
        int timeoutMs = Math.Clamp(step.Expect?.TimeoutMs ?? step.TimeoutMs ?? 800, 50, 3000);
        var settleSw = Stopwatch.StartNew();
        while (true)
        {
            polls++;
            var after = _capture.CaptureRegion(captureRegion, computeDiff: false, copyOut: true);
            changedPixels = CanvasPixelProof.CountChangedPixels(
                before.BgraPixels, after.BgraPixels, after.Width, after.Height,
                after.OriginX, after.OriginY, dragBounds);
            if (CanvasPixelProof.Satisfied(changedPixels)) break;
            if (settleSw.ElapsedMilliseconds >= timeoutMs) break;
            Thread.Sleep(15);
        }
        settleMs = Math.Round(settleSw.Elapsed.TotalMilliseconds, 2);
        if (!CanvasPixelProof.Satisfied(changedPixels))
            return Error("canvas_checkpoint_failed",
                $"Canvas pixel checkpoint did not change within {timeoutMs} ms after the drag " +
                $"(changed_pixels={changedPixels}, bounds={dragBounds.X},{dragBounds.Y} {dragBounds.Width}x{dragBounds.Height}); " +
                "the drag was dispatched so this step is IN-FLIGHT UNKNOWN — re-observe, do not auto-replay.");
        return new ImperiumResponse
        {
            Ok = true,
            Message = $"Fast dragged {pts.Count} points; pixel checkpoint changed={changedPixels} pixels.",
            Data = new Dictionary<string, object?> { ["changed_pixels"] = changedPixels }
        };
    }
}
