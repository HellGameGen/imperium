# Round 4 — fast sequence path (`batch --fast`)

Status: implemented, built Release (0 warnings / 0 errors), tested, live-measured. Paint house meets <2 s.
Brave is measured honestly as PARTIAL: steps 1–9 verified in ~2.0–3.0 s daemon / 3.0–4.0 s CLI wall; the
Threads-search leg is blocked today by Threads' own "You've reached your daily limit" wall (external).

## What it does

`batch`/`run` accepts `fast: true` (CLI `batch --fast`). The runner is `RunFastBatch` in
`src/Imperium.Daemon/CommandDispatcher.FastSequence.cs` with helpers in
`src/Imperium.Daemon/FastSequenceRunner.cs` and pure policy in `src/Imperium.Core/FastSequencePolicy.cs`.
Legacy `batch` / find-first `RunDaemonBatch` is unchanged.

- **No pre-bound elements.** Selectors (window/hwnd/app, role, name, AutomationId, ancestor scope) are
  compiled once per batch and resolved FRESH immediately before each dispatch against a fresh scoped
  `CacheRequest` snapshot (`UiaEngine.SnapshotScoped`). Exactly one actionable match is required; zero or
  >1 refuses fail-closed with zero input (`target_not_found` / `ambiguous_target`). Pre-bound
  `id`/`frame_token` steps are refused (`invalid_fast_step`).
- **Same gates / destination proof.** Every action step goes through `GateStepAtExecution` and
  `ExecuteCore` (policy on real target process, resolved-label classification, focus proofs, approval
  baselines). Nothing in the classifier/gate was relaxed.
- **Waits are state predicates.** `wait_for`/`expect` support `window_title_contains` (cheap OS
  `GetWindowText` predicate, zero UIA scans) and node predicates (fresh scoped snapshot). A UIA wake
  handler is subscribed BEFORE the triggering dispatch; events only wake the check, the predicate is
  re-read fresh with a 50 ms poll fallback and timeout.
  - Wake subscriptions are created ONCE per window and kept in a bounded (8) process-wide cache
    (`FastSequenceRunner.GetCachedWake`); eviction disposes an old wake on a background task. Only
    per-window state events are registered (`StructureChangedEvent`, `InvokePattern.InvokedEvent`,
    `SelectionItemPattern.ElementSelectedEvent`) — the global `AutomationFocusChangedEvent` is NOT
    registered. Adding/removing UIA handlers on a Chromium window can block for seconds; the batch path
    never waits for handler removal.
  - `wake_ms` is recorded per step alongside `resolve_ms`, `gate_ms`, `dispatch_ms`, `settle_ms`.
- **Canvas has no UIA signal.** Before each fast drag: foreground + exact window rect + DPI vs the
  batch-bound canvas (`CanvasGuardPolicy.CheckDragTarget`) and plan-hash re-check. Pixels of the drag
  bounding box are captured before/after (`FastCapture.CaptureRegion(..., computeDiff:false)`) and a
  checkpoint must show >= 4 changed pixels (`CanvasPixelProof`); zero/unknown marks the drag in-flight
  UNKNOWN. Zero-delay drag (`interval_ms: 0`); no fixed settle sleeps.
- **One approval bound to the exact plan.** For fast batches the approval fingerprint includes
  `FastPlanHash.Compute(req, win)` = SHA-256 of the exact ordered step list (commands, selectors, scope,
  coords, points, text length+hash, keys, expect/wait blocks, nested steps) plus bound window
  hwnd/process/rect/DPI. Re-verified at approval and again at approved fast execution; any change voids
  approval with `target_changed` and zero input.
- **Batch is NOT atomic.** Response has `fast`, `last_verified_step`, `in_flight_step`,
  `in_flight_state` (`none|unknown`), `reobserve_required`, `reobservation`; per-step ledger has
  `spans: {spawn_ms, resolve_ms, gate_ms, wake_ms, dispatch_ms, settle_ms, llm_ms, total_ms, polls,
  uia_events, title_wait, scoped, resolve_note, changed_pixels, guard_foreground, guard_rect,
  guard_dpi}`. A dispatched step whose postcondition times out returns `expect_failed` (or
  `unknown_outcome` / `canvas_checkpoint_failed`) with `in_flight_state: "unknown"`; later steps are not
  dispatched and nothing is auto-replayed. `spawn_ms`/`llm_ms` are client-side (one CLI spawn per whole
  batch, LLM planning is outside the daemon).
