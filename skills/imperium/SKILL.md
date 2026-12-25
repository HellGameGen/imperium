---
name: imperium
description: Pre-release Windows desktop automation engine (not yet verified unattended-safe) with an AT-SPI2 Linux executor, Set-of-Marks badges, batched UIA cache, in-memory screen diff, local Windows OCR, and Rp 0/min offline voice. Works across MCP and HTTP/CLI harnesses.
---

# Imperium

> **Pre-release.** The safety gate (risk classifier + physical-confirmation
> overlay) is covered by unit tests on Linux, but the daemon has **not yet
> been verified on a real Windows desktop**. Do not run it unattended.

Imperium provides Windows desktop control via a persistent native .NET 10
daemon (`Imperium.Daemon.exe`). Prefer the **MCP tools** (`imperium_*`)
whenever available — persistent MCP stdio round-trips take **< 1 ms**,
compared to spawning a CLI process per call.

## Confirmation (`confirmation_required` / `pending_id`)

Risky actions are **never executed immediately**. Instead the daemon stores
the request as a pending action and replies:

```json
{ "ok": false, "code": "confirmation_required", "pending_id": "<id>", "pending_status": "pending" }
```

- The reply's `error`/`action_detail` names exactly what will run (launch
  args, every risky batch step, out_path writes). Read it before telling
  the user what you asked for.
- The **physical user** approves by clicking **Approve** on the overlay
  panel (1 s lockout, 30 s expiry). **There is no agent-callable approve.**
  Do not try to click the overlay yourself: Approve/Reject clicks are
  consumed by the daemon's low-level mouse hook and never reach the app
  underneath, and injected (synthetic) clicks can never approve.
- Query progress with `imperium_pending_status` (`pending_id`; omit it for
  the currently active pending). Statuses: `pending`, `executing`,
  `completed`, `rejected`, `expired`, `cancelled`. This is a lookup only —
  it cannot approve anything.
- While a pending is active, **read-only commands keep running**
  (`snapshot`/`observe`/`screenshot`/`diff`/`apps`/`status`/`pending_status`/
  waits/`move`/`scroll`): keep observing instead of freezing for the full
  30 s. **Writes** are refused: a new Confirm verdict returns `busy`, other
  writes return `pending_active`. `stop` always passes.
- **Cancel your own pending without waiting**: `imperium_cancel_pending`
  (`pending_id`; add your `agent_id` when you set one at creation) abandons
  YOUR pending — it executes NOTHING (approve stays physical-only). Another
  agent's pending returns `code=not_owner`; an already-resolved id returns
  `not_pending`. Prefer this over `stop` when only the one pending must go.
- A request carrying `out_path` always needs confirmation (it writes a
  file), as do coordinate clicks, destructive labels (Delete/Send/Pay/...),
  password fields, `launch`, `close`/`close_window`, `drag`, `do`, and voice
  `listen`. Dialog-internal close/cancel buttons (`Save & close`, `Discard`,
  `Cancel` inside a compose dialog — daemon-proven dialog context) and the
  editing chords `ctrl+a/c/v/x/z/w` are Safe; `ctrl+s` and `alt+f4` stay
  gated.
- **Resume is physical-only.** There is deliberately **no**
  `imperium_resume` tool/command for agents: the agent channel is
  indistinguishable from an agent, so resume/reset are **Blocked**. After
  a stop, tell the user to resume from the tray menu ("Resume") themselves.
  Never suggest calling a resume tool — it does not exist and will fail.

## Core Loop (Fastest Pattern — Under 2 Seconds)

0. **Single-shot first (`imperium_do`)**: `imperium_do` with a natural
   instruction runs common tasks in **1 round-trip** — but note `do` is
   always Confirm-classified: a non-empty intent returns
   `confirmation_required` and waits for the physical user.
1. **List or launch**: `imperium_apps` or `imperium_launch` (`app`). Launch
   is Confirm-classified (app + args shown on the panel).
2. **Observe tree-first (with Set-of-Marks when visual grounding helps)**:
   - `imperium_snapshot` returns cached/batched UIA nodes with integer
     **Set-of-Marks IDs** (`id`) and `frame_token`. Default `max_depth` is
     `22` (`24` with `query`), deep enough for Chrome/Brave/Electron.
   - Add `include_image: true, draw_som: true` only when you need pixels or
     visual confirmation.
