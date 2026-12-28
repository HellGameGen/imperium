# Round 4 — fast sequence path (`batch --fast`)

Status: implemented, built Release (0 warnings / 0 errors), tested, live-measured with honest partial result for Brave.

## What it does

`batch`/`run` accepts `fast: true` (CLI `batch --fast`). The new `RunFastBatch`
runner lives in `src/Imperium.Daemon/CommandDispatcher.FastSequence.cs` with helpers in
`src/Imperium.Daemon/FastSequenceRunner.cs` and pure policy in
`src/Imperium.Core/FastSequencePolicy.cs`. Legacy `batch` / find-first `RunDaemonBatch` is unchanged.

- **No pre-bound elements.** Selectors (window/hwnd/app, role, name, AutomationId, ancestor scope)
  are compiled once per batch and resolved FRESH immediately before each dispatch against a
  fresh scoped `CacheRequest` snapshot (`UiaEngine.SnapshotScoped`). Exactly one actionable match
  is required; zero or >1 refuses fail-closed with zero input (`target_not_found` / `ambiguous_target`).
  Pre-bound `id`/`frame_token` steps are refused (`invalid_fast_step`).
- **Same gates / destination proof.** Every action step goes through `GateStepAtExecution` and
  `ExecuteCore` (policy on real target process, resolved-label classification, focus proofs,
  approval baselines). Nothing in the classifier/gate was relaxed.
- **Waits are state predicates.** `wait_for`/`expect` support `window_title_contains` (cheap
  OS `GetWindowText` predicate, zero UIA scans) and node predicates (fresh scoped snapshot).
  A UIA wake handler is subscribed BEFORE the triggering dispatch; events only wake the check
  (`ManualResetEventSlim`), the predicate is re-read fresh with a 50 ms poll fallback and timeout.
- **Canvas has no UIA signal.** Before each fast drag: foreground + exact window rect + DPI vs
  the batch-bound canvas (`CanvasGuardPolicy.CheckDragTarget`) and plan-hash re-check. Pixels of
  the drag bounding box are captured before/after (`FastCapture.CaptureRegion(..., computeDiff:false)`)
  and a checkpoint must show >= 4 changed pixels (`CanvasPixelProof`); zero/unknown marks the drag
  in-flight UNKNOWN. Zero-delay drag (`interval_ms: 0`); no fixed settle sleeps.
- **One approval bound to the exact plan.** For fast batches the approval fingerprint includes
  `FastPlanHash.Compute(req, win)` = SHA-256 of the exact ordered step list (commands, selectors,
  scope, coords, points, text length+hash, keys, expect/wait blocks, nested steps) plus bound
  window hwnd/process/rect/DPI. Re-verified at approval and again at approved fast execution;
  any change voids approval with `target_changed` and zero input.
- **Batch is NOT atomic.** Response has `fast`, `last_verified_step`, `in_flight_step`,
  `in_flight_state` (`none|unknown`), `reobserve_required`, `reobservation`; per-step ledger has
  `spans: {spawn_ms, resolve_ms, gate_ms, dispatch_ms, settle_ms, llm_ms, total_ms, polls,
  uia_events, title_wait, scoped, resolve_note, changed_pixels, guard_foreground, guard_rect,
  guard_dpi}`. A dispatched step whose postcondition times out returns `expect_failed` (or
  `unknown_outcome` / `canvas_checkpoint_failed`) with `in_flight_state: "unknown"`; later steps are
  not dispatched and nothing is auto-replayed. `spawn_ms`/`llm_ms` are client-side (one CLI spawn per
  whole batch, LLM planning is outside the daemon).

## Live measurements (Windows owner desktop 2560x1368 @144 DPI, live policy require_confirmation=false)

Build measured: `dist/` rebuilt from the committed source; fresh daemon started from `dist/Imperium.Daemon.exe`.

### Paint house — single `batch --fast` call, 10 steps

Command: `powershell -NoProfile -ExecutionPolicy Bypass -File recipes/fast-paint-house.ps1 -Live -Hwnd 12847524`
(one `imperium.exe batch --fast --hwnd 12847524 --steps-file ... --timing` spawn; blank white canvas;
canvas coordinates fixed for maximized Paint as in the recipe header).

- **CLI wall (process start→exit): 1,016 ms** — target < 2 s: **MET**
- **Daemon elapsed_ms: 470.03 ms**
- Result: `ok=true`, completed 10/10, `last_verified_step=10`, `in_flight_state=none`, `reobserve_required=false`
- `plan_hash = 3fe205039016a13aaec5285bce8ff55f9c6056cf15dd147d6d9caf589a07140f`
- Screenshot after batch visually confirmed: walls rectangle, triangle roof, door, window, Pencil
  selected/deselected (`paint-fast-final.jpg`). Earlier identical run: CLI wall 1,012 ms, daemon 441.15 ms.

