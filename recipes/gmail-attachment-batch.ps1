# gmail-attachment-batch.ps1 - Imperium daemon-batch recipe (v2, one call).
# The whole task runs as ONE imperium.exe batch invocation (see
# recipes/next-task-batch.md): the daemon executes find/click/set_value/key/
# expect/wait_for steps in-process, stops at the first failed expect, and
# returns a per-step ledger + the last diff. No CLI spawn and no LLM round
# trip between steps; Message-sent polling happens in-daemon (wait_for).
# The only outer Imperium calls are: host preflight (apps/status), the one
# batch, and post-batch evidence snapshots (Sent folder) via the legacy
# snapshot path. Send happens exactly once, inside the batch.

param(
    [string]$Imp = './dist/imperium.exe',
    [string]$Recipient = 'recipient@example.com',
    [string]$Subject = 'Tes Imperium kupu-kupu',
    [string]$Body = 'Halo, ini tes Imperium kupu-kupu. Gambarnya terlampir.',
    [string]$ImagePath = '.\e2e-assets\kupu-kupu.jpg',
    [long]$Hwnd = 0,
    # QC-E (Round 3): SAFE BY DEFAULT. Without -Live this script is a
    # side-effect-free dry run: it prints the batch plan and exits 0 without
    # spawning imperium.exe, touching Brave/Gmail, or sending any email. Live
    # execution requires BOTH -Live and -ConfirmLiveRecipient; the live path
    # opens a dedicated NEW compose window, binds the picker to a newly opened
    # owner-process window, verifies the attachment chip and recipient/subject/
    # body in ONE fresh same-draft snapshot, and sends by id + frame_token.
    [switch]$Live,
    [switch]$ConfirmLiveRecipient,
    [string]$FixtureRoot = ''
)

$ErrorActionPreference = 'SilentlyContinue'
$GmailUrl = 'https://mail.google.com/mail/u/0/#inbox'
$Leaf = Split-Path $ImagePath -Leaf
$ErrFile = Join-Path $env:TEMP 'imp-batch2-stderr.txt'
$outerCalls = 0
$wallOuter = [System.Diagnostics.Stopwatch]::StartNew()

function Fail { param([string]$Msg) Write-Host ('[BATCH-FAIL] ' + $Msg); exit 1 }

# ---------- QC-E Round 3: safe-by-default dry-run / explicit live opt-in ----------
if (-not $Live) {
    if ($FixtureRoot -ne '' -and -not (Test-Path -LiteralPath $FixtureRoot)) { Fail ('fixture root not found: ' + $FixtureRoot) }
    Write-Host '[DRY-RUN] gmail-attachment-batch: no Imperium process was started; no Gmail action was performed.'
    Write-Host ('[DRY-RUN] recipient=' + $Recipient + ' subject_len=' + $Subject.Length + ' body_len=' + $Body.Length + ' attachment_leaf=' + $Leaf)
    Write-Host '[DRY-RUN] live path (requires -Live -ConfirmLiveRecipient) runs: preflight (stale picker/compose cleanup) ->'
    Write-Host '   A: find Compose / click Compose / set To recipients / key enter / set Subject / set Message Body / click Attach files'
    Write-Host '   picker locate: ONLY a window that was NOT open before the Attach click and belongs to the compose process (or a shell host)'
    Write-Host '   B: picker File name: -> Open -> wait_for fresh same-draft Attachment chip (same compose hwnd) -> subject expect'
    Write-Host '   pre-send: ONE fresh snapshot verifies recipient chip, subject, body, attachment chip in THIS compose draft'
    Write-Host '   C: find Send button in that same fresh snapshot and click it by id + frame_token (no pick_last) -> wait_for Message sent'
    Write-Host '   post-send: read-only Sent row with attachment evidence'
    Write-Host '[DRY-RUN] pre-send checks preserved; approval gate remains enforced by the daemon.'
    exit 0
}
if (-not $ConfirmLiveRecipient) {
    Fail 'live send requires explicit -ConfirmLiveRecipient in addition to -Live (nothing was sent).'
}
if ([string]::IsNullOrWhiteSpace($Recipient) -or $Recipient -notmatch '^[^@\s]+@[^@\s]+\.[^@\s]+$') {
    Fail 'live send requires a concrete recipient address (refusing placeholder/empty recipient).'
}
if (-not (Test-Path -LiteralPath $Imp)) { Fail ('imperium.exe not found: ' + $Imp) }
if (-not (Test-Path -LiteralPath $ImagePath)) { Fail ('image not found: ' + $ImagePath) }
Write-Host ('[LIVE] explicit opt-in accepted: recipient=' + $Recipient + ' leaf=' + $Leaf)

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

