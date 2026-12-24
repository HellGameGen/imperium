@echo off
setlocal
set "CLI=%~dp0..\dist\imperium.exe"
"%CLI%" shutdown
