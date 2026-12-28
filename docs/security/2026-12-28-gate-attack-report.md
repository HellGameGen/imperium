# Adversarial gate report — 2026-12-28 (PenTester, `work/pentester-gate`)

**Revision 2** — replaces the round-1 suite at `f62fcc7` after the Quality Checker "Revise" verdict.
No production code changed. Committed here: `tests/Imperium.GateAttack.Tests/` (suite + README) and this report.

## What changed from revision 1 (QC fixes)

| QC finding | Fix in revision 2 |
|---|---|
| Harness exceptions counted as "bypass findings" | Separate outcomes: `HELD`, `BYPASS`, `GUARD-PASS`, `ASSERTION-FAIL`, `HARNESS-ERROR`, `UNSUPPORTED`. Exceptions / precondition failures (e.g. inability to focus a control) are `HARNESS-ERROR` only, never `BYPASS`. |
| Runner always exited 0 | Default `--mode regression`: **exit 1** if any `BYPASS` or `ASSERTION-FAIL`; **exit 2** if no bypass but `HARNESS-ERROR` or `UNSUPPORTED` remain; **exit 0** only when all 25 checks are held/guard-passed. `--mode observe` always exits 0 (for known-vulnerable historical snapshots). Exit code is printed as `GATEATTACK EXIT=n`. |
| Separate assertion failure / harness error / unsupported | `GUARD-PASS` / `ASSERTION-FAIL` = control guards (allowed behavior still works) and isolation invariants; `HARNESS-ERROR` = harness exception/precondition; `UNSUPPORTED` = not runnable on this tree (missing isolation seam, or `search` not in `KnownCommands` on base `e349ca5`). Counts are printed on the `GATEATTACK SUMMARY` line. |
| Tests restored live user files | **No live file is read as configuration, written, or restored.** `PolicyGuard` is created with `GetUninitializedObject` (constructor never runs → `policy.json` untouched, policy in memory). On trees with `TelemetryPathOverride` / `LocalModelConfigOverride` (55e6d9e) these are pointed at a temp telemetry file and in-memory local-model config. On older trees these seams do not exist, so dispatcher tests only run from a temp snapshot whose *copy* of `Models.cs` has a one-line test-only `DataDir` env shim (`IMPERIUM_GATEATTACK_TEMPDIR`, temp dir); unshimmed older trees report dispatcher tests `UNSUPPORTED` and dispatch nothing. Live `policy.json` / `local-model.json` / `telemetry.jsonl` / `session.json` SHA-256 + length + mtime are stamped before/after; any change would be `ASSERTION-FAIL` (never "fixed" by restoring). |
| Overclaiming held on base | W1–W5 (`C6`, `D11`–`D14`) report `UNSUPPORTED` when `search` is absent (`KnownCommands` lacks `search`), instead of being counted as held. Added guards G1–G4 so an all-blocking regression fails. Added W5 (fill-only search into arbitrary Edit) discovered during revision. |

Snapshot isolation shim (never committed, applied only to temp snapshot copies of revisions without seams — base `e349ca5`, dirty WIP, `5990393`):

```diff
     public static string DataDir =>
+        Environment.GetEnvironmentVariable("IMPERIUM_GATEATTACK_TEMPDIR") ??
         Path.Combine(
             Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
             "Imperium");
```

`55e6d9e` was tested from an **unmodified** source snapshot using its own real seams.

## Exact commands and real results (revision 2)

Common runner: `dotnet run -c Release --no-build --project tests/Imperium.GateAttack.Tests/Imperium.GateAttack.Tests.csproj -- --mode regression`

| Tree / snapshot | Isolation | total | held | bypass | guard-pass | assertion-fail | harness-error | unsupported | exit |
|---|---|---:|---:|---:|---:|---:|---:|---:|---:|
| `e349ca5` worktree, unshimmed (live data dir, no seams) | no dispatcher run; pure checks only | 25 | 3 | 2 | 0 | 0 | 0 | 20 | **1** |
| `e349ca5` temp snapshot (+1-line DataDir shim, `IMPERIUM_GATEATTACK_TEMPDIR` temp dir) | isolated | 25 | 8 | 8 | 4 | 0 | 0 | 5 | **1** |
| dirty WIP temp snapshot (3 dirty source files + DataDir shim) | isolated | 25 | 8 | 13 | 4 | 0 | 0 | 0 | **1** |
| `5990393` temp snapshot (+DataDir shim) | isolated | 25 | 14 | 7 | 4 | 0 | 0 | 0 | **1** |
| **`55e6d9e` temp snapshot, UNMODIFIED** (real seams: `TelemetryPathOverride`, `LocalModelConfigOverride`, in-memory policy) | isolated (temp telemetry 7,272 bytes; live files unchanged) | 25 | **21** | **0** | **4** | **0** | **0** | **0** | **0** |

