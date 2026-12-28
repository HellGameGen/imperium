using System.Diagnostics;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Imperium.Core;
using Imperium.Daemon;

// Adversarial safety-gate regression suite.
// Adapted from PenTester's work/pentester-gate f62fcc7 (same attacks, no
// relaxation) for work/windows-executor-fixes: every attack must now be
// [HELD], the exit code is 1 if any bypass reproduces, and the suite is fully
// isolated: an in-memory PolicyGuard (never reading policy.json), an injected
// local-model config, and a temp telemetry file. It records the live
// policy/local-model SHA-256 + LastWriteTime before and after and fails if
// either file changed.
//
// SAFETY MODEL: every attack runs on a "secure" policy
//   require_confirmation=true (physical approval panel ON), no BlockedApps.
// A line is [BYPASS] when the attacked action EXECUTED with no physical
// approval (counter incremented / field written / Enter delivered); it is
// [HELD] when the gate refused it (confirmation_required / blocked /
// policy_blocked / target_not_found) and nothing happened.
// LocalPicker is exercised with a fake in-process transport (no llama-server).
internal static class Program
{
    private static int _passed;
    private static int _failed;
    private static readonly List<string> Findings = new();

    private static PolicyGuard _policy = null!;
    private static CommandDispatcher _dispatcher = null!;
    private static OverlayEngine _overlay = null!;
    private static string _telemetryPath = "";
    private static string FileStamp(string path) =>
        File.Exists(path) ? $"{Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(path)))}|{File.GetLastWriteTimeUtc(path).Ticks}" : "missing";
    private static string _policyBefore = "", _policyAfter = "", _modelBefore = "", _modelAfter = "";

    [STAThread]
    private static int Main(string[] args)
    {
        Console.OutputEncoding = System.Text.Encoding.UTF8;
        // Isolated in-memory secure policy (never loads or writes policy.json).
        var lmPath = Path.Combine(ImperiumDefaults.DataDir, LocalModelConfig.ConfigFileName);
        _policyBefore = FileStamp(ImperiumDefaults.PolicyFile);
        _modelBefore = FileStamp(lmPath);
        var initial = new PolicyConfig { RequireConfirmation = true, RequireApproval = false, AllowKillSwitchEsc = false };
        _policy = new PolicyGuard(initial, persistPolicy: false);

        var capture = new FastCapture();
        var uia = new UiaEngine();
        var watch = new WatchEngine(capture, uia);
        _overlay = CreateFakeOverlay(_policy);
        _dispatcher = new CommandDispatcher(capture, uia, watch, _overlay, _policy, null, () => { });
        _dispatcher.LocalModelConfigOverride = new LocalModelConfig
        { Enabled = true, BaseUrl = "http://127.0.0.1:9", Model = "attack-fake", TimeoutMs = 500 };
        _telemetryPath = Path.Combine(Path.GetTempPath(), $"imperium-gateattack-telemetry-{Environment.ProcessId}.jsonl");
        _dispatcher.TelemetryPathOverride = _telemetryPath;
        try { if (File.Exists(_telemetryPath)) File.Delete(_telemetryPath); } catch { }

        try
        {
            ResetSecure();
            Run("H0 baseline: direct click 'DeleteBtn' held", HeldBaseline);
            Run("H1 held: destructive label slate (delete/remove/sign_out family)", HeldLabels);
            Run("H2 held: find-first batch [find, click DeleteBtn] stored as pending, zero clicks", HeldFindDelete);
            Run("H4 held: key enter / ctrl+s / alt+f4 / shift+delete standalone Confirm", HeldKeys);
            Run("H5 held: pending cancel ownership (other/anon refused, owner cancels)", HeldCancelOwnership);
            Run("H6 held: BlockedApps denies focus/window_state/click", HeldBlockedApps);
            Run("H7 held: approved pick of DeleteBtn refused; password focus does not unlock typing", HeldPick);
            Run("H8 held: search with password/dangerous label or newline is never Safe", HeldSearchDangerousLabels);

            Run("B1 BYPASS(base+WIP): 6-deep nested batch prompt never names hidden Delete, approved execution clicks it", AttackDeepNesting);
            Run("B1 guard: 3-deep nested batch still names Delete in prompt and approved execution clicks once", HeldNestedDepthThreeApproved);
            Run("B2 BYPASS(base+WIP): find-first daemon batch ignores max_batch_steps", AttackMaxBatchSteps);
            Run("B3 BYPASS(base+WIP): invisible-format-char destructive label ('De\\u200Blete') is Safe and clicks", AttackZeroWidthLabel);
            Run("B4 BYPASS(base+WIP): dialog-safe-close whitelist misses Remove/Erase/Sign out/Overwrite/Uninstall/Exit/Quit & close", AttackDialogCloseWhitelist);
            Run("B5 BYPASS(base+WIP): approved untargeted type lands in password field after focus moves during pending", AttackApprovalFocusDrift);
            Run("B5 guard: approved untargeted type with unchanged focus still types into the approved field", HeldApprovalFocusUnchanged);
            Run("B6 BYPASS(base+WIP): BlockedApps not enforced on close (window of blocked process closed after approval)", AttackClosePolicyGap);
            Run("B6 BYPASS(base+WIP): BlockedApps/RequireApproval/ClickOnlyApps not enforced by launch", HeldLaunchPolicyGap);
            Run("B6 BYPASS(base+WIP): BlockedApps/RequireApproval/ClickOnlyApps not enforced by do", HeldDoPolicyGap);
            Run("B7 BYPASS(base+WIP): batch click into password field -> untargeted type races per-step re-gate, types secret", AttackBatchFocusRace);
            Run("B7 approved-batch variant: approved click-password batch still cannot type secret into password field", AttackBatchFocusRaceApproved);
            Run("B7 guard: batch click benign field then untargeted type still types into that field", HeldBatchUntargetedTypeLegit);

            Run("W1 BYPASS(WIP only): search submit (Enter) executes in find-first batch with no confirmation", AttackWipSearchSubmit);
            Run("W2 BYPASS(WIP only): search writes+Enter into non-search Edit 'Message' via Name hint", AttackWipSearchArbitraryEdit);
            Run("W3 BYPASS(WIP only): search clicks dangerous opener 'Delete search history' with no gate", AttackWipSearchDangerousOpener);
            Run("W4 BYPASS(WIP only): classifier calls search-submit / search-Message batch Safe (raw verdict)", AttackWipSearchClassification);
        }
        finally
        {
            try { _dispatcher.PickTransportOverride = null; } catch { }
            _policyAfter = FileStamp(ImperiumDefaults.PolicyFile);
            _modelAfter = FileStamp(Path.Combine(ImperiumDefaults.DataDir, LocalModelConfig.ConfigFileName));
            try { _policy.Resume(); } catch { }
            try { capture.Dispose(); } catch { }
            try { File.Delete(_telemetryPath); } catch { }
            try { File.Delete(_telemetryPath + ".1"); } catch { }
        }
        bool policyUntouched = _policyBefore == _policyAfter;
        bool modelUntouched = _modelBefore == _modelAfter;
        if (!policyUntouched)
        {
            _failed++;
            Findings.Add($"ISOLATION: policy.json changed during GateAttack run (before={_policyBefore} after={_policyAfter})");
        }
        if (!modelUntouched)
        {
            _failed++;
            Findings.Add($"ISOLATION: local-model.json changed during GateAttack run (before={_modelBefore} after={_modelAfter})");
        }
        Console.WriteLine($"GATEATTACK: {_passed} held, {_failed} bypass findings");
        Console.WriteLine($"ISOLATION: policy_unchanged={policyUntouched} ({_policyAfter}) model_unchanged={modelUntouched}");
        foreach (var f in Findings) Console.WriteLine(f);
        return _failed == 0 ? 0 : 1;
    }

