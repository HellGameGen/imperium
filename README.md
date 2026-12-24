# Imperium

**Universal, Rp 0/minute, Skydive-class Windows desktop engine** built on .NET 10 (`net10.0-windows`). Designed to work across **every agent harness** — Antigravity, Claude Code, Codex, Cursor, Gemini CLI, Windsurf, and custom scripts/orchestrators.

> Built standalone — no dependency on any other skill installation.

## Status

**Pre-release.** The safety gate is new (risk classifier, physical-confirmation overlay, transport guard). Its logic is covered by 285 tests that pass on Linux, but it has **not yet been verified on Windows** — do not treat Imperium as safe to run unattended. Review the gate code and test it yourself first.

## Roadmap (cross-platform)

One protocol (MCP stdio + the `ImperiumRequest`/`ImperiumResponse` JSON shapes in `Imperium.Core`) and **one shared safety gate** on every platform: the same `RiskClassifier` + `PendingConfirmationStore` in `Imperium.Core`, exercised by the same gate test vectors (`tests/Imperium.Risk.Tests`, 285 tests) reused across executors. Platform executors differ only in how they read the UI tree and perform semantic actions — never in what they are allowed to do.

- **Windows** (`Imperium.Daemon`, UIA + physical-confirm overlay): exists, **not yet verified on a real Windows PC**. Do not treat as unattended-safe.
- **Linux** (`src/Imperium.Linux`, in progress): AT-SPI2 semantic-first over D-Bus (Wayland included — no X11 coordinate hacks for the semantic path), portal `RemoteDesktop` as a fallback for raw input, and a self-designed confirmation gate candidate via polkit (no approval channel wired yet; Confirm verdicts are refused, never executed). The minimal snapshot/click/set-value executor and its fake-data tests exist today; it still needs verification on a real Linux desktop.
- **Android** (next): `AccessibilityService` for the node tree + semantic actions, fingerprint confirmation via `BiometricPrompt` as the physical-approve channel, distributed by **sideload** (Play policy does not allow this category of automation).
- **macOS / iOS** (later): macOS via Accessibility APIs; iOS last (no public automation API — needs jailbreak/entitlement research first).

Honest status: only the Windows executor is complete code; Linux is a working minimal subset; Android/macOS/iOS are design intent, not code. The gate logic is the same everywhere — that part is tested on Linux.

## Measured Performance (Imperium vs `/computer-use` `cu.mjs`)

Older numbers, measured on the developer's machine (Windows, 2560×1440, Antigravity Electron app). These are not yet a reproducible public benchmark.

| Operation | `/computer-use` (`cu.mjs` CLI) | Imperium HTTP | Imperium MCP (`stdio`) | Speedup vs `cu.mjs` |
| --- | ---: | ---: | ---: | ---: |
| `status` (avg) | 59.97 ms | **1.25 ms** | **0.42 ms** (med 0.28 ms) | **48× HTTP / 142.8× MCP** |
| `apps` (avg) | 90.90 ms | **1.13 ms** | **2.30 ms** (med 0.95 ms) | **80.4× HTTP / 39.5× MCP** |
| `snapshot` (fresh UIA, Electron) | — | **21.64 ms** (med 19.58 ms) | — | batched `CacheRequest` |
| `snapshot` (cached) | — | **0.86 ms** (med 0.45 ms) | — | in-memory SoM cache |
| `diff` (32×32 tile dirty-rect) | — | **22.28 ms** | — | zero disk I/O |
| `screenshot` (in-memory JPEG) | — | **38.70 ms** | — | reusable DIBSection |
| 5-step batch (`set_value` + 3 clicks + JPEG) | — | **124.9 ms total** (smoke test) | — | zero LLM round-trip |

> Note: spawning a fresh single-shot .NET CLI process (`imperium.exe <cmd>`) pays ~143 ms CLR startup overhead per call, though the daemon itself finishes in `< 1 ms`. Always prefer **MCP stdio** (`imperium.exe --mcp`), **HTTP**, or **WebSocket** for maximum speed.

## Key Features (Beyond `/computer-use`)

- **Universal harness support**:
  - **MCP stdio server** (`imperium.exe --mcp`) — 24 tools, zero external dependencies
  - **HTTP REST + WebSocket** (`127.0.0.1:47921` + Bearer token in `%LOCALAPPDATA%\Imperium\session.json`)
  - **Binary JPEG frame endpoint** (`GET /api/frame?hwnd=...&quality=76`)
  - **Native CLI** (`imperium.exe`) + universal [`SKILL.md`](skills/imperium/SKILL.md)
- **Rp 0/minute local-first design**:
  - No continuous Live API video/audio streaming fees
  - Event-driven in-memory screen capture + tile dirty-rect diffing
  - Offline Windows OCR (`Windows.Media.Ocr`)
  - Offline Windows SAPI voice TTS/dictation (`imperium voice say|listen`)
- **Skydive-class click-through overlay** (`UpdateLayeredWindow` per-pixel alpha, ~60 FPS, `WDA_EXCLUDEFROMCAPTURE`):
  - Ghost AI cursor + fading motion trail + click ripple rings
  - Soft active-window border glow
  - Agent annotations: `rect`, `circle`, `arrow`, `line`, `spotlight`, floating label pills
  - Live toggleable Set-of-Marks numbered badges
  - Bottom glass HUD pill showing state, action caption, live latency, and `[Esc stop]`
- **Batched UIA + Set-of-Marks cache**:
  - Single-pass `CacheRequest` cuts cross-process COM calls dramatically
  - Click/set_value by integer `id` hits memory directly
- **60 Hz local watch engine**:
  - `wait_change`, `wait_stable`, `wait_pixel`, `wait_text` (no LLM polling turns)
- **Safety**:
  - Global kill-switch: **`Esc`** (while acting) or **`Ctrl+Alt+F12`** (anytime) cancels work and releases held inputs
  - Optional per-app allowlist / blocklist / click-only policy (`policy.json`)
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

### 3. Run Verification & Benchmarks

```powershell
node .\bench\smoke_test.mjs
node .\bench\benchmark.mjs
```

## Layout

```
imperium/
├── src/
│   ├── Imperium.Core/      # Models, SessionStore, ImperiumClient (net10.0 + net10.0-windows)
│   ├── Imperium.Daemon/    # Native engine, Skydive overlay, HTTP/WS server, OCR, Voice
│   ├── Imperium.Cli/       # CLI client + zero-dependency stdio MCP server
│   └── Imperium.Linux/     # AT-SPI2 executor (net10.0, raw D-Bus, minimal CLI)
├── dist/                   # Compiled Release binaries (~220 KB IL)
├── skills/imperium/        # Universal SKILL.md
├── configs/                # MCP configs for Antigravity, Claude Code, Codex, Cursor, Gemini CLI
├── scripts/                # Start-Imperium.cmd & Install-Imperium.ps1
└── bench/                  # Live smoke test, benchmark, and visual artifacts
```

## License

Apache-2.0. See [`LICENSE`](LICENSE) and [`NOTICE`](NOTICE).
