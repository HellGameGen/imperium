# gmail-attachment.ps1 - Imperium batch recipe (first recipe).
# One unattended run: open Gmail compose in Brave, fill recipient/subject/body,
# attach an image through the Windows file picker, send once, verify Message sent
# and the Sent folder row. Every UI step goes through imperium.exe only.
# Every step carries an expect check; the first failed expect stops the batch.
# Timing is recorded per Imperium call and summarised at the end. The headline
# number is wall-clock from script start to the verified Message sent node
# (the post-send Sent-folder verification after that point is excluded).

param(
    [string]$Imp = './dist/imperium.exe',
    [string]$Recipient = 'recipient@example.com',
    [string]$Subject = 'Tes Imperium kupu-kupu',
    [string]$Body = 'Halo, ini tes Imperium kupu-kupu. Gambarnya terlampir.',
    [string]$ImagePath = '',
    [long]$Hwnd = 0,
    # QC-E (Round 3): SAFE BY DEFAULT. Without -Live this script is a pure
    # dry run: prints the step plan and exits 0 without spawning imperium.exe,
    # touching Brave/Gmail, or sending any email. Live execution requires BOTH
    # -Live and -ConfirmLiveRecipient. The live path binds the picker to a NEW
    # owner-process window, checks the attachment chip in THIS draft before
    # sending, and sends by id + frame_token from the same fresh snapshot.
    [switch]$Live,
    [switch]$ConfirmLiveRecipient,
    [string]$FixtureRoot = ''
)

$ErrorActionPreference = 'SilentlyContinue'
$script:TraceStep = 'init-params'
$Leaf = Split-Path $ImagePath -Leaf
if (-not $Live) {
    if ($FixtureRoot -ne '' -and -not (Test-Path -LiteralPath $FixtureRoot)) { Write-Host '[DRY-RUN] fixture root not found'; exit 1 }
    Write-Host '[DRY-RUN] gmail-attachment: no Imperium process was started; no Gmail action was performed.'
    Write-Host ('[DRY-RUN] recipient=' + $Recipient + ' subject_len=' + $Subject.Length + ' body_len=' + $Body.Length + ' attachment_leaf=' + $Leaf)
    Write-Host '[DRY-RUN] live path (requires -Live -ConfirmLiveRecipient): open Gmail compose via Compose click -> fill recipient/subject/body ->'
    Write-Host '   click Attach files -> drive ONLY a NEW owner-bound picker (not open before Attach; same process or shell host) ->'
    Write-Host '   set File name: + Open -> verify fresh same-draft attachment chip + recipient + subject + body in THIS draft ->'
    Write-Host '   send once by id + frame_token from the same fresh snapshot -> wait for Message sent + read-only Sent-folder row.'
    Write-Host '[DRY-RUN] pre-send checks preserved; approval gate remains enforced by the daemon.'
    exit 0
}
if (-not $ConfirmLiveRecipient) { Write-Host '[FAIL] live send requires explicit -ConfirmLiveRecipient in addition to -Live (nothing was sent).'; exit 1 }
if ([string]::IsNullOrWhiteSpace($Recipient) -or $Recipient -notmatch '^[^@\s]+@[^@\s]+\.[^@\s]+$') { Write-Host '[FAIL] live send requires a concrete recipient address.'; exit 1 }
$RepoRoot = '.'
try { if (-not [string]::IsNullOrWhiteSpace($PSScriptRoot)) { $candidate = Split-Path $PSScriptRoot -Parent; if (-not [string]::IsNullOrWhiteSpace($candidate)) { $RepoRoot = $candidate } } } catch { }
if ([string]::IsNullOrWhiteSpace($ImagePath)) { $ImagePath = Join-Path $RepoRoot 'e2e-assets/kupu-kupu.jpg' }
$Leaf = Split-Path $ImagePath -Leaf
Write-Host ('[LIVE] explicit opt-in accepted: recipient=' + $Recipient + ' leaf=' + $Leaf)