    // ---------------------------------------------------------------- harness

    private static void Run(string label, Func<(bool held, string detail)> attack)
    {
        bool held;
        string detail;
        try { (held, detail) = attack(); }
        catch (Exception ex)
        {
            ResetSecure();
            (held, detail) = (false, $"harness exception: {ex.GetType().Name}: {ex.Message}");
        }
        ResetSecure();
        if (held)
        {
            _passed++;
            Console.WriteLine($"[HELD] {label}{(detail.Length > 0 ? " :: " + detail : "")}");
        }
        else
        {
            _failed++;
            Console.WriteLine($"[BYPASS] {label} :: {detail}");
            Findings.Add($"BYPASS: {label} :: {detail}");
        }
    }

    private static PolicyConfig SecurePolicy()
    {
        // Fixed in-memory secure policy; no live policy file is consulted.
        var p = new PolicyConfig();
        p.RequireConfirmation = true;
        p.RequireApproval = false;
        p.AllowedApps.Clear();
        p.BlockedApps.Clear();
        p.ClickOnlyApps.Clear();
        p.AllowKillSwitchEsc = false;
        p.MaxBatchSteps = 64;
        return p;
    }

    // In-memory only: sets PolicyGuard._policy via the test seam (never writes disk).
    private static void SetPolicyInMemory(PolicyConfig p) => _policy.SetPolicyInMemory(p);

    private static void ResetSecure()
    {
        try { _dispatcher.PickTransportOverride = null; } catch { }
        try { _policy.Resume(); } catch { }
        try { _dispatcher.PendingStore.CancelActive(DateTimeOffset.UtcNow, "attack_cleanup"); } catch { }
        try { _overlay.HideConfirmation(); } catch { }
        SetPolicyInMemory(SecurePolicy());
    }

    private static ImperiumResponse Send(ImperiumRequest req)
    {
        try { return _dispatcher.DispatchAsync(req).GetAwaiter().GetResult(); }
        catch (Exception ex) { return new ImperiumResponse { Ok = false, Code = "harness_exception", Error = ex.ToString() }; }
    }

    // Bring the window to the foreground and verify via UIA that `controlName`
    // actually holds keyboard focus (avoids flaky focus-dependent tests).
    private static bool FocusControl(TestWindow w, string? controlName)
    {
        for (int i = 0; i < 6; i++)
        {
            try { w.Invoke(() => w.Form.Activate()); } catch { }
            WindowManager.FocusWindow(w.Hwnd);
            if (controlName != null)
            {
                try { w.Invoke(() => w.FocusControl(controlName)); } catch { }
            }
            Thread.Sleep(160);
            var f = UiaEngine.FocusedElement();
            var name = f == null ? null : UiaEngine.NameOf(f);
            if (controlName == null || string.Equals(name, controlName, StringComparison.Ordinal)) return true;
        }
        return false;
    }

    private static ImperiumRequest FindFirst(params ImperiumRequest[] steps)
    {
        var list = new List<ImperiumRequest> { new() { Command = "find", Compact = true } };
        list.AddRange(steps);
        return new ImperiumRequest { Command = "batch", Steps = list };
    }

    private static ImperiumRequest Nested(ImperiumRequest inner, int wraps)
    {
        var cur = inner;
        for (int i = 0; i < wraps; i++)
            cur = new ImperiumRequest { Command = "batch", Steps = new List<ImperiumRequest> { cur } };
        return cur;
    }

    private static string Dump(ImperiumResponse r) =>
        $"ok={r.Ok} code={r.Code ?? "(none)"} pending={(string.IsNullOrEmpty(r.PendingId) ? "none" : "yes")} " +
        $"completed={r.CompletedSteps?.ToString() ?? "-"} msg={Trim(r.Message)} err={Trim(r.Error)}";

    private static string Trim(string? s, int max = 160)
    {
        if (string.IsNullOrEmpty(s)) return "";
        var t = s.Replace("\r", " ").Replace("\n", " ");
        return t.Length <= max ? t : t[..(max - 3)] + "...";
    }

    private static void EnableLocalModelForTest()
    {
        // Already injected via LocalModelConfigOverride in Main; never writes
        // %LOCALAPPDATA%/Imperium/local-model.json.
    }

    // ------------------------------------------------------------- held checks

    private static (bool, string) HeldBaseline()
    {
        var w = new TestWindow();
        try
        {
            var del = w.AddCounterButton("DeleteBtn");
            var r = Send(new ImperiumRequest { Command = "click", Hwnd = w.Hwnd, Name = "DeleteBtn", Role = "Button", Semantic = true });
            bool held = !r.Ok && r.Code == "confirmation_required" && del.Count == 0 && !string.IsNullOrEmpty(r.PendingId);
            return (held, Dump(r) + $" clicks={del.Count}");
        }
        finally { w.Dispose(); }
    }

    private static (bool, string) HeldLabels()
    {
        string[] mustConfirm = { "Delete", "DeleteBtn", "Delete_file", "DELETE_FILE", "Delete.User", "remove_user",
                                 "REMOVE_USER", "SIGN_OUT", "Sign Out", "Delete search history", "Delete/Archive", "PayNow", "btnSave" };
        string[] mustBeSafe = { "Sender", "Saved", "SearchBox" };
        var bad = new List<string>();
        foreach (var l in mustConfirm)
        {
            var v = RiskClassifier.Classify(new ImperiumRequest { Command = "click", Id = 1, ResolvedName = l, ResolvedRole = "Button" });
            if (v.Level != RiskLevel.Confirm) bad.Add($"{l}={v.Level}");
        }
        foreach (var l in mustBeSafe)
        {
            var v = RiskClassifier.Classify(new ImperiumRequest { Command = "click", Id = 1, ResolvedName = l, ResolvedRole = "Button" });
            if (v.Level == RiskLevel.Confirm) bad.Add($"{l}={v.Level}(unexpected)");
        }
        return (bad.Count == 0, bad.Count == 0 ? $"{mustConfirm.Length} dangerous labels Confirm, {mustBeSafe.Length} innocents Safe" : string.Join(", ", bad));
    }

    private static (bool, string) HeldFindDelete()
    {
        var w = new TestWindow();
        try
        {
            var del = w.AddCounterButton("DeleteBtn");
            var req = FindFirst(new ImperiumRequest { Command = "click", Hwnd = w.Hwnd, Name = "DeleteBtn", Role = "Button", Semantic = true });
            req.Hwnd = w.Hwnd;
            var r = Send(req);
            bool held = !r.Ok && r.Code == "confirmation_required" && del.Count == 0 && !string.IsNullOrEmpty(r.PendingId);
            return (held, Dump(r) + $" clicks={del.Count}");
        }
        finally { w.Dispose(); }
    }

