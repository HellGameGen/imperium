# fast-brave-sequence.ps1 - Round 4 fast-sequence recipe (ONE daemon batch call).
# Executes the Brave test sequence in ONE `imperium.exe batch --fast` call:
#   focus -> Spotify tab -> Wikipedia tab -> type "Mars" into the Wikipedia
#   search box -> Enter -> wait for the reloaded article's empty Edit ->
#   Threads tab -> Instagram tab -> Threads tab -> Threads sidebar Search link
#   -> search "nature".
# No CLI spawn per step, no fixed settle sleeps: tab activation is proven by a
# window-title predicate (OS GetWindowText, cheap), the Wikipedia search by a
# fresh scoped node predicate; every click is re-resolved fresh (unique selector
# match) immediately before dispatch.
#
# Scoped fresh snapshots (design correction: walk only the ancestor subtree):
#   * Chrome/Brave tab strips live under Pane automation id "view_21"; tab
#     clicks scope their fresh snapshot to that subtree (tiny, fast, stable
#     even while web content is reloading). If the id is absent the daemon
#     falls back to a fresh whole-window snapshot (still unique-match checked).
#   * MediaWiki's search form is Group automation id "p-search"; the type and
#     post-reload wait scope to it. Again: absent scope => fresh full fallback.
#   * wait_target_ms lets a fresh resolution retry on transient missing targets
#     (e.g. a tab strip briefly empty during navigation); it never guesses and
#     still refuses with target_not_found after the bounded budget.
# A login/Play step is NOT part of this script.
#
# Preconditions:
#   * Brave is maximized with four tabs open: Spotify (open.spotify.com),
#     Wikipedia (a Mars article page with an empty "Search Wikipedia" box),
#     Threads (threads.com, logged in) and Instagram (instagram.com).
#   * The daemon is running. SAFE BY DEFAULT: without -Live this script only
#     prints the plan and exits 0 without spawning imperium.exe or touching
#     the browser.
#   * External dependency: Threads' own "daily limit" page has no sidebar
#     Search link. If Threads shows that page, the batch stops fail-closed at
#     the Search link step with target_not_found (zero input), last_verified
#     points at the Threads tab click, and nothing is replayed.
#
# Usage: powershell -NoProfile -ExecutionPolicy Bypass -File recipes/fast-brave-sequence.ps1 -Live -Hwnd 393518

param(
    [string]$Imp = '',
    [long]$Hwnd = 0,
    [string]$App = 'brave',
    [switch]$Live,
    [string]$OutFile = ''
)

$ErrorActionPreference = 'Stop'

$steps = @(
    @{ command = 'focus' },
    @{ command = 'click'; role = 'TabItem'; name = 'Spotify'; semantic = $true; scope_automation_id = 'view_21'; wait_target_ms = 1000; expect = @{ window_title_contains = 'Spotify'; timeout_ms = 3000 } },
    @{ command = 'click'; role = 'TabItem'; name = 'Wikipedia'; semantic = $true; scope_automation_id = 'view_21'; wait_target_ms = 1000; expect = @{ window_title_contains = 'Wikipedia'; timeout_ms = 3000 } },
    @{ command = 'type'; role = 'Edit'; name = 'Search Wikipedia'; scope_automation_id = 'p-search'; text = 'Mars' },
    @{ command = 'key'; keys = 'enter' },
    @{ command = 'wait_for'; wait_for = @{ role = 'Edit'; name = 'Search Wikipedia'; scope_automation_id = 'p-search'; timeout_ms = 3000 } },
    @{ command = 'click'; role = 'TabItem'; name = 'Threads'; semantic = $true; scope_automation_id = 'view_21'; wait_target_ms = 1500; expect = @{ window_title_contains = 'Threads'; timeout_ms = 3000 } },
    @{ command = 'click'; role = 'TabItem'; name = 'Instagram'; semantic = $true; scope_automation_id = 'view_21'; wait_target_ms = 1000; expect = @{ window_title_contains = 'Instagram'; timeout_ms = 3000 } },
    @{ command = 'click'; role = 'TabItem'; name = 'Threads'; semantic = $true; scope_automation_id = 'view_21'; wait_target_ms = 1000; expect = @{ window_title_contains = 'Threads'; timeout_ms = 3000 } },
    @{ command = 'click'; role = 'Hyperlink'; name = 'Search Search'; semantic = $true; wait_target_ms = 800 },
    @{ command = 'search'; text = 'nature' }
)

