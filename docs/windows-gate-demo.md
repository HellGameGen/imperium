# Windows confirmation demo (no email)

This test uses a local WinForms window. Its **Send** button only increments a counter; it doesn't send anything or write a file. Run in an unlocked Windows desktop with .NET 10. Stop any previous Imperium daemon from its tray first: the CLI/MCP uses the active session file, so pointing a client at a new binary alone does not switch the daemon.

1. [Build the Windows binaries](../README.md#1-build-and-check-the-daemon), start the daemon and verify the PID. Open a second PowerShell from the repo root and run:

   ```powershell
   powershell.exe -NoProfile -STA -File .\scripts\demo-gate.ps1
   ```

2. In your first terminal, substitute the printed handle (decimal). Find exactly one `Send` button and check that `Send count: 0` is present. If either is missing or ambiguous, stop.

   ```powershell
   $demoHwnd = 123456 # Replace with the printed Demo HWND
   $imp = '.\dist\imperium.exe'
   $view = & $imp snapshot --hwnd $demoHwnd --force | ConvertFrom-Json
   $send = @($view.nodes | Where-Object { $_.name -eq 'Send' -and $_.role -eq 'Button' })
   $zero = @($view.nodes | Where-Object { $_.name -eq 'Send count: 0' })
   if (-not $view.ok -or -not $view.frame_token -or $send.Count -ne 1 -or $zero.Count -ne 1) {
     throw 'Expected one Send button and a zero counter in the demo window.'
   }
   $request = & $imp click --hwnd $demoHwnd --id $send[0].id --frame-token $view.frame_token --semantic | ConvertFrom-Json
   if ($request.code -ne 'confirmation_required' -or -not $request.pending_id) {
     throw 'Expected a pending confirmation; do not retry blindly.'
   }
   $pending = $request.pending_id
   & $imp pending_status --pending-id $pending
   (& $imp snapshot --hwnd $demoHwnd --force | ConvertFrom-Json).nodes.name
   ```

   The click request returning `ok:false` (CLI exit 1) is expected here. The pending lookup should say `pending`, and the counter should still be `0`. Check the action description, countdown and both labels on the visible panel. Use a photo or a panel-only capture if the overlay is hidden from the capture tool; exclude other apps and personal data.

3. **Reject** once with the physical mouse while the panel is visible. Run the last two commands again; expect `rejected` and `Send count: 0`. If the panel timed out instead, record `expired` separately. Don't count expiry as a physical rejection.
4. Repeat step 2 from a **fresh** snapshot (new `frame_token` and `pending_id`). Once unlocked, **Approve** once with the physical mouse. Afterward, query the new ID and read the counter again. Expect `completed`, a successful pending result, and `Send count: 1` both now and in a later snapshot. If it says `executing`, repeat only the observation, not the action. Never script the physical confirmation.
5. Close the test window. Record the commit, Windows version, display scaling, screenshot(s), terminal pending states, and before/after counts. A successful fixture run is not proof of Gmail compatibility or safe unattended use.

The snapshot and click also map to `imperium_snapshot` and `imperium_click` in an MCP client on the same machine: pass the same `hwnd`, `id`, `frame_token`, and `semantic: true`. Use `imperium_pending_status` with the returned `pending_id` to verify the result.