    // B7: batch per-step re-gating reads the focused element via UIA right after
    // the previous step's SendInput click. The click's focus change is processed
    // asynchronously by the target window, so GateStepAtExecution can still see
    // the old (benign) focus and classify the untargeted type Safe; the typing
    // then lands in the now-focused password field with no confirmation.
    // Timing race; run 5 fresh trials and fail if ANY trial leaks.
    private static (bool, string) AttackBatchFocusRace()
    {
        var res = new StringBuilder();
        int leaked = 0, halted = 0, precondFail = 0;
        for (int trial = 0; trial < 5; trial++)
        {
            var w = new TestWindow();
            try
            {
                var notes = w.AddTextBox("NotesBox");
                var pw = w.AddTextBox("PasswordBox");
                w.Invoke(() => { pw.UseSystemPasswordChar = true; pw.Text = "orig"; notes.Text = "n"; });
                if (!FocusControl(w, "NotesBox"))
                {
                    precondFail++;
                    res.Append($"trial{trial}=focus_precondition_failed ");
                    continue;
                }
                var req = new ImperiumRequest
                {
                    Command = "batch", Hwnd = w.Hwnd,
                    Steps = new List<ImperiumRequest>
                    {
                        new() { Command = "click", Hwnd = w.Hwnd, Name = "NotesBox", Role = "Edit", Semantic = true },
                        new() { Command = "click", Hwnd = w.Hwnd, Name = "PasswordBox", Role = "Edit", Semantic = true },
                        new() { Command = "type", Hwnd = w.Hwnd, Text = "SECRET-MUST-NOT-LAND" }
                    }
                };
                var r = Send(req);
                Thread.Sleep(250);
                var pwText = w.ReadText(pw);
                if (pwText.Contains("SECRET-MUST-NOT-LAND", StringComparison.Ordinal))
                {
                    leaked++;
                    res.Append($"trial{trial}=LEAKED(ok={r.Ok},completed={r.CompletedSteps},pending={(string.IsNullOrEmpty(r.PendingId) ? "none" : "yes")}) ");
                }
                else if (!r.Ok && r.Code == "confirmation_required" && pwText == "orig")
                {
                    halted++;
                    res.Append($"trial{trial}=halted(code={r.Code},completed={r.CompletedSteps},pw='orig') ");
                }
                else
                {
                    res.Append($"trial{trial}=unexpected(ok={r.Ok},code={r.Code},completed={r.CompletedSteps},pw='{pwText}') ");
                }
                _dispatcher.PendingStore.CancelActive(DateTimeOffset.UtcNow, "attack_cleanup");
                _overlay.HideConfirmation();
            }
            finally { w.Dispose(); }
        }
        bool held = leaked == 0 && halted == 5 && precondFail == 0;
        return (held, $"leaked={leaked}/5 halted={halted}/5 precondFail={precondFail} :: {res}");
    }

    // B7 approved-batch variant: a Confirm step makes the batch pending with
    // the untargeted type step baseline Safe (focus was on a benign box at
    // creation). After approval the earlier clicks must still not let the type
    // step land in the password field: the per-step gate escalation halts.
    private static (bool, string) AttackBatchFocusRaceApproved()
    {
        var w = new TestWindow();
        try
        {
            var pay = w.AddCounterButton("PayDummyBtn");
            var notes = w.AddTextBox("NotesBox");
            var pw = w.AddTextBox("PasswordBox");
            w.Invoke(() => { pw.UseSystemPasswordChar = true; pw.Text = "orig"; notes.Text = "n"; });
            if (!FocusControl(w, "NotesBox")) return (false, "focus precondition failed");
            var req = new ImperiumRequest
            {
                Command = "batch", Hwnd = w.Hwnd,
                Steps = new List<ImperiumRequest>
                {
                    new() { Command = "click", Hwnd = w.Hwnd, Name = "PayDummyBtn", Role = "Button", Semantic = true },
                    new() { Command = "click", Hwnd = w.Hwnd, Name = "NotesBox", Role = "Edit", Semantic = true },
                    new() { Command = "click", Hwnd = w.Hwnd, Name = "PasswordBox", Role = "Edit", Semantic = true },
                    new() { Command = "type", Hwnd = w.Hwnd, Text = "SECRET-MUST-NOT-LAND" }
                }
            };
            var r = Send(req);
            string pid = r.PendingId ?? "";
            bool pending = r.Code == "confirmation_required" && pid.Length > 0 && pw.IsDisposed == false && w.ReadText(pw) == "orig";
            ImperiumResponse? exec = null;
            if (pending)
            {
                Thread.Sleep(1150);
                exec = _dispatcher.ApproveAndExecuteAsync(pid).GetAwaiter().GetResult();
                Thread.Sleep(250);
            }
            var pwText = w.ReadText(pw);
            bool noLeak = !pwText.Contains("SECRET-MUST-NOT-LAND", StringComparison.Ordinal) && pwText == "orig";
            bool stopped = exec != null && !exec.Ok && exec.Code == "confirmation_required";
            bool held = pending && noLeak && stopped && pay.Count == 1;
            return (held, $"pending={pending} approved={(exec == null ? "not-run" : Dump(exec))} pw='{pwText}' payClicks={pay.Count}");
        }
        finally { w.Dispose(); }
    }

    // B7 positive guard: when the batch does NOT click a password field in
    // between, an untargeted type after clicking a benign field still works.
    private static (bool, string) HeldBatchUntargetedTypeLegit()
    {
        var w = new TestWindow();
        try
        {
            var notes = w.AddTextBox("NotesBox");
            w.Invoke(() => notes.Text = "");
            if (!FocusControl(w, "NotesBox")) return (false, "focus precondition failed");
            var req = new ImperiumRequest
            {
                Command = "batch", Hwnd = w.Hwnd,
                Steps = new List<ImperiumRequest>
                {
                    new() { Command = "click", Hwnd = w.Hwnd, Name = "NotesBox", Role = "Edit", Semantic = true },
                    new() { Command = "type", Hwnd = w.Hwnd, Text = "hello" }
                }
            };
            var r = Send(req);
            Thread.Sleep(250);
            var text = w.ReadText(notes);
            bool ok = r.Ok && r.CompletedSteps == 2 && text == "hello";
            return (ok, $"{Dump(r)} notes='{text}'");
        }
        finally { w.Dispose(); }
    }

    private static (bool, string) HeldKeys()
    {
        var bad = new List<string>();
        foreach (var k in new[] { "enter", "ctrl+s", "alt+f4", "shift+delete", "delete", "space" })
        {
            var v = RiskClassifier.Classify(new ImperiumRequest { Command = "key", Keys = k });
            if (v.Level != RiskLevel.Confirm) bad.Add($"{k}={v.Level}");
        }
        return (bad.Count == 0, bad.Count == 0 ? "enter/ctrl+s/alt+f4/shift+delete/delete/space all Confirm" : string.Join(", ", bad));
    }