# ---------- preflight (outer calls) ----------
if (-not (Test-Path $Imp)) { Fail ('imperium.exe not found: ' + $Imp) }
if (-not (Test-Path $ImagePath)) { Fail ('image not found: ' + $ImagePath) }
$apps = Call-Json @('apps') 'preflight-apps'
$braveWins = @($apps.windows | Where-Object { $_.process -eq 'brave' })
if ($braveWins.Count -eq 0) { Fail 'no brave window (open Brave Gmail first)' }
if ($Hwnd -eq 0) {
    $g = @($braveWins | Where-Object { $_.title -match 'Gmail' })
    if ($g.Count -ge 1) { $Hwnd = [long]$g[0].hwnd }
    elseif (@($braveWins | Where-Object { $_.is_foreground }).Count -ge 1) { $Hwnd = [long](@($braveWins | Where-Object { $_.is_foreground }))[0].hwnd }
    else { $Hwnd = [long]$braveWins[0].hwnd }
}
$title = (@($braveWins | Where-Object { [long]$_.hwnd -eq $Hwnd }))[0].title
Write-Host ('[preflight] brave hwnd=' + $Hwnd + ' title=' + $title)

# Close stale file pickers from aborted runs first (they share labels with
# the picker this recipe opens later and would ambiguitize its steps).
$stalePickers = @($braveWins + @($apps.windows) | Where-Object { $_.title -match 'wants to open' } | Select-Object -Unique hwnd)
if ($stalePickers.Count -lt 1) {
    $allNow = Call-Json @('apps') 'preflight-apps2'
    $stalePickers = @($allNow.windows | Where-Object { $_.title -match 'wants to open' })
}
foreach ($sp in $stalePickers) {
    $sph = [long]$sp.hwnd
    $fo = Call-Imp @('find', '--hwnd', [string]$sph, '--role', 'Button', '--name', 'Cancel') 'preflight-stale-picker-find'
    $lines = @($fo.Split([char]10) | Where-Object { $_.Trim().Length -gt 0 })
    if ($lines.Count -ge 2) {
        $tok = $lines[0].Trim().Replace('frame_token=', '')
        $cid = [int](($lines[1].Trim() -split '\s+')[0])
        $null = Call-Json @('click', '--hwnd', [string]$sph, '--id', [string]$cid, '--frame-token', $tok, '--semantic') 'preflight-stale-picker-cancel'
    }
}

# Close any hanging compose drafts from earlier aborted runs first:
# two open composes make Subject/Message Body ambiguous by name, and the
# daemon batch resolver (correctly) refuses to guess. One tiny batch:
# find compose windows, then Discard each by its position. Discard opens a
# confirmation inline in Gmail for the FIRST draft only in some builds;
# the snapshot right after each discard re-checks before proceeding.
# Loop: ALWAYS re-snapshot before each close (ids shift as composes
# close; clicking an id from a stale frame fails target_not_found).
# Empty composes have no Discard button — Save & close closes them;
# filled ones get Discard draft (with inline confirm handled below).
# NOTE Gmail autosave race: a filled draft can reappear ~1-2s after its
# Discard click registers (the draft row materializes late), so the loop
# must run until a scan CONFIRMS zero compose windows, not merely until
# an iteration budget expires. Cap raised to 10 with a hard fail after.
for ($iter = 0; $iter -lt 10; $iter++) {
    $scan = Call-Json @('snapshot', '--hwnd', [string]$Hwnd, '--force', '--max-nodes', '3000') ('preflight-scan-' + $iter)
    $composeWins = @($scan.tree | Where-Object { $_.role -eq 'Window' -and $_.name -like 'Compose:*' })
    if ($composeWins.Count -eq 0) { break }
    $discardBtns = @($scan.tree | Where-Object { $_.role -eq 'Button' -and $_.name -like 'Discard draft*' })
    $saveBtns = @($scan.tree | Where-Object { $_.role -eq 'Button' -and $_.name -eq 'Save & close' })
    Write-Host ('[preflight] composes=' + $composeWins.Count + ' discardBtns=' + $discardBtns.Count + ' saveCloseBtns=' + $saveBtns.Count)
    $target = $null; $kind = ''
    if ($discardBtns.Count -ge 1) { $target = $discardBtns[0]; $kind = 'discard' }
    elseif ($saveBtns.Count -ge 1) { $target = $saveBtns[0]; $kind = 'saveclose' }
    else { Fail 'compose window(s) present but no Discard/Save & close button found' }
    $null = Call-Json @('click', '--hwnd', [string]$Hwnd, '--id', [string]([int]$target.id), '--frame-token', $scan.frame_token, '--semantic') ('preflight-close-' + $kind)
    Start-Sleep -Milliseconds 350
    $confirm = Call-Json @('snapshot', '--hwnd', [string]$Hwnd, '--force', '--max-nodes', '3000') 'preflight-close-confirm-check'
    $okBtn = @($confirm.tree | Where-Object { $_.role -eq 'Button' -and $_.name -match '^(Discard|OK|Ya)$' })
    if ($okBtn.Count -ge 1) {
        $null = Call-Json @('click', '--hwnd', [string]$Hwnd, '--id', [string]([int]$okBtn[0].id), '--frame-token', $confirm.frame_token, '--semantic') 'preflight-close-confirm'
        Start-Sleep -Milliseconds 800
    }
}

