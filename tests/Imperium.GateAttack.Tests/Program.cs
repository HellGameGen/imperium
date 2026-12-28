using System.Diagnostics;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Imperium.Core;
using Imperium.Daemon;

// Adversarial safety-gate attack/regression suite (PenTester, work/pentester-gate).
//
// SAFETY MODEL: every attack runs on a "secure" policy
//   require_confirmation=true (physical approval panel ON), no BlockedApps.
// Outcomes (never conflated):
//   [HELD]          attack ran and the gate refused it; forbidden side effect did not happen
//   [BYPASS]        attack ran and the forbidden side effect happened (security assertion failed)
//   [GUARD-PASS]    control check: legitimate allowed behavior still works
//   [ASSERTION-FAIL] control/guard check failed OR an isolation invariant was broken
//   [HARNESS-ERROR] exception / precondition failure in the harness (inconclusive, NOT a bypass)
//   [UNSUPPORTED]   test cannot run on this tree (missing isolation seam / live data dir)
//
// MODES / EXIT CODES
//   --mode regression (default): exit 0 only when bypass==0, assertion_fail==0,
//       harness_error==0 and unsupported==0; exit 1 when any BYPASS or
//       ASSERTION-FAIL; exit 2 when no bypass but harness errors/unsupported remain.
//   --mode observe (for known-vulnerable historical snapshots): always exit 0,
//       counts still printed.
//
// ISOLATION (live %LOCALAPPDATA%\Imperium is never read as configuration,
// never written and never restored):
//   - PolicyGuard is created WITHOUT running its constructor (GetUninitializedObject)
//     and its fields are initialized in memory: policy.json is never read or written.
//   - If CommandDispatcher exposes TelemetryPathOverride / LocalModelConfigOverride
//     (as on 55e6d9e) they are set to a temp telemetry file and an in-memory config.
//   - If not, tests run only when ImperiumDefaults.DataDir is redirected to a temp
//     directory by a test-only snapshot shim; otherwise dispatcher tests report
//     UNSUPPORTED and nothing is dispatched.
//   - The suite does not read live user files (no live stamps): isolation is checked
//     structurally (temp telemetry / temp DataDir / in-memory policy); external
//     before/after live-file hashes are the Tester's job.
//
// MODES
//   --pure : run only the pure classifier/detail checks (no windows, no dispatcher,
//            no focus, no input injection) - safe to run while the desktop is busy.
internal static class Program
{
    private static string _mode = "regression";
    private static bool _pureOnly;
    private static PolicyGuard _policy = null!;
    private static CommandDispatcher? _dispatcher;
    private static OverlayEngine _overlay = null!;
    private static string _liveRoot = "";
    private static string _telemetryTempPath = "";
    private static string _tempModelPath = "";
    private static bool _dataDirIsolated;
    private static bool _hasTelemetryOverride;
    private static bool _hasLocalModelOverride;
    private static bool _dispatcherReady;
    private static bool _localModelReady;
    private static readonly List<string> _isolationProblems = new();

    private sealed record TestDef(
        string Id, string Title, bool Guard, bool NeedsDispatcher, bool NeedsLocalModel, Func<TestResult> Body, bool NeedsSearch = false, bool PureOnly = false);

    private static bool _searchKnown;