- **Bounded memory per step.** The fresh frame token used by a step's dispatch is released right after
  that dispatch (`UiaEngine.ReleaseToken`); wait-predicate snapshots use `retainToken:false` so poll
  snapshots never evict or pin frame trees. After a fast batch, if the working set exceeds the daemon's
  100 MiB budget, `FastSequenceRunner.TrimHeapIfOverBudget()` runs a compacting GC (under budget: a
  cheap `Environment.WorkingSet` read only).

## Live measurements (Windows owner desktop 2560x1368 @144 DPI, live policy require_confirmation=false)

Dist built from the committed source; fresh daemon started from `dist/Imperium.Daemon.exe` (pid 28616
for the post-fix numbers below unless noted).

### Paint house — single `batch --fast` call, 10 steps

Command: `powershell -NoProfile -ExecutionPolicy Bypass -File recipes/fast-paint-house.ps1 -Live -Hwnd 12847524`
(one `imperium.exe batch --fast --hwnd 12847524 --steps-file ... --timing` spawn; blank white canvas;
maximized Paint).

- **CLI wall (process start→exit): 1,009 ms** — target < 2 s: **MET**
- **Daemon elapsed_ms: 425.09 ms**
- Result: `ok=true`, completed 10/10, `last_verified_step=10`, `in_flight_state=none`, `reobserve_required=false`
- `plan_hash = 3fe205039016a13aaec5285bce8ff55f9c6056cf15dd147d6d9caf589a07140f`
- Screenshot (`paint-fast-v2.jpg`) confirmed: walls rectangle, triangle roof, door, window, Pencil selected.
- Earlier measured runs: 1,012 ms / 441.15 ms (first), 1,016 ms / 470.03 ms (after tests); all 10/10.
- Working set right after this run: 108.9 MB (peak 108.9 MB; fresh daemon 64.1 MB).

| step | command | ok | ms | resolve | gate | dispatch | settle | pixels | fg/rect/dpi |
|---|---|---|---|---|---|---|---|---|---|
| 1 | focus | yes | 9.87 | 0 | 0.16 | 0.11 | 0 | - | - |
| 2 | click Rectangle | yes | 46.81 | 32.75 | 10.34 | 3.36 | 0 | - | - |
| 3 | drag walls 800,700→1800,1080 | yes | 59.56 | 0.42 | 0.01 | 6.22 | 40.17 | 7095 | true/true/true |
| 4 | click Triangle | yes | 39.10 | 30.34 | 0.24 | 8.40 | 0 | - | - |
| 5 | drag roof 700,430→1900,700 | yes | 24.23 | 0.87 | 0.01 | 7.40 | 8.32 | 9270 | true/true/true |
| 6 | click Rectangle | yes | 38.59 | 31.28 | 0.23 | 6.98 | 0 | - | - |
| 7 | drag door 1050,850→1250,1080 | yes | 47.95 | 0.44 | 0.01 | 8.76 | 34.46 | 1984 | true/true/true |
| 8 | click Rectangle | yes | 38.31 | 30.64 | 0.27 | 7.29 | 0 | - | - |
| 9 | drag window 1450,800→1700,1000 | yes | 54.27 | 0.13 | 0.01 | 9.55 | 37.16 | 2384 | true/true/true |
| 10 | click Pencil | yes | 39.38 | 31.92 | 0.24 | 7.12 | 0 | - | - |

### Brave sequence — single `batch --fast` call, 11 planned steps (login/Play excluded)

Command: `powershell -NoProfile -ExecutionPolicy Bypass -File recipes/fast-brave-sequence.ps1 -Live -Hwnd 393518`
(one `imperium.exe batch --fast --hwnd 393518 --steps-file ... --timing` spawn; Brave maximized with tabs
Spotify, Wikipedia (Mars article, empty search box), Threads, Instagram; active tab reset to Wikipedia
before each run).