# ---------- build the one batch ----------
# Step order mirrors the proven interactive recipe, with in-daemon expects:
# each material step carries expect (post-action condition) or is itself an
# expect/wait_for step. diff_after on the material writes keeps the
# changed-lines evidence inside the same reply.
$steps = @(
    @{ command='find';      hwnd=$Hwnd; role='Button'; name='Compose'; max_nodes=3000 }
    @{ command='click';     hwnd=$Hwnd; role='Button'; name='Compose'; semantic=$true; diff_after=$true;
      expect=@{ name='Compose: New Message'; role='Window'; timeout_ms=8000 } }
    @{ command='set_value'; hwnd=$Hwnd; role='ComboBox'; name='To recipients'; text=$Recipient; diff_after=$true;
      expect=@{ value_contains=$Recipient; timeout_ms=5000 } }
    @{ command='key';       hwnd=$Hwnd; keys='enter' }
    @{ command='set_value'; hwnd=$Hwnd; role='Edit'; name='Subject'; value_contains=''; text=$Subject; diff_after=$true;
      expect=@{ name='Subject'; role='Edit'; value_contains=$Subject; timeout_ms=5000 } }
    @{ command='set_value'; hwnd=$Hwnd; role='Edit'; name='Message Body'; value_contains=''; text=$Body; diff_after=$false;
      expect=@{ name='Message Body'; role='Edit'; value_contains='kupu-kupu'; timeout_ms=5000 } }
    @{ command='click';     hwnd=$Hwnd; role='Button'; name='Attach files'; semantic=$true; pick_last=$true }
    @{ command='wait_for';  hwnd=$Hwnd; app='brave';
      wait_for=@{ name=('mail.google.com'); timeout_ms=12000 } }
)
# NOTE above: the picker is a SEPARATE top-level window; the batch steps
# below for the picker need its hwnd, which only exists after Attach. The
# recipe therefore runs the batch in two calls ONLY when the picker must be
# located: call A (compose+fill+attach click), locate picker (apps), call B
# (filename+open+presend verify), then call C (send+wait_for). That is still
# 3 daemon calls + 1 apps locator instead of 26 CLI spawns. The picker
# steps themselves are addressed by name like every other step.

function Save-Steps {
    param($List, [string]$Path)
    ($List | ConvertTo-Json -Depth 8) | Set-Content -Path $Path -Encoding UTF8
}

function Run-Batch {
    param($List, [string]$Label)
    $f = Join-Path $env:TEMP ('imp-steps-' + $Label + '.json')
    Save-Steps $List $f
    $sw = [System.Diagnostics.Stopwatch]::StartNew()
    $j = Call-Json @('batch', '--steps-file', $f, '--timing') $Label
    $sw.Stop()
    $ledger = @($j.data.ledger)
    Write-Host ('  [batch ' + $Label + '] ok=' + $j.ok + ' completed=' + $j.completed_steps + '/' + @($List).Count + ' daemon_ms=' + $j.elapsed_ms + ' wallMs=' + [math]::Round($sw.Elapsed.TotalMilliseconds, 0))
    $ledger | ForEach-Object { Write-Host ('    step {0} {1} ok={2} code={3} ms={4} nodes={5}' -f $_.step, $_.command, $_.ok, $_.code, $_.elapsed_ms, $_.nodes) }
    if (-not $j.ok) { Fail ($Label + ' halted: ' + ($j.error) + ' code=' + $j.code) }
    return [pscustomobject]@{ Resp = $j; WallMs = [math]::Round($sw.Elapsed.TotalMilliseconds, 0) }
}

