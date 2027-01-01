$ErrorActionPreference = "Stop"
$appDir = Split-Path -Parent $PSScriptRoot
$exe = Join-Path $appDir "LocalSendLite.exe"
$cli = Join-Path $appDir "localsend-cli.exe"

if (-not (Test-Path $exe)) { throw "LocalSendLite.exe not found in $appDir" }
if (-not (Test-Path $cli)) { throw "localsend-cli.exe not found in $appDir" }

if (-not (Test-Path "$env:WINDIR\System32\vcruntime140.dll")) {
    Write-Host "WARNING: vcruntime140.dll was not found." -ForegroundColor Yellow
    Write-Host "If localsend-cli fails to start, install Microsoft Visual C++ 2015-2022 Redistributable (x64):"
    Write-Host "  winget install Microsoft.VCRedist.2015+.x64"
    Write-Host ""
}

Stop-ScheduledTask -TaskName "LocalSendCLI" -ErrorAction SilentlyContinue
if (Get-Process -Name "LocalSendLite" -ErrorAction SilentlyContinue) {
    # Ask the running instance to quit gracefully so Windows removes its tray icon cleanly (no ghost icon).
    try { Start-Process -FilePath $exe -ArgumentList "--exit" -Wait -WindowStyle Hidden } catch {}
    $deadline = (Get-Date).AddSeconds(3)
    while ((Get-Date) -lt $deadline -and (Get-Process -Name "LocalSendLite" -ErrorAction SilentlyContinue)) {
        Start-Sleep -Milliseconds 150
    }
}
Stop-ScheduledTask -TaskName "LocalSendLite" -ErrorAction SilentlyContinue
Get-Process -Name "LocalSendLite", "LocalSendCLIHelper", "localsend-cli" -ErrorAction SilentlyContinue | Stop-Process -Force
Start-Sleep -Milliseconds 400

$action = New-ScheduledTaskAction -Execute $exe -WorkingDirectory $appDir
$trigger = New-ScheduledTaskTrigger -AtLogOn -User ($env:USERDOMAIN + "\" + $env:USERNAME)
$settings = New-ScheduledTaskSettingsSet -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries -ExecutionTimeLimit ([TimeSpan]::Zero) -RestartCount 3 -RestartInterval (New-TimeSpan -Minutes 1) -MultipleInstances IgnoreNew
$principal = New-ScheduledTaskPrincipal -UserId ($env:USERDOMAIN + "\" + $env:USERNAME) -LogonType Interactive -RunLevel Limited
Register-ScheduledTask -TaskName "LocalSendLite" -Action $action -Trigger $trigger -Settings $settings -Principal $principal -Description "Portable LocalSend Lite background receiver, clipboard sync, timestamp fix, and device picker" -Force | Out-Null

$sendToDir = [Environment]::GetFolderPath("SendTo")
$lnkPath = Join-Path $sendToDir "LocalSend Lite.lnk"
$ws = New-Object -ComObject WScript.Shell
$sc = $ws.CreateShortcut($lnkPath)
$sc.TargetPath = $exe
$sc.Arguments = "--send"
$sc.WorkingDirectory = $appDir
$ico = Join-Path $appDir "localsend.ico"
if (Test-Path $ico) { $sc.IconLocation = "$ico,0" }
$sc.Description = "Send file(s) or folder via LocalSend Lite"
$sc.Save()

Start-ScheduledTask -TaskName "LocalSendLite"

Write-Host "LocalSend Lite installed and started successfully!" -ForegroundColor Green
Write-Host ("  App:     " + $exe)
Write-Host ("  Task:    LocalSendLite (runs at logon, hidden)")
Write-Host ("  Send to: " + $lnkPath)
Write-Host ("  Config:  " + (Join-Path $env:USERPROFILE ".config\localsend-cli"))
