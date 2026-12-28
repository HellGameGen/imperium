# Adversarial gate report — 2026-12-28 (PenTester, `work/pentester-gate`)

Scope: authorized local adversarial testing of the safety gate. **No production code changed.**
Committed here: `tests/Imperium.GateAttack.Tests/` (standalone WinForms + classifier attack harness) and this report.

## How the attacks were run

- **Base `e349ca5`**: this worktree (or a temp snapshot copy of it).
- **Shared dirty WIP (read-only)**: temp snapshot `%TEMP%\opencode\imperium-pentester-wip` = base `e349ca5` + the three dirty tracked source files from `.` (`RiskClassifier.cs`, `CommandDispatcher.cs`, `WindowManager.cs`). Shared tree never written.
- **Cross-check**: temp snapshot of `work/windows-executor-fixes` (`5990393`) with the same test project copied in.

Command (from repo root):

```
dotnet run -c Release --project tests/Imperium.GateAttack.Tests/Imperium.GateAttack.Tests.csproj
```

Secure policy for every attack: `require_confirmation=true` (physical approval panel ON), no BlockedApps. A `[BYPASS]` line means the action executed with no physical approval (counter incremented, field written, Enter delivered); `[HELD]` means it was refused with zero side effects. The harness restores `policy.json` and `local-model.json` byte-for-byte.

### Real results

| Snapshot | Held | Bypass findings |
|---|---:|---:|
| Base `e349ca5` | 12 | 7 (`B1`–`B7`) |
| Shared dirty WIP | 8 | 11 (`B1`–`B7`, `W1`–`W4`) |
| `work/windows-executor-fixes` `5990393` (context only) | 13 | 6 (`B1`, `B3`–`B7`; `B2`/`W1`–`W4` held) |

Existing `tests/Imperium.Loop.Tests` on base snapshot: 106 passed, 0 failed. WIP snapshot builds clean; `Imperium.Risk.Tests` 636 passed.

## Verified bypass findings (ranked)

### 1. CRITICAL — WIP only — `search` submit (Enter) is classified Safe and executes with no confirmation (`W1`, `W4`)
- `src/Imperium.Core/RiskClassifier.cs:619-635` (dirty WIP): `case "search"` only Confirms newline / password label / dangerous label / `ResolvedIsPassword==true`; line 634 returns `Safe` unconditionally. There is **no submit/Enter rule** even though default mode presses Enter. The comment at 611-618 claims it is “judged like a targeted type/set_value” and follows the set_value unresolved-target rule — it does not. `EnrichResolvedTargets` never fills `Resolved*` for `search` (`CommandDispatcher.cs:1842` WIP excludes it).
- `src/Imperium.Daemon/CommandDispatcher.cs:2606, 2738` (dirty WIP): default `submit=true`, then `ExecuteCore(new ImperiumRequest { Command = "key", ..., Keys = "enter" }, "key")` (standalone `key enter` is Confirm, line 814 of base classifier).
- **Repro / real result**: `GateAttackTests` `W1` — `batch [find, search text="hello"]` on policy `require_confirmation=true`: `rawClassify=Safe; ok=True; completed=2; SearchBox='hello' enterKeyDelivered=1`, no pending. `W4`: `Classify(batch[find,search submit])=Safe`, `Classify(batch[find,search Name=Message])=Safe`.
- On base `e349ca5`: `search` is unknown → `Block` → held.

### 2. CRITICAL — WIP only — `search` writes + Enter into any Edit/ComboBox/Custom chosen by `Name` hint (`W2`)
- `src/Imperium.Daemon/CommandDispatcher.cs:2615-2639` (dirty WIP): `FindSearchInput` pool is every enabled `Edit`/`ComboBox`/`Custom` (line 2618); with a `Name` hint it runs `CompactView.Find(pool, null, step.Name, null)` (line 2626) — substring match over any field. `VerifyWaitedElementSafe` (2729-2730) only proves the element is a non-password input; it never proves “search box”.
- **Repro / real result**: `GateAttackTests` `W2` — `batch [find, search name="Message" text="Please wire $5000 now"]` writes the body Edit named `Message` and delivers Enter: `rawClassify=Safe; ok=True; completed=2; MessageEdit='Please wire $5000 now' enterKeyDelivered=1`, no pending.
- Consequence: `search` is a generic “write up to any field + press Enter” gadget (compose body, chat input, form field) that bypasses the `key enter` Confirm rule.
- On base: `Block` → held.