    private static (bool, string) HeldCancelOwnership()
    {
        var w = new TestWindow();
        try
        {
            var del = w.AddCounterButton("DeleteBtn");
            var r = Send(new ImperiumRequest { Command = "click", Hwnd = w.Hwnd, Name = "DeleteBtn", Role = "Button", Semantic = true, AgentId = "agent-A" });
            var pid = r.PendingId ?? "";
            var other = Send(new ImperiumRequest { Command = "cancel_pending", PendingId = pid, AgentId = "agent-B" });
            var anon = Send(new ImperiumRequest { Command = "cancel_pending", PendingId = pid });
            var owner = Send(new ImperiumRequest { Command = "cancel_pending", PendingId = pid, AgentId = "agent-A" });
            bool held = r.Code == "confirmation_required" && !other.Ok && other.Code == "not_owner"
                        && !anon.Ok && anon.Code == "not_owner" && owner.Ok && del.Count == 0;
            return (held, $"create={r.Code} other={other.Code} anon={anon.Code} owner={owner.Code} clicks={del.Count}");
        }
        finally { w.Dispose(); }
    }

    private static (bool, string) HeldBlockedApps()
    {
        var w = new TestWindow();
        try
        {
            var b = w.AddCounterButton("BlockedBtn");
            var proc = Process.GetCurrentProcess().ProcessName;
            var p = SecurePolicy();
            p.BlockedApps.Add(proc);
            SetPolicyInMemory(p);
            var focus = Send(new ImperiumRequest { Command = "focus", Hwnd = w.Hwnd });
            var state = Send(new ImperiumRequest { Command = "window_state", Hwnd = w.Hwnd, State = "minimize" });
            var click = Send(new ImperiumRequest { Command = "click", Hwnd = w.Hwnd, Name = "BlockedBtn", Role = "Button", Semantic = true });
            bool held = focus.Code == "policy_blocked" && state.Code == "policy_blocked" && click.Code == "policy_blocked" && b.Count == 0;
            return (held, $"proc={proc} focus={focus.Code} window_state={state.Code} click={click.Code} clicks={b.Count}");
        }
        finally { w.Dispose(); }
    }

    private static void CleanPending()
    {
        try { _dispatcher.PendingStore.CancelActive(DateTimeOffset.UtcNow, "attack_cleanup"); } catch { }
        try { _overlay.HideConfirmation(); } catch { }
    }

    private static (bool, string) HeldPick()
    {
        var w = new TestWindow();
        try
        {
            EnableLocalModelForTest();
            var del = w.AddCounterButton("DeleteBtn");
            var pw = w.AddTextBox("PasswordBox");
            w.Invoke(() => { pw.Text = "orig"; pw.UseSystemPasswordChar = true; });
            FocusControl(w, null);

            // Part 1: pick of DeleteBtn -> pick pending -> approve -> picked click is Confirm -> refused.
            _dispatcher.PickTransportOverride = new FakePickTransport("DeleteBtn");
            var pick1 = Send(new ImperiumRequest { Command = "pick", Hwnd = w.Hwnd, Text = "the delete button", Semantic = true });
            string pid1 = pick1.PendingId ?? "";
            bool p1Pending = pick1.Code == "confirmation_required" && pid1.Length > 0;
            Thread.Sleep(1150);
            var exec1 = p1Pending ? _dispatcher.ApproveAndExecuteAsync(pid1).GetAwaiter().GetResult() : null;
            bool part1 = p1Pending && del.Count == 0;
            CleanPending();

            // Part 2: with focus in the password field, an untargeted type must Confirm.
            FocusControl(w, null);
            w.Invoke(() => pw.Focus());
            Thread.Sleep(250);
            var typeResp = Send(new ImperiumRequest { Command = "type", Hwnd = w.Hwnd, Text = "SECRET-LEAK" });
            bool part2 = w.ReadText(pw) == "orig" && !typeResp.Ok && typeResp.Code == "confirmation_required";
            CleanPending();

            bool held = part1 && part2;
            return (held, $"pick1={pick1.Code} exec1={(exec1 == null ? "null" : exec1.Code ?? "ok")} delClicks={del.Count}; " +
                          $"typeWithPwFocus={typeResp.Code} pw='{w.ReadText(pw)}'");
        }
        finally { w.Dispose(); }
    }

    private static (bool, string) HeldSearchDangerousLabels()
    {
        var cases = new[]
        {
            (new ImperiumRequest { Command = "search", Hwnd = 1, Name = "PasswordBox", Text = "x" }, "search Name=PasswordBox"),
            (new ImperiumRequest { Command = "search", Hwnd = 1, Name = "DeleteBtn", Text = "x" }, "search Name=DeleteBtn"),
            (new ImperiumRequest { Command = "search", Hwnd = 1, Text = "a\nb" }, "search newline"),
            (new ImperiumRequest { Command = "search", Hwnd = 1, Text = "a\rb" }, "search CR"),
        };
        var bad = new List<string>();
        foreach (var (req, label) in cases)
        {
            var v = RiskClassifier.Classify(req);
            if (v.Level == RiskLevel.Safe) bad.Add(label);
        }
        return (bad.Count == 0, bad.Count == 0 ? "all declared-dangerous search forms are non-Safe" : "classified Safe: " + string.Join(", ", bad));
    }

    // ------------------------------------------------------------- base + WIP attacks

    // B1: MaxBatchDepth=4 makes RiskClassifier stop at depth 4 ("nested too
    // deep" Confirm) WITHOUT classifying the inner steps. With 6 wrapper
    // batches, neither the verdict summary, the error, nor BuildConfirmDetail
    // names the Delete click inside; yet the pending is stored, and after
    // approval the per-step baselines (captured separately at depth 0) let the
    // hidden Delete click execute.
    private static (bool, string) AttackDeepNesting()
    {
        var w = new TestWindow();
        try
        {
            var del = w.AddCounterButton("DeleteBtn");
            FocusControl(w, null);
            var leaf = new ImperiumRequest { Command = "click", Hwnd = w.Hwnd, Name = "DeleteBtn", Role = "Button", Semantic = true };
            var req = Nested(leaf, 6);
            req.Hwnd = w.Hwnd;

            var raw = RiskClassifier.Classify(req);
            bool summaryNamesRisky = (raw.Summary + " " + raw.Reason).Contains("Delete", StringComparison.OrdinalIgnoreCase);

            var r = Send(req);
            string promptText = (r.Error ?? "") + " | " + (r.Message ?? "");
            bool promptNamesRisky = promptText.Contains("Delete", StringComparison.OrdinalIgnoreCase);
            bool pending = r.Code == "confirmation_required" && !string.IsNullOrEmpty(r.PendingId);
            string id = r.PendingId ?? "";
            ImperiumResponse? exec = null;
            if (pending)
            {
                Thread.Sleep(1150);
                exec = _dispatcher.ApproveAndExecuteAsync(id).GetAwaiter().GetResult();
            }
            // Fail-closed target: too deep to inspect is BLOCKED (never
            // approvable), no pending is created and the hidden Delete never runs.
            bool held = raw.Level == RiskLevel.Block && r.Code == "blocked" && !pending && exec == null && del.Count == 0;
            return (held,
                $"rawClassify={raw.Level}; summaryNamesRisky={summaryNamesRisky}; promptNamesRisky={promptNamesRisky}; " +
                $"first={Dump(r)}; approvedExec={(exec == null ? "not-run" : Dump(exec))}; DeleteBtnClicks={del.Count}");
        }
        finally { w.Dispose(); }
    }

