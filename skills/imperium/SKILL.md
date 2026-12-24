---
name: imperium
description: Ultra-fast universal Windows desktop automation engine with Skydive-style click-through overlay, Set-of-Marks badges, batched UIA cache, in-memory screen diff, local Windows OCR, and Rp 0/min offline voice. Works across Antigravity, Claude Code, Codex, Cursor, Gemini CLI, and any MCP or HTTP/CLI harness.
---

# Imperium

Imperium provides real-time Windows desktop control via a persistent native .NET 10 daemon (`Imperium.Daemon.exe`). Prefer the **MCP tools** (`imperium_*`) whenever available — persistent MCP stdio round-trips take **< 1 ms**, compared to spawning a CLI process per call.

## Core Loop (Fastest Pattern — Under 2 Seconds)

0. **Single-shot first (`imperium_do`)**: For common multi-step tasks (GitHub repo issues search, open sites/URLs, create folder on drive, Spotify play/pause/next, open desktop apps), call `imperium_do` with the natural instruction FIRST — it executes everything inside the warm daemon in **1 round-trip** (`~5 ms – 1.4 s`, Rp 0/min).
1. **List or launch**: call `imperium_apps` or `imperium_launch` (`app`).
2. **Observe tree-first (with Set-of-Marks when visual grounding helps)**:
   - `imperium_snapshot` returns cached/batched UIA nodes with integer **Set-of-Marks IDs** (`id`) and `frame_token`. Default `max_depth` is `22` (`24` with `query`), deep enough for Chrome/Brave/Electron.
   - Add `include_image: true, draw_som: true` only when you need pixels or visual confirmation.
3. **Act in batches** whenever steps are predictable:
   - Use `imperium_batch` (`steps: [...]`, up to 64 steps) to combine `set_value`, `click`, `key`, `type`, `wait_change`, `wait_stable`, `wait_text`, and `screenshot` in **one** tool call with zero LLM round-trip between steps.
   - Prefer `id` (from the latest `snapshot`) or `name`+`role` (`semantic: true` for instant UIA Invoke/SetValue when pointer hover isn't required).
4. **Wait locally, never poll in LLM turns**:
   - Use `imperium_wait_change`, `imperium_wait_stable`, or `imperium_wait_text`.
5. **Show what you are doing (Skydive overlay)**:
   - `imperium_overlay` supports `annotate` (`rect`, `circle`, `arrow`, `line`, `spotlight`), `highlight`, `point`, `caption`, `som`, `clear`, `show`, `hide`.
6. **Zero-cost local OCR & voice**:
   - `imperium_ocr` runs offline `Windows.Media.Ocr`.
   - `imperium_voice` (`mode: "say"` / `"listen"`) runs offline Windows SAPI (`Rp 0/min`).

## Safety

- Global kill-switch: pressing **`Esc`** while Imperium is acting, or **`Ctrl+Alt+F12`** at any time, immediately cancels active actions and releases held keys/buttons.
- If a reply returns `state: "stopped"` or `code: "policy_blocked"`, inform the user plainly and wait before calling `imperium_resume`.
- Never replay an input blindly after a timeout; inspect `imperium_diff` or `imperium_snapshot` first.

## CLI Fallback (if MCP is unavailable)

```powershell
$imp = 'C:\path\to\imperium\dist\imperium.exe'
& $imp apps
& $imp snapshot --app Notepad --som --image --out snap.jpg
& $imp batch --hwnd 12345 --steps '[{"command":"set_value","id":3,"text":"Hello"},{"command":"key","keys":"ctrl+s"}]'
```

## Direct HTTP / WebSocket (for custom harnesses)

- Session file: `%LOCALAPPDATA%\Imperium\session.json` (`host`, `port`, `token`)
- `POST http://127.0.0.1:47921/api/command` with `Authorization: Bearer <token>` (Host must be `localhost`/`127.0.0.1` with the daemon port; no `Origin` header — query-string tokens are rejected)
- `GET http://127.0.0.1:47921/api/frame?hwnd=<H>&quality=76` with `Authorization: Bearer <token>` (raw binary JPEG + diff headers)
- `ws://127.0.0.1:47921/ws` with `Authorization: Bearer <token>` on the handshake (no `?token=` query parameter)