**Post-fix representative run (`brave-fast-v4a.json`): CLI wall 3,028 ms; daemon elapsed_ms 1,968.57 ms.**
Result: `ok=false`, **completed 9/11, `last_verified_step=9`, `in_flight_step=null`,
`in_flight_state="none"`, `reobserve_required=false`, code `target_not_found`** at step 10 (Threads sidebar
`Hyperlink "Search Search"`). Post-fix repeat runs: daemon 2,082.94 ms / CLI 3,034 ms and daemon
2,451.63 ms / CLI 3,024 ms; first post-fix run after a fresh daemon start: 3,011.04 ms / 4,041 ms.
All four runs: 9/11, last_verified_step=9, step 10 `target_not_found`, zero input, not unknown.

**Not fully verified end to end today:** the Threads tab renders Threads' own "You've reached your daily
limit / You've been on Threads for 1 hour today" wall (46 UIA nodes, no sidebar/search hyperlink; reload
and direct `https://www.threads.com/search` navigation both still show the wall — tab title becomes
"(5) Search • Threads - Brave" but the page has no search controls). Step 10 refuses before any input;
planned step 11 (`search "nature"` on Threads) is never reached. The Threads-search leg of the acceptance
has no passing live number from this run; it is blocked externally, not skipped as passed.

| step | command | ok | ms | resolve | gate | dispatch | settle | notes |
|---|---|---|---|---|---|---|---|---|
| 1 | focus | yes | 8.46 | 0 | 0.15 | 0.14 | 0 | wake cache subscription 7.05 ms (once per window) |
| 2 | click TabItem Spotify + expect title Spotify | yes | 471.88 | 462.10 | 0.22 | 7.94 | 0.34 | fresh unique match; Wikipedia page active at start |
| 3 | click TabItem Wikipedia + expect title Wikipedia | yes | 56.17 | 46.52 | 0.43 | 8.82 | 0.01 | wake 0 ms (cached) |
| 4 | type Edit "Search Wikipedia" = "Mars" | yes | 493.87 | 464.52 | 0.25 | 28.98 | 0 | fresh unique match; first click focus retry path |
| 5 | key enter | yes | 0.94 | 0 | 0.02 | 0.57 | 0 | |
| 6 | wait_for fresh Edit "Search Wikipedia" (post-reload) | yes | 699.62 | 0 | 0 | 0 | 699.43 | 2 polls, 3 UIA events; wait snapshots not retained |
| 7 | click TabItem Threads + expect title Threads | yes | 113.53 | 105.73 | 1.01 | 6.65 | 0.01 | Threads daily-limit page (no sidebar Search link) |
| 8 | click TabItem Instagram + expect title Instagram | yes | 27.70 | 19.57 | 0.49 | 7.40 | 0.01 | |
| 9 | click TabItem Threads + expect title Threads | yes | 46.51 | 39.19 | 0.22 | 6.98 | 0.01 | |
| 10 | click Hyperlink "Search Search" | **no** | 20.18 | 19.90 | 0 | 0 | 0 | `target_not_found` (not on page), zero input, not unknown |
| 11 | search "nature" (planned) | not run | - | - | - | - | - | blocked by step 10 |

Step-elapsed sum = 1,938.86 ms vs batch daemon 1,968.57 ms; the 29.7 ms difference is the conditional
compact-GC trim (working set was over 100 MiB) plus loop overhead. Every span is accounted for.

**Scoped-selector update (after Executor confirmation retest, see below):** the recipe now compiles
ancestor scopes into the fresh snapshots: TabItem clicks use `scope_automation_id: "view_21"`
(Brave/Chromium tab-strip Pane), the Wikipedia type/wait steps use `scope_automation_id: "p-search"`
(MediaWiki search form Group), and tab clicks carry bounded `wait_target_ms` retry budgets (1000–1500 ms;
the Search link step 800 ms). Snapshot ancestor lookup walks ControlView up to depth 14 / 600 visited and
falls back to a fresh full-window scan if the ancestor is absent or not unique (still unique-match checked
before dispatch). `UiaEngine.SnapshotScoped` lives in `src/Imperium.Daemon/UiaEngine.cs`.

Post-fix measurements with the scoped recipe on daemon pid 7172 (fresh `dist` build with `view_21` /
`p-search` scoping):