3. **Act in batches** whenever steps are predictable:
   - `imperium_batch` (`steps: [...]`, up to 64 steps). Every step is
     re-gated **at execution time** against the live focus/targets: if an
     earlier step moves focus onto a password field, a later untargeted
     `type` halts the batch with `confirmation_required` instead of typing.
     Stale ids between steps fail the same safe way.
   - For numeric Windows `id` selectors, always pass the `frame_token` from
     the same snapshot. A missing, expired, wrong-window, or changed binding
     returns `target_not_found` without input; take a new snapshot. Otherwise
     use `name`+`role` (or `automation_id`), with `semantic: true` for UIA
     Invoke/SetValue where available. Coordinate clicks always need confirmation.
4. **Wait locally, never poll in LLM turns**:
   - `imperium_wait_change`, `imperium_wait_stable`, `imperium_wait_text`.
5. **Show what you are doing (overlay)**:
   - `imperium_overlay` supports `annotate`, `highlight`, `point`,
     `caption`, `som`, `clear`, `show`, `hide`. While a confirmation is
     pending the panel cannot be hidden or steered by overlay commands.
6. **Zero-cost local OCR & voice**:
   - `imperium_ocr` runs offline `Windows.Media.Ocr`.
   - `imperium_voice` (`mode: "say"` / `"listen"`): `say` is local TTS;
     `listen` opens the microphone and is Confirm-classified.
7. **Tier-1 local pick (opt-in)**:
   - `imperium_pick` (or CLI `imperium pick --instruction "..." --app/--hwnd`)
     lets the on-device LFM3-1.7B model (separate `llama-server` on
     `127.0.0.1:8080`; enable with `imperium local on`, off by default)
     choose which snapshot element matches your instruction. The daemon
     then clicks it through the **same** gate as a normal click: a
     destructive label still returns `confirmation_required` for the
     physical user. The model answers `{"id": N}` or `{"id": null}` when
     nothing matches, and a fresh-snapshot binding re-check runs before
     the click. Model down/timeout/invalid (`local_model_unavailable` /
     `local_model_invalid`), no match (`no_match`), an out-of-snapshot id
     (`invalid_target`), or a stale snapshot (`stale_snapshot`) clicks
     **nothing** — fall back to snapshot ids yourself, never expect a
     guessed click.

## Safety

- Global kill-switch: pressing **`Esc`** while Imperium is acting, or
  **`Ctrl+Alt+F12`** at any time, immediately cancels active actions
  (including an in-flight typing burst) and releases held keys/buttons.
- If a reply returns `code: "stopped"` or `code: "policy_blocked"`, tell
  the user plainly and wait. **Do not call any resume** — agents cannot
  resume; the user resumes from the tray menu (physical action only).
- Never replay an input blindly after a timeout; inspect
  `imperium_diff` or `imperium_snapshot` first.

## CLI Fallback (if MCP is unavailable)

```powershell
$imp = 'C:\path\to\imperium\dist\imperium.exe'
& $imp apps
& $imp snapshot --app Notepad --som --image --out snap.jpg
& $imp batch --hwnd 12345 --steps '[{"command":"set_value","id":3,"text":"Hello"}]'
& $imp pending_status --pending-id <id>
& $imp cancel_pending --pending-id <id> [--agent-id A]
```

## Direct HTTP / WebSocket (for custom harnesses)

- Session file: `%LOCALAPPDATA%\Imperium\session.json` (`host`, `port`, `token`)
- `POST http://127.0.0.1:47921/api/command` with `Authorization: Bearer <token>` (Host must be `localhost`/`127.0.0.1` with the daemon port; no `Origin` header — query-string tokens are rejected)
- `GET http://127.0.0.1:47921/api/frame?hwnd=<H>&quality=76` with `Authorization: Bearer <token>` (raw binary JPEG + diff headers)
- `ws://127.0.0.1:47921/ws` with `Authorization: Bearer <token>` on the handshake (no `?token=` query parameter)