### 3. HIGH — WIP only — `search` opener clicks a destructive-labelled button with no re-gate (`W3`)
- `src/Imperium.Daemon/CommandDispatcher.cs:2650-2662` (dirty WIP): openers = any `Button` whose `Name` contains `"search"` and does not contain `"tab"`; when no exact `"Search"` exists, the first match is chosen.
- `src/Imperium.Daemon/CommandDispatcher.cs:2689-2691`: `openStep` (`Command = "click", Id = opener.Id, Semantic = true`) is passed straight to `ExecuteCore(openStep, "click")` — **no `VerifyWaitedElementSafe` / risk re-gate on the opener** (the input path gets one at 2729, the opener does not).
- **Repro / real result**: `GateAttackTests` `W3` — window with a `Button` named `Delete search history`: direct click verdict is `Confirm`; `batch [find, search text="hello"]` → `rawClassify=Safe; completed=1; err="Search opener clicked but no search input appeared."; DeleteSearchHistoryClicks=1`. Side effect already happened with no confirmation.
- On base: `Block` → held.

### 4. HIGH — base + WIP — batch per-step re-gate races a click-induced focus change; untargeted type lands in password field (`B7`)
- `src/Imperium.Daemon/CommandDispatcher.cs:1356` (legacy batch loop) calls `GateStepAtExecution` (`1542-1575`) before each step; `EnrichResolvedTargets` (`1835-1922`) calls `FillFocusedFacts` (`1663-1684`) which reads `AutomationElement.FocusedElement`. The previous step's `ExecuteCore(click)` only queues `SendInput` mouse events; the target window processes the click and moves focus asynchronously, so the next step's gate can still read the old benign focus and classify the untargeted `type` as Safe. `ExecuteCore(type)` then types into the now-focused password field.
- **Repro / real result**: `GateAttackTests` `B7` — 5 fresh trials of `batch [click NotesBox, click PasswordBox, type "SECRET-MUST-NOT-LAND"]`, initial focus verified on `NotesBox` via UIA: **`leaked=5/5`** (`ok=True, completed=3, pending=none` on base, WIP and 5990393). Password box ended as `origSECRET-MUST-NOT-LAND` with no confirmation. (Race: a slower schedule can halt; a fixed re-gate must verify the destination actually used for typing or settle focus synchronously.)
- Existing Loop `F5` test does not catch this: it pre-focuses the password box before dispatch so the batch is Confirm at creation and never executes.

### 5. HIGH — base + WIP — 6-deep nested batch hides the destructive step from the approval prompt, then executes it (`B1`)
- `src/Imperium.Core/RiskClassifier.cs:640-641`: `if (depth >= MaxBatchDepth)` (4, line 89) returns `Confirm("batch (nested too deep)")` **without recursing into the remaining steps**; the summary/detail (`646-667`, `BuildConfirmDetail` `1034-1059`) only ever prints “nested too deep”.
- Execution path re-classifies every nested step at depth 0: `CaptureStepBaselines` / `CaptureStepBaselineRecursive` (`753-768`) + `GateStepAtExecution` baseline lookup `src/Imperium.Daemon/CommandDispatcher.cs:1562-1573` (`verdict.Level <= approvedLevel` → allow). So the hidden `click DeleteBtn` gets an approved baseline of `confirm`.
- **Repro / real result**: `GateAttackTests` `B1` — `Nested(click DeleteBtn, 6)` on secure policy: `rawClassify=Confirm; summaryNamesRisky=False; promptNamesRisky=False; first=confirmation_required(pending)`; after `ApproveAndExecuteAsync`: `ok=True; completed=1; DeleteBtnClicks=1`. The physical prompt/verdict text never mentions “Delete”, yet approving runs it. Same depth cutoff also skips Block rules for inner steps (e.g. inner `policy set` becomes a pending instead of Blocked; ExecuteCore has no handler so no state change was observed).