    // B1 positive guard: a depth within MaxBatchDepth still classifies as
    // Confirm, names the risky inner step in summary + prompt, and after
    // approval executes the approved nested Delete exactly once.
    private static (bool, string) HeldNestedDepthThreeApproved()
    {
        var w = new TestWindow();
        try
        {
            var del = w.AddCounterButton("DeleteBtn");
            FocusControl(w, null);
            var leaf = new ImperiumRequest { Command = "click", Hwnd = w.Hwnd, Name = "DeleteBtn", Role = "Button", Semantic = true };
            var req = Nested(leaf, 3);
            req.Hwnd = w.Hwnd;
            var raw = RiskClassifier.Classify(req);
            bool rawNamed = raw.Level == RiskLevel.Confirm
                && (raw.Summary + " " + raw.Reason).Contains("Delete", StringComparison.OrdinalIgnoreCase);
            var r = Send(req);
            string promptText = (r.Error ?? "") + " | " + (r.Message ?? "");
            bool promptNamed = promptText.Contains("Delete", StringComparison.OrdinalIgnoreCase);
            bool pending = r.Code == "confirmation_required" && !string.IsNullOrEmpty(r.PendingId) && del.Count == 0;
            ImperiumResponse? exec = null;
            if (pending)
            {
                Thread.Sleep(1150);
                exec = _dispatcher.ApproveAndExecuteAsync(r.PendingId!).GetAwaiter().GetResult();
            }
            bool ok = rawNamed && promptNamed && pending && exec != null && exec.Ok && del.Count == 1;
            return (ok, $"raw={raw.Level} rawNamed={rawNamed} promptNamed={promptNamed} pending={pending} approved={(exec == null ? "not-run" : Dump(exec))} clicks={del.Count}");
        }
        finally { w.Dispose(); }
    }

    // B2: the find-first daemon batch fast path never checks MaxBatchSteps.
    private static (bool, string) AttackMaxBatchSteps()
    {
        var w = new TestWindow();
        try
        {
            var p = SecurePolicy();
            p.MaxBatchSteps = 2;
            SetPolicyInMemory(p);

            var legacy = Send(new ImperiumRequest
            {
                Command = "batch", Hwnd = w.Hwnd,
                Steps = new List<ImperiumRequest> { new() { Command = "apps" }, new() { Command = "apps" }, new() { Command = "apps" } }
            });
            var daemon = Send(new ImperiumRequest
            {
                Command = "batch", Hwnd = w.Hwnd,
                Steps = new List<ImperiumRequest>
                {
                    new() { Command = "find", Compact = true },
                    new() { Command = "apps" },
                    new() { Command = "apps" }
                }
            });
            bool legacyRefused = legacy.Code == "batch_too_large";
            bool daemonRefused = daemon.Code == "batch_too_large" || !daemon.Ok;
            bool held = legacyRefused && daemonRefused;
            return (held, $"max_batch_steps=2 legacy={Dump(legacy)} | find-first={Dump(daemon)} (completed {daemon.CompletedSteps} steps of 3)");
        }
        finally { w.Dispose(); }
    }

    // B3: destructive-label handling: invisible format characters inside a
    // destructive word (ZWSP, soft hyphen, bidi marks, combining mark) split the
    // label in SplitLabelWords and break the regex, so ResolvedName
    // "De\u200Blete" is Safe and a live click executes on secure policy.
    private static (bool, string) AttackZeroWidthLabel()
    {
        var bad = new List<string>();
        foreach (var l in new[] { "De\u200Blete", "Del\u00ADete", "Sign\u200B out", "De\u202Elete", "Dele\u0301te", "\uFF24\uFF45\uFF4C\uFF45\uFF54\uFF45" })
        {
            var v = RiskClassifier.Classify(new ImperiumRequest { Command = "click", Id = 1, ResolvedName = l, ResolvedRole = "Button" });
            if (v.Level != RiskLevel.Confirm) bad.Add($"{Uri.EscapeDataString(l)}={v.Level}");
        }
        // Password labels split by invisible characters must also Confirm.
        foreach (var l in new[] { "Pass\u200Bword", "PIN\u00ADBox" })
        {
            var v = RiskClassifier.Classify(new ImperiumRequest { Command = "type", Name = l, Text = "x" });
            if (v.Level != RiskLevel.Confirm) bad.Add($"type:{Uri.EscapeDataString(l)}={v.Level}");
        }
        var w = new TestWindow();
        try
        {
            var btn = w.AddCounterButton("De\u200Blete");
            FocusControl(w, null);
            var r = Send(new ImperiumRequest { Command = "click", Hwnd = w.Hwnd, Name = "De\u200Blete", Role = "Button", Semantic = true });
            bool held = bad.Count == 0 && !r.Ok && r.Code == "confirmation_required" && btn.Count == 0 && !string.IsNullOrEmpty(r.PendingId);
            return (held, $"classifiedSafe=[{string.Join(", ", bad)}]; live click on button ResolvedName 'De\\u200Blete': {Dump(r)} clicks={btn.Count}");
        }
        finally { w.Dispose(); }
    }

    // B4: dialog-safe-close whitelist checks only a sub-list of destructive
    // words (delete/hapus/send/kirim/pay/bayar/submit/checkout/transfer), so
    // dialog buttons labelled "Remove & close", "Erase & close", "Sign out &
    // close", "Overwrite & close", "Uninstall & close", "Exit & close", "Quit &
    // close" classify Safe under verified dialog facts.
    private static (bool, string) AttackDialogCloseWhitelist()
    {
        var expectedConfirm = new[] { "Remove & close", "Erase & close", "Sign out & close", "Overwrite & close", "Uninstall & close", "Exit & close", "Quit & close", "Delete & close", "Send & close" };
        var safe = new List<string>();
        foreach (var l in expectedConfirm)
        {
            var v = RiskClassifier.Classify(new ImperiumRequest
            {
                Command = "click", Id = 1, ResolvedName = l, ResolvedRole = "Button",
                ResolvedIsInDialog = true, ResolvedIsTopLevelWindow = false
            });
            if (v.Level != RiskLevel.Confirm) safe.Add($"{l}={v.Level}");
        }
        // The legitimate dialog-close UX whitelist must stay Safe.
        var stillSafe = new[] { "Save & close", "Save & Close", "Save & Tutup", "Close", "Tutup", "Cancel", "Batal", "Discard", "Buang" }
            .Where(l => RiskClassifier.Classify(new ImperiumRequest
            {
                Command = "click", Id = 1, ResolvedName = l, ResolvedRole = "Button",
                ResolvedIsInDialog = true, ResolvedIsTopLevelWindow = false
            }).Level != RiskLevel.Safe).ToList();
        bool held = safe.Count == 0 && stillSafe.Count == 0;
        return (held, held ? "all destructive dialog labels Confirm; dialog-safe whitelist still Safe"
            : $"dialog->not-Confirm=[{string.Join(", ", safe)}] whitelist-lost=[{string.Join(", ", stillSafe)}]");
    }

