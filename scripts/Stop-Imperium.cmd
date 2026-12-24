@echo off
setlocal
rem Stop-Imperium: the daemon's "shutdown" command is Blocked for agents
rem (RiskClassifier: an agent must never stop the daemon via the wire).
rem The legitimate stop paths are (a) this tray menu item, handled in-process
rem by the physical user, or (b) the agent kill-switch "stop" command, which
rem releases held inputs and stops acting but keeps the daemon up so the
rem user can Resume from the tray. There is no supported CLI shutdown.
rem This script therefore sends the kill-switch "stop" via the CLI.
set "CLI=%~dp0..\dist\imperium.exe"
"%CLI%" stop