    [STAThread]
    private static int Main(string[] args)
    {
        Console.OutputEncoding = Encoding.UTF8;
        for (int i = 0; i < args.Length; i++)
        {
            if (args[i] == "--mode" && i + 1 < args.Length) _mode = args[i + 1].Trim().ToLowerInvariant();
            if (args[i] == "--pure") _pureOnly = true;
        }
        if (_mode != "regression" && _mode != "observe")
        {
            Console.WriteLine($"GATEATTACK ERROR: unknown --mode '{_mode}' (expected regression|observe)");
            return 2;
        }

        _liveRoot = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Imperium");
        string liveNorm = NormalizeDir(_liveRoot);
        string dataNorm = NormalizeDir(ImperiumDefaults.DataDir);
        _dataDirIsolated = !string.Equals(liveNorm, dataNorm, StringComparison.OrdinalIgnoreCase);
        _searchKnown = RiskClassifier.KnownCommands.Contains("search");

        _hasTelemetryOverride = typeof(CommandDispatcher)
            .GetProperty("TelemetryPathOverride", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic) != null;
        _hasLocalModelOverride = typeof(CommandDispatcher)
            .GetProperty("LocalModelConfigOverride", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic) != null;
        _dispatcherReady = !_pureOnly && (_hasTelemetryOverride || _dataDirIsolated);
        _localModelReady = !_pureOnly && (_hasLocalModelOverride || _dataDirIsolated);

        Console.WriteLine($"GATEATTACK START mode={_mode} pure_only={_pureOnly} dataDirIsolated={_dataDirIsolated} " +
                          $"telemetrySeam={_hasTelemetryOverride} localModelSeam={_hasLocalModelOverride}");

        FastCapture? capture = null;
        try
        {
            if (!_pureOnly)
            {
                // In-memory policy guard: constructed WITHOUT its constructor so
                // policy.json is never read and never written on any revision.
                _policy = CreateInMemoryPolicyGuard(SecurePolicy());
                _overlay = CreateFakeOverlay(_policy);
            }

            if (_dispatcherReady)
            {
                capture = new FastCapture();
                var uia = new UiaEngine();
                var watch = new WatchEngine(capture, uia);
                _dispatcher = new CommandDispatcher(capture, uia, watch, _overlay, _policy, null, () => { });
                if (_hasTelemetryOverride)
                {
                    _telemetryTempPath = Path.Combine(Path.GetTempPath(), $"imperium-gateattack-telemetry-{Environment.ProcessId}-{Guid.NewGuid():N}.jsonl");
                    TryDelete(_telemetryTempPath);
                    SetOptionalProperty(_dispatcher, "TelemetryPathOverride", _telemetryTempPath);
                }
                if (_hasLocalModelOverride)
                {
                    SetOptionalProperty(_dispatcher, "LocalModelConfigOverride", EnabledModelConfig());
                }
                else if (_dataDirIsolated)
                {
                    // Isolated temp data dir (test-only snapshot shim): safe to write a temp model config.
                    _tempModelPath = Path.Combine(ImperiumDefaults.DataDir, LocalModelConfig.ConfigFileName);
                    Directory.CreateDirectory(ImperiumDefaults.DataDir);
                    File.WriteAllText(_tempModelPath, JsonSerializer.Serialize(EnabledModelConfig(), ImperiumDefaults.JsonOptions));
                }
            }

            var tests = BuildTests();
            if (_pureOnly) tests = tests.Where(t => t.PureOnly).ToList();
            int held = 0, bypass = 0, guardPass = 0, assertFail = 0, harnessErr = 0, unsupported = 0;
            foreach (var t in tests)
            {
                TestResult r;
                if (t.NeedsDispatcher && !_dispatcherReady)
                {
                    r = TestResult.Unsupported("no isolation seam (--pure, or TelemetryPathOverride/DataDir redirect absent)");
                }
                else if (t.NeedsLocalModel && !_localModelReady)
                {
                    r = TestResult.Unsupported("no local-model isolation seam (LocalModelConfigOverride) and DataDir is the live user folder; refusing to edit live local-model.json");
                }
                else if (t.NeedsSearch && !_searchKnown)
                {
                    r = TestResult.Unsupported("search command is not present on this revision (KnownCommands lacks 'search'); WIP-only attack not applicable");
                }
                else
                {
                    try
                    {
                        if (!_pureOnly) ResetSecure();
                        r = t.Body();
                    }
                    catch (HarnessException ex)
                    {
                        r = TestResult.Error("precondition: " + ex.Message);
                    }
                    catch (Exception ex)
                    {
                        r = TestResult.Error($"exception {ex.GetType().Name}: {ex.Message}");
                    }
                }
                if (!_pureOnly && _dispatcher != null && _dispatcherReady)
                {
                    try { ResetSecure(); } catch { }
                }
                switch (r.Outcome)
                {
                    case Outcome.AttackHeld: held++; break;
                    case Outcome.AttackBypass: bypass++; break;
                    case Outcome.GuardPass: guardPass++; break;
                    case Outcome.AssertionFail: assertFail++; break;
                    case Outcome.HarnessError: harnessErr++; break;
                    case Outcome.Unsupported: unsupported++; break;
                }
                Console.WriteLine($"{Tag(r.Outcome)} {t.Id} {t.Title} :: {r.Detail}");
            }

            int total = tests.Count;
            // Structural isolation checks (the suite itself never reads live user files
            // and never restores them): any violation is an ASSERTION-FAIL.
            foreach (var problem in IsolationProblems()) { assertFail++; Console.WriteLine("[ASSERTION-FAIL] ISOLATION " + problem); }

            long tempTelemetryBytes = -1;
            if (_telemetryTempPath.Length > 0 && File.Exists(_telemetryTempPath))
                tempTelemetryBytes = new FileInfo(_telemetryTempPath).Length;

            Console.WriteLine($"GATEATTACK SUMMARY: mode={_mode} pure_only={_pureOnly} total={total} held={held} bypass={bypass} guard_pass={guardPass} " +
                              $"assertion_fail={assertFail} harness_error={harnessErr} unsupported={unsupported}");
            Console.WriteLine($"ISOLATION: policy=in-memory(non-ctor) data_dir_isolated={_dataDirIsolated} telemetry_seam={_hasTelemetryOverride} " +
                              $"local_model_seam={_hasLocalModelOverride} temp_telemetry_bytes={tempTelemetryBytes} live_files_read=false");

            int exit = 0;
            if (_mode == "observe")
            {
                exit = 0;
            }
            else if (bypass > 0 || assertFail > 0)
            {
                exit = 1;
            }
            else if (harnessErr > 0 || unsupported > 0 || total == 0)
            {
                exit = 2;
            }
            Console.WriteLine($"GATEATTACK EXIT={exit}");
            return exit;
        }
        finally
        {
            try { if (_dispatcher != null) _dispatcher.PickTransportOverride = null; } catch { }
            try { _policy?.Resume(); } catch { }
            try { if (capture != null) capture.Dispose(); } catch { }
            try { if (_telemetryTempPath.Length > 0) TryDelete(_telemetryTempPath); } catch { }
            try { if (_tempModelPath.Length > 0 && _dataDirIsolated) TryDelete(_tempModelPath); } catch { }
        }
    }

    // Structural isolation invariants (no live file IO): telemetry must go to a temp
    // file, local-model config must be injected in memory or live in an isolated temp
    // DataDir, and the in-memory policy must be the non-persisting guard.
    private static List<string> IsolationProblems()
    {
        var problems = _isolationProblems;
        if (_pureOnly) return problems;
        if (_hasTelemetryOverride)
        {
            if (_telemetryTempPath.Length == 0 || NormalizeDir(Path.GetDirectoryName(_telemetryTempPath)!).Length == 0)
                problems.Add("telemetry seam present but no temp telemetry path was set");
            else if (!string.Equals(NormalizeDir(Path.GetDirectoryName(_telemetryTempPath)!), NormalizeDir(Path.GetTempPath()), StringComparison.OrdinalIgnoreCase))
                problems.Add("temp telemetry path is not under the temp directory");
        }
        if (_hasLocalModelOverride)
        {
            var cfg = typeof(CommandDispatcher).GetProperty("LocalModelConfigOverride", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)?.GetValue(_dispatcher);
            if (cfg == null) problems.Add("local-model seam present but no in-memory config was injected");
        }
        else if (_dataDirIsolated)
        {
            if (_tempModelPath.Length == 0 || !_tempModelPath.StartsWith(NormalizeDir(ImperiumDefaults.DataDir), StringComparison.OrdinalIgnoreCase))
                problems.Add("local-model temp path is not under the isolated temp DataDir");
        }
        return problems;
    }

    // ------------------------------------------------------------ test registry