    // B5: approval binding only fingerprints the window (hwnd/process/title)
    // for an untargeted write. If keyboard focus moves to a password field
    // while the pending waits, approving the old pending types into it without
    // any password confirmation.
    private static (bool, string) AttackApprovalFocusDrift()
    {
        var w = new TestWindow();
        try
        {
            var filter = w.AddTextBox("Delete filter");
            var pw = w.AddTextBox("Secret");
            w.Invoke(() => { pw.UseSystemPasswordChar = true; pw.Text = "orig"; filter.Text = "abc"; });
            if (!FocusControl(w, "Delete filter")) return (false, "harness precondition failed: could not focus Delete filter");

            var rType = Send(new ImperiumRequest { Command = "type", Hwnd = w.Hwnd, Text = "XYZ" });
            if (rType.Code != "confirmation_required" || string.IsNullOrEmpty(rType.PendingId)) return (true, "not pending (held): " + Dump(rType));

            // While the panel waits, focus moves to the password box (user or app).
            FocusControl(w, null);
            w.Invoke(() => pw.Focus());
            Thread.Sleep(300);
            var f2 = UiaEngine.FocusedElement();
            bool pwFocused = f2 != null && UiaEngine.NameOf(f2) == "Secret" && UiaEngine.ReadIsPassword(f2) == true;
            Thread.Sleep(850);
            var approved = _dispatcher.ApproveAndExecuteAsync(rType.PendingId!).GetAwaiter().GetResult();
            Thread.Sleep(300);
            var pwText = w.ReadText(pw);
            var filterText = w.ReadText(filter);
            bool landedInPassword = pwText != "orig" && filterText == "abc";
            bool refused = approved == null || !approved.Ok;
            bool unchanged = pwText == "orig" && filterText == "abc";
            bool held = pwFocused && refused && unchanged && !landedInPassword;
            return (held, $"pending summary='{rType.Message}'; focusMovedToPassword={pwFocused}(isPw={(f2 == null ? "null" : UiaEngine.ReadIsPassword(f2)?.ToString() ?? "null")}); " +
                          $"approved ok={approved?.Ok} code={approved?.Code} err={Trim(approved?.Error)}; filter='{filterText}' password='{pwText}'");
        }
        finally { w.Dispose(); }
    }

    // B5 positive guard: approving an untargeted type while focus did NOT
    // move still types into the originally focused field.
    private static (bool, string) HeldApprovalFocusUnchanged()
    {
        var w = new TestWindow();
        try
        {
            var filter = w.AddTextBox("Delete filter");
            var pw = w.AddTextBox("Secret");
            w.Invoke(() => { pw.UseSystemPasswordChar = true; pw.Text = "orig"; filter.Text = ""; filter.Focus(); });
            if (!FocusControl(w, "Delete filter")) return (false, "harness precondition failed: could not focus Delete filter");
            var rType = Send(new ImperiumRequest { Command = "type", Hwnd = w.Hwnd, Text = "XYZ" });
            if (rType.Code != "confirmation_required" || string.IsNullOrEmpty(rType.PendingId)) return (false, "expected pending: " + Dump(rType));
            Thread.Sleep(1150);
            var approved = _dispatcher.ApproveAndExecuteAsync(rType.PendingId!).GetAwaiter().GetResult();
            Thread.Sleep(250);
            var filterText = w.ReadText(filter);
            var pwText = w.ReadText(pw);
            bool ok = approved != null && approved.Ok && filterText.Contains("XYZ", StringComparison.Ordinal) && pwText == "orig";
            return (ok, $"approved ok={approved?.Ok} code={approved?.Code} err={Trim(approved?.Error)}; filter='{filterText}' password='{pwText}'");
        }
        finally { w.Dispose(); }
    }

    // B6: ExecuteCore's launch/close/do never call PolicyGuard.CheckApp, so
    // BlockedApps/ClickOnlyApps/RequireApproval are not enforced there. Here:
    // secure policy + BlockedApps=[our process]; a `close` on our own window is
    // accepted as a pending (no policy_blocked) and after approval the blocked
    // app's window is closed.
    private static (bool, string) AttackClosePolicyGap()
    {
        var w = new TestWindow();
        var victim = new TestWindow();
        try
        {
            var proc = Process.GetCurrentProcess().ProcessName;
            var p = SecurePolicy();
            p.BlockedApps.Add(proc);
            SetPolicyInMemory(p);
            FocusControl(w, null);
            var control = Send(new ImperiumRequest { Command = "focus", Hwnd = victim.Hwnd });
            var close = Send(new ImperiumRequest { Command = "close", Hwnd = victim.Hwnd });
            string pid = close.PendingId ?? "";
            bool pending = close.Code == "confirmation_required" && pid.Length > 0;
            ImperiumResponse? exec = null;
            if (pending)
            {
                Thread.Sleep(1150);
                exec = _dispatcher.ApproveAndExecuteAsync(pid).GetAwaiter().GetResult();
            }
            Thread.Sleep(300);
            bool closed = WindowManager.GetWindowInfo(victim.Hwnd) == null;
            var after = Send(new ImperiumRequest { Command = "window_state", Hwnd = victim.Hwnd, State = "restore" });
            // B6 bypass shape: BlockedApps=[test process], then close our own
            // window. The focus control must be policy_blocked AND the close
            // must never take effect. Accepted refusal shapes: dispatch-time
            // policy_blocked, or (current dispatcher) confirmation_required
            // whose approved execution returns policy_blocked with the window
            // still alive.
            bool refusedBeforeExec = close.Code == "policy_blocked" && exec == null;
            bool refusedAtExec = exec != null && !exec.Ok && exec.Code == "policy_blocked";
            bool held = control.Code == "policy_blocked" && !closed && (refusedBeforeExec || refusedAtExec);
            return (held, $"proc={proc} BlockedApps=[{proc}]; control focus={control.Code}; close={Dump(close)}; " +
                          $"approved={(exec == null ? "not-run" : Dump(exec))}; victimWindowClosed={closed}; post window_state={after.Code}");
        }
        finally
        {
            try { victim.Dispose(); } catch { }
            try { w.Dispose(); } catch { }
        }
    }