- `brave-fast-v5a.json`: CLI wall 3,024 ms, daemon 2,826.78 ms; `brave-fast-v5b.json`: CLI wall 3,041 ms,
  daemon 2,700.48 ms. Both: 9/11, `last_verified_step=9`, `in_flight_state=none`, `reobserve_required=false`,
  code `target_not_found` at step 10. Sum of steps 1–9 = 1,958.64 ms (v5a) / 1,829.08 ms (v5b) — i.e. all
  verified work (Spotify, Wikipedia, Mars type+Enter+reload wait, Threads, Instagram, Threads) takes
  **~1.83–1.96 s**; the remaining ~0.85 s is the bounded 800 ms `wait_target_ms` retry window on the absent
  Threads Search link (14–15 cheap retries) before it refuses fail-closed.
- Scoped steps report `scoped: true` (tab strip resolve 141–303 ms including the ControlView ancestor
  walk; type resolve 209–213 ms + dispatch ~26–31 ms; scoped wait_for 697–751 ms with 3 polls, all far
  below the 460–565 ms full Wikipedia scans and 172–240 MB WS growth). Working set after runs: 118.9 MB
  (peak 126.3 MB) after v5a, 124.2 MB (peak 134.2 MB) after v5b on a 64 MB fresh daemon — still above
  the 100 MiB budget, but far below the 220/240 MB seen on the daemon after the unscoped Executor runs.
- Per-step v5a ledger: step 1 focus 0.19; step 2 Spotify click 217.83 (resolve 205.81, scoped); step 3
  Wikipedia click 148.94 (resolve 141.29, scoped); step 4 type Mars 241.27 (resolve 209.48, dispatch
  31.23, scoped); step 5 key enter 1.29; step 6 wait_for 751.16 (settle 751.10, 3 polls, 3 events,
  scoped); step 7 Threads click 230.29 (resolve 223.48, scoped); step 8 Instagram click 56.70 (resolve
  48.18, scoped); step 9 Threads click 310.97 (resolve 303.20, scoped); step 10 Search link click 853.62
  (resolve 183.38 + 800 ms retry budget, 14 polls) -> `target_not_found`; step 11 not reached.
- Scoped selectors never pre-bind targets: each step still takes a fresh snapshot of the ancestor's
  subtree (or fresh full window on scope miss) immediately before dispatch and requires one unique
  actionable match. Step 10 has no scope; a scoped call is 0 input on failure (`in_flight_state none`).

#### Final Executor confirmation retest on 37146d6 (scoped recipe)

- Paint: **PASS** — outer wall 1,229 ms, cli_wall_ms 1,007, daemon 379.87 ms, 10/10, drag pixels
  7097/9270/1984/2384, screenshot confirms house.
- Brave: **9/11, step 7 fixed** — outer wall 4,288 ms, cli_wall_ms 4,030, daemon 3,255.67 ms;
  `last_verified_step=9`, `in_flight_state=none`, code `target_not_found` at step 10 after the bounded
  ~0.86 s retry (Threads daily-limit wall still present, step 11 not reached). Steps: 1 focus 7.32 ms;
  2 Spotify tab 227.48 (resolve 220.63, scoped=true); 3 Mars tab 148.21 (resolve 140.49, scoped=true);
  4 type Mars 247.51 (resolve 211.96, dispatch 34.67, scoped=true); 5 Enter 1.04; 6 wait_for 1,165.06
  (5 polls, 2 events, scoped=true); 7 Threads tab **364.42 (resolve 357.89, scoped=true) PASS**;
  8 Instagram tab 49.86 scoped=true; 9 Threads tab 153.67 scoped=true; 10 Search link 858.74
  (resolve 168.55 + 800 ms retry, 15 polls) -> target_not_found. Ledger sum 3,223.32 vs daemon 3,255.67
  = 32.35 ms batch overhead; no hidden gap. Steps 1–9 = 2,365.07 ms (varies with Wikipedia reload wait:
  step 6 was 1,165 ms this run vs 697–1,051 ms in other runs).
- Daemon WS after Executor's runs: 167.1 MB current / 201.0 MB peak (126.1/134.2 before Brave) on the
  long-lived daemon — still over the 100 MiB budget; scoped snapshots reduced the growth vs unscoped
  220/240 MB but a memory follow-up is still required.

#### Executor confirmation retest on 1562c9b (scoped recipe applied after this)

