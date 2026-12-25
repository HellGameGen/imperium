# Imperium

**Pre-release Windows desktop automation engine** on .NET 10 (`net10.0-windows`) with a shared safety gate (risk classifier + physical-confirmation overlay) and a minimal AT-SPI2 Linux executor. It exposes MCP stdio, HTTP, and a native CLI so it can be driven from multiple agent harnesses (Antigravity, Claude Code, Codex, Cursor, Gemini CLI, Windsurf, custom scripts).

> Built standalone — no dependency on any other skill installation.

## Status

**Pre-release — not yet verified on a real Windows desktop.** Do not treat Imperium as safe to run unattended. The gate logic (risk classification, pending-confirmation store, transport guard, D-Bus wire codec) is unit-tested on Linux; the Windows executor needs a real Windows session to verify, and the Linux executor needs a real desktop (AT-SPI2 bus) to verify. Review the gate code and test it yourself first.

## Tiered architecture (local-first, gate-locked)

Imperium is tiered so that the cheapest, most predictable layer handles what it can, and nothing escalates silently:

- **Tier 0 — deterministic (default).** Snapshot → Set-of-Marks `id`, batches, local wait engines, offline OCR/voice. No model involved; the agent picks ids itself. This is the normal path.
- **Tier 1 — local model (opt-in, off by default).** **LFM3-1.7B** (`LiquidAI/LFM3-1.7B-GGUF`, Q4_K_M, ~1.1 GB) runs as a **separate `llama-server` process** on a random free loopback port with `--api-key` + `--no-webui` (pin the GGUF SHA-256 first — see [Tier-1 local model](#tier-1-local-model-lfm3-17b-opt-in)). Imperium is only an OpenAI-compatible HTTP client — the daemon **never loads model weights** and stays under its 100 MB RAM budget; the model's ~1.3 GB VRAM delta lives in llama-server's process, not the daemon's. `imperium pick --instruction "Save button"` snapshots the window, sends the compact numbered element list (`id: role "name"`, labels sanitized: control/bidi/template tokens stripped, capped at 80 chars) to the model in **nothink** mode, requires llama.cpp json_schema output `{"id": N}` or `{"id": null}` (parser rejects everything else), validates the id exists in that snapshot, re-verifies the picked id against a fresh snapshot (same window/role/name, else `stale_snapshot`), then dispatches an ordinary by-id click **through the exact same gate** (RiskClassifier + physical-confirmation overlay). A destructive label (Delete/Send/Pay/…) picked by the model still requires the physical Approve — the model choosing a target never waives the gate. If the model is down, times out, replies invalidly, finds no match (`no_match`), hallucinates an out-of-snapshot id (`invalid_target`), or the snapshot went stale, `pick` fails honestly and clicks **nothing** — there is no guessed fallback.
- **Tier 2 — large API models (planner/escalation, external; opt-in, off by default).** The calling harness's own model plans and escalates; Imperium never calls a hosted API itself. Escalation stays disabled by default because it would send screen contents off-device to a third party — enable it only deliberately, per deployment.

Measured on the reference PC (element selection over 30 candidates, nothink): **LFM2.5-350M scored 0/10** — it is not viable as a picker. **LFM3-1.7B Q4_K_M** returned clean JSON with **~58 ms** nothink latency (thinking mode measured 1.0–1.5 s for no picker benefit, so Tier 1 is locked to nothink) and a **~1.3 GB VRAM delta**. Those measured figures are why Tier 1 is exactly this model and mode, and why the smaller 350M is not offered.

Enable/disable: `imperium local on|off|status` manages `%LOCALAPPDATA%\Imperium\local-model.json` (`enabled`, `base_url`, `model`, `timeout_ms`, `mode: nothink`, optional `api_key`; default `enabled=false`). The model is **not bundled** — install llama.cpp and the GGUF yourself (see [Tier-1 local model](#tier-1-local-model-lfm3-17b-opt-in)), then run the server separately.

## Tier-1 local model (LFM3-1.7B, opt-in)

```powershell
# 1) Install llama.cpp (https://github.com/ggml-org/llama.cpp releases) and
#    download the official GGUF: LiquidAI/LFM3-1.7B-GGUF, file LFM3-1.7B-Q4_K_M.gguf (~1.1 GB).
#    The model is NOT bundled with Imperium and is under the LFM Open License
#    (see the model card at huggingface.co/LiquidAI/LFM3-1.7B-GGUF) — review
#    its terms before use/redistribution.
#    Pin the file before use: verify its SHA-256 against the hash published
#    on the model card / release (Get-FileHash LFM3-1.7B-Q4_K_M.gguf) and
#    refuse to run the server on a mismatch — a swapped GGUF is arbitrary
#    code execution inside llama-server, outside Imperium's gate.
# 2) Run the server separately (Imperium never loads weights). Bind a
#    random free port with a random api key and no WebUI — never the
#    well-known 8080 without --api-key:
llama-server -m LFM3-1.7B-Q4_K_M.gguf -ngl 99 -c 8192 --host 127.0.0.1 --port <random-free-port> --api-key <random-key> --no-webui
# 3) Point the client config at that port/key (api_key is optional and is
#    sent as Authorization: Bearer), enable, and pick:
#    edit %LOCALAPPDATA%\Imperium\local-model.json -> base_url + api_key
imperium local on
imperium local status
imperium pick --instruction "Save button" --app notepad   # or: --hwnd <handle>
```

Config file: `%LOCALAPPDATA%\Imperium\local-model.json` — `enabled` (default `false`), `base_url` (`http://127.0.0.1:8080`), `model` (`lfm3-1.7b`), `timeout_ms` (5000), `mode` (`nothink`), `api_key` (optional; sent as `Authorization: Bearer` when set — match it to the server's `--api-key` flag). A corrupt config fails closed to disabled defaults. `imperium local status` probes `GET /health` on the model server. Any `pick` failure returns an honest code and clicks nothing; a successful pick that lands on a dangerous label returns `confirmation_required` like any other click.

Hardened pick contract:

- **Labels are dirty data.** Element names/roles come from whatever window is on screen — treat them as attacker-influenced. The prompt builder strips control characters, bidi overrides (U+202A–202E, U+2066–2069), and chat-template tokens (`<|...|>`), collapses whitespace, and caps every label at 80 characters before anything reaches the model.
- **Output is locked.** The client requests llama.cpp `response_format` json_schema `{"id": <int|null>}` (no other fields); the parser then accepts ONLY that bare shape — fences, prose, extra/duplicate fields, string/float/negative ids all reject as `local_model_invalid`. `{"id": null}` ("no element matches") is an honest `no_match` — the prompt orders the model to answer null instead of guessing.
- **Snapshot binding.** Before the picked click executes, a fresh snapshot of the same window must still show that id with the same sanitized role/name; any drift (element reused, label changed, window swapped) fails `stale_snapshot` and clicks nothing.

Honest limits — read before enabling:

- **A deceptive label can pass the gate.** The risk gate judges labels, and a button labelled "OK" that actually deletes can be clicked by a Safe-classified pick without physical confirmation. Tier 1 (and Tier 0) inherit this: the gate is only as truthful as the labels the app exposes. Prompt sanitization stops label injection into the model; it does not make a lying label honest.
- **License.** LFM weights are under the LFM Open License: commercial use is free only below USD 10M annual revenue; at/above that threshold a paid license is required. Check the current model card before any commercial deployment.
- **Tier 2 stays off.** Large-API escalation is opt-in and off by default because it would send screen contents (element labels, window titles) off-device to a third party. Imperium never enables it silently.

## Roadmap (cross-platform)

One protocol (MCP stdio + the `ImperiumRequest`/`ImperiumResponse` JSON shapes in `Imperium.Core`) and **one shared safety gate** on every platform: the same `RiskClassifier` + `PendingConfirmationStore` in `Imperium.Core`, exercised by the same gate test vectors (`tests/Imperium.Risk.Tests`, 337 tests) reused across executors. Platform executors differ only in how they read the UI tree and perform semantic actions — never in what they are allowed to do.

- **Windows** (`Imperium.Daemon`, UIA + Dynamic Island overlay): exists (compile-verified here with `EnableWindowsTargeting`; its Windows-only test suite `Imperium.Loop.Tests`, 68/68 checks, is built in CI), **not yet verified on a real Windows PC**. Do not treat as unattended-safe.
- **Linux** (`src/Imperium.Linux`, in progress): AT-SPI2 semantic-first over raw D-Bus (verified live against at-spi2-core 2.52/gedit: `Name` is a property; `GetRole`/`GetRoleName`/`GetState`/`GetInterfaces`/`GetChildren` are methods on `org.a11y.atspi.Accessible`; applications are the desktop root's children — the registry only registers events, there is no `GetApplications`/`GetRoot`), portal `RemoteDesktop` as a future fallback for raw input, and no physical-confirm channel yet (Confirm verdicts are stored, never executed). The minimal snapshot/click/set-value executor and its fake-data tests exist today; it still needs more verification on a real Linux desktop.
- **Android** (next): `AccessibilityService` for the node tree + semantic actions, fingerprint confirmation via `BiometricPrompt` as the physical-approve channel, distributed by **sideload** (Play policy does not allow this category of automation).
- **macOS / iOS** (later): macOS via Accessibility APIs; iOS last (no public automation API — needs jailbreak/entitlement research first).

Honest status: the Windows executor is complete code but unverified on real Windows; Linux is a working minimal subset; Android/macOS/iOS are design intent, not code. The gate logic is the same everywhere — that part is tested on Linux (440 Risk tests + 57 Linux tests; the Windows-only Loop suite carries 68 checks, compile-verified here with `EnableWindowsTargeting` — this change keeps the count at 68/68, run it on a real Windows desktop).

## Performance notes (pre-release, unverified)

Older numbers were measured once on the developer's machine (Windows,
2560×1440, Antigravity Electron app). They are **not** a reproducible public
benchmark (`bench/` currently holds only `benchmark-results.json`; the
small Node harnesses referenced in older revisions were never committed).
Treat any millisecond figures from that era as anecdotal. The daemon's
steady-state request path is in-process and typically finishes quickly;
always prefer MCP stdio (`imperium.exe --mcp`), HTTP, or WebSocket over a
fresh single-shot CLI process (which pays full CLR startup per call).

## Features

- **Harness support**:
  - **MCP stdio server** (`imperium.exe --mcp`) — tools for each daemon command + `imperium_pick`, zero external dependencies
  - **HTTP REST + WebSocket** (`127.0.0.1:47921` + Bearer token in `%LOCALAPPDATA%\Imperium\session.json`)
  - **Binary JPEG frame endpoint** (`GET /api/frame?hwnd=...&quality=76`)
  - **Native CLI** (`imperium.exe`) + [`SKILL.md`](skills/imperium/SKILL.md)
- **Rp 0/minute local-first design**:
  - No continuous Live API video/audio streaming fees
  - Event-driven in-memory screen capture + tile dirty-rect diffing
  - Offline Windows OCR (`Windows.Media.Ocr`)
  - Offline Windows SAPI voice TTS/dictation (`imperium voice say|listen`; `listen` requires confirmation)
- **Dynamic Island overlay** (WinForms/GDI layered windows, `UpdateLayeredWindow` per-pixel alpha, `WS_EX_TRANSPARENT` + `WS_EX_NOACTIVATE`, `WDA_EXCLUDEFROMCAPTURE`) — no WPF, Electron, or browser engine:
  - Small pill pinned top-center of the primary screen, flat dark `#0B0C0E` / border `#23262B` / amber accent `#D9A441`. Idle it shrinks to a dot + `Imperium`; while acting it shows a verdict dot (Safe `#34A876`, Confirm amber, Block `#E05555`), a human description (`Clicking OK`, `Typing 27 chars`, `Launching notepad.exe` — typed text is never shown), and the live/final `ms`.
  - Ordinary clicks pass straight through (`WS_EX_TRANSPARENT`). **Ctrl+click** anywhere on the pill (physical mouse only, detected by the existing `WH_MOUSE_LL` hook) expands/collapses the log panel: last actions from a bounded 50-entry ring, gate state, and Stop/Resume buttons that respond only to verified physical clicks. Ctrl+click again collapses. Injected (agent `SendInput`) clicks can neither expand, stop, resume, nor approve.
  - Confirmation requests use a **separate** bottom-center panel (not the island): physical Approve only via the hook, 1 s lockout, 30 s expiry — the gate is unchanged.
  - Timer runs only while something animates (morph, acting counter, flash, countdown). Idle releases discovery caches and retained capture frames; recent Set-of-Marks bindings are bounded and expire.
- **RAM budget (hard constraint): daemon + island in one process, ≤ 100 MB working set idle and executing.** `imperium status` prints the daemon working set in MB and warns when it exceeds 100 MB. See [Measuring memory on Windows](#measuring-memory-on-windows).
- **Autostart (opt-in, default off):** `imperium autostart on|off|status` registers/removes/queries the daemon under `HKCU\...\Run` (no admin). The tray menu has the same toggle.
- **Batched UIA + Set-of-Marks cache**:
  - Single-pass `CacheRequest` cuts cross-process COM calls
  - Windows actions by numeric `id` require the `frame_token` from the same snapshot; the original element is revalidated without renumbering.
- **Tier-1 local element picker (opt-in, off by default)**:
  - `imperium local on|off|status` + `imperium pick --instruction "..." [--app/--hwnd]` (or MCP `imperium_pick`): the separate LFM3-1.7B llama-server picks the snapshot element (locked `{"id": N|null}` output, fresh-snapshot binding re-check); the click goes through the unchanged gate + confirm overlay. Model down/invalid, no match, hallucinated id, or stale snapshot → honest failure, nothing clicked. See [Tier-1 local model](#tier-1-local-model-lfm3-17b-opt-in) for the honest limits (deceptive labels, LFM revenue license threshold, Tier-2 privacy opt-in).
- **Local watch engine**:
  - `wait_change`, `wait_stable`, `wait_pixel`, `wait_text` (no LLM polling turns)
- **Safety**:
  - Risk gate: Safe / Confirm (stored pending, physical Approve only, 1 s lockout, 30 s expiry) / Block (never for an agent)
  - Global kill-switch: **`Esc`** (while acting) or **`Ctrl+Alt+F12`** (anytime) cancels work — including in-flight typing — and releases held inputs; resume is tray-only (physical user), never agent-callable
  - Optional per-app allowlist / blocklist / click-only policy (`policy.json`), evaluated against the real target process (fail-closed when unknown)
  - Localhost-only binding + random Bearer session token

## Quick Start

### 1. Build / Install

```powershell
powershell -ExecutionPolicy Bypass -File .\scripts\Install-Imperium.ps1 -AddToPath -StartDaemon
```

### 2. Connect to Any Agent Harness

See [`configs/mcp-examples.json`](configs/mcp-examples.json) for drop-in snippets for **Antigravity**, **Claude Code**, **Codex**, **Cursor**, and **Gemini CLI**:

```json
{
  "mcpServers": {
    "imperium": {
      "command": "C:\\path\\to\\imperium\\dist\\imperium.exe",
      "args": ["--mcp"]
    }
  }
}
```

### 3. Run the tests

```powershell
# Gate + transport + telemetry + island pure-logic vectors (run anywhere, incl. Linux):
dotnet run --project tests\Imperium.Risk.Tests
# AT-SPI mapping + gate + D-Bus codec vectors (run anywhere, fake data):
dotnet run --project tests\Imperium.Linux.Tests
# Windows-only integration suite, 68/68 (needs a real Windows desktop session):
dotnet run --project tests\Imperium.Loop.Tests
```

## Dynamic Island, Ctrl+click, autostart, RAM budget

- **Island:** top-center pill on the primary screen. Idle = amber dot + `Imperium`. Acting = verdict dot + description + live `ms`; on finish it flashes the final `ms` for 1.5 s then shrinks. Colors: bg `#0B0C0E`, border `#23262B`, accent amber `#D9A441`, Safe `#34A876`, Block `#E05555`.
- **Ctrl+click** (physical, via the low-level mouse hook) toggles the expanded panel: latest action first, gate line, and **Stop/Resume** buttons (only enabled in the matching state). Plain clicks pass through; injected clicks never toggle/stop/resume/approve. Approve for Confirm actions stays on the separate confirmation panel.
- **Autostart:** `imperium autostart on|off|status` (HKCU `Run`, value `ImperiumDaemon`, no admin, **default off**), or the tray toggle.
- **RAM ≤ 100 MB (hard):** one daemon process hosts everything; no WPF/Electron/browser engine, island timer only during animation, 50-entry log ring, discovery caches + retained capture frame dropped after each command; frame bindings are bounded and expire.

## Measuring memory on Windows

```powershell
# 1) CLI (daemon reports its own working set; warns over 100 MB):
imperium status
# 2) Task Manager: Details tab -> sort by Memory -> Imperium.Daemon.exe
# 3) PowerShell, repeat while idle and while a command runs:
Get-Process Imperium.Daemon | Select-Object WorkingSet64, @{n='MB';e={[math]::Round($_.WorkingSet64/1MB,1)}}
# Idle: `imperium status` twice 10 s apart. Executing: run a snapshot/click, re-measure.
```

There is no committed Node benchmark harness in `bench/` — only
`bench/benchmark-results.json` from an earlier one-machine run.

## Layout

```
imperium/
├── src/
│   ├── Imperium.Core/      # Models, SessionStore, ImperiumClient, LocalModel Tier-1 picker (net10.0 + net10.0-windows)
│   ├── Imperium.Daemon/    # Native engine, Skydive overlay, HTTP/WS server, OCR, Voice
│   ├── Imperium.Cli/       # CLI client + zero-dependency stdio MCP server
│   └── Imperium.Linux/     # AT-SPI2 executor (net10.0, raw D-Bus, minimal CLI)
├── dist/                   # Compiled Release binaries when built
├── skills/imperium/        # SKILL.md (agent instructions)
├── configs/                # MCP configs for Antigravity, Claude Code, Codex, Cursor, Gemini CLI
├── scripts/                # Start-Imperium.cmd, Stop-Imperium.cmd & Install-Imperium.ps1
└── bench/                  # benchmark-results.json (historical, one-machine numbers)
```

## License

Apache-2.0. See [`LICENSE`](LICENSE) and [`NOTICE`](NOTICE).