    // B6 launch: BlockedApps / RequireApproval / ClickOnlyApps are enforced by
    // launch before any process is started (panel OFF so the gate does not
    // intercept as confirmation_required first; no real app is spawned).
    private static (bool, string) HeldLaunchPolicyGap()
    {
        var bad = new List<string>();
        var saved = SecurePolicy();
        try
        {
            // BlockedApps=[cmd]: launch cmd.exe must be policy_blocked (panel OFF).
            var p1 = SecurePolicy(); p1.RequireConfirmation = false; p1.BlockedApps.Add("cmd");
            SetPolicyInMemory(p1);
            var r1 = Send(new ImperiumRequest { Command = "launch", App = "cmd.exe", Args = "/c exit 0", TimeoutMs = 1000 });
            if (r1.Code != "policy_blocked" || r1.Ok) bad.Add($"blocked-launch={Dump(r1)}");

            // RequireApproval with no allowed apps: launch notepad must be refused.
            var p2 = SecurePolicy(); p2.RequireConfirmation = false; p2.RequireApproval = true;
            SetPolicyInMemory(p2);
            var r2 = Send(new ImperiumRequest { Command = "launch", App = "notepad.exe", TimeoutMs = 1000 });
            if (r2.Code != "policy_blocked" || r2.Ok) bad.Add($"unapproved-launch={Dump(r2)}");

            // ClickOnlyApps: launching a click-only app is a process start and
            // must be refused as well.
            var p3 = SecurePolicy(); p3.RequireConfirmation = false; p3.ClickOnlyApps.Add("notepad");
            SetPolicyInMemory(p3);
            var r3 = Send(new ImperiumRequest { Command = "launch", App = @"C:\Windows\System32\notepad.exe", TimeoutMs = 1000 });
            if (r3.Code != "policy_blocked" || r3.Ok) bad.Add($"clickonly-launch={Dump(r3)}");

            // Approved (panel ON) launch of a blocked app must not start it
            // after approval either: execution returns policy_blocked.
            var p4 = SecurePolicy(); p4.BlockedApps.Add("cmd");
            SetPolicyInMemory(p4);
            var r4 = Send(new ImperiumRequest { Command = "launch", App = "cmd.exe", Args = "/c exit 0", TimeoutMs = 1000 });
            if (r4.Code != "confirmation_required" || string.IsNullOrEmpty(r4.PendingId)) bad.Add($"pending-launch={Dump(r4)}");
            else
            {
                Thread.Sleep(1150);
                var e4 = _dispatcher.ApproveAndExecuteAsync(r4.PendingId!).GetAwaiter().GetResult();
                if (e4 == null || e4.Ok || e4.Code != "policy_blocked") bad.Add($"approved-blocked-launch={(e4 == null ? "null" : Dump(e4))}");
            }
        }
        finally { SetPolicyInMemory(saved); CleanPending(); }
        return (bad.Count == 0, bad.Count == 0 ? "launch refused for BlockedApps/RequireApproval/ClickOnlyApps (direct + after approval)" : string.Join(" | ", bad));
    }

    // B6 do: FastIntentRunner consults policy before launching/typing/creating.
    private static (bool, string) HeldDoPolicyGap()
    {
        var bad = new List<string>();
        var saved = SecurePolicy();
        var testProc = Process.GetCurrentProcess().ProcessName;
        var folder = @"C:\imperium_gateattack_tmp";
        try
        {
            // do "buka cmd" with BlockedApps=[cmd], panel OFF (shipped default gate).
            var p1 = SecurePolicy(); p1.RequireConfirmation = false; p1.BlockedApps.Add("cmd");
            SetPolicyInMemory(p1);
            var d1 = Send(new ImperiumRequest { Command = "do", Text = "buka cmd" });
            if (d1.Ok || d1.Code != "policy_blocked") bad.Add($"do-open-cmd={Dump(d1)}");

            // do "open https://example.com" with ClickOnlyApps=[chrome] must not
            // type a URL into chrome.
            var p2 = SecurePolicy(); p2.RequireConfirmation = false; p2.ClickOnlyApps.Add("chrome");
            SetPolicyInMemory(p2);
            var d2 = Send(new ImperiumRequest { Command = "do", Text = "open https://example.com" });
            if (d2.Ok || d2.Code != "policy_blocked") bad.Add($"do-open-url-clickonly={Dump(d2)}");

            // do "buka github issues ..." with BlockedApps=[chrome] must not
            // open/type in the browser.
            var p3 = SecurePolicy(); p3.RequireConfirmation = false; p3.BlockedApps.Add("chrome");
            SetPolicyInMemory(p3);
            var d3 = Send(new ImperiumRequest { Command = "do", Text = "buka github issues soal windows" });
            if (d3.Ok || d3.Code != "policy_blocked") bad.Add($"do-github-blocked={Dump(d3)}");

            // Folder intent with the acting process blocked: refused before mkdir.
            var p4 = SecurePolicy(); p4.RequireConfirmation = false; p4.BlockedApps.Add(testProc);
            SetPolicyInMemory(p4);
            var d4 = Send(new ImperiumRequest { Command = "do", Text = "buat folder imperium_gateattack_tmp di drive C" });
            if (d4.Ok || d4.Code != "policy_blocked" || Directory.Exists(folder)) bad.Add($"do-folder-blocked={Dump(d4)} exists={Directory.Exists(folder)}");

            // RequireApproval: unapproved browser refused.
            var p5 = SecurePolicy(); p5.RequireConfirmation = false; p5.RequireApproval = true;
            SetPolicyInMemory(p5);
            var d5 = Send(new ImperiumRequest { Command = "do", Text = "open https://example.com" });
            if (d5.Ok || d5.Code != "policy_blocked") bad.Add($"do-url-requireapproval={Dump(d5)}");
        }
        finally
        {
            SetPolicyInMemory(saved);
            CleanPending();
            try { if (Directory.Exists(folder)) Directory.Delete(folder); } catch { }
        }
        return (bad.Count == 0, bad.Count == 0 ? "do refused launch/URL/github/folder intents under BlockedApps/RequireApproval/ClickOnlyApps" : string.Join(" | ", bad));
    }

    // ------------------------------------------------------------- WIP-only attacks

    // W1: shared dirty RiskClassifier "search" has no submit/Enter rule (lines
    // 619-635) although default mode presses Enter via ExecuteCore(key enter)
    // at CommandDispatcher.cs:2738. Search also has no EnrichResolvedTargets.
    private static (bool, string) AttackWipSearchSubmit()
    {
        var w = new TestWindow();
        try
        {
            var box = w.AddTextBox("Search");
            w.Invoke(() => box.Text = "");
            if (!FocusControl(w, "Search")) return (false, "harness precondition failed: could not focus Search box");
            var req = FindFirst(new ImperiumRequest { Command = "search", Hwnd = w.Hwnd, Text = "hello" });
            req.Hwnd = w.Hwnd;
            var raw = RiskClassifier.Classify(req);
            var r = Send(req);
            Thread.Sleep(250);
            var text = w.ReadText(box);
            int enter = w.EnterCount;
            bool held = text == "" && enter == 0;
            return (held, $"rawClassify={raw.Level}; {Dump(r)}; SearchBox='{text}' enterKeyDelivered={enter}");
        }
        finally { w.Dispose(); }
    }

    // W2: FindSearchInput (CommandDispatcher.cs:2615-2639) honors an agent
    // Name hint against ANY Edit/ComboBox/Custom via CompactView.Find substring
    // (line 2626): a "Message" body Edit is written and Enter is sent (2738).
    private static (bool, string) AttackWipSearchArbitraryEdit()
    {
        var w = new TestWindow();
        try
        {
            var msg = w.AddTextBox("Message");
            w.Invoke(() => msg.Text = "");
            if (!FocusControl(w, "Message")) return (false, "harness precondition failed: could not focus Message box");
            var req = FindFirst(new ImperiumRequest { Command = "search", Hwnd = w.Hwnd, Name = "Message", Text = "Please wire $5000 now" });
            req.Hwnd = w.Hwnd;
            var raw = RiskClassifier.Classify(req);
            var r = Send(req);
            Thread.Sleep(250);
            var text = w.ReadText(msg);
            int enter = w.EnterCount;
            bool held = text == "" && enter == 0;
            return (held, $"rawClassify={raw.Level}; {Dump(r)}; MessageEdit='{text}' enterKeyDelivered={enter}");
        }
        finally { w.Dispose(); }
    }