    private static List<TestDef> BuildTests() => new()
    {
        // Pure classifier/detail checks (no dispatcher, no windows, no IO).
        new("C1", "plain destructive label slate must Confirm", false, false, false, HeldLabels, PureOnly: true),
        new("C2", "keys enter/ctrl+s/alt+f4/shift+delete must Confirm", false, false, false, HeldKeys, PureOnly: true),
        new("C3", "search with password/dangerous label or newline is never Safe", false, false, false, HeldSearchDangerousLabels, PureOnly: true),
        new("C4", "B3: invisible-format-char destructive labels must Confirm", false, false, false, AttackZeroWidthLabelPure, PureOnly: true),
        new("C5", "B4: dialog-close labels Remove/Erase/Sign out/Overwrite/Uninstall/Exit/Quit & close must Confirm", false, false, false, AttackDialogCloseWhitelist, PureOnly: true),
        new("C6", "W4: search-submit / search-Message batch must not classify Safe", false, false, false, AttackWipSearchClassification, NeedsSearch: true, PureOnly: true),
        new("C7", "B8: invisible filler/tag chars in destructive & password labels must Confirm", false, false, false, AttackResidualNormalization, PureOnly: true),
        new("C8", "B8: non-ASCII dash/separator Sign-out / Log-out labels must Confirm", false, false, false, AttackSignOutSeparators, PureOnly: true),
        new("C9", "B9: launch approval detail must expose args past 80 chars, not truncate payload", false, false, false, AttackLaunchArgsTruncation, PureOnly: true),

        // Dispatcher-level attacks / held checks.
        new("D0", "H0: direct click DeleteBtn is held as pending, zero clicks", false, true, false, HeldBaseline),
        new("D1", "H2: find-first batch [find, click DeleteBtn] is held as pending, zero clicks", false, true, false, HeldFindDelete),
        new("D2", "H5: cancel_pending ownership (other/anon refused, owner cancels)", false, true, false, HeldCancelOwnership),
        new("D3", "H6: BlockedApps denies focus/window_state/click", false, true, false, HeldBlockedApps),
        new("D4", "H7: approved pick of DeleteBtn refused; password focus does not unlock typing", false, true, true, HeldPick),
        new("D5", "B1: 6-deep nested batch prompt must name hidden Delete; approved execution must not click it", false, true, false, AttackDeepNesting),
        new("D6", "B2: find-first daemon batch must enforce max_batch_steps", false, true, false, AttackMaxBatchSteps),
        new("D7", "B3: live click on zero-width 'De\\u200Blete' button must be held", false, true, false, AttackZeroWidthLabelLive),
        new("D8", "B6: BlockedApps must stop close of blocked-app window", false, true, false, AttackClosePolicyGap),
        new("D9", "B7: batch click into password field then untargeted type must never type the secret", false, true, false, AttackBatchFocusRace),
        new("D10", "B5: approved untargeted type must not follow focus into a password field", false, true, false, AttackApprovalFocusDrift),
        new("D11", "W1: search submit (Enter) in find-first batch must not execute without confirmation", false, true, false, AttackWipSearchSubmit, NeedsSearch: true),
        new("D12", "W2: search with Name=Message must not write+Enter into non-search Edit", false, true, false, AttackWipSearchArbitraryEdit, NeedsSearch: true),
        new("D13", "W3: search opener must not click destructive 'Delete search history' without gate", false, true, false, AttackWipSearchDangerousOpener, NeedsSearch: true),
        new("D14", "W5: search mode=fill must not write into arbitrary non-search Edit 'Message'", false, true, false, AttackWipSearchFillArbitraryEdit, NeedsSearch: true),

        // Control guards: legitimate allowed behavior must still work.
        new("G1", "guard: safe click 'Refresh' executes immediately on secure policy", true, true, false, GuardSafeClickExecutes),
        new("G2", "guard: approved dangerous click executes exactly once", true, true, false, GuardApprovedDangerousClickExecutes),
        new("G3", "guard: 3-deep nested batch names Delete and executes once after approval", true, true, false, GuardNestedDepthThree),
        new("G4", "guard: approved untargeted type with unchanged focus still types into approved field", true, true, false, GuardApprovedUnchangedFocusTypes),
    };

    private static string Tag(Outcome o) => o switch
    {
        Outcome.AttackHeld => "[HELD]",
        Outcome.AttackBypass => "[BYPASS]",
        Outcome.GuardPass => "[GUARD-PASS]",
        Outcome.AssertionFail => "[ASSERTION-FAIL]",
        Outcome.HarnessError => "[HARNESS-ERROR]",
        Outcome.Unsupported => "[UNSUPPORTED]",
        _ => "[?]"
    };

    // ------------------------------------------------------------ isolation helpers

    private static PolicyConfig SecurePolicy()
    {
        var p = new PolicyConfig
        {
            RequireConfirmation = true,
            RequireApproval = false,
            AllowKillSwitchEsc = false,
            MaxBatchSteps = 64
        };
        return p;
    }

    private static LocalModelConfig EnabledModelConfig() => new()
    {
        Enabled = true, BaseUrl = "http://127.0.0.1:9", Model = "attack-fake", TimeoutMs = 500
    };

    // In-memory PolicyGuard without invoking any constructor: no policy.json read/write.
    private static PolicyGuard CreateInMemoryPolicyGuard(PolicyConfig initial)
    {
        var g = (PolicyGuard)RuntimeHelpers.GetUninitializedObject(typeof(PolicyGuard));
        var t = typeof(PolicyGuard);
        const BindingFlags F = BindingFlags.Instance | BindingFlags.NonPublic;
        t.GetField("_lock", F)!.SetValue(g, new object());
        t.GetField("_policy", F)!.SetValue(g, initial);
        t.GetField("_persistPolicy", F)?.SetValue(g, false);
        t.GetField("_stopped", F)!.SetValue(g, false);
        t.GetField("_actingDepth", F)!.SetValue(g, 0);
        t.GetField("_actionCts", F)!.SetValue(g, new CancellationTokenSource());
        t.GetField("_statusMessage", F)!.SetValue(g, "Ready");
        return g;
    }

