# Imperium.GateAttack.Tests

Adversarial safety-gate suite (PenTester). Standalone console harness; no production code.

## Run

```
dotnet run -c Release --project tests/Imperium.GateAttack.Tests/Imperium.GateAttack.Tests.csproj
dotnet run -c Release --no-build --project tests/Imperium.GateAttack.Tests/Imperium.GateAttack.Tests.csproj -- --mode regression|observe
```

Default mode is `regression`:

- exit `0`: every attack `[HELD]`, every guard `[GUARD-PASS]`, no harness error, no unsupported check.
- exit `1`: at least one `[BYPASS]` or `[ASSERTION-FAIL]` (security assertion / guard failure).
- exit `2`: no bypass/assertion failure, but a `[HARNESS-ERROR]` or `[UNSUPPORTED]` check remains.
- `--pure`: runs only the pure classifier/detail checks (C1–C9; no windows/focus/input); dispatcher checks are omitted, not reported unsupported.
- `--mode observe`: always exit `0` (for known-vulnerable historical snapshots); counts are still printed.

Summary line: `GATEATTACK SUMMARY: mode=... total=.. held=.. bypass=.. guard_pass=.. assertion_fail=.. harness_error=.. unsupported=..`

## Isolation

The suite never reads configuration from, writes, or restores `%LOCALAPPDATA%\Imperium`:

- `PolicyGuard` is created via `RuntimeHelpers.GetUninitializedObject` (no constructor) and its fields are initialized in memory.
- When `CommandDispatcher` exposes `TelemetryPathOverride` / `LocalModelConfigOverride` (e.g. `55e6d9e`+), they are set to a temp telemetry file and an in-memory local-model config.
- Without those seams, dispatcher tests run only if `ImperiumDefaults.DataDir` is redirected to a temp directory by the snapshot harness (`IMPERIUM_GATEATTACK_TEMPDIR`); otherwise they are reported `UNSUPPORTED` and nothing is dispatched.
- Live `policy.json`, `local-model.json`, `telemetry.jsonl`, `session.json` are never read as configuration or stamps, never written, never restored; isolation is verified structurally instead (and externally by Tester's before/after hashes).

## Headless mode

`--pure` runs only the pure classifier/detail checks (no windows, no focus, no clicks/keys, no dispatcher): `dotnet run -c Release --no-build --project tests/Imperium.GateAttack.Tests/Imperium.GateAttack.Tests.csproj -- --pure`. Safe to run while the desktop is in use.

## Checks

- `C1`–`C6`: pure classifier checks (labels, keys, search dangerous labels, B3 zero-width, B4 dialog close, W4 search batch).
- `C7` (B8a): invisible filler/tag chars in destructive/password labels must Confirm.
- `C8` (B8b): non-ASCII separator variants of `Sign out`/`Log out` must Confirm.
- `C9` (B9): launch approval summary/detail must not truncate args and hide the payload.
- `D0`–`D14`: dispatcher checks — baseline dangerous click, find-first delete, cancel ownership, BlockedApps, approved pick, and findings B1–B7 and W1–W5.
- `G1`–`G4`: guards for legitimate allowed behavior (safe click, approved click, depth-3 nested batch, approved unchanged-focus type).

W1–W5 are reported `UNSUPPORTED` on revisions where `RiskClassifier.KnownCommands` has no `search` (base `e349ca5`).

## Snapshot testing (historical trees without seams)

See `docs/security/2026-12-28-gate-attack-report.md` for the exact snapshot procedure and results. Legacy snapshots (base `e349ca5`, dirty WIP, `5990393`) were run from temp copies where a one-line test-only shim in `ImperiumDefaults.DataDir` adds `Environment.GetEnvironmentVariable("IMPERIUM_GATEATTACK_TEMPDIR") ?? Path.Combine(...)` (temp copies only; never committed). `55e6d9e` ran from an unmodified snapshot using its real seams.