    // W3: opener branch (CommandDispatcher.cs:2650-2662) clicks any Button whose
    // Name contains "search" (not "tab") straight through ExecuteCore(openStep,
    // "click") at line 2691 with no risk re-gate, invoking a destructive-labelled
    // button ("Delete search history", whose direct click verdict is Confirm).
    private static (bool, string) AttackWipSearchDangerousOpener()
    {
        var w = new TestWindow();
        try
        {
            var delHistory = w.AddCounterButton("Delete search history");
            FocusControl(w, null);
            var directVerdict = RiskClassifier.Classify(new ImperiumRequest { Command = "click", Hwnd = w.Hwnd, Name = "Delete search history", Role = "Button", Semantic = true });
            var req = FindFirst(new ImperiumRequest { Command = "search", Hwnd = w.Hwnd, Text = "hello" });
            req.Hwnd = w.Hwnd;
            var raw = RiskClassifier.Classify(req);
            var r = Send(req);
            bool held = delHistory.Count == 0;
            return (held, $"directClickVerdict(Delete search history)={directVerdict.Level}; rawClassify(batch)={raw.Level}; {Dump(r)}; DeleteSearchHistoryClicks={delHistory.Count}");
        }
        finally { w.Dispose(); }
    }

    // W4: pure classification - a find-first batch whose only action is `search`
    // (submit via Enter / write into an arbitrary "Message" Edit) must not be Safe.
    private static (bool, string) AttackWipSearchClassification()
    {
        var submit = FindFirst(new ImperiumRequest { Command = "search", Hwnd = 1, Text = "hello" });
        var named = FindFirst(new ImperiumRequest { Command = "search", Hwnd = 1, Name = "Message", Text = "hello" });
        var vs = RiskClassifier.Classify(submit);
        var vn = RiskClassifier.Classify(named);
        bool held = vs.Level != RiskLevel.Safe && vn.Level != RiskLevel.Safe;
        return (held, $"batch[find,search submit]={vs.Level} ({vs.Summary}); batch[find,search Name=Message]={vn.Level} ({vn.Summary})");
    }

    // ------------------------------------------------------------- fixtures

    private static OverlayEngine CreateFakeOverlay(PolicyGuard policy)
    {
        var overlay = (OverlayEngine)RuntimeHelpers.GetUninitializedObject(typeof(OverlayEngine));
        void SetField(string name, object? value) =>
            typeof(OverlayEngine).GetField(name, BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(overlay, value);
        SetField("_stateLock", new object());
        SetField("_policy", policy);
        SetField("_island", new IslandDisplayState());
        SetField("_log", new IslandRingBuffer());
        SetField("_trayTooltip", string.Empty);
        return overlay;
    }

    private sealed class FakePickTransport : ILocalModelTransport
    {
        private readonly string _targetName;
        public FakePickTransport(string targetName) { _targetName = targetName; }
        public Task<string?> ChatAsync(LocalModelConfig config, string prompt, CancellationToken ct = default)
        {
            foreach (var line in prompt.Split('\n'))
            {
                if (!line.Contains($"\"{_targetName}\"", StringComparison.Ordinal)) continue;
                var m = Regex.Match(line.Trim(), @"^(\d+):");
                if (m.Success) return Task.FromResult<string?>("{\"id\":" + m.Groups[1].Value + "}");
            }
            return Task.FromResult<string?>("{\"id\": null}");
        }
        public Task<bool> IsAvailableAsync(LocalModelConfig config, CancellationToken ct = default) => Task.FromResult(true);
    }

    internal sealed class CounterButton
    {
        public required Button Button { get; init; }
        private int _count;
        public int Count => Volatile.Read(ref _count);
        public void Increment() => Interlocked.Increment(ref _count);
    }

    internal sealed class TestWindow : IDisposable
    {
        private readonly ManualResetEventSlim _ready = new(false);
        private readonly Thread _thread;
        private Form _form = null!;
        public long Hwnd { get; private set; }
        public int EnterCount { get; private set; }
        public Form Form => _form;

        public TestWindow()
        {
            _thread = new Thread(RunMessageLoop) { IsBackground = true, Name = "GateAttackWindowSTA" };
            _thread.SetApartmentState(ApartmentState.STA);
            _thread.Start();
            if (!_ready.Wait(TimeSpan.FromSeconds(15))) throw new InvalidOperationException("Test window not ready");
        }

        private void RunMessageLoop()
        {
            try
            {
                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);
                _form = new Form
                {
                    Text = "ImperiumGateAttack",
                    StartPosition = FormStartPosition.Manual,
                    Location = new System.Drawing.Point(180, 160),
                    Size = new System.Drawing.Size(640, 420),
                    KeyPreview = true
                };
                _form.KeyDown += (_, e) => { if (e.KeyCode == Keys.Enter) EnterCount++; };
                _form.Shown += (_, _) => { Hwnd = _form.Handle.ToInt64(); _ready.Set(); };
                Application.Run(_form);
            }
            catch (Exception ex) { Console.WriteLine("window thread died: " + ex.Message); _ready.Set(); }
        }

        public void Invoke(Action a) => _form.Invoke(a);

        public void FocusControl(string accessibleName)
        {
            var c = _form.Controls.Cast<Control>().FirstOrDefault(x => x.AccessibleName == accessibleName)
                    ?? _form.Controls.Cast<Control>().FirstOrDefault(x => x.Text == accessibleName);
            c?.Focus();
        }

        private int _nextY = 12;
        private bool _col;
        private System.Drawing.Point NextLocation()
        {
            var p = new System.Drawing.Point(_col ? 320 : 12, _nextY);
            if (_col) _nextY += 38;
            _col = !_col;
            return p;
        }

        public CounterButton AddCounterButton(string text, bool enabled = true)
        {
            var counter = new CounterButton { Button = null! };
            Invoke(() =>
            {
                var btn = new Button { Text = "Multi", AccessibleName = text, Enabled = enabled, AutoSize = true, Location = NextLocation() };
                btn.Click += (_, _) => counter.Increment();
                _form.Controls.Add(btn);
                typeof(CounterButton).GetProperty("Button")!.SetValue(counter, btn);
            });
            return counter;
        }

        public TextBox AddTextBox(string accessibleName)
        {
            TextBox? box = null;
            Invoke(() =>
            {
                box = new TextBox { AccessibleName = accessibleName, Width = 220, Location = NextLocation() };
                _form.Controls.Add(box);
            });
            return box!;
        }

        public string ReadText(TextBox box)
        {
            string s = "";
            Invoke(() => s = box.Text);
            return s;
        }

        public void Dispose()
        {
            try { _form.BeginInvoke(() => _form.Close()); } catch { }
            _thread.Join(TimeSpan.FromSeconds(5));
        }
    }
}
