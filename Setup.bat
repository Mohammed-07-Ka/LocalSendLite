@echo off
setlocal
powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0source\install.ps1"
if errorlevel 1 (
    echo Setup failed.
    if "%~1" neq "--quiet" pause
    exit /b 1
)
echo.
echo Done! Look for the LocalSend icon in the system tray (near the clock).
if "%~1" neq "--quiet" pause