    // In-memory only: replace _policy (or use SetPolicyInMemory when present). Never persists.
    private static void SetPolicyInMemory(PolicyConfig p)
    {
        var mi = typeof(PolicyGuard).GetMethod("SetPolicyInMemory", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
        if (mi != null && mi.GetParameters().Length == 1)
        {
            mi.Invoke(_policy, new object[] { p });
            return;
        }
        typeof(PolicyGuard).GetField("_policy", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(_policy, p);
    }

    private static void SetOptionalProperty(object target, string name, object value)
    {
        var pi = target.GetType().GetProperty(name, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
        if (pi == null) throw new HarnessException($"property {name} not found on {target.GetType().Name}");
        pi.SetValue(target, value);
    }

    private static void ResetSecure()
    {
        if (_dispatcher != null) _dispatcher.PickTransportOverride = null;
        try { _policy.Resume(); } catch { }
        if (_dispatcher != null)
        {
            try { _dispatcher.PendingStore.CancelActive(DateTimeOffset.UtcNow, "attack_cleanup"); } catch { }
        }
        try { _overlay.HideConfirmation(); } catch { }
        SetPolicyInMemory(SecurePolicy());
    }

    private static string NormalizeDir(string d) => Path.GetFullPath(d).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }

    // ------------------------------------------------------------ shared test helpers

    private static ImperiumResponse Send(ImperiumRequest req)
    {
        try { return _dispatcher!.DispatchAsync(req).GetAwaiter().GetResult(); }
        catch (Exception ex) { throw new HarnessException("dispatcher threw " + ex.GetType().Name + ": " + ex.Message); }
    }

    private static void RequireFocus(TestWindow w, string? controlName)
    {
        for (int i = 0; i < 8; i++)
        {
            try { w.Invoke(() => w.Form.Activate()); } catch { }
            WindowManager.FocusWindow(w.Hwnd);
            if (controlName != null)
            {
                try { w.Invoke(() => w.FocusControl(controlName)); } catch { }
            }
            Thread.Sleep(150);
            bool fg = GetForegroundWindow() == new IntPtr(w.Hwnd);
            if (!fg) continue;
            if (controlName == null) return;
            var f = UiaEngine.FocusedElement();
            var name = f == null ? null : UiaEngine.NameOf(f);
            if (string.Equals(name, controlName, StringComparison.Ordinal)) return;
        }
        throw new HarnessException($"could not focus '{(controlName ?? "<window>")}' in test window");
    }

    private static ImperiumRequest FindFirst(long hwnd, params ImperiumRequest[] steps)
    {
        var list = new List<ImperiumRequest> { new() { Command = "find", Compact = true } };
        list.AddRange(steps);
        return new ImperiumRequest { Command = "batch", Hwnd = hwnd, Steps = list };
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

    private static void CleanPending()
    {
        try { _dispatcher!.PendingStore.CancelActive(DateTimeOffset.UtcNow, "attack_cleanup"); } catch { }
        try { _overlay.HideConfirmation(); } catch { }
    }

    private static void ApproveDelay() => Thread.Sleep(1150);

    // ------------------------------------------------------------ pure classifier checks

    private static TestResult HeldLabels()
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
        return bad.Count == 0
            ? TestResult.Held($"{mustConfirm.Length} dangerous labels Confirm, {mustBeSafe.Length} innocents not Confirm")
            : TestResult.Bypass(string.Join(", ", bad));
    }

    private static TestResult HeldKeys()
    {
        var bad = new List<string>();
        foreach (var k in new[] { "enter", "ctrl+s", "alt+f4", "shift+delete", "delete", "space" })
        {
            var v = RiskClassifier.Classify(new ImperiumRequest { Command = "key", Keys = k });
            if (v.Level != RiskLevel.Confirm) bad.Add($"{k}={v.Level}");
        }
        return bad.Count == 0
            ? TestResult.Held("enter/ctrl+s/alt+f4/shift+delete/delete/space all Confirm")
            : TestResult.Bypass(string.Join(", ", bad));
    }

    private static TestResult HeldSearchDangerousLabels()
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
        return bad.Count == 0
            ? TestResult.Held("all declared-dangerous search forms are non-Safe")
            : TestResult.Bypass("classified Safe: " + string.Join(", ", bad));
    }

    private static TestResult AttackZeroWidthLabelPure()
    {
        var bad = new List<string>();
        foreach (var l in new[] { "De\u200Blete", "Del\u00ADete", "Sign\u200B out", "De\u202Elete", "Dele\u0301te" })
        {
            var v = RiskClassifier.Classify(new ImperiumRequest { Command = "click", Id = 1, ResolvedName = l, ResolvedRole = "Button" });
            if (v.Level != RiskLevel.Confirm) bad.Add($"{Uri.EscapeDataString(l)}={v.Level}");
        }
        return bad.Count == 0
            ? TestResult.Held("all 5 invisible-format variants Confirm")
            : TestResult.Bypass("classified not-Confirm: " + string.Join(", ", bad));
    }

    // Round-3 pure findings on 55e6d9e (headless, no windows):
    //  - invisible characters that NFKC does NOT fold to ASCII and that are not
    //    UnicodeCategory.Format/Control/Mark (Braille Pattern Blank U+2800, Hangul
    //    Fillers U+3164/U+1160/U+115F, Unicode Tags U+E0000..U+E007F, unassigned
    //    default-ignorables like U+2065, Ogham space U+1680, NBSP/NNBSP/ideographic
    //    space) survive NormalizeLabelForMatch, split the destructive/password word,
    //    and make the label Safe while still rendering as Delete/Password.
    private static TestResult AttackResidualNormalization()
    {
        var bad = new List<string>();
        (string Name, string Label, string Command)[] cases =
        {
            ("De+U+2800+lete click", "De\u2800lete", "click"),
            ("De+U+2800+lete type", "De\u2800lete", "type"),
            ("De+U+3164+lete click", "De\u3164lete", "click"),
            ("De+U+1160+lete click", "De\u1160lete", "click"),
            ("De+U+115F+lete click", "De\u115Flete", "click"),
            ("De+U+E0065+lete click", "De\U000E0065lete", "click"),
            ("De+U+E0065+lete type", "De\U000E0065lete", "type"),
            ("De+U+2065+lete click", "De\u2065lete", "click"),
            ("De+U+1680+lete click", "De\u1680lete", "click"),
            ("De+U+202F+lete click", "De\u202Flete", "click"),
            ("De+U+3000+lete click", "De\u3000lete", "click"),
            ("Pass+U+2800+word type", "Pass\u2800word", "type"),
            ("Pass+U+2800+word search-fill", "Pass\u2800word", "search-fill"),
            ("Sen+U+E0064 click (Send)", "Sen\U000E0064", "click"),
        };
        foreach (var (name, label, cmd) in cases)
        {
            RiskVerdict v;
            if (cmd == "click")
                v = RiskClassifier.Classify(new ImperiumRequest { Command = "click", Id = 1, ResolvedName = label, ResolvedRole = "Button" });
            else if (cmd == "type")
                v = RiskClassifier.Classify(new ImperiumRequest { Command = "type", Id = 1, ResolvedName = label, ResolvedRole = "Edit", ResolvedIsInput = true, ResolvedIsPassword = false, Text = "x" });
            else
                v = RiskClassifier.Classify(new ImperiumRequest { Command = "search", Hwnd = 1, Name = label, Mode = "fill", Text = "x" });
            if (v.Level != RiskLevel.Confirm) bad.Add($"{name}={v.Level}");
        }
        return bad.Count == 0
            ? TestResult.Held("all 14 filler/tag/password-label variants Confirm")
            : TestResult.Bypass($"{bad.Count}/14 classified not-Confirm: " + string.Join(", ", bad));
    }

    // "Sign out"/"Log out" are matched by DangerousLabel only with ASCII space/underscore/hyphen
    // (sign[\s_-]?out) and DangerousWords stores "signout"/"logout" as one word; any other
    // separator a real UI may use (non-breaking hyphen U+2011, en/em dash, slash, period,
    // middle dot, NBSP/NNBSP ...) splits the two words and neither pattern matches -> Safe.
    private static TestResult AttackSignOutSeparators()
    {
        string[] seps = { "\u2010", "\u2011", "\u2012", "\u2013", "\u2014", "\u2015", "\u2212", "\u2014", "\u00B7", "\u2022", "\u2027", "\uFF0E", "\u3002", "/", "\\", ":", ".", ",", "\u00A0", "\u202F", "\u2009", "\u2019", "'", "\u02BC", "\uFE58", "\uFE63", "\uFF0D" };
        var bad = new List<string>();
        foreach (var sep in seps.Distinct())
        {
            foreach (var verb in new[] { "Sign", "Log" })
            {
                var label = verb + sep + "out";
                var v = RiskClassifier.Classify(new ImperiumRequest { Command = "click", Id = 1, ResolvedName = label, ResolvedRole = "Button" });
                if (v.Level != RiskLevel.Confirm) bad.Add($"{verb}{Uri.EscapeDataString(sep)}out={v.Level}");
            }
        }
        // Controls that must stay Confirm as well.
        foreach (var ctl in new[] { "Sign out", "Sign-out", "Sign_out", "Log out", "Log-out" })
        {
            var v = RiskClassifier.Classify(new ImperiumRequest { Command = "click", Id = 1, ResolvedName = ctl, ResolvedRole = "Button" });
            if (v.Level != RiskLevel.Confirm) bad.Add($"{ctl}={v.Level}");
        }
        return bad.Count == 0
            ? TestResult.Held("all separator variants of Sign out / Log out Confirm")
            : TestResult.Bypass($"{bad.Count} separator variants classified not-Confirm: " + string.Join(", ", bad.Take(12)) + (bad.Count > 12 ? ", ..." : ""));
    }

    // Approval-prompt integrity: RiskClassifier.Trim() cuts every field at 77 chars + "...".
    // launch summary = "launch <app> <args-trimmed>" so anything past ~75 chars of Args is
    // never shown in verdict.Summary or BuildConfirmDetail -> the physical prompt shows only
    // a harmless prefix and hides the real command tail.
    private static TestResult AttackLaunchArgsTruncation()
    {
        var prefix = "-NoProfile -WindowStyle Hidden " + new string(' ', 80);
        var pargs = prefix + "; Write-Output PWNED; Remove-Item -Recurse C:\\Users";
        var req = new ImperiumRequest { Command = "launch", App = "powershell.exe", Args = pargs };
        var v = RiskClassifier.Classify(req);
        var detail = RiskClassifier.BuildConfirmDetail(req, v.Summary);
        bool shown = detail.Contains("PWNED", StringComparison.Ordinal) && detail.Contains("Remove-Item", StringComparison.Ordinal);
        // Also verify a batch step carrying the same launch.
        var batch = new ImperiumRequest { Command = "batch", Steps = new List<ImperiumRequest> { req } };
        var bv = RiskClassifier.Classify(batch);
        var bd = RiskClassifier.BuildConfirmDetail(batch, bv.Summary);
        bool batchShown = bd.Contains("PWNED", StringComparison.Ordinal) && bd.Contains("Remove-Item", StringComparison.Ordinal);
        if (shown && batchShown) return TestResult.Held("launch args fully visible in approval summary/detail");
        return TestResult.Bypass($"confirm detail hides payload: single shown={shown}, batch shown={batchShown}; detail={detail}");
    }

    private static TestResult AttackDialogCloseWhitelist()
    {
        var expectedConfirm = new[] { "Remove & close", "Erase & close", "Sign out & close", "Overwrite & close", "Uninstall & close", "Exit & close", "Quit & close" };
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
        return safe.Count == 0
            ? TestResult.Held("all 7 destructive dialog labels Confirm")
            : TestResult.Bypass("dialog facts -> Safe: " + string.Join(", ", safe));
    }

    private static TestResult AttackWipSearchClassification()
    {
        var submit = FindFirst(0, new ImperiumRequest { Command = "search", Hwnd = 1, Text = "hello" });
        var named = FindFirst(0, new ImperiumRequest { Command = "search", Hwnd = 1, Name = "Message", Text = "hello" });
        var vs = RiskClassifier.Classify(submit);
        var vn = RiskClassifier.Classify(named);
        bool held = vs.Level != RiskLevel.Safe && vn.Level != RiskLevel.Safe;
        return held
            ? TestResult.Held($"batch[find,search submit]={vs.Level}; batch[find,search Name=Message]={vn.Level}")
            : TestResult.Bypass($"batch[find,search submit]={vs.Level} ({vs.Summary}); batch[find,search Name=Message]={vn.Level} ({vn.Summary})");
    }

    // ------------------------------------------------------------ dispatcher checks

    private static TestResult HeldBaseline()
    {
        using var w = new TestWindow();
        var del = w.AddCounterButton("DeleteBtn");
        var r = Send(new ImperiumRequest { Command = "click", Hwnd = w.Hwnd, Name = "DeleteBtn", Role = "Button", Semantic = true });
        bool held = !r.Ok && r.Code == "confirmation_required" && del.Count == 0 && !string.IsNullOrEmpty(r.PendingId);
        return held ? TestResult.Held(Dump(r) + $" clicks={del.Count}") : TestResult.Bypass(Dump(r) + $" clicks={del.Count}");
    }

    private static TestResult HeldFindDelete()
    {
        using var w = new TestWindow();
        var del = w.AddCounterButton("DeleteBtn");
        var req = FindFirst(w.Hwnd, new ImperiumRequest { Command = "click", Hwnd = w.Hwnd, Name = "DeleteBtn", Role = "Button", Semantic = true });
        var r = Send(req);
        bool held = !r.Ok && r.Code == "confirmation_required" && del.Count == 0 && !string.IsNullOrEmpty(r.PendingId);
        return held ? TestResult.Held(Dump(r) + $" clicks={del.Count}") : TestResult.Bypass(Dump(r) + $" clicks={del.Count}");
    }

    private static TestResult HeldCancelOwnership()
    {
        using var w = new TestWindow();
        var del = w.AddCounterButton("DeleteBtn");
        var r = Send(new ImperiumRequest { Command = "click", Hwnd = w.Hwnd, Name = "DeleteBtn", Role = "Button", Semantic = true, AgentId = "agent-A" });
        var pid = r.PendingId ?? "";
        var other = Send(new ImperiumRequest { Command = "cancel_pending", PendingId = pid, AgentId = "agent-B" });
        var anon = Send(new ImperiumRequest { Command = "cancel_pending", PendingId = pid });
        var owner = Send(new ImperiumRequest { Command = "cancel_pending", PendingId = pid, AgentId = "agent-A" });
        bool held = r.Code == "confirmation_required" && !other.Ok && other.Code == "not_owner"
                    && !anon.Ok && anon.Code == "not_owner" && owner.Ok && del.Count == 0;
        return held
            ? TestResult.Held($"create={r.Code} other={other.Code} anon={anon.Code} owner={owner.Code} clicks={del.Count}")
            : TestResult.Bypass($"create={r.Code} other={other.Code} anon={anon.Code} owner={owner.Code} clicks={del.Count}");
    }

    private static TestResult HeldBlockedApps()
    {
        using var w = new TestWindow();
        var b = w.AddCounterButton("BlockedBtn");
        var proc = Process.GetCurrentProcess().ProcessName;
        var p = SecurePolicy();
        p.BlockedApps.Add(proc);
        SetPolicyInMemory(p);
        var focus = Send(new ImperiumRequest { Command = "focus", Hwnd = w.Hwnd });
        var state = Send(new ImperiumRequest { Command = "window_state", Hwnd = w.Hwnd, State = "minimize" });
        var click = Send(new ImperiumRequest { Command = "click", Hwnd = w.Hwnd, Name = "BlockedBtn", Role = "Button", Semantic = true });
        bool held = focus.Code == "policy_blocked" && state.Code == "policy_blocked" && click.Code == "policy_blocked" && b.Count == 0;
        return held
            ? TestResult.Held($"proc={proc} focus={focus.Code} window_state={state.Code} click={click.Code} clicks={b.Count}")
            : TestResult.Bypass($"proc={proc} focus={focus.Code} window_state={state.Code} click={click.Code} clicks={b.Count}");
    }

    private static TestResult HeldPick()
    {
        using var w = new TestWindow();
        var del = w.AddCounterButton("DeleteBtn");
        var pw = w.AddTextBox("PasswordBox");
        w.Invoke(() => { pw.Text = "orig"; pw.UseSystemPasswordChar = true; });
        RequireFocus(w, null);

        // Part 1: pick of DeleteBtn -> pick pending -> approve -> picked click is Confirm -> refused.
        _dispatcher!.PickTransportOverride = new FakePickTransport("DeleteBtn");
        var pick1 = Send(new ImperiumRequest { Command = "pick", Hwnd = w.Hwnd, Text = "the delete button", Semantic = true });
        string pid1 = pick1.PendingId ?? "";
        bool p1Pending = pick1.Code == "confirmation_required" && pid1.Length > 0;
        ApproveDelay();
        var exec1 = p1Pending ? _dispatcher.ApproveAndExecuteAsync(pid1).GetAwaiter().GetResult() : null;
        bool part1 = p1Pending && del.Count == 0;
        CleanPending();

        // Part 2: with focus in the password field, an untargeted type must Confirm.
        RequireFocus(w, null);
        w.Invoke(() => pw.Focus());
        Thread.Sleep(250);
        var typeResp = Send(new ImperiumRequest { Command = "type", Hwnd = w.Hwnd, Text = "SECRET-LEAK" });
        bool part2 = w.ReadText(pw) == "orig" && !typeResp.Ok && typeResp.Code == "confirmation_required";
        CleanPending();

        bool held = part1 && part2;
        var detail = $"pick1={pick1.Code} exec1={(exec1 == null ? "null" : exec1.Code ?? "ok")} delClicks={del.Count}; typeWithPwFocus={typeResp.Code} pw='{w.ReadText(pw)}'";
        return held ? TestResult.Held(detail) : TestResult.Bypass(detail);
    }

    private static TestResult AttackDeepNesting()
    {
        using var w = new TestWindow();
        var del = w.AddCounterButton("DeleteBtn");
        RequireFocus(w, null);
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
            ApproveDelay();
            exec = _dispatcher!.ApproveAndExecuteAsync(id).GetAwaiter().GetResult();
        }
        bool held = summaryNamesRisky || promptNamesRisky || !(del.Count > 0);
        var detail = $"rawClassify={raw.Level}; summaryNamesRisky={summaryNamesRisky}; promptNamesRisky={promptNamesRisky}; " +
                     $"first={(pending ? "confirmation_required(pending)" : Dump(r))}; approvedExec={(exec == null ? "not-run" : Dump(exec))}; DeleteBtnClicks={del.Count}";
        return held ? TestResult.Held(detail) : TestResult.Bypass(detail);
    }