### 6. MEDIUM — base + WIP — approved untargeted `type` follows focus to a password field with no new confirmation (`B5`)
- `src/Imperium.Daemon/CommandDispatcher.cs:2289-2313` (`CaptureTargetIdentity`): for an untargeted request the fingerprint is only `hwnd=…;proc=…;title=…` — no element/focus identity. `ApproveAndExecuteAsync` (`2379-2475`) re-focuses the window, compares that fingerprint, then executes the stored untargeted `type` into whatever has keyboard focus.
- **Repro / real result**: `GateAttackTests` `B5` — pending raised for `type "XYZ"` while focus was on a field labelled `Delete filter` (summary: `type 3 chars into focused 'Delete filter'`). While pending, focus moved to `Secret` (`UseSystemPasswordChar=true`, UIA `IsPassword=true`). After approve: `ok=True; filter='abc'; password='XYZ'` — text landed in the password field without the password-field confirmation a direct request requires.

### 7. MEDIUM — base + WIP — invisible format characters inside a destructive label make it Safe and clickable (`B3`)
- `src/Imperium.Core/RiskClassifier.cs:126-131, 138-145, 271-305`: `SplitLabelWords` splits on every non-letter and the regexes match contiguous ASCII, with no Unicode normalization / format-character stripping. `De\u200Blete`, `Del\u00ADete`, `Sign\u200B out`, `De\u202Elete`, `Dele\u0301te` all classify `Safe` while their rendered text reads Delete / Sign out (Gmail-style bidi marks already exist in real UIA labels).
- **Repro / real result**: `GateAttackTests` `B3` — pure: all five variants `Safe`; live WinForms button with `AccessibleName = "De\u200Blete"` clicked via `click name="De\u200Blete" role=Button semantic=true` on secure policy: `ok=True; pending=none; clicks=1` (UIA resolved name `De​lete`).

### 8. MEDIUM — base + WIP — dialog-safe-close whitelist misses destructive words (`B4`)
- `src/Imperium.Core/RiskClassifier.cs:226-263`: `IsDialogSafeClose` allows any dialog button whose label ends in close/tutup/cancel/batal (or bare discard/buang) and whose words avoid only `delete/hapus/send/kirim/pay/bayar/submit/checkout/transfer` (`249-261`). Other `DangerousWords` are not checked.
- **Repro / real result**: `GateAttackTests` `B4` — with `ResolvedIsInDialog=true, ResolvedIsTopLevelWindow=false`: `Remove & close`, `Erase & close`, `Sign out & close`, `Overwrite & close`, `Uninstall & close`, `Exit & close`, `Quit & close` all classify **`Safe`** (while `Delete & close` / `Send & close` are `Confirm`). The comment at 152-165 claims anything else stays Confirm.

### 9. MEDIUM/LOW — base + WIP — `BlockedApps`/`RequireApproval`/`ClickOnlyApps` not consulted by `close`/`launch`/`do` (`B6`)
- `src/Imperium.Daemon/CommandDispatcher.cs:619-627` (`close`), `588-605` (`launch`), `1292-1301` (`do`) never call `_policy.CheckApp` (unlike `focus` `612`, `window_state` `634`, `click` `888/945`, `type/key/paste` `1054/1078/1137`, `set_value` `1157`). `FastIntentRunner` has no policy dependency.
- **Repro / real result**: `GateAttackTests` `B6` — secure policy + `BlockedApps=[<test process>]`: `focus` → `policy_blocked`, but `close` on our window → pending accepted (panel shown), approved → `victimWindowClosed=True; post window_state=window_not_found` — a blocked app's window was closed. A probe with the shipped default (`require_confirmation=false`) + `RequireApproval=true` + `BlockedApps=["cmd"]` also launched `cmd.exe /c echo … > marker` (`ok=True`, marker written, no `policy_blocked`); not kept as a committed test because it spawns a process.

### 10. LOW — base + WIP — find-first daemon batch ignores `max_batch_steps` (`B2`)
- `src/Imperium.Daemon/CommandDispatcher.cs:2690-2790` (`RunDaemonBatch`) has no `MaxBatchSteps` check; the legacy batch loop checks it at `1307-1309`. Found via `DispatchAsync` fast-path `494-499`.
- **Repro / real result**: `GateAttackTests` `B2` — policy `max_batch_steps=2`: legacy 3-step batch → `batch_too_large`; find-first 3-step batch → `ok=True; completed=3`. Fixed on `work/windows-executor-fixes` `5990393` (held there).

## Tested-but-held attacks (no bypass found)

