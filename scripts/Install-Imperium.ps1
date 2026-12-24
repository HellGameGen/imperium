param(
  [switch]$AddToPath,
  [switch]$InstallAntigravitySkill,
  [switch]$InstallStartup,
  [switch]$RemoveStartup,
  [switch]$StartDaemon
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$dist = Join-Path $root 'dist'
$daemonExe = Join-Path $dist 'Imperium.Daemon.exe'
$startupDir = [Environment]::GetFolderPath('Startup')
$shortcutPath = Join-Path $startupDir 'Imperium Daemon.lnk'

if ($RemoveStartup) {
  if (Test-Path $shortcutPath) {
    Remove-Item $shortcutPath -Force
    Write-Host "Removed Startup shortcut: $shortcutPath" -ForegroundColor Green
  } else {
    Write-Host "No Startup shortcut found." -ForegroundColor Yellow
  }
  if (-not ($AddToPath -or $InstallAntigravitySkill -or $InstallStartup -or $StartDaemon)) { exit 0 }
}

Write-Host "Building Imperium (Release)..." -ForegroundColor Cyan
dotnet build (Join-Path $root 'src\Imperium.Daemon\Imperium.Daemon.csproj') -c Release -o $dist --nologo | Out-Host
dotnet build (Join-Path $root 'src\Imperium.Cli\Imperium.Cli.csproj') -c Release -o $dist --nologo | Out-Host

if ($AddToPath) {
  $userPath = [Environment]::GetEnvironmentVariable('Path', 'User')
  if (-not ($userPath -split ';' | Where-Object { $_ -eq $dist })) {
    [Environment]::SetEnvironmentVariable('Path', "$userPath;$dist", 'User')
    Write-Host "Added $dist to User PATH." -ForegroundColor Green
  } else {
    Write-Host "$dist is already in User PATH." -ForegroundColor Yellow
  }
}

if ($InstallAntigravitySkill) {
  $dst = Join-Path $env:USERPROFILE '.gemini\config\skills\imperium'
  New-Item -ItemType Directory -Force -Path $dst | Out-Null
  Copy-Item (Join-Path $root 'skills\imperium\SKILL.md') (Join-Path $dst 'SKILL.md') -Force
  Write-Host "Installed universal skill to $dst\SKILL.md" -ForegroundColor Green
}

if ($InstallStartup) {
  $shell = New-Object -ComObject WScript.Shell
  $lnk = $shell.CreateShortcut($shortcutPath)
  $lnk.TargetPath = $daemonExe
  $lnk.WorkingDirectory = $dist
  $lnk.Description = 'Imperium Always-Warm Desktop Daemon'
  $lnk.Save()
  Write-Host "Installed auto-start shortcut at: $shortcutPath" -ForegroundColor Green
}

if ($StartDaemon) {
  Start-Process -FilePath 'explorer.exe' -ArgumentList "`"$daemonExe`""
  Start-Sleep -Milliseconds 600
  Write-Host "Started Imperium.Daemon.exe (detached warm mode)" -ForegroundColor Green
}

Write-Host "`nDone! Copy-paste MCP configs are in: $(Join-Path $root 'configs\mcp-examples.json')" -ForegroundColor Cyan