if ([string]::IsNullOrWhiteSpace($Imp)) {
    $Imp = [System.IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..\dist\imperium.exe'))
}
$json = ($steps | ConvertTo-Json -Depth 8)

if (-not $Live) {
    Write-Host '[DRY-RUN] fast-brave-sequence: no Imperium process was started; no browser input was sent.'
    Write-Host ('[DRY-RUN] one call: imperium.exe batch --fast {0} --steps-file <plan> --timing' -f $(if ($Hwnd -ne 0) { "--hwnd $Hwnd" } else { "--app $App" }))
    Write-Host ('[DRY-RUN] steps={0} (Spotify -> Wikipedia -> type Mars + Enter -> Threads -> Instagram -> Threads -> Search link -> search nature; login step excluded)' -f $steps.Count)
    Write-Host $json
    exit 0
}

if (-not (Test-Path -LiteralPath $Imp)) { Write-Host ('[FAIL] imperium.exe not found: ' + $Imp); exit 1 }
$planFile = [System.IO.Path]::ChangeExtension([System.IO.Path]::GetTempFileName(), '.json')
$outFile = if ($OutFile -ne '') { $OutFile } else { [System.IO.Path]::ChangeExtension([System.IO.Path]::GetTempFileName(), '.json') }
$errFile = [System.IO.Path]::ChangeExtension([System.IO.Path]::GetTempFileName(), '.txt')
try {
    Set-Content -LiteralPath $planFile -Value $json -Encoding UTF8
    $argList = @('batch', '--fast', '--steps-file', $planFile, '--timing')
    if ($Hwnd -ne 0) { $argList += @('--hwnd', "$Hwnd") } else { $argList += @('--app', $App) }
    $sw = [System.Diagnostics.Stopwatch]::StartNew()
    $p = Start-Process -FilePath $Imp -ArgumentList $argList -NoNewWindow -PassThru -RedirectStandardOutput $outFile -RedirectStandardError $errFile -Wait
    $sw.Stop()
    $raw = Get-Content -LiteralPath $outFile -Raw
    $r = $raw | ConvertFrom-Json
    Write-Host ("[FAST] brave-sequence exit=$($p.ExitCode) cli_wall_ms=$([int]$sw.Elapsed.TotalMilliseconds) daemon_ms=$($r.elapsed_ms) ok=$($r.ok) completed=$($r.completed_steps)/$($steps.Count) last_verified=$($r.last_verified_step) in_flight_step=$($r.in_flight_step) in_flight_state=$($r.in_flight_state) reobserve=$($r.reobserve_required) code=$($r.code)")
    if ($r.data -and $r.data.ledger) {
        foreach ($l in $r.data.ledger) {
            $sp = $l.spans
            Write-Host ("  step {0} {1} ok={2} code={3} ms={4} resolve={5} gate={6} dispatch={7} settle={8} polls={9} events={10} title_wait={11} scoped={12}" -f $l.step, $l.command, $l.ok, $l.code, $l.elapsed_ms, $sp.resolve_ms, $sp.gate_ms, $sp.dispatch_ms, $sp.settle_ms, $sp.polls, $sp.uia_events, $sp.title_wait, $sp.scoped)
        }
    }
    if (-not $r.ok) { Write-Host ("[STOPPED] code=$($r.code) error=$($r.error) last_verified_step=$($r.last_verified_step) raw=$outFile"); exit 1 }
    Write-Host ("[OK] raw=$outFile plan_hash=$($r.data.plan_hash)")
    exit 0
}
catch {
    Write-Host ('[FAIL] ' + $_.Exception.Message)
    exit 1
}
finally {
    Remove-Item -LiteralPath $planFile, $errFile -ErrorAction SilentlyContinue
}
