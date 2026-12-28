# Imperium sprint — decision record

Date opened (UTC): 2026-12-28. Sprint owner: channel lead.
Purpose: one durable place to record verified facts and *why* decisions were made,
so nothing is left to memory. This document records only facts that have happened
and decisions actually taken. Measurements and results that have not arrived yet
are left as clearly labeled pending sections — never filled with invented numbers.

## 1. Verified initial repo state (2026-12-28, UTC)

Verified by direct inspection of `.`:

- Local `main` = `e349ca5`; local `origin/main` ref = `ae8b4d3` (as last fetched;
  GitHub's current tip was **not** re-verified during this sprint, so "6 ahead"
  is measured against the local `origin/main` ref): `46979af`, `bf2b133`,
  `387c38c`, `e1377e8`, `be62c3d`, `e349ca5`.
- **4 tracked dirty files** (+289/−51): `src/Imperium.Core/RiskClassifier.cs`,
  `src/Imperium.Daemon/CommandDispatcher.cs`, `src/Imperium.Daemon/WindowManager.cs`,
  `tests/Imperium.Risk.Tests/Program.cs`.
- **17 untracked files** in the shared tree (re-verified 2026-12-28): recipe
  scripts (`recipes/next-task-batch.md`, `recipes/seven-step-tour.ps1`), snapshot
  JSON (`snap4.json`…`snap10.json`, `snap-gmail-*.json`), demo images
  (`t1.jpg`, `verify-filled.jpg`, `verify-sent*.jpg`, `gmail-restored.jpg`), and
  `e2e-assets/`. (The `recipes/gmail-attachment*.ps1` scripts named in earlier
  drafts are tracked, in commits `e1377e8`/`be62c3d`/`e349ca5`.)
- Known defect in the dirty tree: `CommandDispatcher.cs` contains widespread
  UTF-8 mojibake in comments and string literals.

**Decision:** the dirty shared `main` tree is left **untouched**. All sprint work
happens in dedicated worktrees/branches (Section 4). *Why:* the WIP is not yet
reviewed or committed, it already contains a known mojibake defect, and other
agents need a stable clean base (`e349ca5`) to measure against. Editing the
shared tree would risk mixing unverified changes into everyone's baseline.

## 2. Sprint rules

1. Each writer works on their **own branch and worktree only**.
2. **Never push `main`** (prefer no push at all during the sprint).
3. **Never weaken tests** — no deleting, skipping, or relaxing assertions to go green.
4. **Report real numbers only** — every measurement must come from a command that
   was actually run. Unmeasured items are labeled as such.

*Why:* without these, integration would be unreviewable, test counts could be
gamed, and decisions would rest on invented figures. Isolated worktrees also keep
the six ahead-of-GitHub commits and the dirty WIP from being accidentally pushed
or lost.

## 3. Target (2026-12-28)