| step | command | ok | ms | resolve | gate | dispatch | settle | pixels | fg/rect/dpi |
|---|---|---|---|---|---|---|---|---|---|
| 1 | focus | yes | 9.96 | 0 | 0.16 | 0.12 | 0 | - | - |
| 2 | click Rectangle | yes | 52.02 | 33.17 | 10.23 | 3.36 | 0 | - | - |
| 3 | drag walls 800,700→1800,1080 | yes | 68.38 | 0.44 | 0.01 | 11.01 | 37.68 | 7095 | true/true/true |
| 4 | click Triangle | yes | 44.04 | 30.84 | 0.22 | 8.44 | 0 | - | - |
| 5 | drag roof 700,430→1900,700 | yes | 58.87 | 0.14 | 0.01 | 7.54 | 34.51 | 8166 | true/true/true |
| 6 | click Rectangle | yes | 42.50 | 30.54 | 0.18 | 7.11 | 0 | - | - |
| 7 | drag door 1050,850→1250,1080 | yes | 52.62 | 0.15 | 0.01 | 8.66 | 29.69 | 1984 | true/true/true |
| 8 | click Rectangle | yes | 43.42 | 31.55 | 0.25 | 7.00 | 0 | - | - |
| 9 | drag window 1450,800→1700,1000 | yes | 44.21 | 0.12 | 0.01 | 9.10 | 22.41 | 2384 | true/true/true |
| 10 | click Pencil | yes | 43.34 | 31.87 | 0.18 | 6.73 | 0 | - | - |

Observation for QC/owner (not a Round 4 acceptance target): status right after the measured Paint run
reported daemon working set 139.8 MB (peak 158.4 MB) on a fresh daemon that started at 64 MB; the
prior Round 3 ~102 MiB gate-on measurement was not re-run on this branch and is still unverified.

### Brave sequence — single `batch --fast` call, 11 planned steps (login/Play excluded)

Command: `powershell -NoProfile -ExecutionPolicy Bypass -File recipes/fast-brave-sequence.ps1 -Live -Hwnd 393518`
(one `imperium.exe batch --fast --hwnd 393518 --steps-file ... --timing` spawn; Brave maximized with
tabs Spotify, Wikipedia (Mars article, empty search box), Threads, Instagram; active tab Wikipedia).

- **CLI wall: 3,030 ms; daemon elapsed_ms: 2,418.05 ms**
- Result: `ok=false`, **completed 9/11, `last_verified_step=9`, `in_flight_step=null`, `in_flight_state="none"`,
  `reobserve_required=false`, code `target_not_found`** at step 10 (Threads sidebar `Hyperlink "Search Search"`).
- Earlier identical run of the same source: CLI wall 3,014 ms, daemon 2,012.63 ms, same 9/11 stop.
- **Not fully verified end to end today:** the Threads tab renders Threads' own
  "You've reached your daily limit / You've been on Threads for 1 hour today" wall (46 UIA nodes, no
  sidebar/search hyperlink, refresh does not clear it). Step 10 refused before any input; the planned
  step 11 (`search "nature"` on Threads) was never reached, so the Threads-search leg of the
  acceptance has no passing live number from this run. The timeout/stop happened cleanly:
  last verified step reported, zero input on the refused step, no replay.

| step | command | ok | ms | resolve | dispatch | settle | notes |
|---|---|---|---|---|---|---|---|
| 1 | focus | yes | 4.76 | 0 | 0.08 | 0 | |
| 2 | click TabItem Spotify + expect title Spotify | yes | 453.88 | 441.09 | 7.55 | 0.16 | fresh unique match, title wait poll 2 |
| 3 | click TabItem Wikipedia + expect title Wikipedia | yes | 58.24 | 38.53 | 7.26 | 0.02 | |
| 4 | type Edit "Search Wikipedia" = "Mars" | yes | 519.07 | 486.26 | 27.05 | 0 | fresh unique match; first click focus retry path |
| 5 | key enter | yes | 11.14 | 0 | 0.82 | 0 | |
| 6 | wait_for fresh Edit "Search Wikipedia" (post-reload) | yes | 972.06 | 0 | 0 | 971.97 | 4 polls, 1 UIA event; page reloaded after search submit |
| 7 | click TabItem Threads + expect title Threads | yes | 283.47 | 270.74 | 7.15 | 0.02 | Threads daily-limit page (no sidebar Search link) |
| 8 | click TabItem Instagram + expect title Instagram | yes | 32.23 | 17.75 | 6.47 | 0.01 | |
| 9 | click TabItem Threads + expect title Threads | yes | 59.13 | 45.01 | 6.87 | 0.01 | |
| 10 | click Hyperlink "Search Search" | **no** | 19.07 | 18.63 | 0 | 0 | `target_not_found` (not on page), zero input, not unknown |
| 11 | search "nature" (planned) | not run | - | - | - | - | blocked by step 10 |