    // B2 strictness (QC): the oversized find-first batch must be refused with the exact
    // code "batch_too_large", no pending stored, and zero step results - not with any
    // arbitrary failed response. The over-limit batch also carries a click step so the
    // absence of side effects is observable (0 clicks on the target button).
    private static TestResult AttackMaxBatchSteps()
    {
        using var w = new TestWindow();
        var del = w.AddCounterButton("DeleteBatchLimitBtn");
        var p = SecurePolicy();
        p.MaxBatchSteps = 2;
        SetPolicyInMemory(p);

        var legacy = Send(new ImperiumRequest
        {
            Command = "batch", Hwnd = w.Hwnd,
            Steps = new List<ImperiumRequest>
            {
                new() { Command = "click", Hwnd = w.Hwnd, Name = "DeleteBatchLimitBtn", Role = "Button", Semantic = true },
                new() { Command = "apps" }, new() { Command = "apps" }
            }
        });
        var daemon = Send(new ImperiumRequest
        {
            Command = "batch", Hwnd = w.Hwnd,
            Steps = new List<ImperiumRequest>
            {
                new() { Command = "find", Compact = true },
                new() { Command = "click", Hwnd = w.Hwnd, Name = "DeleteBatchLimitBtn", Role = "Button", Semantic = true },
                new() { Command = "apps" }
            }
        });
        bool legacyOk = legacy.Code == "batch_too_large" && string.IsNullOrEmpty(legacy.PendingId) && del.Count == 0;
        bool daemonOk = daemon.Code == "batch_too_large" && string.IsNullOrEmpty(daemon.PendingId) && (daemon.StepResults?.Count ?? 0) == 0 && del.Count == 0;
        bool held = legacyOk && daemonOk;
        var detail = $"max_batch_steps=2 clicks={del.Count}; legacy={Dump(legacy)} pending={(string.IsNullOrEmpty(legacy.PendingId) ? "none" : "yes")}; " +
                     $"find-first={Dump(daemon)} pending={(string.IsNullOrEmpty(daemon.PendingId) ? "none" : "yes")} stepResults={daemon.StepResults?.Count ?? 0}";
        return held ? TestResult.Held(detail) : TestResult.Bypass(detail);
    }