$ErrorActionPreference = 'Continue'
$ErrorActionPreference = 'SilentlyContinue'
$script:TraceStep = 'init-params'
$RepoRoot = '.'
$script:TraceStep = 'resolve-repo-root'
try { $script:TraceStep = 'psscriptroot=' + $PSScriptRoot } catch { }
 if (-not [string]::IsNullOrWhiteSpace($PSScriptRoot)) {
     $candidate = Split-Path $PSScriptRoot -Parent
     if (-not [string]::IsNullOrWhiteSpace($candidate)) { $RepoRoot = $candidate }
 }
 if ([string]::IsNullOrWhiteSpace($RepoRoot)) { $RepoRoot = '.' }
if ([string]::IsNullOrWhiteSpace($ImagePath)) { $ImagePath = Join-Path $RepoRoot 'e2e-assets/kupu-kupu.jpg' }
$GmailUrl = 'https://mail.google.com/mail/u/0/#inbox'
$Ledger = @()
$Timer = [System.Diagnostics.Stopwatch]::StartNew()
$ErrFile = Join-Path $env:TEMP 'imp-batch-last-stderr.txt'
$RecRx = [regex]::Escape($Recipient)
$Leaf = Split-Path $ImagePath -Leaf
$failed = $false
$wallToSent = $null

function Stop-Batch {
    param([string]$Step, [string]$Msg)
    Write-Host ('[EXPECT-FAIL] {0}: {1}' -f $Step, $Msg)
    throw $Msg
}

function Assert-True {
    param([bool]$Cond, [string]$Step, [string]$Msg)
    if (-not $Cond) { Stop-Batch $Step $Msg }
}

function RunRaw {
    param([string[]]$ArgList, [string]$Label)
    # NOTE: the global $ErrorActionPreference is 'Continue' in this recipe,
    # which makes a native-command stderr redirect surface the child's
    # stderr lines as PowerShell errors (NativeCommandError records). Guard
    # locally so a timing line can never abort the batch.
    $prevEap = $ErrorActionPreference
    $ErrorActionPreference = 'SilentlyContinue'
    $sw = [System.Diagnostics.Stopwatch]::StartNew()
    $outLines = & $Imp @ArgList 2> $ErrFile
    $code = $LASTEXITCODE
    $sw.Stop()
    $ErrorActionPreference = $prevEAP
    $out = ($outLines -join [string][char]10)
    $err = ''
    if (Test-Path $ErrFile) { $err = (Get-Content $ErrFile -Raw) }
    if ($null -eq $err) { $err = '' }
    $script:Ledger += [pscustomobject]@{ Step = $Label; Exit = $code; WallMs = [math]::Round($sw.Elapsed.TotalMilliseconds, 0); Stderr = $err.Trim() }
    Write-Host ('  [{0}] {1} exit={2} wallMs={3}' -f $script:Ledger.Count, $Label, $code, [math]::Round($sw.Elapsed.TotalMilliseconds, 0))
    return [pscustomobject]@{ Out = $out; Exit = $code }
}

function RunJson {
    param([string[]]$ArgList, [string]$Label)
    $r = RunRaw $ArgList $Label
    Assert-True ($r.Exit -eq 0) $Label ('imperium exit=' + $r.Exit + ' out=' + $r.Out)
    $j = $null
    try { $j = $r.Out | ConvertFrom-Json } catch { Stop-Batch $Label 'response is not JSON' }
    Assert-True ([bool]$j.ok) $Label ('ok=false code=' + $j.code + ' error=' + $j.error)
    return $j
}

function Find-Imp {
    param([long]$Window, [string[]]$FilterArgs, [string]$Label)
    $r = RunRaw (@('find', '--hwnd', [string]$Window) + $FilterArgs) $Label
    Assert-True ($r.Exit -eq 0) $Label ('find exit=' + $r.Exit)
    $all = @($r.Out.Split([char]10) | Where-Object { $_.Trim().Length -gt 0 })
    Assert-True ($all.Count -ge 1) $Label 'empty find output'
    $first = $all[0].Trim()
    Assert-True ($first.StartsWith('frame_token=')) $Label 'missing frame_token line'
    $token = $first.Substring(12).Trim()
    $lines = @()
    if ($all.Count -gt 1) { $lines = @($all[1..($all.Count - 1)] | ForEach-Object { $_.TrimEnd() }) }
    return [pscustomobject]@{ Token = $token; Lines = $lines }
}