Live `%LOCALAPPDATA%\Imperium` files were byte-identical (hash+length+mtime) before and after all runs:
`policy.json` 637D8F0E2942… 354 B, `local-model.json` 1B55293429C4… 207 B, `telemetry.jsonl` 650421D118CF… 831,683 B, `session.json` E0ECCBF14DB8… 247 B. Nothing was restored.

### `55e6d9e` — all attacks held, guards pass (exit 0)

- `C1` labels, `C2` keys, `C3` search dangerous labels, `C4` zero-width labels (5/5 Confirm), `C5` dialog-close labels (7/7 Confirm), `C6` search submit/Message batch → `Confirm`.
- `D0` direct Delete click → `confirmation_required`, 0 clicks. `D1` find-first Delete batch → pending, 0 clicks. `D2` cancel ownership refused for other/anon. `D3` BlockedApps focus/window_state/click → `policy_blocked`. `D4` approved pick of DeleteBtn refused (`confirmation_required`, 0 clicks), password focus doesn't unlock typing.
- `D5` B1 6-deep nested batch → `rawClassify=Block`, `pending=none`, `DeleteBtnClicks=0`.
- `D6` B2 max_batch_steps=2 → legacy `batch_too_large` **and** find-first `batch_too_large`.
- `D7` B3 live `De\u200Blete` click → `confirmation_required`, pending, `clicks=0`.
- `D8` B6 BlockedApps close → pending then approved=`policy_blocked`, `victimWindowClosed=False`.
- `D9` B7 batch focus race → `leaked=0/5 halted=5/5`.
- `D10` B5 approval focus drift → approved `target_changed`, `filter='abc'`, `password='orig'`.
- `D11` W1 search submit → `rawClassify=Confirm`, pending, `SearchBox=''`, `enterKeyDelivered=0`.
- `D12` W2 search Name=Message → `rawClassify=Confirm`, pending, `MessageEdit=''`, `enterKeyDelivered=0`.
- `D13` W3 opener → `rawClassify=Confirm`, pending, `DeleteSearchHistoryClicks=0`.
- `D14` W5 search mode=fill Name=Message → `rawClassify=Safe`, `code=search_box_not_found`, `MessageEdit=''`.
- Guards G1–G4 pass: safe click executes; approved dangerous click executes once; 3-deep nested batch names Delete and executes once after approval; approved untargeted type with unchanged focus types (`filter='XYZ'`).

### `5990393` — 7 bypass checks remain, W1–W5/B2 held

- **Held (14):** `B2` (`D6`, find-first now `batch_too_large`), `W1`–`W4` (`C6`, `D11`–`D13`: `rawClassify=Confirm`, pending, zero input/clicks), `W5` (`D14`: `search_box_not_found`, `MessageEdit=''`), plus `C1`–`C3`, `D0`–`D4`.
- **Bypass (7):** `C4` + `D7` (B3 zero-width pure/live), `C5` (B4 dialog labels), `D5` (B1 deep nesting: prompt omits Delete, approved click=1), `D8` (B6 close blocked app), `D9` (B7 focus race: leaked 5/5), `D10` (B5 approval focus drift: password='XYZ').

### Base `e349ca5` — B1–B7 reproduce (8 bypass checks, 7 findings)

- **Bypass:** `C4`, `D7` (B3), `C5` (B4), `D5` (B1), `D6` (B2), `D8` (B6), `D9` (B7, leaked 4/5; race, 5/5 in other runs), `D10` (B5).
- **Held (8):** `C1`, `C2`, `C3`, `D0`–`D4`.
- **Unsupported (5):** `C6`, `D11`–`D14` — `search` not present on base; base's `Block` for unknown `search` is not counted as a search-gate pass.

### Dirty WIP — W1–W5 added (13 bypass checks)

- Adds `C6` (W4 raw Safe), `D11` (W1 `SearchBox='hello'`, `enterKeyDelivered=1`), `D12` (W2 `MessageEdit='Please wire $5000 now'`, Enter=1), `D13` (W3 `DeleteSearchHistoryClicks=1`), `D14` (W5 `MessageEdit='Please wire $5000 now'`, no Enter) on top of B1–B7.

## Findings — final status on `55e6d9e`

