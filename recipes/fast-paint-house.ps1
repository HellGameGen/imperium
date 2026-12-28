# fast-paint-house.ps1 - Round 4 fast-sequence recipe (ONE daemon batch call).
# Drives a complete MS Paint house drawing in ONE `imperium.exe batch --fast`
# invocation: no CLI spawn per step, no fixed settle sleeps. Selectors are
# compiled once and resolved fresh immediately before each dispatch (unique
# match required); every drag verifies foreground + exact window rect + DPI
# before sending input and a changed-pixel checkpoint after it. The canvas
# has no UIA signal, so the daemon refuses with zero input if the window moved,
# resized, changed DPI, or lost foreground.
#
# Preconditions (not done by this script - it never clears/creates a canvas):
#   * Paint is open on a blank white canvas, maximized on the 2560x1368
#     reference desktop (144 DPI, 100% zoom) with the canvas at x 510..2050,
#     y 330..1210 so the fixed drawing coordinates below fall on it.
#   * The daemon is running (policy require_confirmation=false for unattended
#     speed; with the panel ON the batch is held as one pending bound to the
#     exact action-list + window/rect/DPI hash and only runs after approval).
#   * SAFE BY DEFAULT: without -Live this script is a side-effect-free dry run
#     that prints the plan and exits 0 without spawning imperium.exe.
#
# Usage: powershell -NoProfile -ExecutionPolicy Bypass -File recipes/fast-paint-house.ps1 -Live -Hwnd 12847524

param(
    [string]$Imp = '',
    [long]$Hwnd = 0,
    [string]$App = 'mspaint',
    [switch]$Live,
    [string]$OutFile = ''
)

$ErrorActionPreference = 'Stop'

$steps = @(
    @{ command = 'focus' },
    @{ command = 'click'; role = 'Button'; name = 'Rectangle'; semantic = $true },
    @{ command = 'drag'; x = 800; y = 700; to_x = 1800; to_y = 1080; interval_ms = 0 },
    @{ command = 'click'; role = 'Button'; name = 'Triangle'; semantic = $true },
    @{ command = 'drag'; x = 700; y = 430; to_x = 1900; to_y = 700; interval_ms = 0 },
    @{ command = 'click'; role = 'Button'; name = 'Rectangle'; semantic = $true },
    @{ command = 'drag'; x = 1050; y = 850; to_x = 1250; to_y = 1080; interval_ms = 0 },
    @{ command = 'click'; role = 'Button'; name = 'Rectangle'; semantic = $true },
    @{ command = 'drag'; x = 1450; y = 800; to_x = 1700; to_y = 1000; interval_ms = 0 },
    @{ command = 'click'; role = 'Button'; name = 'Pencil'; semantic = $true }
)

if ([string]::IsNullOrWhiteSpace($Imp)) {
    $Imp = [System.IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..\dist\imperium.exe'))
}
$json = ($steps | ConvertTo-Json -Depth 8)

if (-not $Live) {
    Write-Host '[DRY-RUN] fast-paint-house: no Imperium process was started; no input was sent.'
    Write-Host ('[DRY-RUN] one call: imperium.exe batch --fast {0} --steps-file <plan> --timing' -f $(if ($Hwnd -ne 0) { "--hwnd $Hwnd" } else { "--app $App" }))
    Write-Host ('[DRY-RUN] steps={0} (fresh selector clicks: Rectangle, Triangle, Rectangle, Rectangle, Pencil; 4 pixel-checkpointed zero-delay drags)' -f $steps.Count)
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
    Write-Host ("[FAST] paint-house exit=$($p.ExitCode) cli_wall_ms=$([int]$sw.Elapsed.TotalMilliseconds) daemon_ms=$($r.elapsed_ms) ok=$($r.ok) completed=$($r.completed_steps)/$($steps.Count) last_verified=$($r.last_verified_step) state=$($r.in_flight_state)")
    if ($r.data -and $r.data.ledger) {
        foreach ($l in $r.data.ledger) {
            $sp = $l.spans
            Write-Host ("  step {0} {1} ok={2} ms={3} resolve={4} gate={5} dispatch={6} settle={7} pixels={8} fg={9} rect={10} dpi={11}" -f $l.step, $l.command, $l.ok, $l.elapsed_ms, $sp.resolve_ms, $sp.gate_ms, $sp.dispatch_ms, $sp.settle_ms, $sp.changed_pixels, $sp.guard_foreground, $sp.guard_rect, $sp.guard_dpi)
        }
    }
    if (-not $r.ok) { Write-Host ("[FAIL] code=$($r.code) error=$($r.error) raw=$outFile"); exit 1 }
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