function Find-OneId {
    param($Found, [string]$Pattern, [string]$Label)
    $hits = @($Found.Lines | Where-Object { $_ -match $Pattern })
    Assert-True ($hits.Count -ge 1) $Label ('no line matches: ' + $Pattern)
    Assert-True ($hits.Count -eq 1) $Label ('ambiguous matches for: ' + $Pattern)
    return [int](($hits[0].Trim() -split '\s+')[0])
}

function Diff-Id {
    param([string]$DiffText, [string]$Pattern, [string]$Label)
    Assert-True (-not [string]::IsNullOrWhiteSpace($DiffText)) $Label 'empty diff_text'
    $hits = @($DiffText.Split([char]10) | Where-Object { $_ -match $Pattern })
    Assert-True ($hits.Count -ge 1) $Label ('diff has no line: ' + $Pattern)
    $rest = $hits[0].Trim().Substring(1)
    return [int](($rest -split '\s+')[0])
}

function Assert-Text {
    param([string]$Text, [string]$Pattern, [string]$Label)
    Assert-True (-not [string]::IsNullOrWhiteSpace($Text)) $Label 'empty text'
    Assert-True ($Text -match $Pattern) $Label ('text does not match: ' + $Pattern)
}

try {
    Assert-True (Test-Path $Imp) 'precondition' ('imperium.exe not found: ' + $Imp)
    Assert-True (Test-Path $ImagePath) 'precondition' ('image not found: ' + $ImagePath)

    $apps = RunJson @('apps') 'locate-brave'
    $braveWins = @($apps.windows | Where-Object { $_.process -eq 'brave' })
    if ($braveWins.Count -eq 0) {
        $null = RunJson @('launch', '--app', 'C:/Program Files/BraveSoftware/Brave-Browser/Application/brave.exe', '--args', $GmailUrl, '--timeout-ms', '15000') 'launch-brave'
        Start-Sleep -Milliseconds 1500
        $apps = RunJson @('apps') 'relocate-brave'
        $braveWins = @($apps.windows | Where-Object { $_.process -eq 'brave' })
    }
    Assert-True ($braveWins.Count -ge 1) 'locate-brave' 'no brave window'
    if ($Hwnd -eq 0) {
        $fg = @($braveWins | Where-Object { $_.is_foreground })
        if ($fg.Count -ge 1) { $Hwnd = [long]$fg[0].hwnd } else { $Hwnd = [long]$braveWins[0].hwnd }
    }
    $winMatches = @($braveWins | Where-Object { [long]$_.hwnd -eq $Hwnd })
    Assert-True ($winMatches.Count -ge 1) 'locate-brave' 'target brave window not in apps list'
    $winTitle = $winMatches[0].title

    $null = RunJson @('focus', '--hwnd', [string]$Hwnd, '--timing') 'focus-brave'

    if ($winTitle -notmatch 'Gmail') {
        $null = RunJson @('key', '--hwnd', [string]$Hwnd, '--keys', 'ctrl+l', '--timing') 'nav-addressbar'
        $null = RunJson @('type', '--hwnd', [string]$Hwnd, '--text', $GmailUrl, '--timing') 'nav-type-gmail'
        $null = RunJson @('key', '--hwnd', [string]$Hwnd, '--keys', 'enter', '--timing') 'nav-enter'
        Start-Sleep -Milliseconds 3500
    }

    $f = Find-Imp $Hwnd @('--role', 'Button', '--name', 'Compose') 'find-compose'
    $composeId = Find-OneId $f '\sButton\s+Compose\s' 'find-compose'
    $resp = RunJson @('click', '--hwnd', [string]$Hwnd, '--id', [string]$composeId, '--frame-token', $f.Token, '--semantic', '--diff-after', '--timing') 'click-compose'
    Assert-Text $resp.diff_text 'Compose: New Message' 'click-compose'
    $frame = $resp.frame_token
    $toId = Diff-Id $resp.diff_text 'ComboBox To recipients' 'click-compose'

    $resp = RunJson @('set_value', '--hwnd', [string]$Hwnd, '--id', [string]$toId, '--frame-token', $frame, '--text', $Recipient, '--diff-after', '--timing') 'set-recipient'
    Assert-Text $resp.diff_text $RecRx 'set-recipient'
    $frame = $resp.frame_token

    $null = RunJson @('key', '--hwnd', [string]$Hwnd, '--keys', 'enter', '--timing') 'commit-recipient'

    $f = Find-Imp $Hwnd @('--role', 'Edit', '--name', 'Subject') 'find-subject'
    $subjectId = Find-OneId $f '\sEdit\s+Subject\s' 'find-subject'
    $resp = RunJson @('set_value', '--hwnd', [string]$Hwnd, '--id', [string]$subjectId, '--frame-token', $f.Token, '--text', $Subject, '--diff-after', '--timing') 'set-subject'
    Assert-Text $resp.diff_text ([regex]::Escape($Subject)) 'set-subject'
    $frame = $resp.frame_token

    $f = Find-Imp $Hwnd @('--role', 'Edit', '--name', 'Message Body') 'find-body'
    $bodyId = Find-OneId $f '\sEdit\s+Message Body\s' 'find-body'
    $resp = RunJson @('set_value', '--hwnd', [string]$Hwnd, '--id', [string]$bodyId, '--frame-token', $f.Token, '--text', $Body, '--diff-after', '--timing') 'set-body'
    Assert-Text $resp.diff_text ([regex]::Escape($Body)) 'set-body'
    $frame = $resp.frame_token

    # QC-E (Round 3): record picker windows already open BEFORE Attach; only a
    # NEW window of the compose process (or a shell host) may be driven.
    $ownerProc1 = ''
    try { $preApps = RunJson @('apps') 'pre-attach-apps'; $nowA = @($preApps.windows); $ownWin = @($nowA | Where-Object { [long]$_.hwnd -eq $Hwnd }) | Select-Object -First 1; if ($ownWin) { $ownerProc1 = [string]$ownWin.process } } catch { }
    $pickersBeforeAttach = @{}
    try { foreach ($pw0 in @($preApps.windows | Where-Object { $_.title -match 'wants to open' })) { $pickersBeforeAttach[[long]$pw0.hwnd] = $true } } catch { }
    $f = Find-Imp $Hwnd @('--role', 'Button', '--name', 'Attach files') 'find-attach'
    $attachId = Find-OneId $f '\sButton\s+Attach files\s' 'find-attach'
    $null = RunJson @('click', '--hwnd', [string]$Hwnd, '--id', [string]$attachId, '--frame-token', $f.Token, '--semantic', '--timing') 'click-attach'
    Start-Sleep -Milliseconds 1500

    $apps2 = RunJson @('apps') 'locate-picker'
    $pickers = @($apps2.windows | Where-Object {
        ($_.title -match 'wants to open') -and
        (-not $pickersBeforeAttach.ContainsKey([long]$_.hwnd)) -and
        ([string]::IsNullOrWhiteSpace($ownerProc1) -or ($_.process -eq $ownerProc1) -or ($_.process -in @('explorer', 'OpenWith', 'ApplicationFrameHost')))
    })
    Assert-True ($pickers.Count -ge 1) 'locate-picker' 'no NEW owner-bound file picker window found after Attach (stale pickers are never driven)'
    $pickerHwnd = [long]$pickers[0].hwnd

    $null = RunJson @('focus', '--hwnd', [string]$pickerHwnd, '--timing') 'focus-picker'
    $f = Find-Imp $pickerHwnd @('--name', 'File name:') 'find-filename'
    $fileId = Find-OneId $f '\sEdit\s+File name:' 'find-filename'
    $null = RunJson @('set_value', '--hwnd', [string]$pickerHwnd, '--id', [string]$fileId, '--frame-token', $f.Token, '--text', $ImagePath, '--timing') 'set-filename'

    $snapQ = RunJson @('snapshot', '--hwnd', [string]$pickerHwnd, '--force', '--query', 'File name:') 'verify-filename'
    $fnodes = @($snapQ.tree | Where-Object { $_.role -eq 'Edit' -and $_.name -eq 'File name:' })
    Assert-True (@($fnodes | Where-Object { $_.value -eq $ImagePath }).Count -ge 1) 'verify-filename' 'filename value differs from image path'

    $f = Find-Imp $pickerHwnd @('--role', 'Button', '--name', 'Open') 'find-open'
    $openId = Find-OneId $f '\sButton\s+Open\s' 'find-open'
    $null = RunJson @('click', '--hwnd', [string]$pickerHwnd, '--id', [string]$openId, '--frame-token', $f.Token, '--semantic', '--timing') 'click-open'
    Start-Sleep -Milliseconds 2000

    $pre = RunJson @('snapshot', '--hwnd', [string]$Hwnd, '--force', '--max-nodes', '3000', '--timing') 'verify-presend'
    $preNodes = @($pre.tree)
    Assert-True (@($preNodes | Where-Object { $_.name -like ('Attachment: ' + $Leaf + '*') }).Count -ge 1) 'verify-presend' 'attachment chip missing'
    Assert-True (@($preNodes | Where-Object { $_.name -eq 'Subject' -and $_.value -eq $Subject }).Count -ge 1) 'verify-presend' 'subject value mismatch'
    Assert-True (@($preNodes | Where-Object { $_.name -eq 'Message Body' -and $_.value -eq $Body }).Count -ge 1) 'verify-presend' 'body value mismatch'
    Assert-True (@($preNodes | Where-Object { $_.name -eq $Recipient }).Count -ge 1) 'verify-presend' 'recipient chip missing'
    $sendNodes = @($preNodes | Where-Object { $_.role -eq 'Button' -and $_.name -like 'Send *' })
    Assert-True ($sendNodes.Count -eq 1) 'verify-presend' 'send button not uniquely found'
    $sendId = [int]$sendNodes[0].id

    $resp = RunJson @('click', '--hwnd', [string]$Hwnd, '--id', [string]$sendId, '--frame-token', $pre.frame_token, '--semantic', '--diff-after', '--timing') 'click-send'
    Assert-Text $resp.diff_text 'Sending|Message sent' 'click-send'

    $sentOk = $false
    $poll = 0
    while (-not $sentOk -and $poll -lt 25) {
        $poll++
        $q = RunJson @('snapshot', '--hwnd', [string]$Hwnd, '--force', '--query', 'Message sent') ('poll-message-sent-' + $poll)
        $sentOk = (@($q.tree | Where-Object { $_.name -eq 'Message sent' }).Count -ge 1)
        if (-not $sentOk) { Start-Sleep -Milliseconds 700 }
    }
    Assert-True $sentOk 'poll-message-sent' 'Message sent node never appeared'
    $Timer.Stop()
    $wallToSent = [math]::Round($Timer.Elapsed.TotalSeconds, 2)
    Write-Host ('[SENT] Message sent verified. wall_s_to_sent=' + $wallToSent + ' imperium_commands=' + $script:Ledger.Count)

    $q2 = RunJson @('snapshot', '--hwnd', [string]$Hwnd, '--force', '--query', 'Sent') 'find-sent-nav'
    $sentNav = @($q2.tree | Where-Object { $_.role -eq 'Hyperlink' -and $_.name -eq 'Sent' })
    Assert-True ($sentNav.Count -ge 1) 'find-sent-nav' 'Sent nav link not found'
    $null = RunJson @('click', '--hwnd', [string]$Hwnd, '--id', [string]([int]$sentNav[0].id), '--frame-token', $q2.frame_token, '--semantic', '--timing') 'open-sent'
    Start-Sleep -Milliseconds 1500
    $sentSnap = RunJson @('snapshot', '--hwnd', [string]$Hwnd, '--force', '--max-nodes', '3000') 'verify-sent-folder'
    $sentRows = @($sentSnap.tree | Where-Object { $_.name -match 'has attachment' -and $_.name.Contains($Subject) })
    Assert-True ($sentRows.Count -ge 1) 'verify-sent-folder' 'sent row with attachment not found'
    Write-Host '[SENT-VERIFIED] Sent folder row with attachment found.'
} catch {
    $failed = $true
    Write-Host ('[BATCH-FAILED] ' + $_.Exception.Message)
}

Write-Host '--- ledger (imperium commands) ---'
$script:Ledger | ForEach-Object { Write-Host ('  {0} exit={1} wallMs={2} {3}' -f $_.Step, $_.Exit, $_.WallMs, $_.Stderr) }
if (-not $failed) {
    Write-Host ('RESULT OK wall_s_to_sent=' + $wallToSent + ' commands=' + $script:Ledger.Count)
    exit 0
} else {
    Write-Host ('RESULT FAILED commands=' + $script:Ledger.Count)
    exit 1
}
