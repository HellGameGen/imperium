# Imperium sprint — decision record

Date opened (UTC): 2026-12-28. Sprint owner: channel lead.
Purpose: one durable place to record verified facts and *why* decisions were made,
so nothing is left to memory. This document records only facts that have happened
and decisions actually taken. Measurements and results that have not arrived yet
are left as clearly labeled pending sections — never filled with invented numbers.

## 1. Verified initial repo state (2026-12-28, UTC)

Verified by direct inspection of `.`:

- Local `main` = `e349ca5`; GitHub/origin `main` = `ae8b4d3`; local is **6 commits
  ahead**: `46979af`, `bf2b133`, `387c38c`, `e1377e8`, `be62c3d`, `e349ca5`.
- **4 tracked dirty files** (+289/−51): `src/Imperium.Core/RiskClassifier.cs`,
  `src/Imperium.Daemon/CommandDispatcher.cs`, `src/Imperium.Daemon/WindowManager.cs`,
  `tests/Imperium.Risk.Tests/Program.cs`.
- **17 untracked files**: recipe scripts, snapshot images, and demo images
  (e.g. `recipes/gmail-attachment*.ps1`, `recipes/next-task-batch.md`,
  `recipes/snap-*`, repo-root demo images).
- Known defect in the dirty tree: `CommandDispatcher.cs` contains widespread
  UTF-8 mojibake in comments and string literals.

**Decision:** the dirty shared `main` tree is left **untouched**. All sprint work
happens in dedicated worktrees/branches (Section 3). *Why:* the WIP is not yet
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
- Daemon working set **under 100 MB**.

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
  **under-3-second batch target**.

These are background context for the target in Section 3. They are not results.
No latency or memory figure from these files is claimed as measured here.

## 6. To be updated after results (pending — do not treat as decided)

The following will be appended only when the responsible agent reports verified
results. Until then they are **open**, not decisions:

- Windows Coder: defects fixed, commits, before/after test counts.
- Linux Coder: defects fixed, commits, before/after Linux/Risk test counts;
  live AT-SPI validation status.
- Tester: baseline and final measurements — test totals per suite, safe-demo
  latency (mechanical vs. human approval time stated separately), daemon working
  set idle and under load vs. the 100 MB target.
- PenTester: adversarial findings and any failing tests committed.
- Quality Checker: Pass/Revise verdicts for diff A and diff B, then per-branch verdicts.
- Integration decision: which branches merge, in what order, and any follow-up fixes.
- Final verdict against the Section 3 target: green tests, demo speed, daemon
  memory — each stated with its measured number or explicitly marked unmeasured.

## 7. How this document is maintained

- Append facts and the *why* behind each decision; do not rewrite history here.
- Dates in UTC. Numbers only from executed commands, with the command named.
- Corrections are appended as dated entries, not silent edits.
