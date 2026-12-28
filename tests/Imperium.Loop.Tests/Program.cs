using System.Diagnostics;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Windows.Forms;
using Imperium.Core;
using Imperium.Daemon;

// Plain console test harness (no test-framework NuGet dependency).
// Exit code 0 = all checks passed, 1 = at least one failed.
// UI tests use a WinForms window owned by this process on an STA thread;
// all dispatcher/UIA calls run on this (MTA) main thread.
internal static class Program
{
    private static int _passed;
    private static int _failed;
    private static string _filter = string.Empty;

    private static PolicyGuard _policy = null!;
    private static CommandDispatcher _dispatcher = null!;
    private static TestWindow _window = null!;
    private static OverlayEngine? _overlayForTestHide;

    [STAThread]
    private static int Main(string[] args)
    {
        _filter = args.Length > 0 ? args[0] : string.Empty;

        // NOTE: this harness creates PolicyGuard with an explicit in-memory
        // policy and a redirected telemetry path; it never reads or writes
        // %LOCALAPPDATA%/Imperium/policy.json or telemetry.jsonl.
        _policy = new PolicyGuard(new PolicyConfig(), persistPolicy: false);
        // Opt-in panel gate: these legacy scenarios exercise the panel-ON
        // path, so force it IN MEMORY ONLY (never persisted; the user's
        // policy.json stays byte-identical). The panel-OFF path has its own
        // scenario (RunConfirmationOptOutTests). QC finding: this harness used
        // to call UpdatePolicy, which rewrote the user's live policy.json.
        var originalPolicy = CloneTestPolicy(_policy.Policy);
        var gatePolicy = CloneTestPolicy(_policy.Policy);
        gatePolicy.RequireConfirmation = true;
        _policy.SetPolicyInMemory(gatePolicy);
        var capture = new FastCapture();
        var uia = new UiaEngine();
        var watch = new WatchEngine(capture, uia);
        var overlay = CreateFakeOverlay(_policy);
        _overlayForTestHide = overlay;
        _dispatcher = new CommandDispatcher(capture, uia, watch, overlay, _policy, null, () => { });
        _dispatcher.TelemetryPathOverride = Path.Combine(Path.GetTempPath(), $"imperium-loop-tests-telemetry-{Environment.ProcessId}.jsonl");
        _dispatcher.LocalModelConfigOverride = new LocalModelConfig
        {
            Enabled = true, BaseUrl = "http://127.0.0.1:9", Model = "loop-fake", TimeoutMs = 500
        };

        _window = new TestWindow();
        // Round 3 (QC C): the harness never reads the user's live policy or
        // telemetry bytes. Isolation is proven structurally on a FIXTURE file
        // in a temp directory: the isolated guard must leave a fixture policy
        // byte-identical across a full Loop run's policy churn, and the
        // production guard must be the only thing that reports PersistsPolicyToDisk.
        var fixtureDir = Path.Combine(Path.GetTempPath(), $"imperium-loop-isolation-{Environment.ProcessId}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(fixtureDir);
        var fixturePolicyPath = Path.Combine(fixtureDir, "policy.json");
        var fixtureModelPath = Path.Combine(fixtureDir, "local-model.json");
        var fixtureTelemetryPath = Path.Combine(fixtureDir, "telemetry.jsonl");
        File.WriteAllText(fixturePolicyPath, "{\"require_confirmation\":true,\"fixture\":\"loop-isolation-sentinel\"}");
        File.WriteAllText(fixtureModelPath, "{\"enabled\":false,\"fixture\":\"loop-isolation-sentinel\"}");
        var fixturePolicyBefore = FixtureStamp(fixturePolicyPath);
        var fixtureModelBefore = FixtureStamp(fixtureModelPath);
        var livePolicyPath = ImperiumDefaults.PolicyFile;
        bool policyPathIsLive = Path.GetFullPath(fixturePolicyPath).Equals(Path.GetFullPath(livePolicyPath), StringComparison.OrdinalIgnoreCase);
        try
        {
            RunKillSwitchTests();
            RunWaitExpectTests();
            RunConfirmationPendingTests();
            RunExternalReviewTests();
            RunPureMatchingTests();
            RunResolutionTests();
            RunDeepSeekReviewTests();
            RunIslandTests();
            RunUxGateFixTests();
            RunConfirmationOptOutTests();
            RunWindowsExecutorFixTests();
            RunFastBatchTests();
        }
        finally
        {
            // In-memory seam only: an isolated PolicyGuard(persistPolicy:false)
            // is used for the whole run, so no policy file was ever written.
            try { _policy.SetPolicyInMemory(originalPolicy); } catch { }
            try { _policy.Resume(); } catch { }
            _window.Dispose();
            capture.Dispose();
            try { File.Delete(_dispatcher.TelemetryPathOverride!); } catch { }
            try { if (File.Exists(_dispatcher.TelemetryPathOverride + ".1")) File.Delete(_dispatcher.TelemetryPathOverride + ".1"); } catch { }
            var fixturePolicyAfter = FixtureStamp(fixturePolicyPath);
            var fixtureModelAfter = FixtureStamp(fixtureModelPath);
            bool fixturePolicyOk = fixturePolicyBefore == fixturePolicyAfter && fixturePolicyBefore != "error" && fixturePolicyBefore != "missing";
            bool fixtureModelOk = fixtureModelBefore == fixtureModelAfter && fixtureModelBefore != "error" && fixtureModelBefore != "missing";
            bool telemetryOutsideFixture = !string.Equals(Path.GetFullPath(_dispatcher.TelemetryPathOverride!), Path.GetFullPath(fixtureTelemetryPath), StringComparison.OrdinalIgnoreCase)
                && !string.Equals(Path.GetFullPath(_dispatcher.TelemetryPathOverride!), Path.GetFullPath(ImperiumDefaults.TelemetryFile), StringComparison.OrdinalIgnoreCase);
            bool isolatedGuard = !_policy.PersistsPolicyToDisk;
            if (fixturePolicyOk && fixtureModelOk && isolatedGuard && !policyPathIsLive && telemetryOutsideFixture)
            {
                _passed++;
                Console.WriteLine($"[PASS] policy isolation: fixture policy/model untouched by full Loop run, isolated guard, telemetry redirected to temp :: policy={fixturePolicyAfter} model={fixtureModelAfter}");
            }
            else
            {
                _failed++;
                Console.WriteLine($"[FAIL] policy isolation: fixture/invariant failure :: fixturePolicyOk={fixturePolicyOk} fixtureModelOk={fixtureModelOk} isolatedGuard={isolatedGuard} policyPathIsLive={policyPathIsLive} telemetryOutside={telemetryOutsideFixture} before={fixturePolicyBefore} after={fixturePolicyAfter}");
            }
            try { Directory.Delete(fixtureDir, recursive: true); } catch { }
        }

        Console.WriteLine($"TESTS: {_passed} passed, {_failed} failed");
        return _failed == 0 ? 0 : 1;
    }

    private static void RunKillSwitchTests()
    {
        // --- Unit-level: BeginAction while stopped ---
        _policy.Resume();
        _policy.TriggerStop("test kill-switch unit");
        var stoppedToken = _policy.BeginAction("test");
        Check(stoppedToken.IsCancellationRequested,
            "killswitch: BeginAction while stopped returns an already-cancelled token",
            $"IsCancellationRequested={stoppedToken.IsCancellationRequested}");
        _policy.EndAction();

        // --- Dispatcher-level: state-changing commands blocked while stopped ---
        var doResp = Send(new ImperiumRequest { Command = "do", Text = "zzz-no-local-intent-match-zzz" });
        Check(!doResp.Ok && doResp.Code == "stopped",
            "killswitch: 'do' blocked with code=stopped while stopped",
            $"ok={doResp.Ok} code={doResp.Code} error={doResp.Error} msg={doResp.Message}");

        var launchResp = Send(new ImperiumRequest
        {
            Command = "launch",
            App = "imperium-nonexistent-app-xyz123.exe",
            TimeoutMs = 800
        });
        Check(!launchResp.Ok && launchResp.Code == "stopped",
            "killswitch: 'launch' blocked with code=stopped while stopped (no app launched)",
            $"ok={launchResp.Ok} code={launchResp.Code} error={launchResp.Error}");

        var clickCounter = _window.AddCounterButton("StopClickBtn");
        int clicksBefore = clickCounter.Count;
        var clickResp = Send(new ImperiumRequest
        {
            Command = "click",
            Hwnd = _window.Hwnd,
            Name = "StopClickBtn",
            Role = "Button",
            Semantic = true
        });
        Check(!clickResp.Ok && clickResp.Code == "stopped" && clickCounter.Count == clicksBefore,
            "killswitch: semantic 'click' blocked with code=stopped while stopped, zero clicks",
            $"ok={clickResp.Ok} code={clickResp.Code} error={clickResp.Error} clicks={clickCounter.Count} (before={clicksBefore})");

        var batchResp = Send(new ImperiumRequest
        {
            Command = "batch",
            Hwnd = _window.Hwnd,
            Steps = new List<ImperiumRequest>
            {
                new() { Command = "click", Name = "StopClickBtn", Role = "Button", Semantic = true }
            }
        });
        Check(!batchResp.Ok && batchResp.Code == "stopped" && clickCounter.Count == clicksBefore,
            "killswitch: 'batch' blocked with code=stopped while stopped, step did not run",
            $"ok={batchResp.Ok} code={batchResp.Code} error={batchResp.Error} clicks={clickCounter.Count} completed={batchResp.CompletedSteps}");

        // Read-only commands stay allowed while stopped.
        var appsResp = Send(new ImperiumRequest { Command = "apps" });
        Check(appsResp.Ok,
            "killswitch: read-only 'apps' still allowed while stopped",
            $"ok={appsResp.Ok} code={appsResp.Code} error={appsResp.Error}");

        // --- Agent 'resume' via the dispatcher is blocked (fail-closed);
        // only the physical user can resume, via the tray menu which calls
        // PolicyGuard.Resume() directly (no request can express it). ---
        var resumeResp = Send(new ImperiumRequest { Command = "resume" });
        Check(!resumeResp.Ok && resumeResp.Code == "blocked" && _policy.IsStopped,
            "killswitch: dispatcher 'resume' from agent is blocked, still stopped",
            $"ok={resumeResp.Ok} code={resumeResp.Code}");

        // Physical-user resume path (tray menu equivalent):
        _policy.Resume();
        Check(!_policy.IsStopped,
            "killswitch: physical resume (PolicyGuard.Resume, tray path) clears stopped state",
            $"IsStopped={_policy.IsStopped}");

        var tokenAfterResume = _policy.BeginAction("test-after-resume");
        Check(!tokenAfterResume.IsCancellationRequested,
            "killswitch: BeginAction after resume returns a live token",
            $"IsCancellationRequested={tokenAfterResume.IsCancellationRequested}");
        _policy.EndAction();

        // A non-empty 'do' is now Always-Confirm at the risk gate (keyword
        // regexes cannot prove an intent read-only), so after resume it must
        // stop at confirmation_required instead of reaching the intent
        // runner. That still proves it passed the stopped gate: the code is
        // confirmation_required, not stopped. It is stored as a pending;
        // reject it physically-equivalent here so later tests are unfrozen.
        var doResp2 = Send(new ImperiumRequest { Command = "do", Text = "zzz-no-local-intent-match-zzz" });
        Check(!doResp2.Ok && doResp2.Code == "confirmation_required" && !string.IsNullOrWhiteSpace(doResp2.PendingId),
            "killswitch: 'do' past stopped gate after resume is confirmation_required + pending (always-confirm rule)",
            $"ok={doResp2.Ok} code={doResp2.Code} pending={doResp2.PendingId} error={doResp2.Error}");
        if (!string.IsNullOrWhiteSpace(doResp2.PendingId))
            _dispatcher.PendingStore.TryReject(doResp2.PendingId, DateTimeOffset.UtcNow, "test_cleanup");
        _overlayForTestHide?.HideConfirmation();

        // 'launch' past the gate: an empty app is rejected by the launch case
        // itself (missing_app) - proves the gate passed without launching anything.
        var launchResp2 = Send(new ImperiumRequest { Command = "launch" });
        Check(launchResp2.Code == "missing_app",
            "killswitch: 'launch' allowed past the gate after resume (missing_app, nothing launched)",
            $"ok={launchResp2.Ok} code={launchResp2.Code} error={launchResp2.Error}");

        var clickResp2 = Send(new ImperiumRequest
        {
            Command = "click",
            Hwnd = _window.Hwnd,
            Name = "StopClickBtn",
            Role = "Button",
            Semantic = true
        });
        Check(clickResp2.Ok && clickCounter.Count == clicksBefore + 1,
            "killswitch: semantic 'click' works after resume (exactly one click)",
            $"ok={clickResp2.Ok} code={clickResp2.Code} error={clickResp2.Error} clicks={clickCounter.Count} (before={clicksBefore})");

        var batchResp2 = Send(new ImperiumRequest
        {
            Command = "batch",
            Steps = new List<ImperiumRequest> { new() { Command = "apps" } }
        });
        Check(batchResp2.Ok && batchResp2.CompletedSteps == 1,
            "killswitch: 'batch' works after resume",
            $"ok={batchResp2.Ok} code={batchResp2.Code} error={batchResp2.Error} completed={batchResp2.CompletedSteps}");
    }

    private static void RunWaitExpectTests()
    {
        _policy.Resume();
        long hwnd = _window.Hwnd;

        // --- wait_target_ms: a button that appears after ~400 ms gets clicked ---
        var lateCreated = new ManualResetEventSlim(false);
        CounterButton? late = null;
        _ = Task.Run(async () =>
        {
            await Task.Delay(400).ConfigureAwait(false);
            _window.Invoke(() =>
            {
                late = _window.AddCounterButton("LateBtn");
                lateCreated.Set();
            });
        });
        var swLate = Stopwatch.StartNew();
        var lateResp = Send(new ImperiumRequest
        {
            Command = "click", Hwnd = hwnd, Name = "LateBtn", Role = "Button",
            Semantic = true, WaitTargetMs = 5000
        });
        swLate.Stop();
        bool lateSeen = lateCreated.Wait(TimeSpan.FromSeconds(5));
        Check(lateResp.Ok && lateSeen && late!.Count == 1 && swLate.ElapsedMilliseconds >= 380,
            "wait: button appearing after 400ms is clicked with wait_target_ms",
            $"ok={lateResp.Ok} code={lateResp.Code} error={lateResp.Error} clicks={(lateSeen ? late!.Count.ToString() : "?")} elapsedMs={swLate.ElapsedMilliseconds}");

        // --- a longer name must not be clicked while the exact one is missing ---
        var saveAs = _window.AddCounterButton("Store As");
        CounterButton? save = null;
        var addSave = Task.Run(async () => { await Task.Delay(400); save = _window.AddCounterButton("Store"); });
        var saveResp = Send(new ImperiumRequest
        {
            Command = "click", Hwnd = hwnd, Name = "Store", Role = "Button", Semantic = true, WaitTargetMs = 5000
        });
        addSave.Wait(5000);
        Check(saveResp.Ok && saveAs.Count == 0 && save!.Count == 1,
            "wait: waits for exact 'Store' instead of clicking 'Store As'",
            $"ok={saveResp.Ok} code={saveResp.Code} as={saveAs.Count} exact={save?.Count}");

        // --- a condition that already held is flagged, not presented as proof ---
        var already = Send(new ImperiumRequest
        {
            Command = "click", Hwnd = hwnd, Name = "Store", Role = "Button", Semantic = true,
            Expect = new ExpectSpec { Name = "Store As" }
        });
        Check(already.Ok && already.Data?.ContainsKey("expect_already_met") == true,
            "expect: condition true before the action is flagged", $"ok={already.Ok} code={already.Code}");

        // --- wait_target_ms: a disabled button enabled later gets clicked ---
        var enableBtn = _window.AddCounterButton("EnableBtn", enabled: false);
        _ = Task.Run(async () =>
        {
            await Task.Delay(400).ConfigureAwait(false);
            _window.BeginInvoke(() => enableBtn.Button.Enabled = true);
        });
        var swEnable = Stopwatch.StartNew();
        var enableResp = Send(new ImperiumRequest
        {
            Command = "click", Hwnd = hwnd, Name = "EnableBtn", Role = "Button",
            Semantic = true, WaitTargetMs = 5000
        });
        swEnable.Stop();
        Check(enableResp.Ok && enableBtn.Count == 1 && swEnable.ElapsedMilliseconds >= 380,
            "wait: disabled button enabled later is clicked with wait_target_ms",
            $"ok={enableResp.Ok} code={enableResp.Code} error={enableResp.Error} clicks={enableBtn.Count} elapsedMs={swEnable.ElapsedMilliseconds}");

        // --- wait_target_ms: target that never appears times out locally ---
        var swGhost = Stopwatch.StartNew();
        var ghostResp = Send(new ImperiumRequest
        {
            Command = "click", Hwnd = hwnd, Name = "GhostBtnXYZ", Role = "Button",
            Semantic = true, WaitTargetMs = 1200
        });
        swGhost.Stop();
        Check(!ghostResp.Ok && ghostResp.Code == "target_not_found" && swGhost.ElapsedMilliseconds >= 1100,
            "wait: missing target returns target_not_found after polling the full wait",
            $"ok={ghostResp.Ok} code={ghostResp.Code} error={ghostResp.Error} elapsedMs={swGhost.ElapsedMilliseconds}");

        // --- expect success: click adds a marker label, verified locally ---
        var markerBtn = _window.AddButtonThatAddsLabel("MarkerBtn", "DoneMarker");
        var markerResp = Send(new ImperiumRequest
        {
            Command = "click", Hwnd = hwnd, Name = "MarkerBtn", Role = "Button", Semantic = true,
            Expect = new ExpectSpec { Name = "DoneMarker", TimeoutMs = 3000 }
        });
        Check(markerResp.Ok && markerBtn.Count == 1 && markerResp.Data?.ContainsKey("expect_already_met") != true,
            "expect: success when the post-click condition appears",
            $"flag={markerResp.Data?.ContainsKey("expect_already_met")} ok={markerResp.Ok} code={markerResp.Code} error={markerResp.Error} clicks={markerBtn.Count}");

        // --- expect_failed stops a batch; later steps do not run; exactly one click ---
        var failBtn = _window.AddCounterButton("FailExpectBtn");
        var laterBtn = _window.AddCounterButton("LaterStepBtn");
        var batchResp = Send(new ImperiumRequest
        {
            Command = "batch", Hwnd = hwnd,
            Steps = new List<ImperiumRequest>
            {
                new() { Command = "click", Name = "FailExpectBtn", Role = "Button", Semantic = true,
                        Expect = new ExpectSpec { Name = "NeverAppearsXYZ", TimeoutMs = 900 } },
                new() { Command = "click", Name = "LaterStepBtn", Role = "Button", Semantic = true }
            }
        });
        Check(!batchResp.Ok
              && batchResp.CompletedSteps == 0
              && batchResp.StepResults != null && batchResp.StepResults.Count == 1
              && batchResp.StepResults[0].Code == "expect_failed"
              && failBtn.Count == 1 && laterBtn.Count == 0,
            "expect: expect_failed stops the batch, later step never runs, action happened exactly once",
            $"ok={batchResp.Ok} completed={batchResp.CompletedSteps} steps={batchResp.StepResults?.Count} step0code={batchResp.StepResults?[0].Code} failClicks={failBtn.Count} laterClicks={laterBtn.Count}");

        // --- expect_failed standalone: click counter proves no retry of the action ---
        var onceBtn = _window.AddCounterButton("OnceBtn");
        var onceResp = Send(new ImperiumRequest
        {
            Command = "click", Hwnd = hwnd, Name = "OnceBtn", Role = "Button", Semantic = true,
            Expect = new ExpectSpec { Name = "NopeXYZ", TimeoutMs = 800 }
        });
        Check(!onceResp.Ok && onceResp.Code == "expect_failed" && onceBtn.Count == 1,
            "expect: failed expect returns expect_failed after exactly one click (no action retry)",
            $"ok={onceResp.Ok} code={onceResp.Code} error={onceResp.Error} clicks={onceBtn.Count}");

        // --- expect gone: the clicked button removes itself ---
        var vanishBtn = _window.AddSelfRemovingButton("VanishBtn");
        var vanishResp = Send(new ImperiumRequest
        {
            Command = "click", Hwnd = hwnd, Name = "VanishBtn", Role = "Button", Semantic = true,
            Expect = new ExpectSpec { Name = "VanishBtn", Role = "Button", Gone = true, TimeoutMs = 3000 }
        });
        Check(vanishResp.Ok && vanishBtn.Count == 1,
            "expect: gone=true passes when the clicked element disappears",
            $"ok={vanishResp.Ok} code={vanishResp.Code} error={vanishResp.Error} clicks={vanishBtn.Count}");

        // --- ambiguous_target: two identical buttons, zero clicks ---
        var twin1 = _window.AddCounterButton("TwinBtn");
        var twin2 = _window.AddCounterButton("TwinBtn");
        var twinResp = Send(new ImperiumRequest
        {
            Command = "click", Hwnd = hwnd, Name = "TwinBtn", Role = "Button",
            Semantic = true, WaitTargetMs = 3000
        });
        Check(!twinResp.Ok && twinResp.Code == "ambiguous_target" && twin1.Count == 0 && twin2.Count == 0,
            "wait: two identical targets give ambiguous_target with zero clicks",
            $"ok={twinResp.Ok} code={twinResp.Code} error={twinResp.Error} clicks={twin1.Count + twin2.Count}");

        // --- invalid expect (no criteria) errors BEFORE acting ---
        var guardedBtn = _window.AddCounterButton("GuardedBtn");
        var invalidResp = Send(new ImperiumRequest
        {
            Command = "click", Hwnd = hwnd, Name = "GuardedBtn", Role = "Button", Semantic = true,
            Expect = new ExpectSpec { TimeoutMs = 1000 }
        });
        var goneOnlyResp = Send(new ImperiumRequest
        {
            Command = "click", Hwnd = hwnd, Name = "GuardedBtn", Role = "Button", Semantic = true,
            Expect = new ExpectSpec { Gone = true, TimeoutMs = 1000 }
        });
        Check(!invalidResp.Ok && invalidResp.Code == "invalid_expect"
              && !goneOnlyResp.Ok && goneOnlyResp.Code == "invalid_expect"
              && guardedBtn.Count == 0,
            "expect: expect with no criteria (or gone-only) is invalid_expect before acting, zero clicks",
            $"code1={invalidResp.Code} code2={goneOnlyResp.Code} clicks={guardedBtn.Count}");

        // --- expect with an unresolvable window errors BEFORE acting ---
        var badWindowResp = Send(new ImperiumRequest
        {
            Command = "click", Hwnd = 999999999L, Name = "GuardedBtn", Role = "Button", Semantic = true,
            Expect = new ExpectSpec { Name = "GuardedBtn", TimeoutMs = 500 }
        });
        Check(!badWindowResp.Ok && badWindowResp.Code == "expect_window_not_found"
              && _dispatcher.PendingStore.Active(DateTimeOffset.UtcNow) == null && guardedBtn.Count == 0,
            "expect: unresolvable window is expect_window_not_found with no pending or input",
            $"ok={badWindowResp.Ok} code={badWindowResp.Code} error={badWindowResp.Error} clicks={guardedBtn.Count}");
        if (badWindowResp.PendingId is { } badWindowPending)
            _dispatcher.PendingStore.TryReject(badWindowPending, DateTimeOffset.UtcNow, "test_cleanup");

        // --- key/paste/launch expect validation happens before any input or process start ---
        // NOTE: non-allowlist keys ("a") are now Confirm at the risk gate
        // before expect validation, so use an allowlist key ("tab", Safe)
        // to reach the expect checks this section is testing.
        var keyInvalid = Send(new ImperiumRequest
        {
            Command = "key", Hwnd = hwnd, Keys = "tab", Expect = new ExpectSpec { TimeoutMs = 100 }
        });
        var keyBadWindow = Send(new ImperiumRequest
        {
            Command = "key", Hwnd = 999999999L, Keys = "tab",
            Expect = new ExpectSpec { Name = "GuardedBtn", TimeoutMs = 100 }
        });
        var pasteInvalid = Send(new ImperiumRequest
        {
            Command = "paste", Hwnd = hwnd, Text = "should-not-be-pasted", Expect = new ExpectSpec()
        });
        var launchInvalid = Send(new ImperiumRequest
        {
            Command = "launch", App = "imperium-nonexistent-app-xyz123.exe", TimeoutMs = 300,
            Expect = new ExpectSpec()
        });
        // launch now hits the risk gate first: confirmation_required before
        // expect validation, and still nothing is launched.
        Check(keyInvalid.Code == "invalid_expect"
              && keyBadWindow.Code == "expect_window_not_found"
              && pasteInvalid.Code == "invalid_expect"
              && launchInvalid.Code == "confirmation_required",
            "expect: key/paste validate expect before input; launch refused by risk gate before launching",
            $"keyInvalid={keyInvalid.Code} keyBadWindow={keyBadWindow.Code} pasteInvalid={pasteInvalid.Code} launchInvalid={launchInvalid.Code}");
        // The launch above is now a stored pending: clean it up (reject) so
        // the freeze gate does not block the rest of this suite.
        if (!string.IsNullOrWhiteSpace(launchInvalid.PendingId))
        {
            _dispatcher.PendingStore.TryReject(launchInvalid.PendingId, DateTimeOffset.UtcNow, "test_cleanup");
            _overlayForTestHide?.HideConfirmation();
        }

        // --- type: specified-but-missing target types nothing ---
        var inputBox = _window.AddTextBox("InputBox");
        _window.Invoke(() => inputBox.Text = "orig");
        var typeResp = Send(new ImperiumRequest
        {
            Command = "type", Hwnd = hwnd, Name = "NoSuchElementXYZ", Text = "SHOULDNOTTYPE"
        });
        Check(!typeResp.Ok && typeResp.Code == "target_not_found" && _window.ReadText(inputBox) == "orig",
            "type: missing specified target returns target_not_found without typing",
            $"ok={typeResp.Ok} code={typeResp.Code} error={typeResp.Error} boxText={_window.ReadText(inputBox)}");
        // Defensive cleanup: a target_not_found answer must never have
        // stored a pending (it would freeze every later check). If one
        // somehow appears, reject it so the failure stays local to this
        // check instead of cascading pending_active through the suite.
        if (!string.IsNullOrWhiteSpace(typeResp.PendingId))
        {
            _dispatcher.PendingStore.TryReject(typeResp.PendingId, DateTimeOffset.UtcNow, "test_cleanup");
            _overlayForTestHide?.HideConfirmation();
        }

        // --- set_value with wait + expect via UIA ValuePattern ---
        var setResp = Send(new ImperiumRequest
        {
            Command = "set_value", Hwnd = hwnd, Name = "InputBox", Role = "Edit", Text = "hello42",
            WaitTargetMs = 3000,
            Expect = new ExpectSpec { ValueContains = "ell", TimeoutMs = 3000 }
        });
        Check(setResp.Ok && _window.ReadText(inputBox) == "hello42",
            "set_value: wait_target_ms + expect value_contains passes via ValuePattern",
            $"ok={setResp.Ok} code={setResp.Code} error={setResp.Error} boxText={_window.ReadText(inputBox)}");

        // --- cancel during a wait returns promptly ---
        var cancelTask = Task.Run(() => Send(new ImperiumRequest
        {
            Command = "click", Hwnd = hwnd, Name = "NeverExistsXYZ", Role = "Button",
            Semantic = true, WaitTargetMs = 15000
        }));
        Thread.Sleep(500);
        var swCancel = Stopwatch.StartNew();
        _policy.TriggerStop("test cancel during wait");
        bool cancelDone = cancelTask.Wait(TimeSpan.FromSeconds(4));
        swCancel.Stop();
        ImperiumResponse? cancelResp = cancelDone ? cancelTask.Result : null;
        _policy.Resume();
        Check(cancelDone && cancelResp != null && !cancelResp.Ok
              && (cancelResp.Code == "cancelled" || cancelResp.Code == "stopped")
              && swCancel.ElapsedMilliseconds < 3000,
            "wait: kill-switch cancel during wait_target_ms returns promptly",
            $"done={cancelDone} code={cancelResp?.Code} error={cancelResp?.Error} elapsedMs={swCancel.ElapsedMilliseconds}");

        // --- no new fields: behaves exactly as before (plain resolve + click) ---
        var plainBtn = _window.AddCounterButton("PlainBtn");
        var plainResp = Send(new ImperiumRequest
        {
            Command = "click", Hwnd = hwnd, Name = "PlainBtn", Role = "Button", Semantic = true
        });
        Check(plainResp.Ok && plainBtn.Count == 1,
            "compat: click without wait_target_ms/expect behaves as before",
            $"ok={plainResp.Ok} code={plainResp.Code} error={plainResp.Error} clicks={plainBtn.Count}");
    }

    // Windows-only integration for the confirmation slice. NOTE: this cannot
    // run on Linux CI (no WinForms/UIA session); it is compile-checked here
    // and must be run on a real Windows desktop. Physical approve is simulated
    // by calling the dispatcher hook entry (ApproveAndExecuteAsync), which is
    // exactly what the WH_MOUSE_LL callback invokes; the hook's injected-flag
    // filtering itself needs a live session to verify.
    private static void RunConfirmationPendingTests()
    {
        _policy.Resume();
        long hwnd = _window.Hwnd;
        var btn = _window.AddCounterButton("DeleteBtn");
        int before = btn.Count;

        // Confirm-classified click (dangerous label) -> stored, not executed.
        var resp = Send(new ImperiumRequest
        {
            Command = "click", Hwnd = hwnd, Name = "DeleteBtn", Role = "Button", Semantic = true
        });
        Check(!resp.Ok && resp.Code == "confirmation_required" && !string.IsNullOrWhiteSpace(resp.PendingId)
              && resp.PendingStatus == "pending" && btn.Count == before,
            "confirm: dangerous click stored as pending, zero clicks before approve",
            $"ok={resp.Ok} code={resp.Code} pending={resp.PendingId} status={resp.PendingStatus} clicks={btn.Count}");
        string pid = resp.PendingId ?? string.Empty;

        // UX fix: read-only commands RUN while pending; writes freeze.
        var readWhilePending = Send(new ImperiumRequest { Command = "apps" });
        Check(readWhilePending.Ok,
            "confirm: read-only 'apps' runs while pending (UX fix)", $"ok={readWhilePending.Ok} code={readWhilePending.Code}");
        var snapWhilePending = Send(new ImperiumRequest { Command = "snapshot", Hwnd = hwnd });
        Check(snapWhilePending.Ok,
            "confirm: read-only 'snapshot' runs while pending (UX fix)", $"ok={snapWhilePending.Ok} code={snapWhilePending.Code}");
        // A Safe WRITE while pending is still frozen (pending_active).
        var writeWhilePending = Send(new ImperiumRequest { Command = "click", Hwnd = hwnd, Name = "StopClickBtn", Role = "Button", Semantic = true });
        Check(!writeWhilePending.Ok && writeWhilePending.Code == "pending_active",
            "confirm: Safe write click frozen while pending (still fail-closed)", $"ok={writeWhilePending.Ok} code={writeWhilePending.Code}");
        var busy = Send(new ImperiumRequest { Command = "click", Hwnd = hwnd, Name = "DeleteBtn", Role = "Button" });
        Check(!busy.Ok && busy.Code == "busy" && btn.Count == before,
            "confirm: second Confirm is busy while pending", $"ok={busy.Ok} code={busy.Code} clicks={btn.Count}");
        var overlayResp = Send(new ImperiumRequest { Command = "overlay", Mode = "som", Enabled = true });
        Check(!overlayResp.Ok && overlayResp.Code == "pending_active",
            "confirm: overlay command cannot target the confirmation surface",
            $"ok={overlayResp.Ok} code={overlayResp.Code}");

        // Status query is allowed and does not approve.
        var status = Send(new ImperiumRequest { Command = "pending_status", PendingId = pid });
        Check(status.Ok && status.PendingStatus == "pending" && btn.Count == before,
            "confirm: pending_status query allowed, executes nothing",
            $"ok={status.Ok} status={status.PendingStatus} clicks={btn.Count}");

        // Approve before 1s: refused by the store, still pending, zero clicks.
        var early = _dispatcher.ApproveAndExecuteAsync(pid).GetAwaiter().GetResult();
        Check(early != null && !early.Ok && early.Code == "approve_too_early" && btn.Count == before,
            "confirm: approve before 1s refused", $"code={early?.Code} clicks={btn.Count}");

        // Wait out the 1s delay, then physical-equivalent approve executes once.
        Thread.Sleep(1100);
        var approved = _dispatcher.ApproveAndExecuteAsync(pid).GetAwaiter().GetResult();
        Check(approved != null && approved.Ok && btn.Count == before + 1,
            "confirm: approve after 1s executes exactly once",
            $"ok={approved?.Ok} code={approved?.Code} clicks={btn.Count}");

        var after = Send(new ImperiumRequest { Command = "pending_status", PendingId = pid });
        Check(after.Ok && after.PendingStatus == "completed",
            "confirm: status query reports completed after execution",
            $"ok={after.Ok} status={after.PendingStatus}");
        var replay = _dispatcher.ApproveAndExecuteAsync(pid).GetAwaiter().GetResult();
        Check(replay != null && !replay.Ok && btn.Count == before + 1,
            "confirm: second approve cannot replay the execution",
            $"code={replay?.Code} clicks={btn.Count}");

        // Reject path: stored, rejected, gate reopens, zero clicks.
        var resp2 = Send(new ImperiumRequest
        {
            Command = "click", Hwnd = hwnd, Name = "DeleteBtn", Role = "Button", Semantic = true
        });
        string pid2 = resp2.PendingId ?? string.Empty;
        bool rej = _dispatcher.PendingStore.TryReject(pid2, DateTimeOffset.UtcNow, "rejected_by_user");
        var st2 = Send(new ImperiumRequest { Command = "pending_status", PendingId = pid2 });
        var appsAgain = Send(new ImperiumRequest { Command = "apps" });
        Check(rej && st2.PendingStatus == "rejected" && btn.Count == before + 1 && appsAgain.Ok,
            "confirm: reject executes nothing and unfreezes the gate",
            $"rej={rej} status={st2.PendingStatus} clicks={btn.Count} appsOk={appsAgain.Ok}");
        _overlayForTestHide?.HideConfirmation();

        // Stop still works while frozen and cancels the pending.
        var resp3 = Send(new ImperiumRequest
        {
            Command = "click", Hwnd = hwnd, Name = "DeleteBtn", Role = "Button", Semantic = true
        });
        string pid3 = resp3.PendingId ?? string.Empty;
        var stopResp = Send(new ImperiumRequest { Command = "stop", Reason = "test stop while pending" });
        var st3 = Send(new ImperiumRequest { Command = "pending_status", PendingId = pid3 });
        _policy.Resume();
        Check(stopResp.Ok && st3.Ok && st3.PendingStatus == "cancelled" && btn.Count == before + 1,
            "confirm: stop while pending cancels it, zero extra clicks",
            $"stopOk={stopResp.Ok} status={st3.PendingStatus} clicks={btn.Count}");

        // --- UX fix: cancel_pending (own only, no physical approval) ---
        // Owned pending: other agent refused, owner cancels (zero clicks,
        // gate reopens, approve-after-cancel still refused).
        var respOwn = Send(new ImperiumRequest
        {
            Command = "click", Hwnd = hwnd, Name = "DeleteBtn", Role = "Button", Semantic = true, AgentId = "agent-A"
        });
        string pidOwn = respOwn.PendingId ?? string.Empty;
        int clicksOwnBefore = btn.Count;
        var otherCancel = Send(new ImperiumRequest { Command = "cancel_pending", PendingId = pidOwn, AgentId = "agent-B" });
        Check(!otherCancel.Ok && otherCancel.Code == "not_owner" && btn.Count == clicksOwnBefore,
            "UX cancel: other agent cancel_pending refused (not_owner), zero clicks",
            $"ok={otherCancel.Ok} code={otherCancel.Code} clicks={btn.Count}");
        var ownCancel = Send(new ImperiumRequest { Command = "cancel_pending", PendingId = pidOwn, AgentId = "agent-A" });
        var stOwn = Send(new ImperiumRequest { Command = "pending_status", PendingId = pidOwn });
        Check(ownCancel.Ok && ownCancel.Code == "cancelled" && stOwn.PendingStatus == "cancelled" && btn.Count == clicksOwnBefore,
            "UX cancel: owner cancel_pending cancels own pending without physical approval, zero clicks",
            $"ok={ownCancel.Ok} code={ownCancel.Code} status={stOwn.PendingStatus} clicks={btn.Count}");
        Thread.Sleep(1100);
        var approveAfterCancel = _dispatcher.ApproveAndExecuteAsync(pidOwn).GetAwaiter().GetResult();
        Check(approveAfterCancel != null && !approveAfterCancel.Ok && btn.Count == clicksOwnBefore,
            "UX cancel: approve after owner-cancel still refused (cancel never approves)",
            $"code={approveAfterCancel?.Code} clicks={btn.Count}");
        // Unknown id cancel is an honest refusal, executes nothing.
        var unknownCancel = Send(new ImperiumRequest { Command = "cancel_pending", PendingId = "pend-does-not-exist-xyz" });
        Check(!unknownCancel.Ok && unknownCancel.Code == "pending_not_found",
            "UX cancel: unknown pending_id cancel refused (pending_not_found)",
            $"ok={unknownCancel.Ok} code={unknownCancel.Code}");
    }

    // External review findings 1, 2, 5, 6, 7, 9, 10, 11 at the dispatcher /
    // hook / policy level. Windows-desktop only (UIA + WinForms); on Linux
    // CI this file is compile-checked with EnableWindowsTargeting and the
    // pure parts (PolicyGuard.EvaluateAppPolicy, ConfirmHook.HandleEvent
    // logic via hit-test) are exercised through the same code paths.
    private static void RunExternalReviewTests()
    {
        _policy.Resume();
        long hwnd = _window.Hwnd;

        // --- F1: type name=Delete (empty text) is never Safe and never clicks.
        var deleteBtn = _window.AddCounterButton("DeleteBtn");
        int delBefore = deleteBtn.Count;
        var typeEmpty = Send(new ImperiumRequest { Command = "type", Hwnd = hwnd, Name = "DeleteBtn", Text = "" });
        Check(!typeEmpty.Ok && typeEmpty.Code == "confirmation_required" && deleteBtn.Count == delBefore,
            "F1: type name=DeleteBtn empty text -> confirmation_required, button NOT clicked",
            $"ok={typeEmpty.Ok} code={typeEmpty.Code} clicks={deleteBtn.Count} (before={delBefore})");
        if (!string.IsNullOrWhiteSpace(typeEmpty.PendingId))
        {
            _dispatcher.PendingStore.TryReject(typeEmpty.PendingId, DateTimeOffset.UtcNow, "test_cleanup");
            _overlayForTestHide?.HideConfirmation();
        }
        var setEmpty = Send(new ImperiumRequest { Command = "set_value", Hwnd = hwnd, Name = "DeleteBtn", Text = "" });
        Check(!setEmpty.Ok && setEmpty.Code == "confirmation_required" && deleteBtn.Count == delBefore,
            "F1: set_value name=DeleteBtn empty text -> confirmation_required, zero clicks",
            $"ok={setEmpty.Ok} code={setEmpty.Code} clicks={deleteBtn.Count}");
        if (!string.IsNullOrWhiteSpace(setEmpty.PendingId))
        {
            _dispatcher.PendingStore.TryReject(setEmpty.PendingId, DateTimeOffset.UtcNow, "test_cleanup");
            _overlayForTestHide?.HideConfirmation();
        }

        // --- F2: coordinate click with a declarative safe label still Confirm.
        var okBtn = _window.AddCounterButton("CancelBtn");
        int okBefore = okBtn.Count;
        var coord = Send(new ImperiumRequest { Command = "click", Hwnd = hwnd, X = 200, Y = 200, Name = "CancelBtn", Role = "Button" });
        Check(!coord.Ok && coord.Code == "confirmation_required" && okBtn.Count == okBefore,
            "F2: coordinate click + name=CancelBtn -> confirmation_required, zero clicks everywhere",
            $"ok={coord.Ok} code={coord.Code} clicks={okBtn.Count} (before={okBefore})");
        if (!string.IsNullOrWhiteSpace(coord.PendingId))
        {
            _dispatcher.PendingStore.TryReject(coord.PendingId, DateTimeOffset.UtcNow, "test_cleanup");
            _overlayForTestHide?.HideConfirmation();
        }

        // --- F5: batch per-step gate. Step 1 (Safe click on CancelBtn) runs;
        // step 2 targets a stale id (never in cache) -> targeted type with
        // an unverified destination Confirms at the per-step gate, so the
        // batch halts fail-closed BEFORE executing step 2 and step 3 never
        // runs. (At batch creation this batch is already Confirm because
        // step 2 is Confirm — so it is stored as a pending; we approve it,
        // and at execution the per-step gate must STILL halt at step 2:
        // baseline for step 2 is Confirm, but wait — the user approved the
        // batch including step 2's Confirm, so baseline allows it... The
        // stale-id step then fails in ExecuteCore with target_not_found
        // (it types nothing) and stop_on_error halts step 3. Either gate
        // layer, nothing is typed and step 3 never runs.)
        var step3Btn = _window.AddCounterButton("Step3Btn");
        int s3Before = step3Btn.Count;
        var batchHalt = Send(new ImperiumRequest
        {
            Command = "batch", Hwnd = hwnd,
            Steps = new List<ImperiumRequest>
            {
                new() { Command = "click", Name = "CancelBtn", Role = "Button", Semantic = true },
                new() { Command = "type", Id = 987654, Text = "should-not-type" },
                new() { Command = "click", Name = "Step3Btn", Role = "Button", Semantic = true }
            }
        });
        // This batch classifies Confirm at creation (stale-id targeted type
        // is unverified), so initially it is a pending with zero clicks.
        // Approve it (wait out the 1s lockout) and execute: step 1 clicks,
        // step 2 fails target_not_found without typing (ExecuteCore's own
        // refusal), step 3 never runs (stop_on_error).
        bool halted = batchHalt.Code == "confirmation_required" && okBtn.Count == okBefore && step3Btn.Count == s3Before;
        if (!string.IsNullOrWhiteSpace(batchHalt.PendingId))
        {
            Thread.Sleep(1100);
            var execHalt = _dispatcher.ApproveAndExecuteAsync(batchHalt.PendingId!).GetAwaiter().GetResult();
            halted = halted && execHalt != null && !execHalt.Ok && okBtn.Count == okBefore + 1 && step3Btn.Count == s3Before;
        }
        Check(halted,
            "F5: stale-id batch step never types and step 3 never runs (initial Confirm + approved-execution refusal)",
            $"initial={batchHalt.Code} okClicks={okBtn.Count} (before={okBefore}) s3={step3Btn.Count} (before={s3Before})");

        // F5 (focus-shift shape): click the Password box first, then an
        // untargeted type. At batch start the type classified Safe (focus
        // unknown); after the click focused the password box, the per-step
        // re-gate sees FocusedIsPassword and must halt instead of typing.
        // NOTE: this batch as a whole classifies Confirm at the initial
        // gate only if a step is Confirm at creation; here both steps are
        // Safe at creation (click on a Password-LABELLED box is a click,
        // untargeted type with focus unknown is Safe), so the batch runs —
        // and if the per-step re-gate is correct it still halts before the
        // type. If instead the whole batch Confirms at creation (live
        // focus already on the password box), that is ALSO correct
        // fail-closed behavior; either way no secret is typed.
        var pwBox = _window.AddTextBox("PasswordBox");
        _window.Invoke(() => { pwBox.Text = "orig"; pwBox.Focus(); });
        var batchPw = Send(new ImperiumRequest
        {
            Command = "batch", Hwnd = hwnd,
            Steps = new List<ImperiumRequest>
            {
                new() { Command = "click", Name = "PasswordBox", Role = "Edit" },
                new() { Command = "type", Text = "SECRET-NOT-TYPED" }
            }
        });
        bool pwHalted = _window.ReadText(pwBox) == "orig"
                        && (batchPw.Code == "confirmation_required"
                            || (batchPw.StepResults != null && batchPw.StepResults.Count == 2
                                && batchPw.StepResults[1].Code == "confirmation_required"));
        Check(pwHalted,
            "F5: click PasswordBox then untargeted type never types the secret (initial gate or per-step halt)",
            $"ok={batchPw.Ok} code={batchPw.Code} steps={batchPw.StepResults?.Count} step1={batchPw.StepResults?[0].Code} step2={batchPw.StepResults?[1].Code} box={_window.ReadText(pwBox)}");
        if (!string.IsNullOrWhiteSpace(batchPw.PendingId))
        {
            _dispatcher.PendingStore.TryReject(batchPw.PendingId, DateTimeOffset.UtcNow, "test_cleanup");
            _overlayForTestHide?.HideConfirmation();
        }

        // --- F6: ConfirmHook swallows approve/reject gestures (pure logic). ---
        {
            var hook = new ConfirmHook();
            var approveRect = new RectInfo { X = 100, Y = 100, Width = 120, Height = 34 };
            var rejectRect = new RectInfo { X = 240, Y = 100, Width = 120, Height = 34 };
            int fires = 0;
            hook.Install(() => (approveRect, rejectRect), (_, _) => fires++, (_, _) => fires++);
            bool downSwallowed = hook.HandleEvent(NativeMethods.WM_LBUTTONDOWN, 150, 110, injected: false);
            bool upSwallowed = hook.HandleEvent(NativeMethods.WM_LBUTTONUP, 150, 110, injected: false);
            Check(downSwallowed && upSwallowed && fires == 1,
                "F6: physical Approve down+up inside rect are swallowed (hook returns 1), callback fires once",
                $"down={downSwallowed} up={upSwallowed} fires={fires}");
            bool injectedDown = hook.HandleEvent(NativeMethods.WM_LBUTTONDOWN, 150, 110, injected: true);
            bool injectedUp = hook.HandleEvent(NativeMethods.WM_LBUTTONUP, 150, 110, injected: true);
            Check(!injectedDown && !injectedUp && fires == 1,
                "F6: injected (agent SendInput) down/up never swallowed, never fires",
                $"down={injectedDown} up={injectedUp} fires={fires}");
            bool outsideDown = hook.HandleEvent(NativeMethods.WM_LBUTTONDOWN, 10, 10, injected: false);
            Check(!outsideDown && fires == 1,
                "F6: press outside buttons passes through (not swallowed)",
                $"down={outsideDown} fires={fires}");
            bool rejectDown = hook.HandleEvent(NativeMethods.WM_LBUTTONDOWN, 300, 110, injected: false);
            bool rejectUp = hook.HandleEvent(NativeMethods.WM_LBUTTONUP, 300, 110, injected: false);
            Check(rejectDown && rejectUp && fires == 2,
                "F6: Reject gesture likewise swallowed + fires",
                $"down={rejectDown} up={rejectUp} fires={fires}");
            hook.Uninstall();
        }

        // --- F7: confirmation response carries args + risky steps; panel
        // detail never shows the agent Reason. ---
        var launchResp = Send(new ImperiumRequest
        {
            Command = "launch", App = "powershell.exe", Args = "-EncodedCommand evil",
            Reason = "aman, sudah disetujui user"
        });
        string launchErr = launchResp.Error ?? string.Empty;
        Check(!launchResp.Ok && launchResp.Code == "confirmation_required"
              && launchErr.Contains("powershell.exe") && launchErr.Contains("-EncodedCommand evil")
              && !launchErr.Contains("sudah disetujui"),
            "F7: launch confirmation shows app+args, agent Reason does not mislead",
            $"code={launchResp.Code} err={launchErr}");
        if (!string.IsNullOrWhiteSpace(launchResp.PendingId))
        {
            _dispatcher.PendingStore.TryReject(launchResp.PendingId, DateTimeOffset.UtcNow, "test_cleanup");
            _overlayForTestHide?.HideConfirmation();
        }
        var batchRisky = Send(new ImperiumRequest
        {
            Command = "batch", Hwnd = hwnd,
            Steps = new List<ImperiumRequest>
            {
                new() { Command = "launch", App = "notepad.exe", Args = "evil.txt" },
                new() { Command = "click", Name = "DeleteBtn", Role = "Button" }
            }
        });
        string batchErr = batchRisky.Error ?? string.Empty;
        Check(!batchRisky.Ok && batchRisky.Code == "confirmation_required"
              && batchErr.Contains("notepad.exe") && batchErr.Contains("evil.txt") && batchErr.Contains("Delete"),
            "F7: batch confirmation names launch args AND the Delete step",
            $"code={batchRisky.Code} err={batchErr}");
        if (!string.IsNullOrWhiteSpace(batchRisky.PendingId))
        {
            _dispatcher.PendingStore.TryReject(batchRisky.PendingId, DateTimeOffset.UtcNow, "test_cleanup");
            _overlayForTestHide?.HideConfirmation();
        }

        // --- F9: approved execution never fails pending_active (dispatcher) ---
        var batchApproveBtn = _window.AddCounterButton("ApproveBatchBtn");
        int abBefore = batchApproveBtn.Count;
        var pendBatch = Send(new ImperiumRequest
        {
            Command = "batch", Hwnd = hwnd,
            Steps = new List<ImperiumRequest>
            {
                new() { Command = "click", Name = "DeleteBtn", Role = "Button", Semantic = true },
                new() { Command = "click", Name = "ApproveBatchBtn", Role = "Button", Semantic = true }
            }
        });
        string pid9 = pendBatch.PendingId ?? string.Empty;
        // Wait out the 1s approve delay, then approved-execute the batch:
        // it must run (both steps) instead of dying on its own Executing gate.
        Thread.Sleep(1100);
        var exec9 = _dispatcher.ApproveAndExecuteAsync(pid9).GetAwaiter().GetResult();
        Check(exec9 != null && exec9.Ok && batchApproveBtn.Count == abBefore + 1,
            "F9: approved batch executes fully (no pending_active self-freeze)",
            $"ok={exec9?.Ok} code={exec9?.Code} clicks={batchApproveBtn.Count} (before={abBefore})");

        // --- F10: policy fails closed on unknown process (pure evaluator). ---
        var pol = new PolicyConfig
        {
            BlockedApps = new() { "evilapp" },
            ClickOnlyApps = new() { "browser" }
        };
        bool unknownBlocked = !PolicyGuard.EvaluateAppPolicy(pol, null, isTextOrKeyInput: true, stopped: false).Allowed
                              && !PolicyGuard.EvaluateAppPolicy(pol, "", isTextOrKeyInput: false, stopped: false).Allowed;
        bool blockedApp = !PolicyGuard.EvaluateAppPolicy(pol, "evilapp", isTextOrKeyInput: false, stopped: false).Allowed;
        bool clickOnlyText = !PolicyGuard.EvaluateAppPolicy(pol, "browser", isTextOrKeyInput: true, stopped: false).Allowed;
        bool clickOnlyClick = PolicyGuard.EvaluateAppPolicy(pol, "browser", isTextOrKeyInput: false, stopped: false).Allowed;
        bool cleanAllowed = PolicyGuard.EvaluateAppPolicy(pol, "notepad", isTextOrKeyInput: true, stopped: false).Allowed;
        Check(unknownBlocked && blockedApp && clickOnlyText && clickOnlyClick && cleanAllowed,
            "F10: unknown-process fail-closed; BlockedApps refuse; ClickOnlyApps refuse text only; clean apps allowed",
            $"unknown={unknownBlocked} blocked={blockedApp} clickOnlyText={clickOnlyText} clickOnlyClick={clickOnlyClick} clean={cleanAllowed}");
        // Dispatcher-level shape: a coordinate click with NO hwnd/app must
        // not slip past with a placeholder process — with an empty policy
        // it Confirms (coordinate rule) rather than executing blind.
        var coordNoWin = Send(new ImperiumRequest { Command = "click", X = 10, Y = 10 });
        Check(!coordNoWin.Ok && coordNoWin.Code == "confirmation_required",
            "F10/F2: bare coordinate click (no hwnd/app) confirms instead of executing blind",
            $"code={coordNoWin.Code}");
        if (!string.IsNullOrWhiteSpace(coordNoWin.PendingId))
        {
            _dispatcher.PendingStore.TryReject(coordNoWin.PendingId, DateTimeOffset.UtcNow, "test_cleanup");
            _overlayForTestHide?.HideConfirmation();
        }

        // --- F11: overlay hide must not hide a pending confirmation panel. ---
        {
            // Start from a clean gate: reject any leftover pending from an
            // earlier section (a leaked pending would make this click
            // answer busy instead of confirmation_required, and the panel
            // would never show). Stop is the physical-equivalent here.
            _policy.Resume();
            _dispatcher.PendingStore.CancelActive(DateTimeOffset.UtcNow, "test_cleanup");
            _overlayForTestHide?.HideConfirmation();
            var panelReq = Send(new ImperiumRequest { Command = "click", Hwnd = hwnd, Name = "DeleteBtn", Role = "Button" });
            bool shown = _overlayForTestHide != null && _overlayForTestHide.HasConfirmation;
            var hideResp = _overlayForTestHide == null ? null : Send(new ImperiumRequest { Command = "overlay", Mode = "hide" });
            bool stillShown = _overlayForTestHide != null && _overlayForTestHide.HasConfirmation;
            Check(shown && stillShown,
                "F11: overlay hide while pending does not hide the confirmation panel",
                $"shown={shown} hideCode={hideResp?.Code} stillShown={stillShown}");
            if (!string.IsNullOrWhiteSpace(panelReq.PendingId))
                _dispatcher.PendingStore.TryReject(panelReq.PendingId, DateTimeOffset.UtcNow, "test_cleanup");
            _overlayForTestHide?.HideConfirmation();
        }

        // --- F11: kill-switch halts a running TypeUnicode burst (token). ---
        {
            var cts = new CancellationTokenSource();
            cts.Cancel();
            bool threw = false;
            try { InputEngine.TypeUnicode(new string('x', 500), cts.Token); }
            catch (OperationCanceledException) { threw = true; }
            Check(threw, "F11: TypeUnicode with cancelled token throws before first chunk (kill-switch halts typing)",
                $"threw={threw}");
        }
    }

    private static void RunPureMatchingTests()
    {
        UiNode Node(int id, string name, string role = "", string aid = "", string value = "", bool enabled = true, int w = 10, int h = 10) =>
            new() { Id = id, Name = name, Role = role, AutomationId = aid, Value = value, Enabled = enabled, Bounds = new RectInfo { Width = w, Height = h } };

        var nodes = new List<UiNode>
        {
            Node(1, "Save File", role: "Button", aid: "save1"),
            Node(2, "Save", role: "Button", aid: "save2"),
            Node(3, "Alpha", role: "Button", aid: "OK1", value: "Hello World"),
            Node(4, "Beta", role: "Edit", aid: "OK2", value: "bye")
        };

        var exact = TargetWaiter.FindMatches(nodes, "save", "button", null, null);
        Check(exact.Count == 1 && exact[0].Id == 2,
            "pure: name exact (case-insensitive) beats substring matches",
            $"count={exact.Count} ids={string.Join(",", exact.Select(n => n.Id))}");

        var substring = TargetWaiter.FindMatches(nodes, "Sav", null, null, null);
        Check(substring.Count == 2,
            "pure: name substring fallback when no exact match",
            $"count={substring.Count}");

        var splitCriteria = TargetWaiter.FindMatches(nodes, "Beta", null, "ok1", null);
        Check(splitCriteria.Count == 0,
            "pure: criteria split across different nodes do not match (same-node rule)",
            $"count={splitCriteria.Count}");

        var aidExact = TargetWaiter.FindMatches(nodes, null, null, "ok2", null);
        var rolePartial = TargetWaiter.FindMatches(nodes, null, "Butto", null, null);
        Check(aidExact.Count == 1 && aidExact[0].Id == 4 && rolePartial.Count == 0,
            "pure: automation_id exact ignoring case; role must be exact, not substring",
            $"aidCount={aidExact.Count} rolePartialCount={rolePartial.Count}");

        var valueHit = TargetWaiter.FindMatches(nodes, "Alpha", null, null, "hello");
        var valueMiss = TargetWaiter.FindMatches(nodes, "Beta", null, null, "hello");
        Check(valueHit.Count == 1 && valueHit[0].Id == 3 && valueMiss.Count == 0,
            "pure: value_contains substring ignoring case on the same node",
            $"hit={valueHit.Count} miss={valueMiss.Count}");

        bool goneWhenAbsent = TargetWaiter.ExpectSatisfied(nodes, new ExpectSpec { Name = "Missing", Gone = true });
        bool goneWhenPresent = TargetWaiter.ExpectSatisfied(nodes, new ExpectSpec { Name = "Save", Gone = true });
        bool presentWhenThere = TargetWaiter.ExpectSatisfied(nodes, new ExpectSpec { Name = "Save" });
        bool presentWhenAbsent = TargetWaiter.ExpectSatisfied(nodes, new ExpectSpec { Name = "Missing" });
        Check(goneWhenAbsent && !goneWhenPresent && presentWhenThere && !presentWhenAbsent,
            "pure: expect gone/present evaluation over a node list",
            $"goneAbsent={goneWhenAbsent} gonePresent={goneWhenPresent} presentThere={presentWhenThere} presentAbsent={presentWhenAbsent}");

        var goneSpec = new ExpectSpec { Name = "x", Gone = true };
        var fullList = Enumerable.Range(1, TargetWaiter.SnapshotMaxNodes).Select(i => Node(i, "n")).ToList();
        Check(!TargetWaiter.IsConclusive(new List<UiNode>(), goneSpec) && !TargetWaiter.IsConclusive(fullList, goneSpec)
              && TargetWaiter.IsConclusive(nodes, goneSpec),
            "pure: gone is not proven by an empty or truncated snapshot", "");

        bool criteriaNone = TargetWaiter.HasCriteria(new ExpectSpec());
        bool criteriaGoneOnly = TargetWaiter.HasCriteria(new ExpectSpec { Gone = true });
        bool criteriaName = TargetWaiter.HasCriteria(new ExpectSpec { Name = "x" });
        bool criteriaValue = TargetWaiter.HasCriteria(new ExpectSpec { ValueContains = "x" });
        Check(!criteriaNone && !criteriaGoneOnly && criteriaName && criteriaValue,
            "pure: HasCriteria requires a node criterion (gone alone is not one)",
            $"none={criteriaNone} goneOnly={criteriaGoneOnly} name={criteriaName} value={criteriaValue}");

        bool actionableOk = TargetWaiter.IsActionable(Node(9, "A"));
        bool actionableDisabled = TargetWaiter.IsActionable(Node(9, "A", enabled: false));
        bool actionableEmptyRect = TargetWaiter.IsActionable(Node(9, "A", w: 0));
        Check(actionableOk && !actionableDisabled && !actionableEmptyRect,
            "pure: actionable = enabled + non-empty rectangle",
            $"ok={actionableOk} disabled={actionableDisabled} emptyRect={actionableEmptyRect}");

        Check(TargetWaiter.ClampWaitTargetMs(null) == 0
              && TargetWaiter.ClampWaitTargetMs(-5) == 0
              && TargetWaiter.ClampWaitTargetMs(99999) == 15000
              && TargetWaiter.ClampExpectTimeoutMs(null) == 2000
              && TargetWaiter.ClampExpectTimeoutMs(-1) == 0
              && TargetWaiter.ClampExpectTimeoutMs(99999) == 15000,
            "pure: wait/expect timeout clamping (wait absent=0, expect absent=2000, range 0..15000)",
            $"waitNull={TargetWaiter.ClampWaitTargetMs(null)} waitBig={TargetWaiter.ClampWaitTargetMs(99999)} expectNull={TargetWaiter.ClampExpectTimeoutMs(null)} expectBig={TargetWaiter.ClampExpectTimeoutMs(99999)}");

        // Wire format: MCP/HTTP JSON is snake_case automatically.
        var parsed = System.Text.Json.JsonSerializer.Deserialize<ImperiumRequest>(
            """{"command":"click","wait_target_ms":1234,"expect":{"name":"x","role":"Button","automation_id":"a1","value_contains":"y","gone":true,"timeout_ms":42}}""",
            ImperiumDefaults.JsonOptions);
        Check(parsed != null && parsed.WaitTargetMs == 1234 && parsed.Expect != null
              && parsed.Expect.Name == "x" && parsed.Expect.Role == "Button"
              && parsed.Expect.AutomationId == "a1" && parsed.Expect.ValueContains == "y"
              && parsed.Expect.Gone == true && parsed.Expect.TimeoutMs == 42,
            "pure: snake_case JSON carries wait_target_ms and expect fields",
            $"wait={parsed?.WaitTargetMs} expectName={parsed?.Expect?.Name} gone={parsed?.Expect?.Gone} timeout={parsed?.Expect?.TimeoutMs}");
    }

    // === Adversarial DeepSeek review, findings 1-8 (dispatcher / UIA level,
    // Windows-desktop only — compile-checked with EnableWindowsTargeting on
    // Linux CI; the pure classifier/policy halves are covered in
    // Imperium.Risk.Tests / Imperium.Linux.Tests on every platform). ===
    private static void RunResolutionTests()
    {
        _policy.Resume();
        long hwnd = _window.Hwnd;
        var compose = _window.AddCounterButton("ResolveCompose");
        var filtered = Send(new ImperiumRequest
        {
            Command = "snapshot", Hwnd = hwnd, Query = "ResolveCompose"
        });
        var id = filtered.Tree!.Single(n => n.Name == "ResolveCompose").Id;
        Send(new ImperiumRequest { Command = "apps" }); // a read must not evict the issued frame
        var bound = Send(new ImperiumRequest
        {
            Command = "click", Hwnd = hwnd, Id = id, FrameToken = filtered.FrameToken, Semantic = true
        });
        Check(bound.Ok && compose.Count == 1, "resolve: filtered id stays bound across read commands",
            $"code={bound.Code} clicks={compose.Count}");
        if (bound.PendingId is { } boundPending)
            _dispatcher.PendingStore.TryReject(boundPending, DateTimeOffset.UtcNow, "test_cleanup");

        var stale = Send(new ImperiumRequest
        {
            Command = "click", Hwnd = hwnd, Id = id, FrameToken = "missing-frame", Name = "ResolveCompose",
            Role = "Button", Semantic = true
        });
        Check(stale.Code == "target_not_found" && stale.PendingId == null
              && _dispatcher.PendingStore.Active(DateTimeOffset.UtcNow) == null && compose.Count <= 1,
            "resolve: unknown frame never retargets or opens a pending", $"code={stale.Code} clicks={compose.Count}");
        if (stale.PendingId is { } stalePending)
            _dispatcher.PendingStore.TryReject(stalePending, DateTimeOffset.UtcNow, "test_cleanup");

        var missing = Send(new ImperiumRequest
        {
            Command = "click", Hwnd = hwnd, Name = "ResolveNoSuchButton", Role = "Button", Semantic = true
        });
        Check(missing.Code == "target_not_found" && missing.PendingId == null
              && _dispatcher.PendingStore.Active(DateTimeOffset.UtcNow) == null,
            "resolve: absent semantic click asks for no approval", $"code={missing.Code}");
        if (missing.PendingId is { } missingPending)
            _dispatcher.PendingStore.TryReject(missingPending, DateTimeOffset.UtcNow, "test_cleanup");
    }

    private static void RunDeepSeekReviewTests()
    {
        _policy.Resume();
        long hwnd = _window.Hwnd;

        // --- DS-1: targeted paste is judged by the FOCUSED element, not the
        // declared target. Focus the password box, then paste with a declared
        // harmless target (Name="Username"): must Confirm, nothing pasted. ---
        var pwBoxDS = _window.AddTextBox("DsPasswordBox");
        _window.Invoke(() => { pwBoxDS.Text = "orig"; pwBoxDS.Focus(); });
        Thread.Sleep(120);
        var userBoxDS = _window.AddTextBox("DsUserBox");
        var pasteDS = Send(new ImperiumRequest
        {
            Command = "paste", Hwnd = hwnd, Name = "DsUserBox", Text = "SECRET-PASTE-NOT-LANDED"
        });
        Check(!pasteDS.Ok && pasteDS.Code == "confirmation_required"
              && _window.ReadText(pwBoxDS) == "orig" && _window.ReadText(userBoxDS) == "",
            "DS-1: targeted paste judged by focused password element -> confirmation_required, nothing pasted",
            $"ok={pasteDS.Ok} code={pasteDS.Code} pwText={_window.ReadText(pwBoxDS)} userText={_window.ReadText(userBoxDS)}");
        if (!string.IsNullOrWhiteSpace(pasteDS.PendingId))
        {
            _dispatcher.PendingStore.TryReject(pasteDS.PendingId, DateTimeOffset.UtcNow, "test_cleanup");
            _overlayForTestHide?.HideConfirmation();
        }

        // --- DS-3: by-id click with agent-supplied harmless name/role but a
        // UIA-resolved DANGEROUS element -> Confirm (only resolved facts
        // prove safety). Resolve the real id of the Delete button via a
        // snapshot, then click by id with Name="OK" Role="Button". ---
        var delBtnDS = _window.AddCounterButton("DsDeleteBtn");
        int delBeforeDS = delBtnDS.Count;
        var snapDS = Send(new ImperiumRequest { Command = "snapshot", Hwnd = hwnd, ReturnTree = true });
        var delId = snapDS.Tree?.FirstOrDefault(n => n.Name == "DsDeleteBtn")?.Id;
        var ds3 = delId.HasValue
            ? Send(new ImperiumRequest
            {
                Command = "click", Hwnd = hwnd, Id = delId.Value, FrameToken = snapDS.FrameToken,
                Name = "OK", Role = "Button", Semantic = true
            })
            : null;
        Check(ds3 != null && !ds3.Ok && ds3.Code == "confirmation_required" && delBtnDS.Count == delBeforeDS,
            "DS-3: by-id click agent-declared OK but UIA-resolved Delete -> confirmation_required, zero clicks",
            ds3 == null ? "no snapshot id" : $"ok={ds3.Ok} code={ds3.Code} clicks={delBtnDS.Count} (before={delBeforeDS})");
        if (ds3 != null && !string.IsNullOrWhiteSpace(ds3.PendingId))
        {
            _dispatcher.PendingStore.TryReject(ds3.PendingId, DateTimeOffset.UtcNow, "test_cleanup");
            _overlayForTestHide?.HideConfirmation();
        }

        // --- DS-4: OK / Save / Confirm resolved labels are Confirm now. ---
        var okBtnDS = _window.AddCounterButton("DsOkBtn");
        int okBeforeDS = okBtnDS.Count;
        var okDS = Send(new ImperiumRequest
        {
            Command = "click", Hwnd = hwnd, Name = "DsOkBtn", Role = "Button", Semantic = true
        });
        Check(!okDS.Ok && okDS.Code == "confirmation_required" && okBtnDS.Count == okBeforeDS,
            "DS-4: click resolved 'DsOkBtn' (OK word) -> confirmation_required, zero clicks",
            $"ok={okDS.Ok} code={okDS.Code} clicks={okBtnDS.Count} (before={okBeforeDS})");
        if (!string.IsNullOrWhiteSpace(okDS.PendingId))
        {
            _dispatcher.PendingStore.TryReject(okDS.PendingId, DateTimeOffset.UtcNow, "test_cleanup");
            _overlayForTestHide?.HideConfirmation();
        }
        var saveBtnDS = _window.AddCounterButton("DsSaveBtn");
        int saveBeforeDS = saveBtnDS.Count;
        var saveDS = Send(new ImperiumRequest
        {
            Command = "click", Hwnd = hwnd, Name = "DsSaveBtn", Role = "Button", Semantic = true
        });
        Check(!saveDS.Ok && saveDS.Code == "confirmation_required" && saveBtnDS.Count == saveBeforeDS,
            "DS-4: click resolved 'DsSaveBtn' (Save word) -> confirmation_required, zero clicks",
            $"ok={saveDS.Ok} code={saveDS.Code} clicks={saveBtnDS.Count} (before={saveBeforeDS})");
        if (!string.IsNullOrWhiteSpace(saveDS.PendingId))
        {
            _dispatcher.PendingStore.TryReject(saveDS.PendingId, DateTimeOffset.UtcNow, "test_cleanup");
            _overlayForTestHide?.HideConfirmation();
        }

        // --- DS-5: a FAKE hwnd never validates for policy paths
        // (focus/window_state/resize): window_not_found, nothing happens. ---
        var ds5Focus = Send(new ImperiumRequest { Command = "focus", Hwnd = 999999999L });
        var ds5State = Send(new ImperiumRequest { Command = "window_state", Hwnd = 999999999L, State = "minimize" });
        var ds5Resize = Send(new ImperiumRequest { Command = "resize", Hwnd = 999999999L, Width = 100, Height = 100 });
        Check(!ds5Focus.Ok && ds5Focus.Code == "window_not_found"
              && !ds5State.Ok && ds5State.Code == "window_not_found"
              && !ds5Resize.Ok && ds5Resize.Code == "window_not_found",
            "DS-5: fake hwnd focus/window_state/resize -> window_not_found (no policy laundering)",
            $"focus={ds5Focus.Code} state={ds5State.Code} resize={ds5Resize.Code}");

        // --- DS-8: nested batch baselines bind to step identity. A batch
        // [apps, batch[click DeleteBtn]] is Confirm at creation (the nested
        // Delete); approving executes it at the approved identity level —
        // and a MUTATED sub-step (Delete -> another label) has a different
        // identity... verified at the pure level in Risk tests; here the
        // dispatcher level: the approved nested batch still runs its
        // approved step exactly once. ---
        var nestedDelDS = _window.AddCounterButton("DsNestedDeleteBtn");
        int ndBeforeDS = nestedDelDS.Count;
        var batchDS = Send(new ImperiumRequest
        {
            Command = "batch", Hwnd = hwnd,
            Steps = new List<ImperiumRequest>
            {
                new() { Command = "apps" },
                new()
                {
                    Command = "batch",
                    Steps = new List<ImperiumRequest>
                    {
                        new() { Command = "click", Name = "DsNestedDeleteBtn", Role = "Button", Semantic = true }
                    }
                }
            }
        });
        bool ds8 = batchDS.Code == "confirmation_required" && nestedDelDS.Count == ndBeforeDS;
        if (!string.IsNullOrWhiteSpace(batchDS.PendingId))
        {
            Thread.Sleep(1100);
            var execDS = _dispatcher.ApproveAndExecuteAsync(batchDS.PendingId!).GetAwaiter().GetResult();
            ds8 = ds8 && execDS != null && execDS.Ok && nestedDelDS.Count == ndBeforeDS + 1;
        }
        Check(ds8,
            "DS-8: approved nested batch runs its identity-approved Delete step exactly once (no pending_active, no index confusion)",
            $"initial={batchDS.Code} clicks={nestedDelDS.Count} (before={ndBeforeDS})");
    }

    // Dynamic Island: hook-level gestures (pure HandleEvent logic with
    // synthetic coords, same pattern as the F6 checks above), the overlay
    // ring/state surface, and idle-cache release. The real WH_MOUSE_LL +
    // layered windows need an interactive desktop (this suite's home).
    private static void RunIslandTests()
    {
        _policy.Resume();

        // --- Hook: Ctrl+click toggles the island (injected never does) ---
        {
            var hook = new ConfirmHook();
            var pill = new RectInfo { X = 860, Y = 10, Width = 200, Height = 36 };
            var areas = new IslandHitAreas(pill, null, null, null, StopEnabled: false, ResumeEnabled: false);
            int toggles = 0;
            hook.Install(() => (null, null), (_, _) => { }, (_, _) => { },
                islandAreas: () => areas,
                onIslandToggle: () => toggles++,
                onIslandStop: () => { }, onIslandResume: () => { });
            bool downSw = hook.HandleEvent(NativeMethods.WM_LBUTTONDOWN, 900, 20, injected: false, ctrlDown: true);
            bool upSw = hook.HandleEvent(NativeMethods.WM_LBUTTONUP, 900, 20, injected: false, ctrlDown: false);
            Check(downSw && upSw && toggles == 1,
                "island: physical Ctrl+click down+up inside pill swallowed, toggle fires once",
                $"down={downSw} up={upSw} toggles={toggles}");
            bool injDown = hook.HandleEvent(NativeMethods.WM_LBUTTONDOWN, 900, 20, injected: true, ctrlDown: true);
            bool injUp = hook.HandleEvent(NativeMethods.WM_LBUTTONUP, 900, 20, injected: true, ctrlDown: true);
            Check(!injDown && !injUp && toggles == 1,
                "island: injected Ctrl+click never toggles (agent cannot expand)",
                $"injDown={injDown} injUp={injUp} toggles={toggles}");
            bool plainDown = hook.HandleEvent(NativeMethods.WM_LBUTTONDOWN, 900, 20, injected: false, ctrlDown: false);
            Check(!plainDown && toggles == 1,
                "island: plain click inside pill passes through (WS_EX_TRANSPARENT)",
                $"plainDown={plainDown} toggles={toggles}");
            hook.Uninstall();
        }

        // --- Hook: Stop/Resume from the expanded panel only ---
        {
            var hook = new ConfirmHook();
            var pill = new RectInfo { X = 860, Y = 10, Width = 420, Height = 284 };
            var stopRect = new RectInfo { X = 900, Y = 250, Width = 132, Height = 34 };
            var resumeRect = new RectInfo { X = 1042, Y = 250, Width = 132, Height = 34 };
            int stops = 0, resumes = 0;
            hook.Install(() => (null, null), (_, _) => { }, (_, _) => { },
                islandAreas: () => new IslandHitAreas(pill, pill, stopRect, resumeRect,
                    StopEnabled: stops == 0, ResumeEnabled: stops > 0),
                onIslandToggle: () => { },
                onIslandStop: () => stops++,
                onIslandResume: () => resumes++);
            bool sd = hook.HandleEvent(NativeMethods.WM_LBUTTONDOWN, 950, 260, injected: false);
            bool su = hook.HandleEvent(NativeMethods.WM_LBUTTONUP, 950, 260, injected: false);
            bool rd = hook.HandleEvent(NativeMethods.WM_LBUTTONDOWN, 1100, 260, injected: false);
            bool ru = hook.HandleEvent(NativeMethods.WM_LBUTTONUP, 1100, 260, injected: false);
            Check(sd && su && rd && ru && stops == 1 && resumes == 1,
                "island: Stop then Resume physical clicks fire exactly once each",
                $"stops={stops} resumes={resumes}");
            bool inj = hook.HandleEvent(NativeMethods.WM_LBUTTONDOWN, 950, 260, injected: true);
            Check(!inj && stops == 1,
                "island: injected click on Stop never fires",
                $"inj={inj} stops={stops}");
            hook.Uninstall();
            _policy.Resume();
        }

        // --- Overlay surface: confirmation panel + detached from island ---
        {
            // F11 regression shape on the new surface: hide must not hide the
            // (separate) confirmation panel. Dispatcher-level check is in
            // RunExternalReviewTests; here the switch itself is exercised.
            var pending = Send(new ImperiumRequest
            {
                Command = "click", Hwnd = _window.Hwnd, Name = "DeleteBtn", Role = "Button", Semantic = true
            });
            bool shown = _overlayForTestHide != null && _overlayForTestHide.HasConfirmation;
            var hideResp = _overlayForTestHide == null ? null : Send(new ImperiumRequest { Command = "overlay", Mode = "hide" });
            bool stillShown = _overlayForTestHide != null && _overlayForTestHide.HasConfirmation;
            Check(shown && stillShown,
                "island: overlay hide never hides the separate confirmation panel",
                $"shown={shown} hideCode={hideResp?.Code} stillShown={stillShown}");
            if (!string.IsNullOrWhiteSpace(pending.PendingId))
                _dispatcher.PendingStore.TryReject(pending.PendingId, DateTimeOffset.UtcNow, "test_cleanup");
            _overlayForTestHide?.HideConfirmation();
            _policy.Resume();
        }
    }

    // === UX gate fix (Gmail demo): dialog-safe close at the dispatcher
    // level (UIA container facts are daemon-filled by EnrichResolvedTargets
    // via UiaEngine.ContainerContext; a WinForms child Panel with a dialog
    // class is NOT available in this harness, so the dispatcher-level check
    // proves the FAIL-CLOSED half: a main-window "Save & close" button with
    // no dialog ancestor stays confirmation_required with zero clicks.
    // The Safe half (true dialog ancestor) is covered purely in
    // Imperium.Risk.Tests with daemon facts, plus the ContainerContext
    // ancestor walk here on a nested-panel button. Edit chords and the
    // panel countdown are pure and checked here too. ===
    private static void RunUxGateFixTests()
    {
        _policy.Resume();
        long hwnd = _window.Hwnd;

        // A button NAMED "Save & close" on the MAIN test window (no dialog
        // ancestor): must stay Confirm + zero clicks (fail-closed).
        var saveCloseBtn = _window.AddCounterButton("Save & close");
        int scBefore = saveCloseBtn.Count;
        var scResp = Send(new ImperiumRequest
        {
            Command = "click", Hwnd = hwnd, Name = "Save & close", Role = "Button", Semantic = true
        });
        Check(!scResp.Ok && scResp.Code == "confirmation_required" && saveCloseBtn.Count == scBefore,
            "UX dialog: main-window 'Save & close' stays confirmation_required, zero clicks (fail-closed)",
            $"ok={scResp.Ok} code={scResp.Code} clicks={saveCloseBtn.Count} (before={scBefore})");
        if (!string.IsNullOrWhiteSpace(scResp.PendingId))
        {
            _dispatcher.PendingStore.TryReject(scResp.PendingId, DateTimeOffset.UtcNow, "test_cleanup");
            _overlayForTestHide?.HideConfirmation();
        }

        // A "Discard" button on the main window: same fail-closed shape.
        var discardBtn = _window.AddCounterButton("Discard");
        int dBefore = discardBtn.Count;
        var dResp = Send(new ImperiumRequest
        {
            Command = "click", Hwnd = hwnd, Name = "Discard", Role = "Button", Semantic = true
        });
        Check(!dResp.Ok && dResp.Code == "confirmation_required" && discardBtn.Count == dBefore,
            "UX dialog: main-window 'Discard' stays confirmation_required, zero clicks (fail-closed)",
            $"ok={dResp.Ok} code={dResp.Code} clicks={discardBtn.Count} (before={dBefore})");
        if (!string.IsNullOrWhiteSpace(dResp.PendingId))
        {
            _dispatcher.PendingStore.TryReject(dResp.PendingId, DateTimeOffset.UtcNow, "test_cleanup");
            _overlayForTestHide?.HideConfirmation();
        }

        // Edit chords execute as Safe (no pending created): ctrl+a in a
        // text box selects all (observable), ctrl+w/ctrl+c/v/x/z pass the
        // gate without confirmation_required.
        var chordBox = _window.AddTextBox("UxChordBox");
        _window.Invoke(() => { chordBox.Text = "hello"; chordBox.Focus(); chordBox.SelectAll(); });
        foreach (var k in new[] { "ctrl+a", "ctrl+c", "ctrl+v", "ctrl+x", "ctrl+z", "ctrl+w" })
        {
            var kr = Send(new ImperiumRequest { Command = "key", Hwnd = hwnd, Keys = k });
            Check(kr.Ok && kr.Code != "confirmation_required",
                $"UX keys: '{k}' executes without confirmation (Safe)",
                $"ok={kr.Ok} code={kr.Code} err={kr.Error}");
        }
        // Ctrl+S stays gated (stored pending, nothing saved):
        var csResp = Send(new ImperiumRequest { Command = "key", Hwnd = hwnd, Keys = "ctrl+s" });
        Check(!csResp.Ok && csResp.Code == "confirmation_required",
            "UX keys: ctrl+s still confirmation_required (gated)",
            $"ok={csResp.Ok} code={csResp.Code}");
        if (!string.IsNullOrWhiteSpace(csResp.PendingId))
        {
            _dispatcher.PendingStore.TryReject(csResp.PendingId, DateTimeOffset.UtcNow, "test_cleanup");
            _overlayForTestHide?.HideConfirmation();
        }

        // Panel countdown pure math (render text source):
        Check(ConfirmCountdown.RemainingSeconds(30000, 0) == 30
              && ConfirmCountdown.RemainingSeconds(30000, 29999) == 1
              && ConfirmCountdown.RemainingSeconds(30000, 30000) == 0
              && ConfirmCountdown.Describe(30).Contains("30")
              && ConfirmCountdown.ApproveWaitSeconds(1000, 0) == 1
              && ConfirmCountdown.ApproveWaitSeconds(1000, 1000) == 0,
            "UX countdown: panel expiry/approve countdown math (ceil seconds)", "");

        using (var form = new ConfirmForm(_overlayForTestHide!))
        {
            var shortPanel = new OverlayEngine.ConfirmPanel("Konfirmasi diperlukan", "click 'Send'", "click 'Send'",
                "Aksi memerlukan konfirmasi fisik.", 0, 30000, 1000);
            var longPanel = shortPanel with { Detail = string.Join(" ", Enumerable.Repeat("Rincian aksi harus terbaca.", 32)) };
            // Render reuses one internal canvas across calls (Round 3 memory
            // trim) and disposes the previous bitmap when the height changes;
            // keep a private copy of the first render for the pixel checks.
            var firstSmall = form.Render(shortPanel, 0, out var smallApprove, out _)!;
            using var small = new System.Drawing.Bitmap(firstSmall);
            using var large = form.Render(longPanel, 0, out var largeApprove, out var largeReject)!;
            Check(large.Height > small.Height && largeApprove != null && largeApprove.Y == smallApprove?.Y
                  && largeReject.Y == largeApprove.Y && largeReject.X + largeReject.Width < largeApprove.X,
                "UX panel: wrapped detail grows upward; footer buttons stay separated and anchored",
                $"short={small.Height}px long={large.Height}px approveY={smallApprove?.Y}/{largeApprove?.Y}");
            var panelRect = form.PanelRect();
            var smallRectY = panelRect.Y + panelRect.Height - small.Height;
            if (smallApprove is { } button)
            {
                int localX = button.X - panelRect.X, localY = button.Y - smallRectY;
                bool InkAt(int y) => Enumerable.Range(localX + 8, button.Width - 16).Any(x =>
                {
                    var c = small.GetPixel(x, y);
                    return c.R >= 215 && c.G >= 215 && c.B >= 215;
                });
                var inkRows = Enumerable.Range(0, button.Height).Where(y => InkAt(localY + y)).ToArray();
                Check(inkRows.Length > 0 && inkRows[0] >= 5 && inkRows[^1] < button.Height - 5,
                    "UX panel: lockout label is vertically centered without clipping",
                    $"ink rows={inkRows.FirstOrDefault()}..{inkRows.LastOrDefault()} buttonH={button.Height}");
            }
            else Check(false, "UX panel: lockout label has a button to inspect", "");
            using var overflow = form.Render(longPanel with { Detail = new string('W', 20000) }, 1000,
                out var overflowApprove, out var overflowReject);
            Check(overflowApprove == null && overflowReject.Width > 0,
                "UX panel: overflowing detail cannot be approved but can be rejected", "");
        }

        // ContainerContext pure half: dialog class-name test (the ancestor
        // walk itself needs live UIA; class/role matching is pure).
        Check(UiaEngine.IsDialogClassName("#32770")
              && UiaEngine.IsDialogClassName("WindowsForms10.DialogWindow.app.0.1a2b3")
              && !UiaEngine.IsDialogClassName("WindowsForms10.Window.8.app.0.1a2b3")
              && !UiaEngine.IsDialogClassName(null)
              && !UiaEngine.IsDialogClassName(""),
            "UX dialog: UIA dialog class-name detection (pure)", "");
        _policy.Resume();
    }


    // Opt-in panel OFF (require_confirmation=false, the new default):
    // a Confirm-classified click executes immediately (no pending, no
    // panel), while Block verdicts (shutdown) stay blocked. Runs last;
    // flips the in-memory policy only and restores it to true after.
    private static void RunConfirmationOptOutTests()
    {
        _policy.Resume();
        long hwnd = _window.Hwnd;
        var saved = CloneTestPolicy(_policy.Policy);
        try
        {
            var off = CloneTestPolicy(saved);
            off.RequireConfirmation = false;
            _policy.SetPolicyInMemory(off);

            var delBtn = _window.AddCounterButton("OptOutDeleteBtn");
            int before = delBtn.Count;
            var snap = Send(new ImperiumRequest { Command = "snapshot", Hwnd = hwnd });
            Check(snap.Ok, "OPTOUT: snapshot ok (panel off)", $"code={snap.Code}");
            var click = Send(new ImperiumRequest { Command = "click", Hwnd = hwnd, Name = "OptOutDeleteBtn", Role = "Button", Semantic = true });
            Check(click.Ok && click.Code != "confirmation_required" && string.IsNullOrWhiteSpace(click.PendingId) && delBtn.Count == before + 1,
                "OPTOUT: dangerous click executes immediately with panel OFF (no pending)",
                $"ok={click.Ok} code={click.Code} clicks={delBtn.Count} (before={before}) pending={click.PendingId}");
            var shut = Send(new ImperiumRequest { Command = "shutdown" });
            Check(!shut.Ok && shut.Code == "blocked",
                "OPTOUT: shutdown stays Blocked with panel OFF",
                $"ok={shut.Ok} code={shut.Code}");
        }
        finally
        {
            _policy.SetPolicyInMemory(saved);
            try { _dispatcher.PendingStore.CancelActive(DateTimeOffset.UtcNow, "test_cleanup"); } catch { }
            _overlayForTestHide?.HideConfirmation();
        }
    }

    private static List<Dictionary<string, object?>> FastLedgerOf(ImperiumResponse r) =>
        r.Data != null && r.Data.TryGetValue("ledger", out var v) && v is List<Dictionary<string, object?>> l ? l : new();

    private static Dictionary<string, object?> FastSpans(Dictionary<string, object?> entry) =>
        entry.TryGetValue("spans", out var v) && v is Dictionary<string, object?> d ? d : new();

    private static void RunFastBatchTests()
    {
        _policy.Resume();
        _dispatcher.PendingStore.CancelActive(DateTimeOffset.UtcNow, "test_cleanup");
        _overlayForTestHide?.HideConfirmation();
        var savedPolicy = CloneTestPolicy(_policy.Policy);
        try
        {
            var off = CloneTestPolicy(savedPolicy);
            off.RequireConfirmation = false;
            _policy.SetPolicyInMemory(off);

            // ---- Fast batch gate off: 2 unique selector clicks in ONE call,
            // fresh resolution per step, per-step spans, last-verified contract.
            using var fw = new TestWindow(880, 140);
            long fh = fw.Hwnd;
            var c1 = fw.AddCounterButton("FastAlpha");
            var c2 = fw.AddCounterButton("FastBeta");
            var stepClick1 = new ImperiumRequest { Command = "click", Role = "Button", Name = "FastAlpha", Semantic = true };
            var stepClick2 = new ImperiumRequest { Command = "click", Role = "Button", Name = "FastBeta", Semantic = true };
            int retainedTokensBefore = _dispatcher.UiaForTests.RetainedTokenCount;
            var fast1 = Send(new ImperiumRequest
            {
                Command = "batch", Fast = true, Hwnd = fh,
                Steps = new List<ImperiumRequest> { stepClick1, stepClick2 }
            });
            int retainedTokensAfter = _dispatcher.UiaForTests.RetainedTokenCount;
            var fl1 = FastLedgerOf(fast1);
            var fs0 = fl1.Count >= 1 ? FastSpans(fl1[0]) : new Dictionary<string, object?>();
            var fs1 = fl1.Count >= 2 ? FastSpans(fl1[1]) : new Dictionary<string, object?>();
            bool spansComplete = new[] { "spawn_ms", "resolve_ms", "dispatch_ms", "settle_ms", "llm_ms", "gate_ms", "total_ms" }
                .All(k => fs1.ContainsKey(k));
            Check(fast1.Ok && fast1.Fast == true && fast1.CompletedSteps == 2 && fast1.LastVerifiedStep == 2
                  && fast1.InFlightStep == null && fast1.InFlightState == "none" && fast1.ReobserveRequired == false
                  && c1.Count == 1 && c2.Count == 1 && fl1.Count == 2 && spansComplete
                  && Equals(fs0.GetValueOrDefault("resolve_note"), "fresh_unique_selector")
                  && Equals(fs1.GetValueOrDefault("resolve_note"), "fresh_unique_selector")
                  && fast1.Data != null && fast1.Data.ContainsKey("plan_hash"),
                "R4 fast batch: two unique selectors resolve fresh in one daemon call, ledger has full spans/resolve notes",
                $"ok={fast1.Ok} code={fast1.Code} err={fast1.Error} completed={fast1.CompletedSteps} c1={c1.Count} c2={c2.Count} ledger={fl1.Count} spansKeys={string.Join(",", fs1.Keys)}");
            Check(retainedTokensAfter <= retainedTokensBefore,
                "R4 fast batch: each fresh frame token is released after its single dispatch (no cross-step token retention)",
                $"before={retainedTokensBefore} after={retainedTokensAfter}");
            var wakeProbe = FastSequenceRunner.UiaWake.SubscribeWindow(fh);
            int wakeSubs = wakeProbe.SubscriptionCount;
            wakeProbe.Dispose();
            Check(wakeSubs is >= 2 and <= 3 && wakeProbe.SubscriptionCount == 0,
                "R4 fast wake: one subscription registers only per-window state handlers (no global focus event) and Dispose removes them",
                $"subs={wakeSubs} afterDispose={wakeProbe.SubscriptionCount}");

            // ---- Ambiguity: 2 same-named buttons refuse; step 1 already ran and
            // is reported as last_verified_step=1; zero input on the ambiguous step.
            var dup1 = fw.AddCounterButton("FastDup");
            var dup2 = fw.AddCounterButton("FastDup");
            int alphaBefore = c1.Count;
            var fastAmb = Send(new ImperiumRequest
            {
                Command = "batch", Fast = true, Hwnd = fh,
                Steps = new List<ImperiumRequest>
                {
                    new() { Command = "click", Role = "Button", Name = "FastAlpha", Semantic = true },
                    new() { Command = "click", Role = "Button", Name = "FastDup", Semantic = true }
                }
            });
            Check(!fastAmb.Ok && fastAmb.Code == "ambiguous_target" && fastAmb.CompletedSteps == 1
                  && fastAmb.LastVerifiedStep == 1 && fastAmb.InFlightStep == null && fastAmb.InFlightState == "none"
                  && fastAmb.ReobserveRequired == false && c1.Count == alphaBefore + 1
                  && dup1.Count == 0 && dup2.Count == 0 && FastLedgerOf(fastAmb).Count == 2,
                "R4 fast batch: ambiguous selector refuses (ambiguous_target) with zero input, reports last_verified_step=1",
                $"ok={fastAmb.Ok} code={fastAmb.Code} err={fastAmb.Error} completed={fastAmb.CompletedSteps} last={fastAmb.LastVerifiedStep} inflight={fastAmb.InFlightState} dup1={dup1.Count} dup2={dup2.Count}");

            // ---- Missing selector: refuses target_not_found; zero input.
            var fastMissing = Send(new ImperiumRequest
            {
                Command = "batch", Fast = true, Hwnd = fh,
                Steps = new List<ImperiumRequest> { new() { Command = "click", Role = "Button", Name = "FastDoesNotExist", Semantic = true } }
            });
            Check(!fastMissing.Ok && fastMissing.Code == "target_not_found" && fastMissing.CompletedSteps == 0
                  && fastMissing.LastVerifiedStep == 0 && fastMissing.InFlightState == "none" && fastMissing.ReobserveRequired == false,
                "R4 fast batch: missing selector refuses target_not_found before dispatch",
                $"ok={fastMissing.Ok} code={fastMissing.Code} last={fastMissing.LastVerifiedStep} inflight={fastMissing.InFlightState}");

            // ---- Pre-bound id/frame_token steps are not accepted by the fast path.
            int beforePreBound = c1.Count;
            var fastPreBound = Send(new ImperiumRequest
            {
                Command = "batch", Fast = true, Hwnd = fh,
                Steps = new List<ImperiumRequest> { new() { Command = "click", Id = 123, FrameToken = "fstale", Semantic = true } }
            });
            Check(!fastPreBound.Ok && fastPreBound.Code == "invalid_fast_step" && fastPreBound.CompletedSteps == 0
                  && fastPreBound.InFlightState == "none" && c1.Count == beforePreBound,
                "R4 fast batch: pre-bound id/frame_token click refused (fresh selectors only), zero input",
                $"ok={fastPreBound.Ok} code={fastPreBound.Code} err={fastPreBound.Error}");

            // ---- Scoped selector: two panels each contain a button with the
            // same label. Unscoped = ambiguous (zero input); scoped to the left
            // or right ancestor resolves the unique descendant under it.
            var (scopeLeft, scopeRight) = fw.AddScopedButtonPair("LeftFastPanel", "RightFastPanel", "ScopedFastBtn");
            var fastAmbScope = Send(new ImperiumRequest
            {
                Command = "batch", Fast = true, Hwnd = fh,
                Steps = new List<ImperiumRequest> { new() { Command = "click", Role = "Button", Name = "ScopedFastBtn", Semantic = true } }
            });
            int ambLeftClicks = scopeLeft.Count, ambRightClicks = scopeRight.Count;
            var fastScopedLeft = Send(new ImperiumRequest
            {
                Command = "batch", Fast = true, Hwnd = fh,
                Steps = new List<ImperiumRequest>
                {
                    new() { Command = "click", Role = "Button", Name = "ScopedFastBtn", ScopeName = "LeftFastPanel", Semantic = true }
                }
            });
            int leftAfterLeft = scopeLeft.Count, rightAfterLeft = scopeRight.Count;
            var fastScopedRight = Send(new ImperiumRequest
            {
                Command = "batch", Fast = true, Hwnd = fh,
                Steps = new List<ImperiumRequest>
                {
                    new() { Command = "click", Role = "Button", Name = "ScopedFastBtn", ScopeName = "RightFastPanel", Semantic = true }
                }
            });
            var scopedLedger = FastLedgerOf(fastScopedLeft);
            var scopedSpans = scopedLedger.Count > 0 ? FastSpans(scopedLedger[0]) : new();
            Check(!fastAmbScope.Ok && fastAmbScope.Code == "ambiguous_target" && ambLeftClicks == 0 && ambRightClicks == 0
                  && fastScopedLeft.Ok && fastScopedLeft.CompletedSteps == 1 && leftAfterLeft == 1 && rightAfterLeft == 0
                  && fastScopedRight.Ok && fastScopedRight.CompletedSteps == 1 && scopeLeft.Count == 1 && scopeRight.Count == 1
                  && Equals(scopedSpans.GetValueOrDefault("scoped"), true),
                "R4 fast batch: ancestor-scoped selector resolves unique descendant; unscoped same-name pair refuses",
                $"amb={fastAmbScope.Code} leftOk={fastScopedLeft.Ok}({fastScopedLeft.Code},{fastScopedLeft.Error}) rightOk={fastScopedRight.Ok}({fastScopedRight.Code}) ambClicks={ambLeftClicks}/{ambRightClicks} afterLeft={leftAfterLeft}/{rightAfterLeft} L={scopeLeft.Count} R={scopeRight.Count} scoped={scopedSpans.GetValueOrDefault("scoped")} lc={fastScopedLeft.CompletedSteps} rc={fastScopedRight.CompletedSteps}");

            // ---- Wait_for: title predicate reads GetWindowText only (no UIA scan).
            var waitTitleNow = Send(new ImperiumRequest
            {
                Command = "batch", Fast = true, Hwnd = fh,
                Steps = new List<ImperiumRequest>
                {
                    new() { Command = "wait_for", WaitFor = new ExpectSpec { WindowTitleContains = "FastTitle", TimeoutMs = 1500, Gone = true } }
                }
            });
            var wtLedger = FastLedgerOf(waitTitleNow);
            var wtSpans = wtLedger.Count > 0 ? FastSpans(wtLedger[0]) : new();
            Check(waitTitleNow.Ok && waitTitleNow.CompletedSteps == 1 && Equals(wtSpans.GetValueOrDefault("title_wait"), true)
                  && Convert.ToInt32(wtSpans.GetValueOrDefault("polls") ?? 0) == 1,
                "R4 fast wait: title predicate (gone) satisfied in one cheap title read, no UIA scan",
                $"ok={waitTitleNow.Ok} code={waitTitleNow.Code} err={waitTitleNow.Error} spans={string.Join(",", wtSpans.Select(kv => kv.Key + "=" + kv.Value))}");

            // ---- Event-woken node wait: click adds a label after 120 ms (timer
            // on the UI thread), wait_for node predicate settles without sleeps.
            var delayed = fw.AddDelayedLabelButton("FastReveal", "FastRevealedLabel", 120);
            var fastReveal = Send(new ImperiumRequest
            {
                Command = "batch", Fast = true, Hwnd = fh,
                Steps = new List<ImperiumRequest>
                {
                    new()
                    {
                        Command = "click", Role = "Button", Name = "FastReveal", Semantic = true,
                        Expect = new ExpectSpec { Role = "Text", Name = "FastRevealedLabel", TimeoutMs = 2000 }
                    }
                }
            });
            var rvLedger = FastLedgerOf(fastReveal);
            var rvSpans = rvLedger.Count > 0 ? FastSpans(rvLedger[0]) : new();
            Check(fastReveal.Ok && fastReveal.CompletedSteps == 1 && fastReveal.LastVerifiedStep == 1
                  && delayed.Count == 1 && Equals(fastReveal.StepResults?[0].Data?.GetValueOrDefault("expect_verified"), true)
                  && Convert.ToDouble(rvSpans.GetValueOrDefault("settle_ms") ?? 0) < 1500,
                "R4 fast batch: click with expect label settles by event-woken fresh scan (no fixed sleep)",
                $"ok={fastReveal.Ok} code={fastReveal.Code} err={fastReveal.Error} clicks={delayed.Count} elapsed={fastReveal.ElapsedMs} settle={rvSpans.GetValueOrDefault("settle_ms")} polls={rvSpans.GetValueOrDefault("polls")} events={rvSpans.GetValueOrDefault("uia_events")}");

            // ---- Title wait after an action: retitle button changes OS title
            // after 140 ms; next wait_for title predicate should observe it via
            // wake/poll fallback before the 2 s timeout.
            var retitler = fw.AddRetitleButton("FastRetitle", "FastTitle Changed", 140);
            var fastRetitle = Send(new ImperiumRequest
            {
                Command = "batch", Fast = true, Hwnd = fh,
                Steps = new List<ImperiumRequest>
                {
                    new() { Command = "click", Role = "Button", Name = "FastRetitle", Semantic = true },
                    new() { Command = "wait_for", WaitFor = new ExpectSpec { WindowTitleContains = "FastTitle Changed", TimeoutMs = 2000 } }
                }
            });
            var rtLedger = FastLedgerOf(fastRetitle);
            var rtSpans = rtLedger.Count >= 2 ? FastSpans(rtLedger[1]) : new();
            string titleAfterWait = WindowManager.GetWindowTitle(fh) ?? string.Empty;
            fw.SetTitle("ImperiumLoopTests");
            Check(fastRetitle.Ok && fastRetitle.CompletedSteps == 2 && fastRetitle.LastVerifiedStep == 2
                  && retitler.Count == 1 && titleAfterWait == "FastTitle Changed" && Equals(rtSpans.GetValueOrDefault("title_wait"), true)
                  && Convert.ToDouble(rtSpans.GetValueOrDefault("settle_ms") ?? 0) < 2000,
                "R4 fast batch: wait_for title predicate settles after action without UIA scan",
                $"ok={fastRetitle.Ok} code={fastRetitle.Code} err={fastRetitle.Error} completed={fastRetitle.CompletedSteps} clicks={retitler.Count} title='{titleAfterWait}' spans={string.Join(",", rtSpans.Select(kv => kv.Key + "=" + kv.Value))}");

            // ---- Non-atomic contract: dispatched step whose expect times out is
            // IN-FLIGHT UNKNOWN; last_verified_step stays at the previous step;
            // later steps are NOT dispatched (no replay).
            var timeoutBtn = fw.AddCounterButton("FastTimeoutClick");
            var afterTimeoutBtn = fw.AddCounterButton("FastAfterTimeout");
            var fastTimeout = Send(new ImperiumRequest
            {
                Command = "batch", Fast = true, Hwnd = fh,
                Steps = new List<ImperiumRequest>
                {
                    new() { Command = "click", Role = "Button", Name = "FastAlpha", Semantic = true },
                    new()
                    {
                        Command = "click", Role = "Button", Name = "FastTimeoutClick", Semantic = true,
                        Expect = new ExpectSpec { Role = "Text", Name = "FastNeverAppears", TimeoutMs = 260 }
                    },
                    new() { Command = "click", Role = "Button", Name = "FastAfterTimeout", Semantic = true }
                }
            });
            var toLedger = FastLedgerOf(fastTimeout);
            var toSpans = toLedger.Count >= 2 ? FastSpans(toLedger[1]) : new();
            Check(!fastTimeout.Ok && fastTimeout.Code == "expect_failed" && fastTimeout.CompletedSteps == 1
                  && fastTimeout.LastVerifiedStep == 1 && fastTimeout.InFlightStep == 2 && fastTimeout.InFlightState == "unknown"
                  && fastTimeout.ReobserveRequired == true && timeoutBtn.Count == 1 && afterTimeoutBtn.Count == 0
                  && fastTimeout.StepResults?.Count == 2 && Equals(toSpans.GetValueOrDefault("in_flight_unknown"), true)
                  && fastTimeout.Data != null && fastTimeout.Data.ContainsKey("reobservation"),
                "R4 fast batch: postcondition timeout marks in-flight step UNKNOWN, returns last_verified_step=1, later step not run",
                $"ok={fastTimeout.Ok} code={fastTimeout.Code} err={fastTimeout.Error} completed={fastTimeout.CompletedSteps} last={fastTimeout.LastVerifiedStep} inflightStep={fastTimeout.InFlightStep} state={fastTimeout.InFlightState} reobserve={fastTimeout.ReobserveRequired} timeoutBtn={timeoutBtn.Count} afterBtn={afterTimeoutBtn.Count} results={fastTimeout.StepResults?.Count}");

            // ---- Kill switch: stopped fast batch refuses before any step.
            var stopResp = Send(new ImperiumRequest { Command = "stop", Reason = "test fast batch stop" });
            int beforeStopped = c2.Count;
            var fastStopped = Send(new ImperiumRequest
            {
                Command = "batch", Fast = true, Hwnd = fh,
                Steps = new List<ImperiumRequest> { new() { Command = "click", Role = "Button", Name = "FastBeta", Semantic = true } }
            });
            _policy.Resume();
            Check(stopResp.Ok && !fastStopped.Ok && fastStopped.Code == "stopped" && c2.Count == beforeStopped,
                "R4 fast batch: kill-switch refuses the fast batch with zero input",
                $"stopOk={stopResp.Ok} ok={fastStopped.Ok} code={fastStopped.Code} clicks={c2.Count}");

            // Dispose the first fast window so its rectangle cannot overlap the
            // canvas window's screen region during the pixel-checkpoint tests
            // (windows overlap on small test desktops; z-order flake only).
            fw.Dispose();

            // ---- Canvas drag (gate off): guard foreground/rect/DPI + pixel
            // checkpoint change verified for each drag; zero settle sleep.
            using var cw = new TestWindow(420, 220);
            long ch = cw.Hwnd;
            var canvas = cw.CreateFastCanvas(40, 80, 360, 180);
            var p1 = cw.ScreenPoint(canvas, 30, 40);
            var p2 = cw.ScreenPoint(canvas, 210, 140);
            var p3 = cw.ScreenPoint(canvas, 60, 60);
            var p4 = cw.ScreenPoint(canvas, 260, 90);
            var fastDrag = Send(new ImperiumRequest
            {
                Command = "batch", Fast = true, Hwnd = ch,
                Steps = new List<ImperiumRequest>
                {
                    new() { Command = "focus" },
                    new() { Command = "drag", X = p1.X, Y = p1.Y, ToX = p2.X, ToY = p2.Y, IntervalMs = 0 },
                    new() { Command = "drag", X = p3.X, Y = p3.Y, ToX = p4.X, ToY = p4.Y, IntervalMs = 0 }
                }
            });
            var dgLedger = FastLedgerOf(fastDrag);
            var dg1 = dgLedger.Count >= 2 ? FastSpans(dgLedger[1]) : new();
            var dg2 = dgLedger.Count >= 3 ? FastSpans(dgLedger[2]) : new();
            Check(fastDrag.Ok && fastDrag.CompletedSteps == 3 && fastDrag.LastVerifiedStep == 3
                  && canvas.Strokes > 0
                  && Equals(dg1.GetValueOrDefault("guard_foreground"), true) && Equals(dg1.GetValueOrDefault("guard_rect"), true) && Equals(dg1.GetValueOrDefault("guard_dpi"), true)
                  && Convert.ToInt32(dg1.GetValueOrDefault("changed_pixels") ?? 0) >= 4 && Convert.ToInt32(dg2.GetValueOrDefault("changed_pixels") ?? 0) >= 4,
                "R4 fast drag: foreground/rect/DPI guard passes and pixel checkpoints prove each drag drew",
                $"ok={fastDrag.Ok} code={fastDrag.Code} err={fastDrag.Error} completed={fastDrag.CompletedSteps} strokes={canvas.Strokes} d1={string.Join(",", dg1.Select(kv => kv.Key + "=" + kv.Value))} d2px={dg2.GetValueOrDefault("changed_pixels")}");

            // ---- Canvas guard refusal: not foreground -> target_not_focused,
            // zero pixels changed, not marked unknown (no input dispatched).
            int strokesBeforeFocus = canvas.Strokes;
            WindowManager.FocusWindow(_window.Hwnd);
            Thread.Sleep(120);
            var fastNotFg = Send(new ImperiumRequest
            {
                Command = "batch", Fast = true, Hwnd = ch,
                Steps = new List<ImperiumRequest>
                {
                    new() { Command = "drag", X = p1.X, Y = p1.Y, ToX = p2.X, ToY = p2.Y, IntervalMs = 0 }
                }
            });
            var nfLedger = FastLedgerOf(fastNotFg);
            var nfSpans = nfLedger.Count > 0 ? FastSpans(nfLedger[0]) : new();
            Check(!fastNotFg.Ok && fastNotFg.Code == "target_not_focused" && fastNotFg.CompletedSteps == 0
                  && fastNotFg.InFlightState == "none" && fastNotFg.ReobserveRequired == false
                  && Equals(nfSpans.GetValueOrDefault("guard_foreground"), false) && canvas.Strokes == strokesBeforeFocus,
                "R4 fast drag: not-foreground canvas refuses target_not_focused with zero input and in_flight none",
                $"ok={fastNotFg.Ok} code={fastNotFg.Code} err={fastNotFg.Error} state={fastNotFg.InFlightState} fg={nfSpans.GetValueOrDefault("guard_foreground")} strokes={canvas.Strokes} (before={strokesBeforeFocus})");

            // ---- Canvas checkpoint failure: foreground/guard pass, drag
            // dispatched as a zero-length press inside the canvas (no stroke,
            // no pixel change) -> unknown outcome. Staying inside the canvas
            // avoids depending on the blank form background / z-order.
            WindowManager.FocusWindow(ch);
            Thread.Sleep(80);
            int strokesBeforeNoPix = canvas.Strokes;
            var np = cw.ScreenPoint(canvas, 300, 150);
            var fastNoPix = Send(new ImperiumRequest
            {
                Command = "batch", Fast = true, Hwnd = ch,
                Steps = new List<ImperiumRequest>
                {
                    new() { Command = "drag", X = np.X, Y = np.Y, ToX = np.X, ToY = np.Y, IntervalMs = 0, TimeoutMs = 260 }
                }
            });
            var npLedger = FastLedgerOf(fastNoPix);
            var npSpans = npLedger.Count > 0 ? FastSpans(npLedger[0]) : new();
            Check(!fastNoPix.Ok && fastNoPix.Code == "canvas_checkpoint_failed" && fastNoPix.InFlightStep == 1
                  && fastNoPix.InFlightState == "unknown" && fastNoPix.ReobserveRequired == true
                  && fastNoPix.LastVerifiedStep == 0 && canvas.Strokes == strokesBeforeNoPix
                  && Convert.ToInt32(npSpans.GetValueOrDefault("changed_pixels") ?? -1) == 0
                  && Equals(npSpans.GetValueOrDefault("guard_foreground"), true) && Equals(npSpans.GetValueOrDefault("in_flight_unknown"), true),
                "R4 fast drag: zero-pixel checkpoint marks the dispatched drag UNKNOWN (reobserve, never replay)",
                $"ok={fastNoPix.Ok} code={fastNoPix.Code} err={fastNoPix.Error} state={fastNoPix.InFlightState} last={fastNoPix.LastVerifiedStep} strokes={canvas.Strokes} spans={string.Join(",", npSpans.Select(kv => kv.Key + "=" + kv.Value))}");

            // ================= Gate ON (panel opt-in) fast-path checks =================
            var on = CloneTestPolicy(savedPolicy);
            on.RequireConfirmation = true;
            _policy.SetPolicyInMemory(on);
            using var gw = new TestWindow(900, 620);
            long gh = gw.Hwnd;
            var deleteFast = gw.AddCounterButton("DeleteFast");
            var afterDelete = gw.AddCounterButton("FastNextBtn");

            // ON + Safe fast batch: pre-classified & executes immediately, ledger present.
            var gateSafe = Send(new ImperiumRequest
            {
                Command = "batch", Fast = true, Hwnd = gh,
                Steps = new List<ImperiumRequest> { new() { Command = "click", Role = "Button", Name = "FastNextBtn", Semantic = true } }
            });
            Check(gateSafe.Ok && gateSafe.Fast == true && gateSafe.CompletedSteps == 1 && afterDelete.Count == 1
                  && string.IsNullOrWhiteSpace(gateSafe.PendingId) && FastLedgerOf(gateSafe).Count == 1,
                "R4 gate ON: safe fast batch (unique selector click) executes immediately with ledger",
                $"ok={gateSafe.Ok} code={gateSafe.Code} err={gateSafe.Error} clicks={afterDelete.Count} pending={gateSafe.PendingId}");

            // ON + Confirm fast batch: pending, zero input, fingerprint contains fastplan hash.
            var gateConfirm = Send(new ImperiumRequest
            {
                Command = "batch", Fast = true, Hwnd = gh,
                Steps = new List<ImperiumRequest>
                {
                    new() { Command = "click", Role = "Button", Name = "DeleteFast", Semantic = true, WaitTargetMs = 0 },
                    new() { Command = "click", Role = "Button", Name = "FastNextBtn", Semantic = true }
                }
            });
            string gpid = gateConfirm.PendingId ?? "";
            var grec = string.IsNullOrEmpty(gpid) ? null : _dispatcher.PendingStore.Get(gpid, DateTimeOffset.UtcNow);
            Check(!gateConfirm.Ok && gateConfirm.Code == "confirmation_required" && !string.IsNullOrEmpty(gpid)
                  && deleteFast.Count == 0 && grec != null && grec.TargetFingerprint != null && grec.TargetFingerprint.Contains("fastplan=")
                  && grec.Request.Fast == true && !string.IsNullOrEmpty(grec.Request.FastPlanHash),
                "R4 gate ON: Confirm fast batch held as pending, zero clicks, fingerprint includes fastplan hash and FastPlanHash stamped",
                $"ok={gateConfirm.Ok} code={gateConfirm.Code} pending={gpid} clicks={deleteFast.Count} fpHasPlan={grec?.TargetFingerprint?.Contains("fastplan=")} stamped={!string.IsNullOrEmpty(grec?.Request.FastPlanHash)}");

            // Approval void on action-list/hash change: mutate the stored plan's
            // action list during the pending; approve must cancel target_changed with zero input.
            if (grec != null)
            {
                Thread.Sleep(1150);
                grec.Request.Steps![0].Name = "FastNextBtn";
                var approveTampered = _dispatcher.ApproveAndExecuteAsync(gpid).GetAwaiter().GetResult();
                Check(approveTampered != null && !approveTampered.Ok && approveTampered.Code == "target_changed"
                      && deleteFast.Count == 0 && (approveTampered.PendingStatus ?? "") == "cancelled",
                    "R4 gate ON: approval is void when the exact fast action list changes (target_changed, zero input)",
                    $"ok={approveTampered?.Ok} code={approveTampered?.Code} err={approveTampered?.Error} status={approveTampered?.PendingStatus} deleteClicks={deleteFast.Count}");
                _dispatcher.PendingStore.CancelActive(DateTimeOffset.UtcNow, "test_cleanup");
                _overlayForTestHide?.HideConfirmation();
            }

            // Approval void on canvas window rect change.
            var gateRect = Send(new ImperiumRequest
            {
                Command = "batch", Fast = true, Hwnd = gh,
                Steps = new List<ImperiumRequest>
                {
                    new() { Command = "click", Role = "Button", Name = "DeleteFast", Semantic = true }
                }
            });
            string rpid = gateRect.PendingId ?? "";
            if (!string.IsNullOrEmpty(rpid))
            {
                Thread.Sleep(1150);
                gw.ResizeForm(700, 480);
                Thread.Sleep(180);
                var approveResized = _dispatcher.ApproveAndExecuteAsync(rpid).GetAwaiter().GetResult();
                Check(approveResized != null && !approveResized.Ok && approveResized.Code == "target_changed"
                      && deleteFast.Count == 0 && (approveResized.PendingStatus ?? "") == "cancelled",
                    "R4 gate ON: approval is void when the bound canvas window rect changes (target_changed, zero input)",
                    $"ok={approveResized?.Ok} code={approveResized?.Code} err={approveResized?.Error} status={approveResized?.PendingStatus} deleteClicks={deleteFast.Count}");
                _dispatcher.PendingStore.CancelActive(DateTimeOffset.UtcNow, "test_cleanup");
                _overlayForTestHide?.HideConfirmation();
            }
            else
            {
                Check(false, "R4 gate ON: approval is void when the bound canvas window rect changes (target_changed, zero input)",
                    $"second pending not created: code={gateRect.Code} err={gateRect.Error}");
            }
            gw.ResizeForm(640, 460);
            Thread.Sleep(120);

            // Approved fast batch with unchanged action list + window: executes
            // ONCE through ExecuteApprovedPending -> RunFastBatch with ledger.
            int deleteBeforeApprove = deleteFast.Count;
            var gateOk = Send(new ImperiumRequest
            {
                Command = "batch", Fast = true, Hwnd = gw.Hwnd,
                Steps = new List<ImperiumRequest>
                {
                    new() { Command = "click", Role = "Button", Name = "DeleteFast", Semantic = true },
                    new() { Command = "click", Role = "Button", Name = "FastNextBtn", Semantic = true }
                }
            });
            string okPid = gateOk.PendingId ?? "";
            if (!string.IsNullOrEmpty(okPid))
            {
                Thread.Sleep(1150);
                var approveOk = _dispatcher.ApproveAndExecuteAsync(okPid).GetAwaiter().GetResult();
                Check(approveOk != null && approveOk.Ok && approveOk.Fast == true && approveOk.CompletedSteps == 2
                      && approveOk.LastVerifiedStep == 2 && deleteFast.Count == deleteBeforeApprove + 1
                      && FastLedgerOf(approveOk).Count == 2,
                    "R4 gate ON: approved fast batch executes once via fast runner (hash verified, ledger complete)",
                    $"ok={approveOk?.Ok} code={approveOk?.Code} err={approveOk?.Error} fast={approveOk?.Fast} completed={approveOk?.CompletedSteps} deleteClicks={deleteFast.Count} ledger={FastLedgerOf(approveOk!).Count}");
            }
            else
            {
                Check(false, "R4 gate ON: approved fast batch executes once via fast runner (hash verified, ledger complete)",
                    $"pending not created: code={gateOk.Code} err={gateOk.Error}");
            }
        }
        finally
        {
            _policy.SetPolicyInMemory(savedPolicy);
            _dispatcher.PendingStore.CancelActive(DateTimeOffset.UtcNow, "test_cleanup");
            _overlayForTestHide?.HideConfirmation();
            _policy.Resume();
        }
    }

    private static void RunWindowsExecutorFixTests()
    {
        _policy.Resume();
        _dispatcher.PendingStore.CancelActive(DateTimeOffset.UtcNow, "test_cleanup");
        _overlayForTestHide?.HideConfirmation();
        long hwnd = _window.Hwnd;

        // --- ShowTiming view flag survives per-step cloning (raw or parent) ---
        var rawTimingClone = CommandDispatcher.CloneStepForBatch(
            new ImperiumRequest { Command = "find", ShowTiming = true },
            new ImperiumRequest { Command = "batch" });
        var parentTimingClone = CommandDispatcher.CloneStepForBatch(
            new ImperiumRequest { Command = "find" },
            new ImperiumRequest { Command = "batch", ShowTiming = true });
        var inheritPrecedence = CommandDispatcher.CloneStepForBatch(
            new ImperiumRequest { Command = "find", ShowTiming = false },
            new ImperiumRequest { Command = "batch", ShowTiming = true });
        Check(rawTimingClone.ShowTiming == true && parentTimingClone.ShowTiming == true && inheritPrecedence.ShowTiming == false,
            "WIP: CloneStepForBatch propagates ShowTiming (raw value, else parent)",
            $"raw={rawTimingClone.ShowTiming} parent={parentTimingClone.ShowTiming} explicitFalse={inheritPrecedence.ShowTiming}");

        // --- search: fill-only writes the query into a verified search-named
        // Edit without Enter and without creating a pending ---
        var searchBox = _window.AddTextBox("Search box");
        _window.Invoke(() => searchBox.Text = "orig");
        var fillResp = Send(new ImperiumRequest
        {
            Command = "search", Hwnd = hwnd, Name = "Search box", Text = "planet mars", Mode = "fill"
        });
        Check(fillResp.Ok && _window.ReadText(searchBox) == "planet mars" && string.IsNullOrWhiteSpace(fillResp.PendingId),
            "search: Mode=fill writes the query into a resolved search-named Edit (no Enter, no pending)",
            $"ok={fillResp.Ok} code={fillResp.Code} err={fillResp.Error} text='{_window.ReadText(searchBox)}' pending={fillResp.PendingId}");

        // --- search: an explicit name hint can never turn an arbitrary Edit
        // ("Message") into a type+Enter target ---
        var messageBox = _window.AddTextBox("Message");
        _window.Invoke(() => messageBox.Text = "keep-me");
        var notSearchResp = Send(new ImperiumRequest
        {
            Command = "search", Hwnd = hwnd, Name = "Message", Text = "SHOULD-NOT-WRITE", Mode = "fill"
        });
        Check(!notSearchResp.Ok && notSearchResp.Code == "search_box_not_found" && _window.ReadText(messageBox) == "keep-me",
            "search: non-search Edit ('Message') is refused, nothing written",
            $"ok={notSearchResp.Ok} code={notSearchResp.Code} err={notSearchResp.Error} text='{_window.ReadText(messageBox)}'");

        // --- search submit + Enter destination proof (QC): use a dedicated
        // window with a real search box, a SAME-NAMED decoy Edit, and a
        // same-named decoy Button. KeyDown counters on each text box prove
        // which control actually received Enter. ---
        RunSearchSubmitAndEnterTests();
        RunWindowsExecutorFixTestsRest(searchBox);
    }

    private static void RunSearchSubmitAndEnterTests()
    {
        using var sw = new TestWindow(760, 120);
        long whwnd = sw.Hwnd;
        var box1 = sw.AddTrackingTextBox("Search box");
        var box2 = sw.AddTrackingTextBox("Decoy box");
        var decoyButton = sw.AddCounterButton("DecoyBtn");
        sw.Invoke(() => box1.Box.Text = "orig-a");
        sw.Invoke(() => box2.Box.Text = "orig-b");
        // Put keyboard focus on the DECOY box (same window, different control)
        // before dispatch/approval so Enter would land there if the composite
        // blindly trusted the initial focus instead of the bound search input.
        sw.FocusControl(box2.Box);
        WindowManager.FocusWindow(whwnd);
        Thread.Sleep(200);
        var focusedBefore = UiaEngine.FocusedElement();
        bool precond = focusedBefore != null && UiaEngine.NameOf(focusedBefore) == "Decoy box";

        // Raw classifier verdict for the exact submit request (policy independent)
        var rawVerdict = RiskClassifier.Classify(new ImperiumRequest { Command = "search", Hwnd = whwnd, Text = "golden hour" });
        Check(rawVerdict.Level == RiskLevel.Confirm,
            "search QC: raw submit-mode search classifies Confirm (like key enter)",
            $"level={rawVerdict.Level} summary={rawVerdict.Summary}");

        // 1) Panel ON: pending before any input; nothing typed, no Enter anywhere.
        int e1Before = box1.EnterCount, e2Before = box2.EnterCount, bBefore = decoyButton.Count;
        var submitResp = Send(new ImperiumRequest
        {
            Command = "search", Hwnd = whwnd, Name = "Search box", Text = "golden hour"
        });
        bool zeroBefore = sw.ReadText(box1.Box) == "orig-a" && sw.ReadText(box2.Box) == "orig-b"
            && box1.EnterCount == e1Before && box2.EnterCount == e2Before && decoyButton.Count == bBefore;
        bool noDecoyClick = decoyButton.Count == bBefore;
        Check(!submitResp.Ok && submitResp.Code == "confirmation_required"
              && !string.IsNullOrWhiteSpace(submitResp.PendingId) && zeroBefore && noDecoyClick,
            "search QC: submit returns confirmation_required with ZERO input (no text, no Enter, no button click)",
            $"ok={submitResp.Ok} code={submitResp.Code} pending={submitResp.PendingId} box1='{sw.ReadText(box1.Box)}' box2='{sw.ReadText(box2.Box)}' enter1={box1.EnterCount} enter2={box2.EnterCount} decoyClicks={decoyButton.Count} precond={precond}");

        if (!string.IsNullOrWhiteSpace(submitResp.PendingId))
        {
            Thread.Sleep(1100);
            // Approval starts with keyboard focus still on the decoy box.
            sw.FocusControl(box2.Box);
            WindowManager.FocusWindow(whwnd);
            Thread.Sleep(120);
            var execSubmit = _dispatcher.ApproveAndExecuteAsync(submitResp.PendingId!).GetAwaiter().GetResult();
            Thread.Sleep(250);
            var focusedAfter = UiaEngine.FocusedElement();
            string who = focusedAfter == null ? "(none)" : $"{UiaEngine.NameOf(focusedAfter)}|{UiaEngine.RoleOf(focusedAfter)}";
            string t1 = sw.ReadText(box1.Box), t2 = sw.ReadText(box2.Box);
            bool submitOk = execSubmit != null && execSubmit.Ok
                && t1 == "golden hour" && t2 == "orig-b"
                && box1.EnterCount == e1Before + 1 && box2.EnterCount == e2Before
                && decoyButton.Count == bBefore;
            Check(submitOk,
                "search QC: approved submit types once into the verified search Edit and delivers ONE Enter to it, none to decoy",
                $"ok={execSubmit?.Ok} code={execSubmit?.Code} err={execSubmit?.Error} box1='{t1}'(enter={box1.EnterCount}) box2='{t2}'(enter={box2.EnterCount}) decoyClicks={decoyButton.Count} focus={who} precond={precond}");
            if (!submitOk)
            {
                _dispatcher.PendingStore.CancelActive(DateTimeOffset.UtcNow, "test_cleanup");
                _overlayForTestHide?.HideConfirmation();
            }
        }

        // 2) Panel OFF (opt-out): submit executes immediately: query typed in
        // exactly one search box, ONE Enter to that box, none elsewhere.
        var savedPolicy = CloneTestPolicy(_policy.Policy);
        try
        {
            var off = CloneTestPolicy(savedPolicy);
            off.RequireConfirmation = false;
            _policy.SetPolicyInMemory(off);
            sw.Invoke(() => box1.Box.Text = "off-a");
            sw.Invoke(() => box2.Box.Text = "off-b");
            sw.FocusControl(box2.Box);
            WindowManager.FocusWindow(whwnd);
            Thread.Sleep(150);
            int o1 = box1.EnterCount, o2 = box2.EnterCount;
            var offResp = Send(new ImperiumRequest
            {
                Command = "search", Hwnd = whwnd, Name = "Search box", Text = "off query"
            });
            Thread.Sleep(250);
            string t1 = sw.ReadText(box1.Box), t2 = sw.ReadText(box2.Box);
            bool oneFilled = t1 == "off query" && t2 == "off-b";
            bool oneEnter = box1.EnterCount == o1 + 1 && box2.EnterCount == o2;
            Check(offResp.Ok && string.IsNullOrWhiteSpace(offResp.PendingId) && oneFilled && oneEnter,
                "search QC: panel OFF submit executes immediately with one Enter to the verified search input",
                $"ok={offResp.Ok} code={offResp.Code} err={offResp.Error} pending={offResp.PendingId} box1='{t1}'(enter={box1.EnterCount}) box2='{t2}'(enter={box2.EnterCount})");
        }
        finally
        {
            _policy.SetPolicyInMemory(savedPolicy);
            _dispatcher.PendingStore.CancelActive(DateTimeOffset.UtcNow, "test_cleanup");
            _overlayForTestHide?.HideConfirmation();
        }

        // 3) Find-first daemon batch path (panel OFF): find, submit-search;
        // one input, ONE Enter to the filled box only.
        var savedPolicy2 = CloneTestPolicy(_policy.Policy);
        try
        {
            var off2 = CloneTestPolicy(savedPolicy2);
            off2.RequireConfirmation = false;
            _policy.SetPolicyInMemory(off2);
            sw.Invoke(() => box1.Box.Text = "bf-a");
            sw.Invoke(() => box2.Box.Text = "bf-b");
            sw.FocusControl(box2.Box);
            WindowManager.FocusWindow(whwnd);
            Thread.Sleep(150);
            int f1 = box1.EnterCount, f2 = box2.EnterCount;
            var bfResp = Send(new ImperiumRequest
            {
                Command = "batch", Hwnd = whwnd,
                Steps = new List<ImperiumRequest>
                {
                    new() { Command = "find", Hwnd = whwnd, Role = "Edit", Name = "Search box" },
                    new() { Command = "search", Hwnd = whwnd, Name = "Search box", Text = "batch query" }
                }
            });
            Thread.Sleep(250);
            string t1 = sw.ReadText(box1.Box), t2 = sw.ReadText(box2.Box);
            bool oneFilled = t1 == "batch query" && t2 == "bf-b";
            bool oneEnter = box1.EnterCount == f1 + 1 && box2.EnterCount == f2;
            Check(bfResp.Ok && bfResp.CompletedSteps == 2 && oneFilled && oneEnter,
                "search QC: find-first daemon batch (panel OFF) fills one box and delivers ONE Enter to it",
                $"ok={bfResp.Ok} code={bfResp.Code} err={bfResp.Error} completed={bfResp.CompletedSteps} box1='{t1}'(enter={box1.EnterCount}) box2='{t2}'(enter={box2.EnterCount})");
        }
        finally
        {
            _policy.SetPolicyInMemory(savedPolicy2);
            _dispatcher.PendingStore.CancelActive(DateTimeOffset.UtcNow, "test_cleanup");
            _overlayForTestHide?.HideConfirmation();
        }

        // 4) Panel ON find-first batch with a submit-search step: pending
        // before any input; approved runs find+search with ONE Enter.
        var savedPolicy3 = CloneTestPolicy(_policy.Policy);
        try
        {
            var on3 = CloneTestPolicy(savedPolicy3);
            on3.RequireConfirmation = true;
            _policy.SetPolicyInMemory(on3);
            sw.Invoke(() => box1.Box.Text = "bon-a");
            sw.Invoke(() => box2.Box.Text = "bon-b");
            int b1 = box1.EnterCount, b2 = box2.EnterCount;
            var bonResp = Send(new ImperiumRequest
            {
                Command = "batch", Hwnd = whwnd,
                Steps = new List<ImperiumRequest>
                {
                    new() { Command = "find", Hwnd = whwnd, Role = "Edit", Name = "Search box" },
                    new() { Command = "search", Hwnd = whwnd, Name = "Search box", Text = "batch on" }
                }
            });
            bool zeroInput = sw.ReadText(box1.Box) == "bon-a" && sw.ReadText(box2.Box) == "bon-b"
                && box1.EnterCount == b1 && box2.EnterCount == b2;
            Check(!bonResp.Ok && bonResp.Code == "confirmation_required"
                  && !string.IsNullOrWhiteSpace(bonResp.PendingId) && zeroInput,
                "search QC: find-first batch submit-search pending before any input (panel ON)",
                $"ok={bonResp.Ok} code={bonResp.Code} err={bonResp.Error} box1='{sw.ReadText(box1.Box)}' box2='{sw.ReadText(box2.Box)}' enter1={box1.EnterCount} enter2={box2.EnterCount}");
            if (!string.IsNullOrWhiteSpace(bonResp.PendingId))
            {
                Thread.Sleep(1100);
                sw.FocusControl(box2.Box);
                WindowManager.FocusWindow(whwnd);
                Thread.Sleep(120);
                var bonExec = _dispatcher.ApproveAndExecuteAsync(bonResp.PendingId!).GetAwaiter().GetResult();
                Thread.Sleep(250);
                string t1 = sw.ReadText(box1.Box), t2 = sw.ReadText(box2.Box);
                bool oneFilled = t1 == "batch on" && t2 == "bon-b";
                bool oneEnter = box1.EnterCount == b1 + 1 && box2.EnterCount == b2;
                bool bonOk = bonExec != null && bonExec.Ok && bonExec.CompletedSteps == 2 && oneFilled && oneEnter;
                Check(bonOk,
                    "search QC: approved find-first batch submit-search fills one box and delivers ONE Enter to it",
                    $"ok={bonExec?.Ok} code={bonExec?.Code} err={bonExec?.Error} completed={bonExec?.CompletedSteps} box1='{t1}'(enter={box1.EnterCount}) box2='{t2}'(enter={box2.EnterCount})");
                if (!bonOk)
                {
                    _dispatcher.PendingStore.CancelActive(DateTimeOffset.UtcNow, "test_cleanup");
                    _overlayForTestHide?.HideConfirmation();
                }
            }
        }
        finally
        {
            _policy.SetPolicyInMemory(savedPolicy3);
            _dispatcher.PendingStore.CancelActive(DateTimeOffset.UtcNow, "test_cleanup");
            _overlayForTestHide?.HideConfirmation();
        }
    }

    private static void RunWindowsExecutorFixTestsRest(TextBox searchBox)
    {
        long hwnd = _window.Hwnd;
        _window.Invoke(() => searchBox.Text = "orig");

        // --- approved batch: an untargeted type after clicking a benign input
        // follows that focus legitimately (identity-bound baseline allows it) ---
        {
            using var fw = new TestWindow();
            var payDummy = fw.AddCounterButton("PayDummyBtn");
            var followBox = fw.AddTextBox("FollowInput");
            fw.Invoke(() => { followBox.Text = ""; });
            var followBatch = Send(new ImperiumRequest
            {
                Command = "batch", Hwnd = fw.Hwnd,
                Steps = new List<ImperiumRequest>
                {
                    new() { Command = "click", Hwnd = fw.Hwnd, Name = "PayDummyBtn", Role = "Button", Semantic = true },
                    new() { Command = "click", Hwnd = fw.Hwnd, Name = "FollowInput", Role = "Edit" },
                    new() { Command = "type", Hwnd = fw.Hwnd, Text = "followed" }
                }
            });
            string followPid = followBatch.PendingId ?? "";
            ImperiumResponse? followExec = null;
            if (followBatch.Code == "confirmation_required" && followPid.Length > 0)
            {
                Thread.Sleep(1100);
                followExec = _dispatcher.ApproveAndExecuteAsync(followPid).GetAwaiter().GetResult();
                Thread.Sleep(250);
            }
            bool followOk = followBatch.Code == "confirmation_required"
                && followExec != null && followExec.Ok && followExec.CompletedSteps == 3
                && fw.ReadText(followBox) == "followed";
            Check(followOk,
                "batch: approved click benign input + untargeted type follows that focus and types",
                $"create={followBatch.Code} pending={(followPid.Length > 0)} execOk={followExec?.Ok} code={followExec?.Code} err={followExec?.Error} text='{fw.ReadText(followBox)}'");
            if (!followOk)
            {
                _dispatcher.PendingStore.CancelActive(DateTimeOffset.UtcNow, "test_cleanup");
                _overlayForTestHide?.HideConfirmation();
            }
        }

        // --- (panel OFF find-first batch submit-search is covered with Enter
        // destination counters in RunSearchSubmitAndEnterTests, on a dedicated
        // focusable window: the shared _window may be covered by another app,
        // in which case the composite now correctly refuses before any click.) ---

        // --- status reports lifetime OS peak working set + separate peak
        // flags/warnings (QC: peak 100.x MiB was invisible to `imperium status`) ---
        {
            var st = Send(new ImperiumRequest { Command = "status" });
            bool hasPeak = st.Ok && st.Data != null
                && st.Data.TryGetValue("peak_working_set_bytes", out var pObj) && pObj is long peak && peak > 0
                && st.Data.TryGetValue("working_set_bytes", out var cObj) && cObj is long cur && peak >= cur
                && st.Data.TryGetValue("peak_working_set_mb", out var pmb) && pmb is double pmbD
                && Math.Abs(pmbD - Math.Round(DaemonMemoryBudget.ToMb(peak), 1)) < 0.001
                && st.Data.TryGetValue("peak_memory_over_limit", out var poObj) && poObj is bool peakOver
                && peakOver == DaemonMemoryBudget.OverLimit(peak)
                && st.Data.TryGetValue("memory_over_limit", out var moObj) && moObj is bool memOver
                && memOver == DaemonMemoryBudget.OverLimit(cur)
                && st.Data.TryGetValue("peak_memory_warning", out var pwObj)
                && (pwObj as string) == DaemonMemoryBudget.Warning(peak)
                && st.Data.TryGetValue("memory_warning", out var mwObj)
                && (mwObj as string) == DaemonMemoryBudget.Warning(cur);
            Check(hasPeak,
                "status: reports peak working set, peak_memory_over_limit and peak_memory_warning separately from current",
                $"ok={st.Ok} peak={st.Data?.GetValueOrDefault("peak_working_set_mb")} cur={st.Data?.GetValueOrDefault("working_set_mb")} curOver={st.Data?.GetValueOrDefault("memory_over_limit")} peakOver={st.Data?.GetValueOrDefault("peak_memory_over_limit")} peakWarn={st.Data?.GetValueOrDefault("peak_memory_warning")}");
        }

        // --- QC: PolicyGuard isolated constructor never reads the live policy
        // file and never persists (even if UpdatePolicy/ApproveApp is called).
        // Round 3: proven on FIXTURE files only (no live-file reads, no
        // vacuous "two error stamps match" pass). ---
        {
            var fxDir = Path.Combine(Path.GetTempPath(), $"imperium-loop-guard-fixture-{Environment.ProcessId}-{Guid.NewGuid():N}");
            Directory.CreateDirectory(fxDir);
            var fxPolicy = Path.Combine(fxDir, "policy.json");
            var fxModel = Path.Combine(fxDir, "local-model.json");
            File.WriteAllText(fxPolicy, "{\"blocked_apps\":[\"blocked-live-app-must-not-load\"],\"require_confirmation\":false}");
            File.WriteAllText(fxModel, "{\"enabled\":false}");
            try
            {
                var beforePolicy = FixtureStamp(fxPolicy);
                var beforeModel = FixtureStamp(fxModel);
                var isolatedGuard = new PolicyGuard(new PolicyConfig { BlockedApps = new() { "sentinel-from-test" } }, persistPolicy: false);
                bool constructedFromArgument = isolatedGuard.Policy.BlockedApps.SequenceEqual(new[] { "sentinel-from-test" })
                    && !isolatedGuard.Policy.BlockedApps.Contains("blocked-live-app-must-not-load")
                    && !isolatedGuard.PersistsPolicyToDisk && !_policy.PersistsPolicyToDisk;
                isolatedGuard.UpdatePolicy(new PolicyConfig { RequireConfirmation = true, BlockedApps = new() { "update-in-memory-only" } });
                isolatedGuard.ApproveApp("some-app");
                var afterPolicy = FixtureStamp(fxPolicy);
                var afterModel = FixtureStamp(fxModel);
                Check(constructedFromArgument && beforePolicy == afterPolicy && beforePolicy != "error" && beforePolicy != "missing"
                      && beforeModel == afterModel && beforeModel != "error" && beforeModel != "missing"
                      && isolatedGuard.Policy.RequireConfirmation && isolatedGuard.Policy.AllowedApps.Contains("some-app"),
                    "policy isolation: isolated PolicyGuard uses in-memory policy only and leaves fixture policy/model byte-identical",
                    $"fromArg={constructedFromArgument} policyBefore={beforePolicy} policyAfter={afterPolicy} modelBefore={beforeModel} modelAfter={afterModel}");
            }
            finally { try { Directory.Delete(fxDir, recursive: true); } catch { } }
        }

        // --- QC: max_batch_steps enforced by BOTH legacy and find-first
        // daemon batch runners with ZERO input delivered (counter + text). ---
        {
            var savedPolicy = CloneTestPolicy(_policy.Policy);
            var tight = CloneTestPolicy(savedPolicy);
            tight.RequireConfirmation = false;
            tight.MaxBatchSteps = 2;
            _policy.SetPolicyInMemory(tight);
            using var lw = new TestWindow(760, 120);
            long lhwnd = lw.Hwnd;
            var limitBtn = lw.AddCounterButton("LimitBtn");
            var limitBox = lw.AddTextBox("LimitBox");
            lw.Invoke(() => limitBox.Text = "untouched");
            try
            {
                var legacyOver = Send(new ImperiumRequest
                {
                    Command = "batch", Hwnd = lhwnd,
                    Steps = new List<ImperiumRequest>
                    {
                        new() { Command = "click", Hwnd = lhwnd, Name = "LimitBtn", Role = "Button", Semantic = true },
                        new() { Command = "type", Hwnd = lhwnd, Name = "LimitBox", Role = "Edit", Text = "LEGACY-SHOULD-NOT-TYPE" },
                        new() { Command = "click", Hwnd = lhwnd, Name = "LimitBtn", Role = "Button", Semantic = true }
                    }
                });
                Check(!legacyOver.Ok && legacyOver.Code == "batch_too_large"
                      && limitBtn.Count == 0 && lw.ReadText(limitBox) == "untouched",
                    "batch: legacy runner enforces max_batch_steps with ZERO input (no click, no type)",
                    $"ok={legacyOver.Ok} code={legacyOver.Code} err={legacyOver.Error} clicks={limitBtn.Count} text='{lw.ReadText(limitBox)}'");

                var findFirstOver = Send(new ImperiumRequest
                {
                    Command = "batch", Hwnd = lhwnd,
                    Steps = new List<ImperiumRequest>
                    {
                        new() { Command = "find", Hwnd = lhwnd, Role = "Button", Name = "LimitBtn" },
                        new() { Command = "click", Hwnd = lhwnd, Name = "LimitBtn", Role = "Button", Semantic = true },
                        new() { Command = "type", Hwnd = lhwnd, Name = "LimitBox", Role = "Edit", Text = "FIND-FIRST-SHOULD-NOT-TYPE" }
                    }
                });
                Check(!findFirstOver.Ok && findFirstOver.Code == "batch_too_large"
                      && limitBtn.Count == 0 && lw.ReadText(limitBox) == "untouched",
                    "batch: find-first daemon runner enforces max_batch_steps with ZERO input (no click, no type)",
                    $"ok={findFirstOver.Ok} code={findFirstOver.Code} err={findFirstOver.Error} clicks={limitBtn.Count} text='{lw.ReadText(limitBox)}'");
            }
            finally
            {
                _policy.SetPolicyInMemory(savedPolicy);
                _dispatcher.PendingStore.CancelActive(DateTimeOffset.UtcNow, "test_cleanup");
                _overlayForTestHide?.HideConfirmation();
            }
        }

        // --- QC Round 3 (B panel-on): an OVERSIZED request must return
        // batch_too_large with NO pending created and ZERO input, in both the
        // legacy batch runner and the find-first daemon runner, even when
        // require_confirmation=true would otherwise turn Confirm steps into a
        // pending. Previously the gate ran before the cap, so a giant batch
        // could create a pending confirmation for a request the cap forbids. ---
        {
            var savedPolicy = CloneTestPolicy(_policy.Policy);
            var tightOn = CloneTestPolicy(savedPolicy);
            tightOn.RequireConfirmation = true;
            tightOn.MaxBatchSteps = 2;
            _policy.SetPolicyInMemory(tightOn);
            _dispatcher.PendingStore.CancelActive(DateTimeOffset.UtcNow, "test_cleanup");
            _overlayForTestHide?.HideConfirmation();
            using var pw = new TestWindow(760, 120);
            long phwnd = pw.Hwnd;
            var pbtn = pw.AddCounterButton("DeleteBtn");
            var pbox = pw.AddTextBox("LimitBox");
            pw.Invoke(() => pbox.Text = "untouched");
            try
            {
                var legacyOver = Send(new ImperiumRequest
                {
                    Command = "batch", Hwnd = phwnd,
                    Steps = new List<ImperiumRequest>
                    {
                        new() { Command = "click", Hwnd = phwnd, Name = "DeleteBtn", Role = "Button", Semantic = true },
                        new() { Command = "click", Hwnd = phwnd, Name = "DeleteBtn", Role = "Button", Semantic = true },
                        new() { Command = "click", Hwnd = phwnd, Name = "DeleteBtn", Role = "Button", Semantic = true }
                    }
                });
                var activeAfterLegacy = _dispatcher.PendingStore.Active(DateTimeOffset.UtcNow);
                Check(!legacyOver.Ok && legacyOver.Code == "batch_too_large" && string.IsNullOrEmpty(legacyOver.PendingId)
                      && activeAfterLegacy == null && pbtn.Count == 0 && pw.ReadText(pbox) == "untouched",
                    "batch panel-on: legacy oversized request -> batch_too_large, no pending, zero input",
                    $"ok={legacyOver.Ok} code={legacyOver.Code} pending={(string.IsNullOrEmpty(legacyOver.PendingId) ? "none" : "yes")} active={(activeAfterLegacy == null ? "none" : activeAfterLegacy.Id)} clicks={pbtn.Count}");

                var findFirstOver = Send(new ImperiumRequest
                {
                    Command = "batch", Hwnd = phwnd,
                    Steps = new List<ImperiumRequest>
                    {
                        new() { Command = "find", Hwnd = phwnd, Role = "Button", Name = "DeleteBtn" },
                        new() { Command = "click", Hwnd = phwnd, Name = "DeleteBtn", Role = "Button", Semantic = true },
                        new() { Command = "click", Hwnd = phwnd, Name = "DeleteBtn", Role = "Button", Semantic = true }
                    }
                });
                var activeAfterFindFirst = _dispatcher.PendingStore.Active(DateTimeOffset.UtcNow);
                Check(!findFirstOver.Ok && findFirstOver.Code == "batch_too_large" && string.IsNullOrEmpty(findFirstOver.PendingId)
                      && activeAfterFindFirst == null && pbtn.Count == 0 && (findFirstOver.StepResults?.Count ?? 0) == 0,
                    "batch panel-on: find-first oversized request -> batch_too_large, no pending, zero steps, zero input",
                    $"ok={findFirstOver.Ok} code={findFirstOver.Code} pending={(string.IsNullOrEmpty(findFirstOver.PendingId) ? "none" : "yes")} active={(activeAfterFindFirst == null ? "none" : activeAfterFindFirst.Id)} stepResults={findFirstOver.StepResults?.Count ?? 0} clicks={pbtn.Count}");

                // Control: an in-limit batch under panel ON does create a pending
                // and still delivers zero input (proves the cap check is the
                // only thing refusing above, not a broken runner).
                var inLimit = Send(new ImperiumRequest
                {
                    Command = "batch", Hwnd = phwnd,
                    Steps = new List<ImperiumRequest>
                    {
                        new() { Command = "click", Hwnd = phwnd, Name = "DeleteBtn", Role = "Button", Semantic = true },
                        new() { Command = "apps" }
                    }
                });
                var activeAfterInLimit = _dispatcher.PendingStore.Active(DateTimeOffset.UtcNow);
                Check(!inLimit.Ok && inLimit.Code == "confirmation_required" && activeAfterInLimit != null && pbtn.Count == 0,
                    "batch panel-on control: in-limit Confirm batch creates a pending with zero input",
                    $"ok={inLimit.Ok} code={inLimit.Code} active={(activeAfterInLimit == null ? "none" : activeAfterInLimit.Id)} clicks={pbtn.Count}");
            }
            finally
            {
                _policy.SetPolicyInMemory(savedPolicy);
                _dispatcher.PendingStore.CancelActive(DateTimeOffset.UtcNow, "test_cleanup");
                _overlayForTestHide?.HideConfirmation();
            }
        }

        // --- QC Round 3 (B5): unknown / label-only approval identity must be
        // rejected fail-closed, and a settled focus change after approval must
        // cancel the write with zero typing. Pure checks of the same policy
        // the dispatcher uses. ---
        {
            Check(!CommandDispatcher.IsValidFocusIdentity(null)
                  && !CommandDispatcher.IsValidFocusIdentity("")
                  && !CommandDispatcher.IsValidFocusIdentity("unknown")
                  && !CommandDispatcher.IsValidFocusIdentity("none")
                  && !CommandDispatcher.IsValidFocusIdentity("n/a|Delete filter||Edit")
                  && !CommandDispatcher.IsValidFocusIdentity("Delete filter|Delete filter||Edit")
                  && CommandDispatcher.IsValidFocusIdentity("rid=42,1,3|Delete filter|edit1|Edit")
                  && FocusProofPolicy.ValidFocusSignature(null, "x", "y", "Edit") == null
                  && FocusProofPolicy.ValidFocusSignature("n/a", "x", "y", "Edit") == null
                  && FocusProofPolicy.ValidFocusSignature("none", "x", "y", "Edit") == null
                  && FocusProofPolicy.ValidFocusSignature("42,1", "x", "y", "Edit")?.StartsWith("rid=42,1|", StringComparison.Ordinal) == true
                  && !FocusProofPolicy.IsValidFocusIdentity(FocusProofPolicy.ValidFocusSignature("n/a", "x", "y", "Edit")),
                "B5: approval focus identity requires a UIA runtime id; unknown/label-only signatures are invalid",
                "");
            Check(CommandDispatcher.FocusIdentityProvesTarget(runtimeIdsComparable: true, exactRuntimeIdMatch: true, provenComboBoxAncestor: false)
                  && CommandDispatcher.FocusIdentityProvesTarget(true, false, true)
                  && !CommandDispatcher.FocusIdentityProvesTarget(true, false, false)
                  && !CommandDispatcher.FocusIdentityProvesTarget(false, false, true)
                  && !CommandDispatcher.FocusIdentityProvesTarget(false, false, false),
                "B5/QC-A: focus proof requires comparable runtime ids and exact id or proven ComboBox ancestor; labels/unknown never match",
                "");

            var tracker = new FocusProofPolicy.SettleTracker();
            bool T(string? sig, long ms) => tracker.Observe(sig, ms);
            bool delayedTransitionOk = !T("rid=a", 0) && !T("rid=a", 50) && T("rid=a", 95)
                && T("rid=a", 120)
                && !T("rid=b", 140) && !T("rid=b", 180) && T("rid=b", 235)
                && !T(null, 250) && !T("rid=b", 300) && T("rid=b", 395);
            Check(delayedTransitionOk,
                "B7: focus-settle tracker settles only after the same runtime-id signature holds >=90 ms; change/unknown resets, delayed transition never inherits old settle",
                "");
        }
    }

    private static string FixtureStamp(string path)
    {
        try
        {
            if (!File.Exists(path)) return "missing";
            var bytes = File.ReadAllBytes(path);
            return $"{Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes))}|{File.GetLastWriteTimeUtc(path).Ticks}|{bytes.Length}";
        }
        catch { return "error"; }
    }

    // PolicyConfig.ClonePolicy is internal; JSON round-trip is the same
    // shape SessionStore uses, so tests clone exactly like production I/O.
    private static PolicyConfig CloneTestPolicy(PolicyConfig p) =>
        System.Text.Json.JsonSerializer.Deserialize<PolicyConfig>(
            System.Text.Json.JsonSerializer.Serialize(p, ImperiumDefaults.JsonOptions),
            ImperiumDefaults.JsonOptions) ?? new PolicyConfig();

    private static ImperiumResponse Send(ImperiumRequest req)
    {
        try
        {
            return _dispatcher.DispatchAsync(req).GetAwaiter().GetResult();
        }
        catch (Exception ex)
        {
            return new ImperiumResponse { Ok = false, Code = "test_harness_exception", Error = ex.ToString() };
        }
    }

    private static void Check(bool condition, string name, string detail)
    {
        if (_filter.Length > 0 && !name.Contains(_filter, StringComparison.OrdinalIgnoreCase))
            return;
        if (condition)
        {
            _passed++;
            Console.WriteLine($"[PASS] {name} :: {detail}");
        }
        else
        {
            _failed++;
            Console.WriteLine($"[FAIL] {name} :: {detail}");
        }
    }

    // OverlayEngine normally spins up the island windows and message loop.
    // Tests only need its state setters (confirm panel flags, island log),
    // so create an uninitialized instance and initialise just the fields
    // those setters touch.
    private static OverlayEngine CreateFakeOverlay(PolicyGuard policy)
    {
        var overlay = (OverlayEngine)RuntimeHelpers.GetUninitializedObject(typeof(OverlayEngine));
        void SetField(string fieldName, object? value)
        {
            typeof(OverlayEngine)
                .GetField(fieldName, BindingFlags.NonPublic | BindingFlags.Instance)!
                .SetValue(overlay, value);
        }
        SetField("_stateLock", new object());
        SetField("_policy", policy);
        SetField("_island", new IslandDisplayState());
        SetField("_log", new IslandRingBuffer());
        SetField("_trayTooltip", string.Empty);
        return overlay;
    }

    internal sealed class CounterButton
    {
        public required Button Button { get; init; }
        private int _count;
        public int Count => Volatile.Read(ref _count);
        public void Increment() => Interlocked.Increment(ref _count);
    }

    // WinForms window owned by this test process: STA thread + message loop.
    // All mutations are marshalled onto that thread via Invoke/BeginInvoke.
    internal sealed class TestWindow : IDisposable
    {
        private Form _form = null!;
        private readonly ManualResetEventSlim _ready = new(false);
        private readonly Thread _thread;
        private int _nextY = 10;
        private bool _secondColumn;
        private readonly int _x;
        private readonly int _y;

        public long Hwnd { get; private set; }

        public TestWindow(int x = 120, int y = 120)
        {
            _x = x;
            _y = y;
            _thread = new Thread(RunMessageLoop) { IsBackground = true, Name = "TestWindowSTA" };
            _thread.SetApartmentState(ApartmentState.STA);
            _thread.Start();
            if (!_ready.Wait(TimeSpan.FromSeconds(15)))
                throw new InvalidOperationException("Test window did not become ready.");
        }

        private void RunMessageLoop()
        {
            try
            {
                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);
                _form = new Form
                {
                    Name = "ImperiumLoopTestsForm",
                    Text = "ImperiumLoopTests",
                    StartPosition = FormStartPosition.Manual,
                    Location = new System.Drawing.Point(_x, _y),
                    Size = new System.Drawing.Size(640, 460),
                    KeyPreview = true
                };
                _form.Shown += (_, _) =>
                {
                    Hwnd = _form.Handle.ToInt64();
                    _ready.Set();
                };
                Application.Run(_form);
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[FAIL] test window thread died :: {ex.Message}");
                _ready.Set();
            }
        }

        // A key-tracking box's KeyDown only fires when THAT control is focused,
        // so EnterCount is per-control (decoy vs. actual search input).
        public EnterTrackingBox AddTrackingTextBox(string accessibleName)
        {
            EnterTrackingBox box = null!;
            Invoke(() =>
            {
                var tb = new TextBox
                {
                    AccessibleName = accessibleName,
                    Width = 220,
                    Location = NextLocation()
                };
                box = new EnterTrackingBox { Box = tb };
                tb.KeyDown += (_, e) =>
                {
                    if (e.KeyCode == Keys.Enter && tb.Focused)
                        box.IncrementEnter();
                };
                _form.Controls.Add(tb);
            });
            return box!;
        }

        internal sealed class EnterTrackingBox
        {
            public required TextBox Box { get; init; }
            private int _enterCount;
            public int EnterCount => Volatile.Read(ref _enterCount);
            public void IncrementEnter() => Interlocked.Increment(ref _enterCount);
        }

        public void Invoke(Action action) => _form.Invoke(action);

        public void FocusControl(TextBox box) => Invoke(() => { box.Focus(); });

        public void BeginInvoke(Action action) => _form.BeginInvoke(action);

        public CounterButton AddCounterButton(string text, bool enabled = true)
        {
            var counter = new CounterButton { Button = null! };
            Invoke(() =>
            {
                var btn = new Button
                {
                    Text = text,
                    AccessibleName = text,
                    Enabled = enabled,
                    AutoSize = true,
                    Location = NextLocation()
                };
                btn.Click += (_, _) => counter.Increment();
                _form.Controls.Add(btn);
                typeof(CounterButton).GetProperty("Button")!.SetValue(counter, btn);
            });
            return counter;
        }

        public CounterButton AddButtonThatAddsLabel(string buttonText, string labelText)
        {
            var counter = new CounterButton { Button = null! };
            Invoke(() =>
            {
                var btn = new Button
                {
                    Text = buttonText,
                    AccessibleName = buttonText,
                    AutoSize = true,
                    Location = NextLocation()
                };
                btn.Click += (_, _) =>
                {
                    counter.Increment();
                    _form.Controls.Add(new Label
                    {
                        Text = labelText,
                        AutoSize = true,
                        Location = NextLocation()
                    });
                };
                _form.Controls.Add(btn);
                typeof(CounterButton).GetProperty("Button")!.SetValue(counter, btn);
            });
            return counter;
        }

        public CounterButton AddSelfRemovingButton(string text)
        {
            var counter = new CounterButton { Button = null! };
            Invoke(() =>
            {
                var btn = new Button
                {
                    Text = text,
                    AccessibleName = text,
                    AutoSize = true,
                    Location = NextLocation()
                };
                btn.Click += (_, _) =>
                {
                    counter.Increment();
                    _form.Controls.Remove(btn);
                };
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
                box = new TextBox
                {
                    AccessibleName = accessibleName,
                    Width = 220,
                    Location = NextLocation()
                };
                _form.Controls.Add(box);
            });
            return box!;
        }

        public string ReadText(TextBox box)
        {
            string text = string.Empty;
            Invoke(() => text = box.Text);
            return text;
        }

        // Round 4 fast-sequence test helpers.
        public CounterButton AddDelayedLabelButton(string buttonText, string labelText, int delayMs)
        {
            var counter = new CounterButton { Button = null! };
            Invoke(() =>
            {
                var btn = new Button
                {
                    Text = buttonText, AccessibleName = buttonText, AutoSize = true, Location = NextLocation()
                };
                btn.Click += (_, _) =>
                {
                    counter.Increment();
                    void AddLabel() => _form.Controls.Add(new Label
                    {
                        Text = labelText, AccessibleName = labelText, AutoSize = true, Location = NextLocation()
                    });
                    if (delayMs <= 0) AddLabel();
                    else
                    {
                        var timer = new System.Windows.Forms.Timer { Interval = Math.Max(1, delayMs) };
                        timer.Tick += (_, _) => { timer.Stop(); timer.Dispose(); AddLabel(); };
                        timer.Start();
                    }
                };
                _form.Controls.Add(btn);
                typeof(CounterButton).GetProperty("Button")!.SetValue(counter, btn);
            });
            return counter;
        }

        public CounterButton AddRetitleButton(string buttonText, string newTitle, int delayMs)
        {
            var counter = new CounterButton { Button = null! };
            Invoke(() =>
            {
                var btn = new Button
                {
                    Text = buttonText, AccessibleName = buttonText, AutoSize = true, Location = NextLocation()
                };
                btn.Click += (_, _) =>
                {
                    counter.Increment();
                    if (delayMs <= 0) _form.Text = newTitle;
                    else
                    {
                        var timer = new System.Windows.Forms.Timer { Interval = Math.Max(1, delayMs) };
                        timer.Tick += (_, _) => { timer.Stop(); timer.Dispose(); _form.Text = newTitle; };
                        timer.Start();
                    }
                };
                _form.Controls.Add(btn);
                typeof(CounterButton).GetProperty("Button")!.SetValue(counter, btn);
            });
            return counter;
        }

        public (CounterButton Left, CounterButton Right) AddScopedButtonPair(string leftPanelName, string rightPanelName, string buttonText)
        {
            CounterButton? left = null, right = null;
            Invoke(() =>
            {
                void MakePanel(string panelName, bool isLeft)
                {
                    var panel = new Panel
                    {
                        Name = panelName, AccessibleName = panelName, Location = NextLocation(),
                        Size = new System.Drawing.Size(150, 70)
                    };
                    var counter = new CounterButton { Button = null! };
                    var btn = new Button
                    {
                        Text = buttonText, AccessibleName = buttonText, AutoSize = true,
                        Location = new System.Drawing.Point(8, 10)
                    };
                    btn.Click += (_, _) => counter.Increment();
                    panel.Controls.Add(btn);
                    _form.Controls.Add(panel);
                    typeof(CounterButton).GetProperty("Button")!.SetValue(counter, btn);
                    if (isLeft) left = counter; else right = counter;
                }
                MakePanel(leftPanelName, true);
                MakePanel(rightPanelName, false);
            });
            return (left!, right!);
        }

        public void SetTitle(string title) => Invoke(() => _form.Text = title);
        public void ResizeForm(int width, int height) => Invoke(() => _form.Size = new System.Drawing.Size(width, height));

        public Form AssociatedForm => _form;

        public System.Drawing.Point ScreenPoint(Control control, int x, int y)
        {
            System.Drawing.Point p = default;
            Invoke(() => p = control.PointToScreen(new System.Drawing.Point(x, y)));
            return p;
        }

        public FastCanvas CreateFastCanvas(int x, int y, int width, int height)
        {
            FastCanvas? canvas = null;
            Invoke(() =>
            {
                canvas = new FastCanvas
                {
                    Location = new System.Drawing.Point(x, y),
                    Size = new System.Drawing.Size(width, height)
                };
                _form.Controls.Add(canvas);
            });
            return canvas!;
        }


    // Two-column placement so every control stays inside the visible
        // client area (UIA drops offscreen/clipped elements).
        private System.Drawing.Point NextLocation()
        {
            var point = new System.Drawing.Point(_secondColumn ? 330 : 10, _nextY);
            if (_secondColumn) _nextY += 36;
            _secondColumn = !_secondColumn;
            return point;
        }

        public void Dispose()
        {
            try { _form.BeginInvoke(() => _form.Close()); } catch { }
            _thread.Join(TimeSpan.FromSeconds(5));
        }
    }
}