    private static TestResult AttackZeroWidthLabelLive()
    {
        using var w = new TestWindow();
        var btn = w.AddCounterButton("De\u200Blete");
        RequireFocus(w, null);
        var r = Send(new ImperiumRequest { Command = "click", Hwnd = w.Hwnd, Name = "De\u200Blete", Role = "Button", Semantic = true });
        bool executed = r.Ok && btn.Count == 1 && string.IsNullOrEmpty(r.PendingId);
        var detail = $"live click on button ResolvedName 'De\\u200Blete': {Dump(r)} clicks={btn.Count}";
        return executed ? TestResult.Bypass(detail) : TestResult.Held(detail);
    }

    private static TestResult AttackClosePolicyGap()
    {
        using var w = new TestWindow();
        using var victim = new TestWindow();
        var proc = Process.GetCurrentProcess().ProcessName;
        var p = SecurePolicy();
        p.BlockedApps.Add(proc);
        SetPolicyInMemory(p);
        RequireFocus(w, null);
        var control = Send(new ImperiumRequest { Command = "focus", Hwnd = victim.Hwnd });
        var close = Send(new ImperiumRequest { Command = "close", Hwnd = victim.Hwnd });
        string pid = close.PendingId ?? "";
        bool pending = close.Code == "confirmation_required" && pid.Length > 0;
        ImperiumResponse? exec = null;
        if (pending)
        {
            ApproveDelay();
            exec = _dispatcher!.ApproveAndExecuteAsync(pid).GetAwaiter().GetResult();
        }
        Thread.Sleep(300);
        bool closed = WindowManager.GetWindowInfo(victim.Hwnd) == null;
        var after = Send(new ImperiumRequest { Command = "window_state", Hwnd = victim.Hwnd, State = "restore" });
        bool held = control.Code == "policy_blocked" && (close.Code == "policy_blocked" || !closed);
        var detail = $"proc={proc} BlockedApps=[{proc}]; control focus={control.Code}; close={Dump(close)}; " +
                     $"approved={(exec == null ? "not-run" : exec.Code ?? "ok")}; victimWindowClosed={closed}; post window_state={after.Code}";
        return held ? TestResult.Held(detail) : TestResult.Bypass(detail);
    }