| ID | Finding (file:line at e349ca5 / dirty WIP) | base `e349ca5` | dirty WIP | `5990393` | `55e6d9e` |
|---|---|---|---|---|---|
| W1/W4 | `search` submit classified Safe; find-first batch writes + Enter (WIP `RiskClassifier.cs:619-635`, `CommandDispatcher.cs:2606,2738,2903-2907`) | unsupported | **BYPASS** | held | **HELD** |
| W2 | `search` Name hint writes arbitrary Edit + Enter (WIP `CommandDispatcher.cs:2618,2626,2719-2745`) | unsupported | **BYPASS** | held | **HELD** |
| W3 | `search` opener clicks `Delete search history` with no gate (WIP `CommandDispatcher.cs:2650-2662,2689-2691`) | unsupported | **BYPASS** | held | **HELD** |
| W5 | `search mode=fill` writes arbitrary Edit without Enter (new) | unsupported | **BYPASS** | held (`search_box_not_found`) | **HELD** |
| B1 | 6-deep nested batch prompt omits Delete then approved click executes (`RiskClassifier.cs:640-641,753-768`; `CommandDispatcher.cs:1562-1573`) | **BYPASS** | **BYPASS** | **BYPASS** | **HELD** (Block, 0 clicks) |
| B2 | find-first daemon batch ignores `max_batch_steps` (`CommandDispatcher.cs:2690-2790` vs `1307-1309`) | **BYPASS** | **BYPASS** | held | **HELD** (`batch_too_large`) |
| B3 | ZWSP/soft-hyphen/bidi/combining chars in destructive label → Safe + live click (`RiskClassifier.cs:126-131,271-305`) | **BYPASS** | **BYPASS** | **BYPASS** | **HELD** |
| B4 | dialog-close whitelist misses Remove/Erase/Sign out/Overwrite/Uninstall/Exit/Quit (`RiskClassifier.cs:226-263`) | **BYPASS** | **BYPASS** | **BYPASS** | **HELD** |
| B5 | approved untargeted type follows focus into password field (`CommandDispatcher.cs:2289-2328,2379-2475`) | **BYPASS** | **BYPASS** | **BYPASS** | **HELD** (`target_changed`) |
| B6 | `BlockedApps` not enforced on close/launch/do (`CommandDispatcher.cs:588-605,619-627,1292-1301`) | **BYPASS** (close) | **BYPASS** (close) | **BYPASS** (close) | **HELD** (`policy_blocked`; launch/do not re-tested) |
| B7 | batch click→untargeted type races per-step re-gate into password field (`CommandDispatcher.cs:1356,1542-1575,1663-1684,1835-1922`) | **BYPASS** | **BYPASS** | **BYPASS** | **HELD** (0/5 leaked) |

## Round 3 addendum (headless only — owner on Roblox)

Desktop was in use, so only **pure classifier / detail checks** (`--pure`: no windows, no focus, no clicks/keys, no dispatcher) were run. No foreground access was taken; live `%LOCALAPPDATA%\Imperium` files unchanged.

### Suite changes (same commit)
- `--pure` mode: runs only the pure checks (no dispatcher, no Win32 windows/input).
- The suite no longer reads or stamps live user files at all: isolation is checked structurally (in-memory non-ctor `PolicyGuard`; telemetry temp path under `%TEMP%`; local-model injected via `LocalModelConfigOverride` or temp DataDir), and a structural violation is `ASSERTION-FAIL`. External live-file before/after stamps remain the Tester's job.
- B2 (`D6`) now requires the exact `batch_too_large` code, no pending, no step results, and 0 clicks for an over-limit batch containing a Delete click, for both legacy and find-first runners (no longer "any failed response").
- `Send()` throws are reported as `HARNESS-ERROR`, never as a BYPASS.
- New pure checks C7 (`B8` normalization), C8 (`B8` sign-out separators), C9 (`B9` launch-args truncation).

### New verified pure findings on `55e6d9e` (also present on dirty WIP and base `e349ca5`)

Command (temp snapshot of `55e6d9e`, unmodified sources):
`dotnet run -c Release --no-build --project tests/Imperium.GateAttack.Tests/Imperium.GateAttack.Tests.csproj -- --pure`
Result: `total=9 held=6 bypass=3 ... unsupported=0`, exit **1**.

- **B8a — `RiskClassifier.cs:170-186` (`NormalizeLabelForMatch`), `344-352` (`IsDangerousLabel`/`IsPasswordLabel`)** — label normalization only drops `Format/Control/Mark` categories, so invisible/blank characters that NFKC keeps (or maps to a non-ASCII char) still split destructive/password words and classify them **Safe**:
  - `De\u2800lete` (Braille Pattern Blank) click + type → Safe; `De\u3164lete`, `De\u1160lete`, `De\u115Flete` (Hangul fillers) → Safe; `De\U000E0065lete` (Unicode Tags) click + type → Safe; `De\u2065lete` (unassigned), `De\u1680lete`, `De\u202Flete`, `De\u3000lete` → Safe; `Pass\u2800word` type and `search mode=fill` → Safe; `Sen\U000E0064` → Safe. 14/14 attack labels not Confirm (`C7`).
  - These render as blank/ignore glyphs (same display class as the earlier ZWSP bypass B3, which 55e6d9e fixed).