Notes:
- The browser "search Mars" leg is done by fresh-selector `type` into "Search Wikipedia" + `key enter`;
  Wikipedia's exact-title "Go" lands back on the Mars article, so the observable proof is the typed
  value (probe: `ComboBox Search Wikipedia = Mars`) and the post-reload empty Edit predicate (step 6).
- The daemon `search` composite submitted an empty query on the Wikipedia article page in a probe
  (`Special:Search?search=&title=...`), which is why the recipe uses type+Enter there instead. The
  Threads-search step would use `search` as in the baseline; that leg remains unverified today.
- Tab clicks dominate resolve time on web-content tabs (full fresh snapshot of the active page:
  ~440–490 ms on Wikipedia, ~20–45 ms on the lightweight pages), then ~7 ms dispatch; tab
  activation proofs settle in ~0–100 ms (title predicate) or via node predicate (step 6).

## Tests run (this branch)

- `tests/Imperium.Risk.Tests` Release: **832 passed, 0 failed** (includes 66 new Round 4 pure checks:
  selector compile/uniqueness/ambiguity/actionability/scope/descendant; plan hash invariance and
  changes for action list/coords/text/keys/points/scope/expect/window rect/DPI/hwnd/process; canvas
  guard foreground/minimized/rect/DPI/hwnd/process; pixel proof box/tolerance/origin/threshold; title
  predicate and expect DTO round-trip; internal hash/marker `[JsonIgnore]`).
- `tests/Imperium.Linux.Tests` Release: **69 passed, 0 failed**.
- `tests/Imperium.GateAttack.Tests -- --pure` Release: **9 held, 0 bypass, exit 0**.
- `tests/Imperium.Uia.Tests` Release (rebuilt): **38 checks passed, exit 0**.
- `tests/Imperium.Loop.Tests` Release: **145 passed, 1 failed**. The 18 new Round 4 desktop checks all
  pass: fresh unique selector clicks (gate off), ambiguity refusal with zero input and
  `last_verified_step=1`, missing selector, pre-bound id/frame_token refusal, ancestor-scoped selector
  (left/right same-name panels; unscoped ambiguous), title-only wait with zero UIA scans (1 poll),
  event-woken label expect, title wait after retitle action, postcondition timeout -> in-flight step
  UNKNOWN / last verified step 1 / later step not run, kill-switch refusal, canvas drag guard + pixel
  checkpoint on real WinForms drawing surface, not-foreground refusal (target_not_focused, zero
  strokes), zero-pixel checkpoint -> UNKNOWN, gate-ON safe immediate run, gate-ON Confirm held pending
  with `fastplan=` fingerprint + stamped hash, approval void on action-list change (`target_changed`,
  zero clicks), approval void on window rect change (`target_changed`, zero clicks), approved fast
  batch executes once through the fast runner with ledger.
  - The 1 Loop failure is **pre-existing on `fd6ab90`** (verified from a clean `git archive fd6ab90`
    build: it fails there identically; with the pre-existing UX-panel canvas-reuse crash patched in
    the harness that baseline gives 127 passed / 1 failed): `search QC: panel OFF submit executes
    immediately with one Enter to the verified search input` → `target_not_focused`. Not caused by
    Round 4; left untouched so the diff does not mask/alter that existing check. The Loop harness
    also had a pre-existing use-after-dispose crash (`RunUxGateFixTests` used the first
    `ConfirmForm.Render` bitmap after the reused canvas was disposed by the second render); fixed in
    the test by copying the first bitmap (`new Bitmap(firstSmall)`), assertions unchanged.
- Not run: full desktop GateAttack (non-pure) and the Round 3 official memory measurement on this branch.

## Files

- `src/Imperium.Core/FastSequencePolicy.cs` (selector match, plan hash, canvas guard, pixel proof,
  title predicate), `src/Imperium.Core/Models.cs` (Fast/Scope/Expect title fields, fast response fields,
  internal `[JsonIgnore]` stamps).
- `src/Imperium.Daemon/CommandDispatcher.FastSequence.cs`, `FastSequenceRunner.cs`,
  `CommandDispatcher.cs` (dispatch intercept, approved re-entry, approval fingerprint/hash stamping,
  type focus retry, scoped snapshot helper and 25 ms search polls), `TargetWaiter.cs` (title predicate
  support), `UiaEngine.cs` (`SnapshotScoped`), `WindowManager.cs` (`GetWindowTitle`).
- `src/Imperium.Cli/Program.cs` (`batch --fast`).
- `recipes/fast-paint-house.ps1`, `recipes/fast-brave-sequence.ps1` (safe-by-default dry run; `-Live`
  sends the ONE batch), `docs/round4-fast-path.md`.
- `tests/Imperium.Risk.Tests` pure checks; `tests/Imperium.Loop.Tests` desktop checks + harness fix;
  csproj links updated in Risk/Loop/GateAttack tests.

No merge, no push.
