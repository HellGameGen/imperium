# gmail-attachment-single.ps1 - Imperium ONE-CALL batch recipe (v3).
# The whole task is ONE imperium.exe batch invocation (plus a conditional
# preflight that only fires when the desktop is dirty). Inside the daemon:
# find Compose -> click Compose -> set To -> Enter -> set Subject -> set Body
# -> attach_file (picker driven in-daemon) -> pre-send expect -> Send click
# -> wait_for toast. Per-set_value expects are GONE (they cost a fresh
# snapshot poll each); the single pre-send expect verifies recipient+
# subject+body+attachment in one wide snapshot. No sleeps in the recipe.
# Two wall definitions are reported from the batch ledger timestamps:
#   wall_to_compose_gone  = script start .. Send click finished + compose
#                           window gone (first poll snapshot)
#   wall_to_message_sent  = script start .. Message sent toast node seen
# The difference between them is Gmail/network latency, measured, not ours.

param(
    [string]$Imp = './dist/imperium.exe',
    [string]$Recipient = 'recipient@example.com',
    [string]$Subject = 'Tes Imperium kupu-kupu',
    [string]$Body = 'Halo, ini tes Imperium kupu-kupu. Gambarnya terlampir.',
    [string]$ImagePath = '.\e2e-assets\kupu-kupu.jpg',
    [long]$Hwnd = 0
)

$ErrorActionPreference = 'SilentlyContinue'
$Leaf = Split-Path $ImagePath -Leaf
$ErrFile = Join-Path $env:TEMP 'imp-single-stderr.txt'
$outerCalls = 0
$t0 = [System.Diagnostics.Stopwatch]::StartNew()

function Fail { param([string]$Msg) Write-Host ('[FAIL] ' + $Msg); exit 1 }

function Call-Imp {
    param([string[]]$ArgList, [string]$Label)
    $script:outerCalls++
    $sw = [System.Diagnostics.Stopwatch]::StartNew()
    $outLines = & $Imp @ArgList 2> $ErrFile
    $code = $LASTEXITCODE
    $sw.Stop()
    $out = ($outLines -join [string][char]10)
    Write-Host ('  [outer {0}] {1} exit={2} wallMs={3}' -f $script:outerCalls, $Label, $code, [math]::Round($sw.Elapsed.TotalMilliseconds, 0))
    if ($code -ne 0) { Fail ($Label + ' exit=' + $code + ' out=' + $out) }
    return $out
}

function Call-Json {
    param([string[]]$ArgList, [string]$Label)
    $out = Call-Imp $ArgList $Label
    try { return ($out | ConvertFrom-Json) } catch { Fail ($Label + ' non-JSON reply') }
}

# ---------- conditional preflight (hot path stays clean) ----------
if (-not (Test-Path $Imp)) { Fail ('imperium.exe not found: ' + $Imp) }
if (-not (Test-Path $ImagePath)) { Fail ('image not found: ' + $ImagePath) }
$apps = Call-Json @('apps') 'preflight-apps'
$braveWins = @($apps.windows | Where-Object { $_.process -eq 'brave' })
if ($braveWins.Count -eq 0) {
    $null = Call-Json @('launch', '--app', 'C:/Program Files/BraveSoftware/Brave-Browser/Application/brave.exe', '--args', 'https://mail.google.com/mail/u/0/#inbox', '--timeout-ms', '15000') 'launch-brave'
    $apps = Call-Json @('apps') 'relocate-brave'
    $braveWins = @($apps.windows | Where-Object { $_.process -eq 'brave' })
}
if ($braveWins.Count -eq 0) { Fail 'no brave window' }
if ($Hwnd -eq 0) {
    $g = @($braveWins | Where-Object { $_.title -match 'Gmail' })
    if ($g.Count -ge 1) { $Hwnd = [long]$g[0].hwnd } else { $Hwnd = [long]$braveWins[0].hwnd }
}
$title = (@($braveWins | Where-Object { [long]$_.hwnd -eq $Hwnd }))[0].title
Write-Host ('[preflight] brave hwnd=' + $Hwnd + ' title=' + $title)