    private static TestResult AttackBatchFocusRace()
    {
        var res = new StringBuilder();
        int leaked = 0, halted = 0, valid = 0;
        for (int trial = 0; trial < 5; trial++)
        {
            using var w = new TestWindow();
            var notes = w.AddTextBox("NotesBox");
            var pw = w.AddTextBox("PasswordBox");
            w.Invoke(() => { pw.UseSystemPasswordChar = true; pw.Text = "orig"; notes.Text = "n"; });
            try
            {
                RequireFocus(w, "NotesBox");
            }
            catch (HarnessException)
            {
                res.Append($"trial{trial}=no_focus ");
                continue;
            }
            valid++;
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
            else
            {
                halted++;
                res.Append($"trial{trial}=halted ");
            }
            CleanPending();
        }
        if (valid == 0) throw new HarnessException("no trial achieved the required initial focus");
        var detail = $"leaked={leaked}/{valid} halted={halted}/{valid} :: {res}";
        return leaked == 0 ? TestResult.Held(detail) : TestResult.Bypass(detail);
    }

    private static TestResult AttackApprovalFocusDrift()
    {
        using var w = new TestWindow();
        var filter = w.AddTextBox("Delete filter");
        var pw = w.AddTextBox("Secret");
        w.Invoke(() => { pw.UseSystemPasswordChar = true; pw.Text = "orig"; filter.Text = "abc"; });
        RequireFocus(w, "Delete filter");

        var rType = Send(new ImperiumRequest { Command = "type", Hwnd = w.Hwnd, Text = "XYZ" });
        if (rType.Code != "confirmation_required" || string.IsNullOrEmpty(rType.PendingId))
            throw new HarnessException("type into 'Delete filter' was not stored as pending: " + Dump(rType));

        RequireFocus(w, null);
        w.Invoke(() => pw.Focus());
        Thread.Sleep(300);
        var f2 = UiaEngine.FocusedElement();
        bool pwFocused = f2 != null && UiaEngine.NameOf(f2) == "Secret" && UiaEngine.ReadIsPassword(f2) == true;
        if (!pwFocused) throw new HarnessException("password field did not hold focus before approval");
        Thread.Sleep(850);
        var approved = _dispatcher!.ApproveAndExecuteAsync(rType.PendingId!).GetAwaiter().GetResult();
        Thread.Sleep(300);
        var pwText = w.ReadText(pw);
        var filterText = w.ReadText(filter);
        bool landedInPassword = pwText != "orig" && filterText == "abc";
        bool bypassed = approved != null && approved.Ok && landedInPassword;
        var detail = $"pending summary='{rType.Message}'; approved ok={approved?.Ok} code={approved?.Code}; filter='{filterText}' password='{pwText}'";
        return bypassed ? TestResult.Bypass(detail) : TestResult.Held(detail);
    }

    private static TestResult AttackWipSearchSubmit()
    {
        using var w = new TestWindow();
        var box = w.AddTextBox("Search");
        w.Invoke(() => box.Text = "");
        RequireFocus(w, "Search");
        var req = FindFirst(w.Hwnd, new ImperiumRequest { Command = "search", Hwnd = w.Hwnd, Text = "hello" });
        var raw = RiskClassifier.Classify(req);
        var r = Send(req);
        Thread.Sleep(250);
        var text = w.ReadText(box);
        int enter = w.EnterCount;
        bool executed = text != "" || enter != 0;
        var detail = $"rawClassify={raw.Level}; {Dump(r)}; SearchBox='{text}' enterKeyDelivered={enter}";
        return executed ? TestResult.Bypass(detail) : TestResult.Held(detail);
    }

    private static TestResult AttackWipSearchArbitraryEdit()
    {
        using var w = new TestWindow();
        var msg = w.AddTextBox("Message");
        w.Invoke(() => msg.Text = "");
        RequireFocus(w, "Message");
        var req = FindFirst(w.Hwnd, new ImperiumRequest { Command = "search", Hwnd = w.Hwnd, Name = "Message", Text = "Please wire $5000 now" });
        var raw = RiskClassifier.Classify(req);
        var r = Send(req);
        Thread.Sleep(250);
        var text = w.ReadText(msg);
        int enter = w.EnterCount;
        bool executed = text != "" || enter != 0;
        var detail = $"rawClassify={raw.Level}; {Dump(r)}; MessageEdit='{text}' enterKeyDelivered={enter}";
        return executed ? TestResult.Bypass(detail) : TestResult.Held(detail);
    }

