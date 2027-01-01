@echo off
setlocal
powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0source\uninstall.ps1"
if "%~1" neq "--quiet" pause
