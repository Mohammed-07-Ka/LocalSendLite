$appDir = Split-Path -Parent $PSScriptRoot
$exe = Join-Path $appDir "LocalSendLite.exe"
if ((Test-Path $exe) -and (Get-Process -Name "LocalSendLite" -ErrorAction SilentlyContinue)) {
    try { Start-Process -FilePath $exe -ArgumentList "--exit" -Wait -WindowStyle Hidden } catch {}
    $deadline = (Get-Date).AddSeconds(3)
    while ((Get-Date) -lt $deadline -and (Get-Process -Name "LocalSendLite" -ErrorAction SilentlyContinue)) {
        Start-Sleep -Milliseconds 150
    }
}
Stop-ScheduledTask -TaskName "LocalSendLite" -ErrorAction SilentlyContinue
Unregister-ScheduledTask -TaskName "LocalSendLite" -Confirm:$false -ErrorAction SilentlyContinue
Get-Process -Name "LocalSendLite", "localsend-cli" -ErrorAction SilentlyContinue | Stop-Process -Force
$lnk = Join-Path ([Environment]::GetFolderPath("SendTo")) "LocalSend Lite.lnk"
if (Test-Path $lnk) { Remove-Item $lnk -Force }
Write-Host "LocalSend Lite removed (Downloads and config folder were kept intact)." -ForegroundColor Yellow