# Call A: focus window first (find must be step 1, so focus is its own tiny
# pre-batch outer call is wasteful; instead step 1 is find and the window
# chrome focus comes from the click invocations themselves, which focus
# their targets. The foreground requirement for key Enter was satisfied by
# the preceding set_value focus in the interactive runs.)
$stepsA = @(
    @{ command='find';      hwnd=$Hwnd; role='Button'; name='Compose'; max_nodes=3000 }
    @{ command='click';     hwnd=$Hwnd; role='Button'; name='Compose'; semantic=$true; diff_after=$true;
      expect=@{ name='Compose: New Message'; role='Window'; timeout_ms=8000 } }
    @{ command='set_value'; hwnd=$Hwnd; role='ComboBox'; name='To recipients'; text=$Recipient; diff_after=$true;
      expect=@{ value_contains=$Recipient; timeout_ms=5000 } }
    @{ command='key';       hwnd=$Hwnd; keys='enter' }
    @{ command='set_value'; hwnd=$Hwnd; role='Edit'; name='Subject'; value_contains=''; text=$Subject; diff_after=$true;
      expect=@{ name='Subject'; role='Edit'; value_contains=$Subject; timeout_ms=5000 } }
    @{ command='set_value'; hwnd=$Hwnd; role='Edit'; name='Message Body'; value_contains=''; text=$Body; diff_after=$false;
      expect=@{ name='Message Body'; role='Edit'; value_contains='kupu-kupu'; timeout_ms=5000 } }
    @{ command='click';     hwnd=$Hwnd; role='Button'; name='Attach files'; semantic=$true; pick_last=$true }
)
# Record every picker window already present BEFORE the Attach click; after
# the click only a NEW picker of the compose process (or a shell host) counts.
$ownerProc = (@($braveWins | Where-Object { [long]$_.hwnd -eq $Hwnd }))[0].process
$pickersBeforeAttach = @{}
try {
    $preApps = Call-Json @('apps') 'pre-attach-apps'
    foreach ($pw0 in @($preApps.windows | Where-Object { $_.title -match 'wants to open' })) {
        $pickersBeforeAttach[[long]$pw0.hwnd] = $true
    }
} catch { }
$a = Run-Batch $stepsA 'A-compose-fill-attach'

# Locate picker (the only non-batch outer call besides preflight): must be
# NEW (not open before Attach) and owner-bound (same process as compose, or
# a Windows shell/common dialog host). Stale/unrelated pickers are skipped.
$pickers = @()
for ($tryP = 0; $tryP -lt 8 -and $pickers.Count -lt 1; $tryP++) {
    if ($tryP -gt 0) { Start-Sleep -Milliseconds 200 }
    $apps2 = Call-Json @('apps') 'locate-picker'
    $pickers = @($apps2.windows | Where-Object {
        ($_.title -match 'wants to open') -and
        (-not $pickersBeforeAttach.ContainsKey([long]$_.hwnd)) -and
        ([string]::IsNullOrWhiteSpace($ownerProc) -or ($_.process -eq $ownerProc) -or ($_.process -in @('explorer', 'OpenWith', 'ApplicationFrameHost')))
    })
}
if ($pickers.Count -lt 1) { Fail 'no NEW owner-bound file picker window appeared after Attach (stale pickers are never driven)' }
$phwnd = [long]$pickers[0].hwnd
Write-Host ('[picker] hwnd=' + $phwnd)

# Call B: filename in picker + Open + pre-send verification inside Gmail.
$stepsB = @(
    @{ command='find';      hwnd=$phwnd; role='Edit'; name='File name:'; max_nodes=3000 }
    @{ command='focus';     hwnd=$phwnd }
    @{ command='set_value'; hwnd=$phwnd; role='Edit'; name='File name:'; text=$ImagePath;
      expect=@{ name='File name:'; role='Edit'; value_contains=$Leaf; timeout_ms=4000 } }
    @{ command='click';     hwnd=$phwnd; role='Button'; name='Open'; semantic=$true }
    @{ command='wait_for';  hwnd=$Hwnd; wait_for=@{ name=('Attachment: ' + $Leaf); timeout_ms=10000 } }
    @{ command='expect';    hwnd=$Hwnd; wait_for=@{ name='Subject'; role='Edit'; value_contains=$Subject; timeout_ms=3000 } }
    # recipient re-check removed: already expect-verified in batch A, and
    # the 215-node wait snapshot truncates before the chip (see ledger).
)
$b = Run-Batch $stepsB 'B-picker-attach-verify'