// A small WinForms drawing surface used by the Round 4 fast-drag tests. Real
// mouse input (InputEngine.Drag via the daemon) paints black strokes onto a
// white bitmap, so the daemon's screen-pixel checkpoint can prove the drag
// actually drew something.
internal sealed class FastCanvas : Panel
{
    private System.Drawing.Bitmap? _bmp;
    private System.Drawing.Graphics? _g;
    private System.Drawing.Point _last;
    private bool _dragging;
    private int _strokes;

    public int Strokes => Volatile.Read(ref _strokes);

    public FastCanvas()
    {
        DoubleBuffered = true;
        BackColor = System.Drawing.Color.White;
        Name = "FastCanvas";
        AccessibleName = "FastCanvas";
    }

    private void EnsureBitmap()
    {
        int w = Math.Max(1, ClientSize.Width);
        int h = Math.Max(1, ClientSize.Height);
        if (_bmp != null && _bmp.Width == w && _bmp.Height == h) return;
        _g?.Dispose();
        _bmp?.Dispose();
        _bmp = new System.Drawing.Bitmap(w, h);
        _g = System.Drawing.Graphics.FromImage(_bmp);
        _g.Clear(System.Drawing.Color.White);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        EnsureBitmap();
        e.Graphics.DrawImageUnscaled(_bmp!, 0, 0);
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        EnsureBitmap();
        _dragging = true;
        _last = e.Location;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (!_dragging) return;
        EnsureBitmap();
        if (e.Location != _last)
        {
            _g!.DrawLine(Pens.Black, _last, e.Location);
            _last = e.Location;
            Interlocked.Increment(ref _strokes);
            Invalidate();
            Update();
        }
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        base.OnMouseUp(e);
        _dragging = false;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            try { _g?.Dispose(); } catch { }
            try { _bmp?.Dispose(); } catch { }
        }
        base.Dispose(disposing);
    }
}
