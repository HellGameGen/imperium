@echo off
setlocal
set "EXE=%~dp0..\dist\Imperium.Daemon.exe"
if not exist "%EXE%" (
  echo Imperium.Daemon.exe not found at "%EXE%"
  exit /b 1
)
rem Launch via explorer.exe so it detaches completely from any parent terminal Job Object
start "" explorer.exe "%EXE%"
echo Imperium Always-Warm Daemon started (system tray + http://127.0.0.1:47921).