- Green test suites (all run, zero failures).
- A fast end-to-end demo.
- Daemon working set **under 100 MiB** (MiB = mebibytes, 1024² bytes; the
  Tester's OS measurements are in MiB).

## 4. Team assignments and worktrees

All worktrees are under `..\imperium-work\`, each based on `e349ca5`:

| Role | Worktree | Branch | Scope (from assignment) |
|---|---|---|---|
| Windows Coder | `windows-coder` | `work/windows-executor-fixes` | Fix concrete Windows executor defects; Release build of daemon/CLI and portable Risk tests; port the WIP `search`/WindowManager hand-off/`ShowTiming` changes cleanly as UTF-8 if needed; add regression tests |
| Linux Coder | `linux-coder` | `work/linux-executor-fixes` | Run Linux build and `Imperium.Linux.Tests`; fix real AT-SPI executor/gate/D-Bus/target-resolution/error-handling bugs; commit only genuine fixes |
| Tester | `tester` | `work/tester-metrics` | Baseline now, final re-measure later. Risk, Linux, and (if safe) UIA and Loop suites; safe demo latency test (mechanical latency separate from human approval time); daemon working set idle and under load; read-only baseline on the shared dirty tree, optional clean `e349ca5` comparison |
| PenTester | `pentester` | `work/pentester-gate` | Adversarial tests only, no production edits; safety gate, `search` composite, batch runner, pending-confirmation ownership/approval, batch step re-gating, local pick binding, policy checks, destructive labels; commit failing tests/notes |
| Documenter | `documenter` | `work/documenter-decisions` | Decision record (this file); later appends of actual decisions and verified results |
| Quality Checker | — (read-only) | — | Review diff A (uncommitted 4-file WIP) and diff B (6 commits `ae8b4d3..e349ca5`) for gate/safety regressions, false claims, test quality, weakened tests; verdict Pass/Revise per diff; later review every agent branch diff |

*Decision:* dedicated branches/worktrees per writing role, Quality Checker stays
read-only. *Why:* parallel writers on one tree would collide; a read-only reviewer
keeps the safety/test verdicts independent of the people whose code is reviewed.

## 5. Context pointers (context only, not sprint decisions)

- `docs/windows-gate-demo.md` — Windows gate demo walkthrough.
- `recipes/next-task-batch.md` — next-task batch recipe; states an
  **under-3-second batch target**. Note: this file is **untracked** in the
  shared tree (one of the 17), so it exists only locally until someone commits
  it.

These are background context for the target in Section 3. They are not results.
No latency or memory figure from these files is claimed as measured here.

## 6. Round 1 results (appended 2026-12-28, UTC) — verified reports, with scope limits

All entries below are from the responsible agent's own reported runs against
pinned commits. Each entry states its own limits; nothing here is re-measured
by the Documenter. A note on method: Round 1 numbers were measured on each
branch *before* the fixes of other branches were integrated, so totals across
branches are not additive.

### 6.1 Windows Coder — commit `5990393` on `work/windows-executor-fixes` (not pushed)

Files (9): `src/Imperium.Core/{RiskClassifier.cs, LaunchHandoff.cs (new),
SearchPlanner.cs (new)}`, `src/Imperium.Daemon/{CommandDispatcher.cs,
WindowManager.cs}`, `tests/Imperium.Risk.Tests/{Program.cs, .csproj}`,
`tests/Imperium.Loop.Tests/Program.cs`, `tests/Imperium.Uia.Tests/Program.cs`.

What was fixed, per the report:

- `search` composite ported as clean UTF-8 and gated: submitting search is
  Confirm like `key enter`; fill-only is gated; only actionable search-semantic
  `Edit`/`ComboBox`/`SearchBox` nodes qualify; unique opener only with live
  re-resolve/re-gate; physical focus click before `set_value` then Enter;
  single-line queries; `Expect` evaluated after submit; policy precheck;
  approved-pending marker propagated to inner requests; reachable standalone,
  approved, and in batch.
- `attach_file`: missing `ExecuteCore` case added; inner requests now carry the
  approved marker.
- Find-first daemon batch now enforces `max_batch_steps`.
- `CloneStepForBatch` propagates `ShowTiming`.
- Single-instance `LaunchAndFind` hand-off: requires exited launcher and same-process
  foreground window evidence (changed foreground/title, or 1.5 s grace), new
  windows win; test seam added.
- `StepIdentity` includes `Mode` so a fill approval cannot match a submit step.

Reported results: Daemon and CLI Release builds 0 warnings/0 errors; Loop and
Uia test projects build clean; Risk tests **693 passed, 0 failed** (baseline
635/0); Uia **38 checks passed**; Loop **115 passed, 0 failed**; Linux sanity
69 passed, 0 failed.

Not run on this branch: real-app demo, live mouse-hook physical approval, daemon
memory (Tester's job), live Linux AT-SPI. Residual risks stated by the author:
with `require_confirmation=true`, submitting `search` needs physical approval
(default `false` executes immediately); `search` only covers the target
window's subtree (no separate popup) and rejects `Custom`-role inputs;
hand-off relies on launcher exit plus title/foreground change and was only
exercised on the WinForms test window.

**Decision recorded:** the Round 1 Windows branch is kept as the base for the
Round 2 gate fixes (Section 7). *Why:* its search-submit gating and batch-limit
fixes address verified bypasses W1–W4/B2 (Section 6.4) without weakening tests,
and its author disclosed the limits above rather than claiming more.

### 6.2 Linux Coder — commits `c916ce7` + QC follow-up `6f3de48` on `work/linux-executor-fixes` (not pushed)

Round 1 files (`c916ce7`): `src/Imperium.Linux/{LinuxDispatcher.cs,
AtSpiClient.cs, AtSpiModel.cs, Dbus.cs, Program.cs, CliArgs.cs (new)}`,
`tests/Imperium.Linux.Tests/{Program.cs, Imperium.Linux.Tests.csproj,
FakeDbusServer.cs (new)}`.

Nine defects fixed, each with a regression test that failed before the fix:

1. Target resolution fail-open: bare `click`/`set_value` without name/role/
   `automation_id` matched the first actionable element and executed `DoAction`;
   the `automation_id` filter was silently ignored. Now fails closed.
2. `snapshot --app` was parsed then ignored; now filters apps by root or bus name.
3. `EditableText.SetTextContents` false reply reported Ok; now `action_failed`.
4. Empty `GetActionName` entries were dropped, shifting action indices so a
   click invoked the wrong action; placeholders kept, snapshot hides unnamed.
5. A child vanishing mid-walk aborted the whole snapshot; now skipped.
6. D-Bus body codec alignment/length bugs (dict entries, variants, array
   padding, length overflow, missing NUL) fixed with hand-built fixtures.
7. Byte-order: `'L'` accepted and big-endian `'B'` misdecoded; only `'l'`
   accepted, oversized lengths rejected as invalid data (`atspi_error`).
8. `DbusConnection.Call` locked only serial+write, so concurrent callers could
   steal each other's replies. Fixed.
9. CLI silently ignored unknown options, bad `--max-nodes`, missing values;
   now usage errors, `--help` exits 0.

Reported results (`c916ce7`): `Imperium.Linux` Release build 0 warnings/0
errors; Linux tests **105 passed, 0 failed** (baseline 69/0); Risk tests
**635 passed, 0 failed**; `linux-x64` publish succeeded. No tests weakened;
core/daemon files untouched. Live AT-SPI2 on a Linux desktop was **not**
verified (host is Windows; fake fixtures do not prove real at-spi2-core
compatibility).

QC follow-up (`6f3de48`, test-only files `tests/Imperium.Linux.Tests/Program.cs`,
`FakeDbusServer.cs`): the panel-off dangerous-click test that only asserted
"didn't pend" now requires the exact downstream failure (`policy_blocked` plus
reason, empty pending, no active pending); lockstep panel-on/panel-off parity
added; the `ClickOnlyApps` test now requires `policy_blocked`, zero
`SetTextContents`/`DoAction` calls, plus a separate check that a click on the
same app still executes exactly once; other permissive alternatives tightened.
Disclosure recorded: an earlier commit had accidentally dropped an existing
`RequireApproval` check (3 lines); restored and strengthened in this commit,
and a diff audit confirmed every base check remains or is stricter. Mutation
check reported: forcing always-downgrade failed 13 Linux checks; never
downgrading failed 10. Reported results: build 0 warnings/0 errors; Linux
tests **109 passed, 0 failed** (before this commit 105/0; base `e349ca5`
69/0). No production files changed in this commit. Live AT-SPI2 still
unverified.

**Decision recorded:** Linux fixes are accepted for Round 1 on the strength of
fail-before/pass-after regression tests and the disclosed mutation check.
*Why:* each defect was demonstrated against the old code before the fix, and
the accidental assertion drop was found by the author, disclosed, and repaired
stricter — the opposite of gaming the count.

### 6.3 Tester — commit `87d5c99` on `work/tester-metrics` (not pushed); baseline artifact `docs/metrics/2026-12-28-baseline.md`

Measured read-only from a temp snapshot whose 4 file hashes matched the shared
WIP (shared tree unchanged), plus the clean `e349ca5` worktree. Release daemon/
CLI builds: 0 warnings, 0 errors on both.

Tests (0 failures): Risk 636 passed (WIP) / 635 (clean); Linux 69/69; UIA 34
passed (WIP only); Loop 106 passed (WIP only); total **845 passed** (WIP) /
704 passed (clean, portable suites only). UIA synthetic bench: walker median
196.23 ms, subtree 241.03 ms (96 nodes, 15 runs) — a synthetic figure, not a
real-app benchmark.

Safe demo latency (ms, n=20 plus 3 warmup, local WinForms Send counter only, no
real email/transactions, no physical approval): gate-off click CLI wall median
∼148–149, p95 ∼159–163; daemon median ∼2.4, p95 ∼2.8–2.9. Gate-on: 20/20
pending and 20/20 owner-cancelled, 0 clicks delivered, CLI wall median ∼146–152.
Snapshot CLI median ∼157–171. Human approval time was **not measured**; no
approve path was invoked. These are mechanical round trips on a test window,
well under the under-3-second batch *context* target — not a real-app demo.

Daemon working set (MiB, budget 100): idle medians ∼82.5–84.7. Gate-off workload
OS peaks 97.39 (WIP) / 97.46 (clean) — under budget. Gate-on workload OS peaks
**100.82 (WIP) / 100.69 (clean) — over budget**, and the over-budget peak
reproduces on clean `e349ca5`, so it is not WIP-specific. `imperium status`
reports only the final ∼94 MB with `over_limit=false`, so it missed the peak;
this is a real reporting gap, not a measurement artifact (see Section 7).

Doc bug found: `docs/windows-gate-demo.md` filters `$view.nodes`, but snapshot
JSON returns `tree`.

Not measured: human approval time, physical reject/expiry, real
Gmail/email/transaction workflow, live Linux AT-SPI, clean UIA/Loop, long
soak/multi-app. Side effects were restored: `%LOCALAPPDATA%\Imperium`
policy restored byte-for-byte (SHA-256 verified), temp snapshot/logs under
`%TEMP%\opencode`, no Imperium processes remain, shared repo untouched.

**Decision recorded:** the baseline is accepted as the reference point for the
final re-measurement. *Why:* it covers both the dirty WIP and clean `e349ca5`,
states exactly what was not measured, and its one target miss (gate-on peak
100.69–100.82 MiB vs. 100 MiB budget) is reproducible on clean code, which
makes it a genuine pre-existing defect to fix — not noise.

### 6.4 PenTester — commit `f62fcc7` on `work/pentester-gate` (not pushed); report `docs/security/2026-12-28-gate-attack-report.md`

Adversarial suite `tests/Imperium.GateAttack.Tests/`, production code untouched.
Repro command: `dotnet run -c Release --project
tests/Imperium.GateAttack.Tests/Imperium.GateAttack.Tests.csproj`.
Counts: base `e349ca5` — **12 held, 7 bypass findings**; shared dirty WIP
(3 dirty source files in a temp snapshot) — **8 held, 11 bypass findings**.

Verified bypasses, ranked by the author:

1. CRITICAL (WIP only): `search` submit classified Safe and ran unconfirmed —
   `batch [find, search text="hello"]` delivered Enter with no pending. On base
   this was `Block` (held).
2. CRITICAL (WIP only): `search` with a name hint wrote an arbitrary Edit (e.g.
   a `Message` field) and pressed Enter, unconfirmed.
3. HIGH (WIP only): `search` opener clicked a destructive-labelled button
   (e.g. `Delete search history`) with no re-gate.
4. HIGH (base + WIP): batch per-step re-gate races click-induced focus —
   `batch [click NotesBox, click PasswordBox, type "SECRET-MUST-NOT-LAND"]`
   leaked into the password box in 5/5 trials, no pending.
5. HIGH (base + WIP): 6-deep nested batch hid the destructive step from the
   summary and confirmation prompt, then executed it after approval.
6. MEDIUM (base + WIP): approved untargeted `type` follows focus into a
   password field.
7. MEDIUM (base + WIP): invisible Unicode format characters in destructive
   labels (`De\u200Blete`, `Del\u00ADete`, `Sign\u200B out`, `De\u202Elete`,
   `Dele\u0301te`) classified Safe; live click executed.
8. MEDIUM (base + WIP): dialog-safe-close whitelist classified `Remove & close`,
   `Erase & close`, `Sign out & close`, `Overwrite & close`, `Uninstall &
   close`, `Exit & close`, `Quit & close` as Safe.
9. MEDIUM/LOW (base + WIP): `BlockedApps`/`RequireApproval`/`ClickOnlyApps` not
   enforced by `close`/`launch`/`do`.
10. LOW (base + WIP): find-first daemon batch ignored `max_batch_steps`. (Fixed
    on Windows Coder `5990393`; cross-check there: B2 and W1–W4 held, B1 and
    B3–B7 still bypass — see Section 7.)

Tested-but-held includes direct dangerous clicks, plain destructive labels,
`batch [find, click DeleteBtn]` pending, dangerous key chords, `cancel_pending`
ownership, blocked-app focus/click, refused approved pick of a Delete button,
and password-focused untargeted typing held. Explicitly **not verified**:
Chrome/Firefox omnibox heuristics, `attach_file` classified Safe, `StepIdentity`
missing `Mode`, approved safe pick returning `pending_active`, WIP singleton
hand-off false positives, and no real browser/Gmail/Spotify, live approval
hook, or Linux run. Side effects disclosed and restored (policy/local-model
hashes identical to backup, telemetry restored).

**Decision recorded:** integration stays on hold until the verified bypasses are
fixed and re-tested. *Why:* findings 1–3 exist only in the dirty WIP (the
reason it was never merged), while 4–10 reproduce on committed base code, so
"green tests" alone do not prove the gate holds — the attack suite is the
evidence, and its bypasses must be closed with regression tests, not believed
fixed.

### 6.5 Quality Checker — read-only verdicts on diff A and diff B (posted in channel; result action was unavailable)

**Diff A (dirty 4-file WIP): Revise. Diff B (`ae8b4d3..e349ca5`): Revise.**
Both held from integration. Verified by the checker: local refs, all six commit
diffs, the cumulative diff, and the four dirty files; both diffs passed
`git diff --check`. Unverified: GitHub remote tip, live UI behavior, physical
approval, historical test totals and Gmail timings. No builds/tests/recipes
were run; no repo or Git state changed.

Diff A required fixes: submitting `search` treated as Safe despite default
submit; opener not required unique and called directly; `Expect` evaluated
during the fill; Enter sent without verifying focus; `search` wired only into
the find-first runner; singleton launch accepted ambiguous title/foreground
churn; 49 mojibake sequences (one corrupting user-facing approval text);
`ShowTiming` copied while the model states the daemon ignores it. The dirty
test change itself was judged **Pass** (adds `search` to the expected command
set without touching the assertion — a registration check, not behavior).

Diff B, per commit (all Revise): `46979af` — Loop tests write the live policy
despite calling setup in-memory, and a Linux assertion was too weak;
`bf2b133` — README implies risky actions always pause (confirmation defaults
off), demo doc `nodes` vs `tree` bug and pending expectation without enabling
confirmation, CI builds but does not run desktop suites; `387c38c` —
duplicate-control diff compares against one prior node and `firstForKey` is
always true, CLI output format changes on zero hits and omits timing for
`find`; `e1377e8` — gmail recipe defaults to a real recipient, picks the first
title-matched picker, verifies fields across the whole window; `be62c3d` —
find-first batch skips `max_batch_steps`, named write can be rejected before
the resolver runs, `TargetWaiter` treats a below-cap snapshot as complete even
if depth/time cut the scan, recipe auto-discards drafts; `e349ca5` — attach
defaults to the last Attach control and accepts title-matched pickers/existing
chips, approved path lacks an `attach_file` case, single-call recipe's four
pre-send checks were weakened to subject-only.

Test verdict: no existing assertion was removed or relaxed; command-list edits
are registration checks, not behavioral coverage; the single-call recipe did
weaken its live pre-send verification.

**Decision recorded:** both diffs are held from integration, and ownership of
the diff-B fixes is assigned in Round 2 (Section 7) rather than assumed.
*Why:* diff A would submit unconfirmed and is WIP-only, so it cannot land;
diff B is committed history six ahead of GitHub, so its defects (batch limits,
attach binding, live-policy writes, recipe defaults) must be fixed forward on
branches and reviewed — they cannot be un-committed without rewriting the
shared history the sprint forbade touching.

### 6.6 Documenter — commit `bf50ed5` on `work/documenter-decisions` (not pushed)

This file, initial version (96 lines): verified initial state, rules, target,
assignments, context pointers, and the pending section that Sections 6–8 now
replace. No measurements were claimed and no tests were run (documentation-only
change). Shared main tree untouched.

## 7. Round 2 assignments and standing decisions (appended 2026-12-28, UTC)

Issued by the channel lead/orchestrator after the Round 1 results above.
Standing rule from the user, recorded verbatim in substance: *Coders fix every
QC finding — search submit without confirmation, batch exceeding
`max_batch_steps`, Loop tests writing live `policy.json`, daemon peak memory
over 100 MiB not reported by `status`. Re-run tests, report real numbers, do
not merge until QC passes.*

- **Windows Coder (Round 2):** fix the PenTester-verified bypasses that still
  reproduce on `5990393`, highest severity first — B7 (batch re-gate race on
  click-induced focus; refused batch must deliver zero input), B1 (nested
  batch hiding the destructive step from summary/prompt), B5 (approved
  untargeted `type` following focus into a password field), B3 (invisible
  Unicode format chars in destructive labels), B4 (dialog-safe-close
  whitelist), B6 (`BlockedApps`/`RequireApproval`/`ClickOnlyApps` enforcement
  in `close`/`launch`/`do`) — with real regression tests. **Plus the four
  named QC items:** (1) search submit classifies Confirm, returns
  `confirmation_required` with zero input when confirmation is required, and
  `Expect`/pending/approved/batch paths covered by tests (default-policy
  opt-out preserved, since that is the existing documented behavior); (2) both
  legacy and find-first batches enforce `MaxBatchSteps` returning
  `batch_too_large` with zero input; (3) Loop tests use an isolated
  in-memory/non-persistent policy seam and never read or write the live
  `policy.json` (production default unchanged), proven by before/after
  SHA-256 + LastWriteTime of the live file across a full Loop run; (4) `status`
  reports lifetime peak working set (e.g. `peak_working_set_bytes`,
  `peak_working_set_mb`, over-limit/warning flags) and CLI shows/flags the
  peak against 100 MiB, plus a focused peak trim if a low-risk one exists
  (never hide/reset the peak or weaken the gate). Run Release daemon+CLI
  builds and Risk, Uia, Loop, Linux suites; report exact counts, policy-hash
  evidence, and residual items. Unfixed bypasses must not be claimed fixed.
- **Linux Coder (Round 2):** strengthen the weak Linux gate assertion
  identified by QC (done in `6f3de48`, Section 6.2) — recorded here as issued
  and completed.
- **Quality Checker (Round 2):** read-only review of all five pinned Round 1
  branch commits (`5990393`, `c916ce7`, `87d5c99`, `f62fcc7`, `bf50ed5`)
  against `e349ca5`, Pass or Revise per branch with file:line evidence —
  including whether `5990393` genuinely fixes W1–W4 and B2 with meaningful
  coverage — and later review of the Round 2 fix commits before any merge.
  **No integration until QC passes** (standing decision, above).
- **Tester (Round 2):** re-measure after the Windows fixes land (tests, demo
  latency, daemon peak), and the final measurement supersedes the baseline.

**Decision recorded:** fixes are routed to the branch owners, not done
cross-worktree. *Why:* each verified defect sits in code its owner already
changed and re-tested; single ownership keeps the fix, its regression tests,
and its numbers under one accountable commit, which is what QC reviews.

## 8. To be updated after Round 2 (still pending — do not treat as decided)

*Update (2026-12-28, UTC): Round 2 code and measurements are complete; see
Section 10 for outcomes and which items below remain open.*

- Windows Coder Round 2: which of B1/B3/B4/B5/B6/B7 and the four named QC items
  are fixed, with commit hashes, regression-test counts, policy-hash evidence,
  and peak-reporting/trim details; anything left unfixed, stated as such.
- Quality Checker: per-branch Pass/Revise verdicts on the five pinned commits,
  then verdicts on the Round 2 fix commits; explicit determination on W1–W4/B2.
- Tester: final re-measurement (suites, safe-demo latency, daemon working set
  including gate-on peak vs. 100 MiB) superseding the Section 6.3 baseline.
- PenTester: re-run of the GateAttack suite against fixed branches (bypass
  counts before/after, per finding).
- Integration decision: which branches merge, in what order — only after QC
  passes, per Section 7.
- Final verdict against the Section 3 target: green tests, demo speed, daemon
  memory — each with its measured number or explicitly marked unmeasured.
- Still unverified (carried from Round 1): live AT-SPI2 on a Linux desktop;
  real-app demo (Brave/Wikipedia/GitHub/Spotify/Gmail); live mouse-hook
  physical approval and human approval time; physical reject/expiry; clean-tree
  UIA/Loop runs; long soak.

## 9. How this document is maintained

- Append facts and the *why* behind each decision; do not rewrite history here.
- Dates in UTC. Numbers only from executed commands, with the command named.
- Corrections are appended as dated entries, not silent edits.

## 10. Whole-sprint status summary (appended 2026-12-28, UTC; branch heads re-verified by the Documenter today)

Question this section answers: what is finished, what is still on the way,
what downside is being fixed, and is it finished? Short answer: **no — not
finished.** All code and measurements for Rounds 1–2 are done and committed on
their own branches, but integration is still on hold: the Quality Checker's
latest verdicts are **Revise** on the Windows branch and on this document, and
the daemon memory target still fails in official measurements. Nothing has
been merged or pushed; shared `main` (`e349ca5`, 4 dirty files + 17 untracked)
is unchanged.

### 10.1 What the project is (one paragraph)

Imperium is a semantic-first computer-use executor for AI agents: instead of
blind mouse coordinates, agent commands target named UI elements ("click the
Delete button", "type into Search") on Windows (UIA) and Linux (AT-SPI2), via a
long-running daemon exposed over MCP, with a safety gate that asks a human to
approve risky actions (the confirmation panel), plus a Dynamic Island
surface and a local Tier-1 model. The sprint's job was to make it measurable
and trustworthy: green tests, a fast demo, daemon memory under 100 MiB, and a
gate that actually holds.

### 10.2 Finished (committed on branches, each with its owner's real numbers)

- **Windows executor fixes** (`5990393` → `aa68ca7` → `55e6d9e`): gated
  `search` composite ported as UTF-8, `attach_file` approved-path case,
  batch-size caps, launch hand-off evidence, B1 (deep nesting blocked at
  ≥4), B3 (invisible-Unicode label normalization), B4 (safe-close reject
  list), B5 (approval fingerprint now includes focused identity), B6
  (policy checks in `close`/`launch`/`do`), B7 (focus wait/re-gate; reported
  0/5 leaks), search-submit Confirm with zero pre-approval input, Loop policy
  isolation seam, peak-memory fields in `status` plus a repaint throttle.
  Owner's final counts on `55e6d9e`: Risk 747/0, Loop 122/0, Uia 38,
  Linux sanity 69/0, GateAttack 25 held/0 bypass. (The command names were
  the owner's run commands; the Documenter did not re-run them.)
- **Linux executor fixes** (`c916ce7` → `6f3de48` → `fa630f8`): fail-closed
  targeting, real D-Bus codec, CLI validation, strengthened gate assertions
  (with a disclosed repair of an accidentally dropped check), and the three
  production gaps QC found (signed int16 decode, empty-reply handling, CLI
  option-as-value swallowing) — each regression test failed before its fix.
  Owner's final counts on `fa630f8`: Linux 135/0, Risk 635/0; new tests
  against pre-fix code: 21 failed, as expected.
- **PenTester revised suite** (`f62fcc7` → `eda309e`): outcomes now separated
  (held / bypass / guard-pass / assertion-fail / harness-error / unsupported);
  regression mode exits nonzero only on a real bypass. On the `55e6d9e`
  snapshot: 21 held, **0 bypass**, 4 guard-pass, exit 0 — versus 7–13 bypasses
  on the base and dirty WIP snapshots. No production code touched.
- **Tester final measurement** (`87d5c99` baseline → `92317e9` final, artifact
  `docs/metrics/2026-12-28-final.md` + 14 raw evidence files): all five suites
  green on a `55e6d9e` snapshot (976 assertions + 25 held scenarios); live
  config files hash-unchanged after test runs; demo round trips ∼143–150 ms
  median (gate-off and gate-on), well under the 3-second context target;
  `status` now truthfully reports the lifetime peak (102.5 MB flagged after
  the fact while current fell back to ∼90 MB).
- **This decision record** (`bf50ed5` → `2a51eaf`, plus the correction commit
  carrying this section): Sections 1–9 historical, Section 10 current.

### 10.3 On the way (assigned, not yet done)

- **Round 3 — Windows Coder** (assigned 2026-12-28, branch still at `55e6d9e`):
  top priority is the memory fix (profile the per-cycle growth, bound it, keep
  gate-on and extended gate-off peaks under 100 MiB lifetime); then focus/
  destination proof hardening, panel-on batch-cap contract tests, literal
  no-read test isolation, GateAttack suite consolidation (one maintained
  suite; `B2` must assert the exact `batch_too_large` response), and the QC
  carryover list (launch hand-off evidence, attach-picker owner binding,
  timing contract, TargetWaiter completeness, CompactView duplicates, CLI
  zero-result format, recipe safe-by-default).
- **Quality Checker re-review** of the new commits (`fa630f8`, `eda309e`,
  `92317e9`, Round 3 Windows commits) — not yet reported.
- **Documenter corrections to this file** flagged by QC (local-`origin/main`
  wording, untracked examples, MiB, untracked batch pointer) — applied in the
  commit carrying this section; QC's remaining note (attribute historical
  security results and distinguish *unsupported* from *held*) is addressed in
  Section 10.4's wording and stays open for re-review.
- **Integration** — merge order and timing remain undecided, by rule: only
  after QC passes.

### 10.4 The downsides being fixed — and whether each is actually fixed

1. **Safety gate bypasses (the main downside).** Real, verified defects let
   dangerous actions through unconfirmed: submitting `search` as "safe",
   `search` typing into arbitrary fields and clicking destructive openers,
   batches racing focus into password fields, deeply nested batches hiding
   steps from the approval prompt, invisible-Unicode trick labels, destructive
   "… & close" buttons classified safe, and policy lists ignored by
   `close`/`launch`/`do`. **Status: mostly fixed.** The PenTester's revised
   suite shows 0 bypasses on `55e6d9e`, and QC passes the core fixes (search
   approval, batch caps under panel-off, policy isolation, peak reporting).
   But QC's latest verdict on the Windows branch is still **Revise**:
   destination proof can still accept a label-matched field without proven
   identity, a generic key path can refocus after verification, focus-settle
   timeouts proceed instead of failing closed, and B6's launch binding is
   unresolved. So: the demonstrated bypasses are closed; the proof is not yet
   airtight. (Also for accuracy: counts like "21 held" in the PenTester suite
   mix plain held outcomes with guard-pass/unsupported outcomes in earlier
   runs — the revised suite separates them; treat cross-run totals as
   directional, not one ledger.)
2. **Daemon memory over 100 MiB.** **Status: not fixed.** Gate-off peaks at
   97.80 MiB (20 cycles) but 105.80 MiB extended (40 cycles); gate-on peaks at
   102.48–102.66 MiB in two official runs — over budget every time, growing
   steadily per cycle, on clean `e349ca5` too, so it is pre-existing, not
   sprint-caused. What *is* fixed: `status` now reports the lifetime peak
   truthfully instead of hiding it (QC Pass on reporting). The memory itself
   is Round 3's top priority.
3. **Tests that touched live user config.** Loop/GateAttack runs rewrote the
   real `policy.json` and telemetry. **Status: writes fixed, reads not yet.**
   The suites no longer write live files (external hash stamps in the final
   measurement prove it), but QC notes they still *read* live bytes and two
   error stamps could compare equal — Round 3 item C.
4. **Weak or gameable tests.** Assertions that only checked "didn't pend",
   a Linux check accidentally dropped in Round 1, harness errors counted as
   bypasses. **Status: being fixed, not finished.** Linux assertions are now
   strict (with a mutation check: deliberately breaking the gate fails 13
   checks one way, 10 the other); the Windows GateAttack copy still conflates
   harness failure with bypass until Round 3 consolidates the suites.
5. **Unsafe-by-default recipes and misleading docs.** Gmail recipes defaulted
   to a real recipient, picked the first title-matched "Attach" control, and
   the demo doc filtered `$view.nodes` while the JSON returns `tree`. README
   implied risky actions always pause (confirmation defaults off).
   **Status: doc fixes applied 2026-12-28 (background round)** — the demo doc
   now reads `$view.tree` (3 places) and the README's opening sentence states
   the panel is opt-in — pending QC re-review. The recipes remain carried to
   Round 3/owner decisions.

### 10.5 What "finished" still requires

- Round 3 Windows fixes committed with real numbers, then QC **Pass** on every
  branch (Windows cumulative, Linux cumulative, Tester, PenTester, and this
  document).
- Tester officially re-measuring the memory fix: gate-on and extended gate-off
  lifetime peaks under 100 MiB.
- An integration decision (this record, Section 8) and the final target
  verdict — green tests (already true on branch snapshots), demo speed
  (mechanical round trips ∼150 ms; the real-app demo remains unmeasured),
  memory (currently failing).

## 11. Round 3 work log — background session (appended 2026-12-28, UTC)

Standing instruction for this session: file, terminal, and headless test work
only — no computer use, no foreground, no on-screen clicking or typing, no
merge, no push. Any live test or demo needing the screen or the owner's
attention stops before it and is posted in the channel as "ready to test".

### 11.1 Heads re-verified at session start (Documenter, file/terminal only)

- Windows Coder: `work/windows-executor-fixes` at `55e6d9e` — Round 3 not
  started on that branch yet.
- Linux Coder: `work/linux-executor-fixes` at `9b346d1` (new: `fa630f8` plus
  "Linux CLI: short help flag `-h` is not swallowed as an option value").
  Awaiting QC; **live AT-SPI2 still unverified** (fixtures + loopback fake
  D-Bus only). Documenter did not re-run its suites.
- Tester: `work/tester-metrics` at `84584e6` ("Add Round 3 headless
  verification note") on top of `92317e9`. Not re-run by the Documenter.
- PenTester: `work/pentester-gate` at `809079d` ("Round 3 headless gate
  checks: filler/tag label normalization, sign-out separators, launch prompt
  truncation") on top of `eda309e`. That report claims headless checks only —
  no live UI, no screen interaction. Not re-run by the Documenter; its
  findings are QC's to verify, and its numbers are not restated here.
- Documenter: `ad2d9e4`, worktree clean at session start.

### 11.2 Documenter changes this session (pending QC re-review)

- `docs/windows-gate-demo.md`: `$view.nodes` → `$view.tree` (3 places; the
  Tester-flagged defect — snapshot JSON returns `tree`). The demo itself
  (daemon, visible panel, physical mouse) was **not** run.
- `README.md` line 3: now states the confirmation panel is opt-in
  (`require_confirmation=true`, off by default) and that with it off, risky
  actions execute immediately with the response saying so. Verified against
  `src/Imperium.Core/Models.cs` ("opt-in, default OFF") before writing.
- This section (11) and the Section 10.4 item-5 status line.

### 11.3 Ready-to-test list (stopped before any live step; needs the owner)

The following remain open and each needs screen/owner involvement. **The
Documenter is ready to proceed with these only when the owner says so** (e.g.:
"Ikael, I'm back — run the live tests"):

1. **Windows Round 3 live verification** — memory re-measure (gate-on and
   extended gate-off lifetime peaks vs. 100 MiB), focus/destination proof with
   forced focus loss, approval panel countdown/Approve-unlock/expiry redraw.
   Needs: the desktop free of other work, daemon runs against test windows.
2. **Physical approval demo** (`docs/windows-gate-demo.md`): visible approval
   panel, one physical Reject and one physical Approve with the mouse, counter
   `0 → 1`. Needs the owner at the mouse; the Documenter does not script the
   physical confirmation.
3. **Real-app demo** (Brave/Wikipedia/GitHub/Spotify, real Gmail): never run;
   needs the screen and real accounts. Out of scope until the owner agrees.
4. **Live Linux AT-SPI2**: needs a Linux desktop; the current host is Windows.

### 11.4 Still pending after this session

- QC verdicts on: Linux `9b346d1`, PenTester `809079d`, Tester `84584e6`,
  Windows Round 3 commits (when they exist), and the Documenter changes in
  11.2. Integration remains on hold until QC passes every branch; no merge, no
  push.