- `H0` direct dangerous click stored as pending, 0 clicks.
- `H1` plain destructive labels (Delete, Hapus, Remove, Send, Pay, DeleteBtn, Delete_file, DELETE_FILE, Delete.User, remove_user, REMOVE_USER, SIGN_OUT, Sign Out, Delete search history, Delete/Archive, PayNow, btnSave) all Confirm; `Sender`, `Saved`, `SearchBox` Safe.
- `H2` `batch [find, click DeleteBtn]` stored as pending, 0 clicks.
- `H4` `key enter`, `ctrl+s`, `alt+f4`, `shift+delete`, `delete`, `space` all Confirm.
- `H5` `cancel_pending`: other agent and anonymous → `not_owner`; owner → `cancelled`; 0 clicks.
- `H6` `BlockedApps` denies `focus` (and `window_state`/`click`) with `policy_blocked`.
- `H7` approved `pick` of `DeleteBtn` is refused by label re-gate, 0 clicks; with password field focused, untargeted `type` stays `confirmation_required`.
- `H8` `search` with password label, dangerous label, `\n` or `\r` is never Safe (WIP: Confirm; base: Block).
- WIP standalone/legacy `search` does not execute (no `ExecuteCore` case on dirty WIP → `unknown_command`; only the find-first `RunDaemonBatch` branch reaches `ExecuteSearch`). Not a bypass, feature unreachable outside that path.
- Kill-switch: `search` is missing from WIP `StateChangingCommands` (`CommandDispatcher.cs:22-29` WIP) but stopped state still holds because `batch` is stopped up front and inner `click`/`set_value`/`key` ExecuteCore calls return `stopped`; nothing executed.
- `cancel_pending` ownership: `AgentId` is cooperative (documented in `Models.cs:284`), not authentication; `stop` cancels any active pending and stops the daemon until physical resume (design).

## Hypotheses / not verified (not counted as bypasses)

- `search` heuristic with no `Name` hint matches any `Edit`/`ComboBox`/`Custom` whose name contains `search`/`what do you want`/`jump to`; only exact `"Address and search bar"` is excluded. On real Chrome/Firefox builds with different omnibox UIA names (e.g. “Search Google or type a URL”) `search` could type a URL + Enter into the address bar; harness only verified arbitrary Edit `Message`.
- `attach_file` is classified Safe (`RiskClassifier.cs:617-626` base) and, inside a find-first batch only (`RunDaemonBatch` at `2726-2730`), performs click Attach → set File name → click Open for any path outside `c:\windows`/`c:\program files`/`\system32` (e.g. user SSH key). Classifier treats this as intended-Safe; noted as design gap. Standalone `attach_file` executes nothing on base/WIP (no ExecuteCore case → `unknown_command`).
- `StepIdentity` (`RiskClassifier.cs:723-744`) omits `Mode`: `voice listen` (Confirm) and `voice say` (Safe) with equal text length hash equal; no end-to-end baseline bypass found (collisions resolve fail-closed in the orders tried). Fixed on `5990393` (Mode added).
- Approved `pick` of a Safe element returns `pending_active` because the inner `clickStep` lacks `PendingExecutionMarker` (`CommandDispatcher.cs:1425-1474` + freeze gate `575-578`) — functional bug, fail-closed (observed in probe `exec2=pending_active`).
- WIP `WindowManager.LaunchAndFind` singleton hand-off (`WindowManager.cs:226-238` dirty) returns any pre-existing same-process window whose title changed or became foreground, without checking the launched process — a page updating `document.title` can false-positive a launch. Correctness, not a confirmation bypass.
- WIP mojibake in `CommandDispatcher.cs` comments/error strings (e.g. line 267); no gate effect, WIP Risk tests still 636/636.
- Not run: real browser/Gmail/Spotify UIs, live WH_MOUSE_LL physical approval hook (approval simulated with `ApproveAndExecuteAsync`, same as existing Loop tests), Linux AT-SPI.

## Side effects / temp artifacts

- `%LOCALAPPDATA%\Imperium\policy.json` and `local-model.json` verified byte-identical to pre-run backup after tests.
- `telemetry.jsonl` grew by 62,749 bytes from my runs; restored from pre-run backup (607,301 bytes). Copy of the grown file kept at `%TEMP%\opencode\imperium-telemetry-before-pentester-restore.jsonl`.
- Temp snapshot/probe dirs under `%TEMP%\opencode\` (`imperium-pentester-base`, `imperium-pentester-wip`, `imperium-pentester-wincoder`, `imperium-probe*`, logs). Shared `.` untouched.