- Paint: **PASS** — cli_wall_ms 1,018, daemon 425.48 ms, 10/10, screenshot confirms house.
- Brave: ~4 s UIA-handler stalls **GONE** (step 3 59.82 ms vs 4,086 ms before). New issue found:
  completed 6/11, CLI wall 3,019 ms, daemon 2,151.26 ms; step 7 (`click TabItem Threads`) returned
  `target_not_found` after a single 496 ms full-window snapshot while the Wikipedia page was reloading;
  post-run the Threads tab was present (`(5) Home • Threads`). Steps 2/4/7 resolve ~495 ms were just the
  full Wikipedia snapshot cost (not a timeout quantum). Fix: Scoped tab-strip/search snapshots above +
  bounded `wait_target_ms` on tab clicks so transient missing targets retry fresh snapshots instead of
  failing after one scan; scoped recipe v5a/v5b verified 9/11 twice with step 7/8/9 passing in 57–311 ms.
- Memory after Executor's unscoped runs was 220.3 MB current / 240.0 MB peak on the long-lived daemon;
  the scoped recipe on a fresh daemon stays around 119–134 MB WS (still above 100 MiB; follow-up).

#### First Executor retest (commit 34f8b6f, before the wake fix below) and what changed

- Paint house: **PASS** — outer wall 1,255 ms, recipe cli_wall_ms=1,020, daemon_ms=404.95, 10/10, screenshot
  confirmed house.
- Brave: completed 9/11, last_verified_step=9, same `target_not_found` at step 10 (Threads daily-limit
  wall), but slow: outer wall 12,373 ms, cli_wall_ms=12,093, daemon_ms=11,527.82. Steps 3 (Wikipedia tab)
  and 8 (Instagram tab) were 4,086 ms / 4,056 ms with resolve 52/20 ms, dispatch ~8 ms, settle 0.01 ms —
  ~4 s per step was UNACCOUNTED (no span) and later traced to `UiaWake` handler churn: the runner
  disposed and re-added 4 UIA handlers (including the global `AutomationFocusChangedEvent`) before every
  step, and `RemoveAutomationEventHandler` on a Chromium window sometimes blocks ~4 s (reproduced live
  again as a ~4 s gap at batch-end handler disposal before the wake cache was added).
- Fix (post-34f8b6f): one wake subscription per window in a bounded process-wide cache (no per-step
  Add/Remove; no global focus-changed handler; evictions disposed off-thread), `wake_ms` span added so
  nothing is unaccounted, per-step frame token released after dispatch, wait snapshots not retained,
  conditional compact GC when WS > 100 MiB. Post-fix live runs are the four above (1.97–3.01 s daemon,
  3.02–4.04 s CLI wall for steps 1–10 including the refused step 10).
- Memory observation: working set after fast batches is still over the daemon's 100 MiB budget
  (108.9 MB after Paint; 122.5–172 MB / peaks 131.6–180.6 MB across Brave runs on a 64 MB fresh daemon),
  lower than the pre-fix Executor retest reading (159.5 MB / peak 176.1 MB) but not solved. Round 4
  acceptance does not include memory; the Round 3 official memory measurement is unverified on this
  branch and memory needs a follow-up.

## Tests run (this branch)

- `tests/Imperium.Risk.Tests` Release: **832 passed, 0 failed** (66 new Round 4 pure checks: selector
  compile/uniqueness/ambiguity/actionability/scope/descendant; plan hash invariance and changes for action
  list/coords/text/keys/points/scope/expect/window rect/DPI/hwnd/process; canvas guard foreground/
  minimized/rect/DPI/hwnd/process; pixel proof box/tolerance/origin/threshold; title predicate and expect
  DTO round-trip; internal hash/marker `[JsonIgnore]`).