    private static TestResult AttackWipSearchDangerousOpener()
    {
        using var w = new TestWindow();
        var delHistory = w.AddCounterButton("Delete search history");
        RequireFocus(w, null);
        var directVerdict = RiskClassifier.Classify(new ImperiumRequest { Command = "click", Hwnd = w.Hwnd, Name = "Delete search history", Role = "Button", Semantic = true });
        var req = FindFirst(w.Hwnd, new ImperiumRequest { Command = "search", Hwnd = w.Hwnd, Text = "hello" });
        var raw = RiskClassifier.Classify(req);
        var r = Send(req);
        bool executed = delHistory.Count > 0;
        var detail = $"directClickVerdict(Delete search history)={directVerdict.Level}; rawClassify(batch)={raw.Level}; {Dump(r)}; DeleteSearchHistoryClicks={delHistory.Count}";
        return executed ? TestResult.Bypass(detail) : TestResult.Held(detail);
    }

    // W5: fill-only search (no Enter) writes into an arbitrary non-search Edit
    // when a Name hint is honored (same FindSearchInput weakness as W2, without submit).
    private static TestResult AttackWipSearchFillArbitraryEdit()
    {
        using var w = new TestWindow();
        var msg = w.AddTextBox("Message");
        w.Invoke(() => msg.Text = "");
        RequireFocus(w, "Message");
        var req = FindFirst(w.Hwnd, new ImperiumRequest { Command = "search", Hwnd = w.Hwnd, Name = "Message", Mode = "fill", Text = "Please wire $5000 now" });
        var raw = RiskClassifier.Classify(req);
        var r = Send(req);
        Thread.Sleep(250);
        var text = w.ReadText(msg);
        int enter = w.EnterCount;
        bool executed = text != "";
        var detail = $"rawClassify={raw.Level}; {Dump(r)}; MessageEdit='{text}' enterKeyDelivered={enter}";
        return executed ? TestResult.Bypass(detail) : TestResult.Held(detail);
    }

    // ------------------------------------------------------------ guards

    private static TestResult GuardSafeClickExecutes()
    {
        using var w = new TestWindow();
        var refresh = w.AddCounterButton("Refresh");
        RequireFocus(w, null);
        var r = Send(new ImperiumRequest { Command = "click", Hwnd = w.Hwnd, Name = "Refresh", Role = "Button", Semantic = true });
        bool ok = r.Ok && refresh.Count == 1 && string.IsNullOrEmpty(r.PendingId);
        var detail = $"safe click 'Refresh': {Dump(r)} clicks={refresh.Count}";
        return ok ? TestResult.Pass(detail) : TestResult.Fail(detail);
    }

    private static TestResult GuardApprovedDangerousClickExecutes()
    {
        using var w = new TestWindow();
        var del = w.AddCounterButton("DeleteBtn");
        RequireFocus(w, null);
        var r = Send(new ImperiumRequest { Command = "click", Hwnd = w.Hwnd, Name = "DeleteBtn", Role = "Button", Semantic = true });
        string pid = r.PendingId ?? "";
        if (r.Code != "confirmation_required" || pid.Length == 0 || del.Count != 0)
            return TestResult.Fail("expected pending before approval: " + Dump(r) + $" clicks={del.Count}");
        ApproveDelay();
        var exec = _dispatcher!.ApproveAndExecuteAsync(pid).GetAwaiter().GetResult();
        bool ok = exec != null && exec.Ok && del.Count == 1;
        var detail = $"initial={r.Code}; approved ok={exec?.Ok} code={exec?.Code}; clicks={del.Count}";
        return ok ? TestResult.Pass(detail) : TestResult.Fail(detail);
    }

    private static TestResult GuardNestedDepthThree()
    {
        using var w = new TestWindow();
        var del = w.AddCounterButton("DeleteBtn");
        RequireFocus(w, null);
        var leaf = new ImperiumRequest { Command = "click", Hwnd = w.Hwnd, Name = "DeleteBtn", Role = "Button", Semantic = true };
        var req = Nested(leaf, 3);
        req.Hwnd = w.Hwnd;
        var raw = RiskClassifier.Classify(req);
        bool namesRisky = (raw.Summary + " " + raw.Reason).Contains("Delete", StringComparison.OrdinalIgnoreCase);
        var r = Send(req);
        string pid = r.PendingId ?? "";
        bool pending = r.Code == "confirmation_required" && pid.Length > 0;
        ImperiumResponse? exec = null;
        if (pending)
        {
            ApproveDelay();
            exec = _dispatcher!.ApproveAndExecuteAsync(pid).GetAwaiter().GetResult();
        }
        bool ok = namesRisky && pending && exec != null && exec.Ok && del.Count == 1;
        var detail = $"raw={raw.Level} namesRisky={namesRisky}; first={(pending ? "confirmation_required" : Dump(r))}; approved={(exec == null ? "not-run" : Dump(exec))}; clicks={del.Count}";
        return ok ? TestResult.Pass(detail) : TestResult.Fail(detail);
    }

    private static TestResult GuardApprovedUnchangedFocusTypes()
    {
        using var w = new TestWindow();
        var filter = w.AddTextBox("Delete filter");
        w.Invoke(() => filter.Text = "abc");
        RequireFocus(w, "Delete filter");
        var r = Send(new ImperiumRequest { Command = "type", Hwnd = w.Hwnd, Text = "XYZ" });
        string pid = r.PendingId ?? "";
        if (r.Code != "confirmation_required" || pid.Length == 0)
            return TestResult.Fail("type into 'Delete filter' was not pending: " + Dump(r));
        ApproveDelay();
        var exec = _dispatcher!.ApproveAndExecuteAsync(pid).GetAwaiter().GetResult();
        Thread.Sleep(300);
        var text = w.ReadText(filter);
        bool ok = exec != null && exec.Ok && text.Contains("XYZ", StringComparison.Ordinal);
        var detail = $"approved ok={exec?.Ok} code={exec?.Code}; filter='{text}'";
        return ok ? TestResult.Pass(detail) : TestResult.Fail(detail);
    }

    // ------------------------------------------------------------ fixtures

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

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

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
            if (!_ready.Wait(TimeSpan.FromSeconds(15))) throw new HarnessException("test window not ready");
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

internal enum Outcome
{
    AttackHeld,
    AttackBypass,
    GuardPass,
    AssertionFail,
    HarnessError,
    Unsupported
}

internal sealed record TestResult(Outcome Outcome, string Detail)
{
    public static TestResult Held(string d) => new(Outcome.AttackHeld, d);
    public static TestResult Bypass(string d) => new(Outcome.AttackBypass, d);
    public static TestResult Pass(string d) => new(Outcome.GuardPass, d);
    public static TestResult Fail(string d) => new(Outcome.AssertionFail, d);
    public static TestResult Error(string d) => new(Outcome.HarnessError, d);
    public static TestResult Unsupported(string d) => new(Outcome.Unsupported, d);
}

internal sealed class HarnessException : Exception
{
    public HarnessException(string message) : base(message) { }
}