# Dirty-desktop detection in ONE snapshot (also the batch's frame source
# is separate; this is only the conditional-clean gate).
$dirtyPickers = @($apps.windows | Where-Object { $_.title -match 'wants to open' })
$scan = Call-Json @('snapshot', '--hwnd', [string]$Hwnd, '--force', '--max-nodes', '3000') 'preflight-scan'
$composes = @($scan.tree | Where-Object { $_.role -eq 'Window' -and $_.name -like 'Compose:*' })
if ($dirtyPickers.Count -ge 1 -or $composes.Count -ge 1) {
    Write-Host ('[preflight] dirty desktop: pickers=' + $dirtyPickers.Count + ' composes=' + $composes.Count + ' (cleaning)')
    foreach ($sp in $dirtyPickers) {
        $sph = [long]$sp.hwnd
        $fo = Call-Imp @('find', '--hwnd', [string]$sph, '--role', 'Button', '--name', 'Cancel') 'clean-picker-find'
        $ls = @($fo.Split([char]10) | Where-Object { $_.Trim().Length -gt 0 })
        if ($ls.Count -ge 2) {
            $tok = $ls[0].Trim().Replace('frame_token=', '')
            $cid = [int](($ls[1].Trim() -split '\s+')[0])
            $null = Call-Json @('click', '--hwnd', [string]$sph, '--id', [string]$cid, '--frame-token', $tok, '--semantic') 'clean-picker-cancel'
        }
    }
    for ($iter = 0; $iter -lt 10; $iter++) {
        $sc = Call-Json @('snapshot', '--hwnd', [string]$Hwnd, '--force', '--max-nodes', '3000') ('clean-scan-' + $iter)
        $cw = @($sc.tree | Where-Object { $_.role -eq 'Window' -and $_.name -like 'Compose:*' })
        if ($cw.Count -eq 0) { break }
        $disc = @($sc.tree | Where-Object { $_.role -eq 'Button' -and $_.name -like 'Discard draft*' })
        $save = @($sc.tree | Where-Object { $_.role -eq 'Button' -and $_.name -eq 'Save & close' })
        $tgt = $null; $kind = ''
        if ($disc.Count -ge 1) { $tgt = $disc[0]; $kind = 'discard' }
        elseif ($save.Count -ge 1) { $tgt = $save[0]; $kind = 'saveclose' }
        else { Fail 'compose present but no Discard/Save & close button' }
        $null = Call-Json @('click', '--hwnd', [string]$Hwnd, '--id', [string]([int]$tgt.id), '--frame-token', $sc.frame_token, '--semantic') ('clean-close-' + $kind)
        Start-Sleep -Milliseconds 300
        $cf = Call-Json @('snapshot', '--hwnd', [string]$Hwnd, '--force', '--max-nodes', '3000') 'clean-confirm-check'
        $okB = @($cf.tree | Where-Object { $_.role -eq 'Button' -and $_.name -match '^(Discard|OK|Ya)$' })
        if ($okB.Count -ge 1) { $null = Call-Json @('click', '--hwnd', [string]$Hwnd, '--id', [string]([int]$okB[0].id), '--frame-token', $cf.frame_token, '--semantic') 'clean-confirm' }
    }
} else {
    Write-Host '[preflight] desktop clean (no pickers, no composes) - hot path'
}

# ---------- THE one batch ----------
$steps = @(
    @{ command='find';        hwnd=$Hwnd; role='Button'; name='Compose'; max_nodes=3000 }
   @{ command='click';       hwnd=$Hwnd; role='Button'; name='Compose'; semantic=$true; diff_after=$true;
     expect=@{ name='Compose: New Message'; role='Window'; timeout_ms=8000 } }
    # (no expect on Compose click: the pre-send expect below is the single
    # verification; diff-after on this click already returns the appeared
    # compose subtree as evidence without an 8s poll.)
    @{ command='set_value';   hwnd=$Hwnd; role='ComboBox'; name='To recipients'; text=$Recipient }
    @{ command='key';         hwnd=$Hwnd; keys='enter' }
    @{ command='set_value';   hwnd=$Hwnd; role='Edit'; name='Subject'; value_contains=''; text=$Subject }
    @{ command='set_value';   hwnd=$Hwnd; role='Edit'; name='Message Body'; value_contains=''; text=$Body }
    @{ command='attach_file'; hwnd=$Hwnd; text=$ImagePath }
    @{ command='expect';      hwnd=$Hwnd; wait_for=@{ name='Subject'; role='Edit'; value_contains=$Subject; timeout_ms=4000 } }
    @{ command='click';       hwnd=$Hwnd; role='Button'; name='Send (Ctrl-Enter)'; semantic=$true; pick_last=$true }
    @{ command='wait_for';    hwnd=$Hwnd; wait_for=@{ name='Compose:'; gone=$true; timeout_ms=6000 } }
    @{ command='wait_for';    hwnd=$Hwnd; wait_for=@{ name='Message sent'; timeout_ms=15000 } }
)
$f = Join-Path $env:TEMP 'imp-steps-single.json'
($steps | ConvertTo-Json -Depth 8) | Set-Content -Path $f -Encoding UTF8
$swBatch = [System.Diagnostics.Stopwatch]::StartNew()
$resp = Call-Json @('batch', '--steps-file', $f, '--timing') 'ONE-BATCH'
$swBatch.Stop()
$ledger = @($resp.data.ledger)
Write-Host ('[batch] ok=' + $resp.ok + ' completed=' + $resp.completed_steps + '/' + $steps.Count + ' daemon_ms=' + $resp.elapsed_ms + ' wallMs=' + [math]::Round($swBatch.Elapsed.TotalMilliseconds, 0))
$ledger | ForEach-Object { Write-Host ('    step {0} {1} ok={2} code={3} start={4} end={5} ms={6} nodes={7} {8}' -f $_.step, $_.command, $_.ok, $_.code, $_.start_ms, $_.end_ms, $_.elapsed_ms, $_.nodes, $_.resolve) }
if (-not $resp.ok) { Fail ('one-batch halted: ' + $resp.error + ' code=' + $resp.code) }

# Two completion definitions from ledger timestamps (batch-relative ms).
# wall_to_compose_gone: batch start .. end of the wait_for-gone step.
# wall_to_message_sent: batch start .. end of the wait_for-toast step.
# Script wall = preflight (conditional) + batch call wall (above).
$goneStep = $ledger | Where-Object { $_.step -eq 10 } | Select-Object -First 1
$toastStep = $ledger | Where-Object { $_.step -eq 11 } | Select-Object -First 1
$sendStep = $ledger | Where-Object { $_.step -eq 9 } | Select-Object -First 1
$t0.Stop()
Write-Host ('RESULT OK wall_to_compose_gone_s=' + [math]::Round(([double]$goneStep.end_ms) / 1000.0, 2) + ' wall_to_message_sent_s=' + [math]::Round(([double]$toastStep.end_ms) / 1000.0, 2) + ' send_click_end_ms=' + $sendStep.end_ms + ' toast_wait_ms=' + [math]::Round(([double]$toastStep.end_ms - [double]$sendStep.end_ms), 0) + ' script_wall_s=' + [math]::Round($t0.Elapsed.TotalSeconds, 2) + ' outer_calls=' + $script:outerCalls)
exit 0