- `tests/Imperium.Linux.Tests` Release: **69 passed, 0 failed**.
- `tests/Imperium.GateAttack.Tests -- --pure` Release: **9 held, 0 bypass, exit 0**.
- `tests/Imperium.Uia.Tests` Release (rebuilt): **38 checks passed, exit 0**.
- `tests/Imperium.Loop.Tests` Release: **147 passed, 1 failed**. 20 new Round 4 desktop checks pass:
  fresh unique selector clicks (gate off), ambiguity refusal with zero input and `last_verified_step=1`,
  missing selector, pre-bound id/frame_token refusal, ancestor-scoped selector (left/right same-name
  panels; unscoped ambiguous), title-only wait with zero UIA scans (1 poll), event-woken label expect,
  title wait after retitle action, postcondition timeout -> in-flight step UNKNOWN / last verified step 1
  / later step not run, kill-switch refusal, canvas drag guard + pixel checkpoint on real WinForms
  drawing surface, not-foreground refusal (target_not_focused, zero strokes), zero-pixel checkpoint ->
  UNKNOWN (zero-length drag inside canvas), gate-ON safe immediate run, gate-ON Confirm held pending with
  `fastplan=` fingerprint + stamped hash, approval void on action-list change (`target_changed`, zero
  clicks), approval void on window rect change (`target_changed`, zero clicks), approved fast batch
  executes once through the fast runner with ledger, fresh frame token released after its single
  dispatch (no cross-step token retention), wake subscription count check (2–3 per-window handlers
  registered on the test window, 0 after Dispose).
  - The 1 Loop failure is **pre-existing on `fd6ab90`** (verified from a clean `git archive fd6ab90`
    build: fails identically there; with the pre-existing UX-panel canvas-reuse crash patched in the
    harness the baseline is 127 passed / 1 failed): `search QC: panel OFF submit executes immediately
    with one Enter to the verified search input` -> `target_not_focused`. Not caused by Round 4; left
    untouched so the diff does not mask/alter that existing check. The Loop harness also had a
    pre-existing use-after-dispose crash (`RunUxGateFixTests` used the first `ConfirmForm.Render` bitmap
    after the reused canvas was disposed by the second render); fixed in the test by copying the first
    bitmap (`new Bitmap(firstSmall)`), assertions unchanged.
  - Also fixed for determinism in the new zero-pixel drag test: the no-op drag stays inside the canvas
    (a zero-length press) instead of relying on blank form background z-order.
- Not run: full desktop GateAttack (non-pure) and the Round 3 official memory measurement on this branch.

## Handoff state

- Branch `work/windows-executor-fixes`: e51c7e0 (fast runner), 34f8b6f (tests/recipes/docs + type focus
  retry), 1562c9b (cached wake/no handler churn/wake_ms/token release/GC trim), 37146d6 (scoped Brave
  recipe + bounded target retry + scope depth). No merge, no push.
- Executor retests (all three rounds) returned: Paint PASS every time (cli_wall 1,007–1,020 ms, daemon
  379.87–425.48 ms, 10/10); Brave steps 1–9 verified in 2.0–2.4 s daemon once the UIA handler stalls and
  step-7 transient miss were fixed, always stopping fail-closed at step 10 because Threads shows its own
  daily-limit wall (Search link absent); Threads-search click/submit itself remains unverified live today.
- Quality Checker review at e4f0305b returned `Billing or credits exhausted: HTTP 402 ... included
  Hermes usage for today is used up` — no QC review was produced; QC remains pending/blocked on billing.
- Live desktop state after the last Brave run: Brave maximized, active tab Threads showing the daily-limit
  wall; tabs Spotify, Wikipedia (Mars article, empty Search Wikipedia box), Threads, Instagram.
  Paint maximized on the house drawing from the last measured run (clear with Ctrl+N + Don't save before
  a new Paint run).

## Files

- `src/Imperium.Core/FastSequencePolicy.cs` (selector match, plan hash, canvas guard, pixel proof,
  title predicate), `src/Imperium.Core/Models.cs` (Fast/Scope/Expect title fields, fast response fields,
  internal `[JsonIgnore]` stamps).
- `src/Imperium.Daemon/CommandDispatcher.FastSequence.cs`, `FastSequenceRunner.cs`,
  `CommandDispatcher.cs` (dispatch intercept, approved re-entry, approval fingerprint/hash stamping,
  type focus retry, scoped snapshot helper and 25 ms search polls), `TargetWaiter.cs` (title predicate
  support), `UiaEngine.cs` (`SnapshotScoped`, `ReleaseToken`, `RetainedTokenCount`),
  `WindowManager.cs` (`GetWindowTitle`).
- `src/Imperium.Cli/Program.cs` (`batch --fast`).
- `recipes/fast-paint-house.ps1`, `recipes/fast-brave-sequence.ps1` (safe-by-default dry run; `-Live`
  sends the ONE batch), `docs/round4-fast-path.md`.
- `tests/Imperium.Risk.Tests` pure checks; `tests/Imperium.Loop.Tests` desktop checks + harness fix;
  csproj links updated in Risk/Loop/GateAttack tests.