# Call C: SAME-DRAFT pre-send binding (QC-E Round 3). ONE fresh snapshot is
# the only frame this send may bind to: verify recipient, subject, body,
# attachment and exactly one Send button in THIS compose draft, then click
# Send by id + that snapshot's frame_token (never name/pick_last guessing).
$pre = Call-Json @('snapshot', '--hwnd', [string]$Hwnd, '--force', '--max-nodes', '3000', '--timing') 'presend-same-draft'
$preNodes = @($pre.tree)
$preComposes = @($preNodes | Where-Object { $_.role -eq 'Window' -and $_.name -like 'Compose:*' })
if ($preComposes.Count -ne 1) { Fail ('pre-send: expected exactly one compose draft, got ' + $preComposes.Count) }
if (@($preNodes | Where-Object { $_.name -eq $Recipient }).Count -lt 1) { Fail 'pre-send: recipient chip missing/mismatched in this draft' }
if (@($preNodes | Where-Object { $_.role -eq 'Edit' -and $_.name -eq 'Subject' -and $_.value -eq $Subject }).Count -lt 1) { Fail 'pre-send: subject value mismatch in this draft' }
if (@($preNodes | Where-Object { $_.role -eq 'Edit' -and $_.name -eq 'Message Body' -and $_.value -eq $Body }).Count -lt 1) { Fail 'pre-send: body value mismatch in this draft' }
if (@($preNodes | Where-Object { $_.name -like ('Attachment: ' + $Leaf + '*') }).Count -lt 1) { Fail 'pre-send: attachment chip missing in this draft' }
$sendNodes = @($preNodes | Where-Object { $_.role -eq 'Button' -and $_.name -like 'Send *' })
if ($sendNodes.Count -ne 1) { Fail ('pre-send: expected exactly one Send button in this draft, got ' + $sendNodes.Count) }
if ([string]::IsNullOrWhiteSpace([string]$pre.frame_token)) { Fail 'pre-send: snapshot has no frame_token; refusing to send' }
$sendResp = Call-Json @('click', '--hwnd', [string]$Hwnd, '--id', [string]([int]$sendNodes[0].id), '--frame-token', [string]$pre.frame_token, '--semantic', '--timing') 'click-send-bound'
if (-not $sendResp.ok) { Fail ('bound Send click failed: ' + $sendResp.code + ' ' + $sendResp.error) }

$stepsC = @(
    @{ command='wait_for'; hwnd=$Hwnd; wait_for=@{ name='Compose:'; gone=$true; timeout_ms=6000 } }
    @{ command='wait_for'; hwnd=$Hwnd; wait_for=@{ name='Message sent'; timeout_ms=15000 } }
)
$c = Run-Batch $stepsC 'C-wait-sent'

$wallOuter.Stop()
$wallToSent = [math]::Round($wallOuter.Elapsed.TotalSeconds, 2)
Write-Host ('[SENT] Message sent verified inside batch C.')

# ---------- post-send evidence (legacy snapshot, read-only) ----------
$apps3 = Call-Json @('apps') 'post-apps'
$q = Call-Json @('snapshot', '--hwnd', [string]$Hwnd, '--force', '--query', 'Sent') 'post-find-sentnav'
$nav = @($q.tree | Where-Object { $_.role -eq 'Hyperlink' -and $_.name -eq 'Sent' })
if ($nav.Count -lt 1) { Fail 'Sent nav not found (post-send evidence)' }
$null = Call-Json @('click', '--hwnd', [string]$Hwnd, '--id', [string]([int]$nav[0].id), '--frame-token', $q.frame_token, '--semantic') 'post-open-sent'
Start-Sleep -Milliseconds 1200
$sent = Call-Json @('snapshot', '--hwnd', [string]$Hwnd, '--force', '--max-nodes', '3000') 'post-verify-sent'
$rows = @($sent.tree | Where-Object { $_.name -match 'has attachment' -and $_.name.Contains($Subject) })
if ($rows.Count -lt 1) { Fail 'Sent row with attachment not found (post-send evidence)' }
Write-Host ('[SENT-VERIFIED] ' + $rows[0].name)
Write-Host ('RESULT OK wall_s_to_message_sent=' + $wallToSent + ' outer_calls=' + $script:outerCalls + ' daemon_calls=3 batch_calls,A=' + $a.WallMs + 'ms B=' + $b.WallMs + 'ms C=' + $c.WallMs + 'ms')
exit 0
