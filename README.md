# Imperium

**Pre-release Windows desktop automation engine** on .NET 10 (`net10.0-windows`) with a shared safety gate (risk classifier + physical-confirmation overlay) and a minimal AT-SPI2 Linux executor. It exposes MCP stdio, HTTP, and a native CLI so it can be driven from multiple agent harnesses (Antigravity, Claude Code, Codex, Cursor, Gemini CLI, Windsurf, custom scripts).

> Built standalone — no dependency on any other skill installation.

## Status

**Pre-release — not yet verified on a real Windows desktop.** Do not treat Imperium as safe to run unattended. The gate logic (risk classification, pending-confirmation store, transport guard, D-Bus wire codec) is unit-tested on Linux; the Windows executor needs a real Windows session to verify, and the Linux executor needs a real desktop (AT-SPI2 bus) to verify. Review the gate code and test it yourself first.

## Roadmap (cross-platform)

One protocol (MCP stdio + the `ImperiumRequest`/`ImperiumResponse` JSON shapes in `Imperium.Core`) and **one shared safety gate** on every platform: the same `RiskClassifier` + `PendingConfirmationStore` in `Imperium.Core`, exercised by the same gate test vectors (`tests/Imperium.Risk.Tests`, 337 tests) reused across executors. Platform executors differ only in how they read the UI tree and perform semantic actions — never in what they are allowed to do.

- **Windows** (`Imperium.Daemon`, UIA + physical-confirm overlay): exists (compile-verified here with `EnableWindowsTargeting`; its Windows-only test suite `Imperium.Loop.Tests` is built in CI), **not yet verified on a real Windows PC**. Do not treat as unattended-safe.
- **Linux** (`src/Imperium.Linux`, in progress): AT-SPI2 semantic-first over raw D-Bus (verified live against at-spi2-core 2.52/gedit: `Name` is a property; `GetRole`/`GetRoleName`/`GetState`/`GetInterfaces`/`GetChildren` are methods on `org.a11y.atspi.Accessible`; applications are the desktop root's children — the registry only registers events, there is no `GetApplications`/`GetRoot`), portal `RemoteDesktop` as a future fallback for raw input, and no physical-confirm channel yet (Confirm verdicts are stored, never executed). The minimal snapshot/click/set-value executor and its fake-data tests exist today; it still needs more verification on a real Linux desktop.
- **Android** (next): `AccessibilityService` for the node tree + semantic actions, fingerprint confirmation via `BiometricPrompt` as the physical-approve channel, distributed by **sideload** (Play policy does not allow this category of automation).
- **macOS / iOS** (later): macOS via Accessibility APIs; iOS last (no public automation API — needs jailbreak/entitlement research first).

Honest status: the Windows executor is complete code but unverified on real Windows; Linux is a working minimal subset; Android/macOS/iOS are design intent, not code. The gate logic is the same everywhere — that part is tested on Linux (337 Risk tests + 55 Linux tests).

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
  - **MCP stdio server** (`imperium.exe --mcp`) — tools for each daemon command, zero external dependencies
  - **HTTP REST + WebSocket** (`127.0.0.1:47921` + Bearer token in `%LOCALAPPDATA%\Imperium\session.json`)
  - **Binary JPEG frame endpoint** (`GET /api/frame?hwnd=...&quality=76`)
  - **Native CLI** (`imperium.exe`) + [`SKILL.md`](skills/imperium/SKILL.md)
- **Rp 0/minute local-first design**:
  - No continuous Live API video/audio streaming fees
  - Event-driven in-memory screen capture + tile dirty-rect diffing
  - Offline Windows OCR (`Windows.Media.Ocr`)
  - Offline Windows SAPI voice TTS/dictation (`imperium voice say|listen`; `listen` requires confirmation)
- **Click-through overlay** (`UpdateLayeredWindow` per-pixel alpha, `WDA_EXCLUDEFROMCAPTURE`):
  - Ghost AI cursor + fading motion trail + click ripple rings
  - Soft active-window border glow
  - Agent annotations: `rect`, `circle`, `arrow`, `line`, `spotlight`, floating label pills
  - Live toggleable Set-of-Marks numbered badges
  - Bottom glass HUD pill showing state, action caption, live latency, and `[Esc stop]`
- **Batched UIA + Set-of-Marks cache**:
  - Single-pass `CacheRequest` cuts cross-process COM calls
  - Click/set_value by integer `id` hits memory directly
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
# Gate + transport + telemetry vectors (run anywhere, incl. Linux):
dotnet run --project tests\Imperium.Risk.Tests
# AT-SPI mapping + gate + D-Bus codec vectors (run anywhere, fake data):
dotnet run --project tests\Imperium.Linux.Tests
# Windows-only integration suite (needs a real Windows desktop session):
dotnet run --project tests\Imperium.Loop.Tests
```

There is no committed Node benchmark harness in `bench/` — only
`bench/benchmark-results.json` from an earlier one-machine run.

## Layout

```
imperium/
├── src/
│   ├── Imperium.Core/      # Models, SessionStore, ImperiumClient (net10.0 + net10.0-windows)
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