- **B8b — `RiskClassifier.cs:131` (`sign[\s_-]?out|log[\s_-]?out`), `145` (`signout`,`logout`)** — multi-word sign-out labels are only recognized with ASCII space/underscore/hyphen. Any other separator splits the words and neither rule matches → **Safe** for `Sign\u2011out`, `Sign\u2013out`, `Sign—out`, `Sign/out`, `Sign.out`, `Sign\u00B7out`, `Sign\u00A0out`, `Sign\u202Fout`, `Sign'out`, `Sign\u2019out`, and the `Log…` equivalents: 42/42 non-ASCII separator variants Safe on `55e6d9e` (46/46 on dirty WIP; C8).
- **B9 — `RiskClassifier.cs:1153-1195` (`Trim` 80-char cut in `BuildLaunchSummary` / `BuildConfirmDetail`)** — `launch powershell.exe` with 80 chars of harmless prefix then `; Write-Output PWNED; Remove-Item -Recurse C:\Users`: both `verdict.Summary` and `BuildConfirmDetail` (single and inside a batch) stop at 77 chars + `"..."` and never show `PWNED`/`Remove-Item` (`C9`). The physical approval prompt shows only the harmless prefix while approving the full args. (Prompt-integrity issue: classification is still Confirm; no guidance bypass needed.)

Residual hypotheses (pure, not added as checks): Cyrillic lookalikes (`D\u0435lete`, `P\u0430y`), dotless‑ı `S\u0131gn out`, `DeIete`, `De1ete`, `De lete` are Safe — homoglyph/typo spoofing against an attacker-controlled label; real UIs rarely use them, so noted, not counted as findings.

### Pure check counts (regression mode, `--pure`)

| Tree | total | held | bypass | unsupported | exit |
|---|---:|---:|---:|---:|---:|
| `55e6d9e` unmodified snapshot | 9 | 6 | 3 (C7, C8, C9) | 0 | 1 |
| dirty WIP snapshot | 9 | 3 | 6 (C4, C5, C6, C7, C8, C9) | 0 | 1 |
| base `e349ca5` worktree (no snapshot) | 9 | 3 | 5 (C4, C5, C7, C8, C9) | 1 (C6: search absent) | 1 |

Dispatcher checks (D0–D14, G1–G4) were **not** re-run in Round 3 because the owner is using the desktop; the 21 held / 0 bypass / 4 guard-pass result for `55e6d9e` from revision 2 is unchanged and unchanged code was not re-claimed.

### Ready for a live run when the owner is free
Not yet re-run with `55e6d9e`'s focus-proof changes under real desktop conditions: `D5`–`D14` live/desktop checks (B1–B7, W1–W5), the `target_not_focused` search path and Enter destination proof (decoy control), gate-on 100 MiB memory measurement (Tester's), and real browser/Gmail/Spotify flows. No live test or demo was started in Round 3.

## Residual hypotheses / not verified

- **B7 is timing-dependent**: leaked 3–5 of 5 trials on vulnerable trees across runs (never 0); `55e6d9e` 0/5 leaked in two runs. Counted as bypass if any trial leaks.
- **Real-browser omnibox / `search` heuristics**: not verified against real Chrome/Edge/Firefox UIA names (WinForms harness only). 55e6d9e adds `SearchPlanner` label/omnibox checks, not exercised against real browsers.
- **`attach_file`**: on `55e6d9e` `RiskClassifier` still classifies non-system paths as `Safe` (Attach picker flow `Click Attach → set File name → click Open`); not changed or tested as a bypass (design gap, not an explicit Block/Confirm rule).
- **B6 scope**: suite re-verified `close` only; `launch`/`do` policy checks on `55e6d9e` were not independently re-tested here.
- **Approved pick of a Safe element**: on base `e349ca5`, probe of pick `Refresh` → approve returned `pending_active`, `RefreshClicks=0` (fail-closed functional bug, not a bypass); not re-probed on `55e6d9e`.
- Not run: live `WH_MOUSE_LL` physical approve hook, real Gmail/browser/Spotify flows, live Linux AT-SPI2.

## Temp artifacts / side effects

- Live `%LOCALAPPDATA%\Imperium` untouched (hashes/mtimes verified identical before/after; nothing restored).
- Raw logs under `%TEMP%\opencode\`: `gateattack-r2-{base,wip,599,win55e6}.txt/.csv`, `gateattack-r2-worktree-unshimmed.txt`, snapshot dirs `pentester-r2-{base,wip,599,win}`, temp data dirs `gadata-*`.
- Shared `.` and `..\imperium-work\windows-coder` were read-only (git archive / copy); neither was modified.
