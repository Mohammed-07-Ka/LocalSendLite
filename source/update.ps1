param(
    [Parameter(Mandatory = $true)][string]$DownloadUrl,
    [Parameter(Mandatory = $false)][string]$TargetTag = "latest",
    [Parameter(Mandatory = $false)][string]$ExpectedSha256 = "",
    [switch]$NoPause
)

$ErrorActionPreference = "Stop"
$appDir = Split-Path -Parent $PSScriptRoot
$allowedPrefix = "https://github.com/Mohammed-07-Ka/LocalSendLite/releases/download/"

if (-not $DownloadUrl.StartsWith($allowedPrefix, [StringComparison]::OrdinalIgnoreCase)) {
    throw "Refusing to download update from unexpected URL: $DownloadUrl"
}

$tmpRoot = Join-Path $env:TEMP ("LocalSendLite_Update_" + [guid]::NewGuid().ToString("N"))
$zipPath = Join-Path $tmpRoot "update.zip"
$extractDir = Join-Path $tmpRoot "extracted"
New-Item -ItemType Directory -Path $extractDir -Force | Out-Null

try {
    Write-Host ("Downloading LocalSend Lite " + $TargetTag + " from GitHub...") -ForegroundColor Cyan
    [Net.ServicePointManager]::SecurityProtocol = [Net.ServicePointManager]::SecurityProtocol -bor [Net.SecurityProtocolType]::Tls12
    Invoke-WebRequest -Uri $DownloadUrl -OutFile $zipPath -UseBasicParsing -TimeoutSec 60 -Headers @{ "User-Agent" = "LocalSendLite-Updater" }

    if ($ExpectedSha256 -match "^[0-9A-Fa-f]{64}$") {
        $actualHash = (Get-FileHash -Path $zipPath -Algorithm SHA256).Hash
        if ($actualHash -ne $ExpectedSha256.ToUpperInvariant()) {
            throw "SHA-256 checksum mismatch (expected $ExpectedSha256, got $actualHash)."
        }
        Write-Host "Verified SHA-256 checksum." -ForegroundColor Green
    }

    Write-Host "Extracting package..." -ForegroundColor Cyan
    Expand-Archive -Path $zipPath -DestinationPath $extractDir -Force

    # Handle zip that wraps everything inside a single top-level folder
    $payloadDir = $extractDir
    if (-not (Test-Path (Join-Path $payloadDir "LocalSendLite.exe"))) {
        $subDirs = Get-ChildItem -Path $extractDir -Directory
        if ($subDirs.Count -eq 1 -and (Test-Path (Join-Path $subDirs[0].FullName "LocalSendLite.exe"))) {
            $payloadDir = $subDirs[0].FullName
        }
    }
    if (-not (Test-Path (Join-Path $payloadDir "LocalSendLite.exe")) -or -not (Test-Path (Join-Path $payloadDir "localsend-cli.exe"))) {
        throw "Downloaded archive does not contain LocalSendLite.exe and localsend-cli.exe."
    }

    $currentExe = Join-Path $appDir "LocalSendLite.exe"
    if ((Test-Path $currentExe) -and (Get-Process -Name "LocalSendLite" -ErrorAction SilentlyContinue)) {
        Write-Host "Closing running LocalSend Lite..." -ForegroundColor Cyan
        try { Start-Process -FilePath $currentExe -ArgumentList "--exit" -Wait -WindowStyle Hidden } catch {}
        $deadline = (Get-Date).AddSeconds(4)
        while ((Get-Date) -lt $deadline -and (Get-Process -Name "LocalSendLite" -ErrorAction SilentlyContinue)) {
            Start-Sleep -Milliseconds 150
        }
    }
    Stop-ScheduledTask -TaskName "LocalSendLite" -ErrorAction SilentlyContinue
    Get-Process -Name "LocalSendLite", "localsend-cli" -ErrorAction SilentlyContinue | Stop-Process -Force
    Start-Sleep -Milliseconds 400

    Write-Host "Installing updated files (config and Downloads stay untouched)..." -ForegroundColor Cyan
    Copy-Item -Path (Join-Path $payloadDir "*") -Destination $appDir -Recurse -Force

    $installScript = Join-Path $appDir "source\install.ps1"
    if (Test-Path $installScript) {
        & powershell -NoProfile -ExecutionPolicy Bypass -File $installScript
    } else {
        Start-ScheduledTask -TaskName "LocalSendLite" -ErrorAction SilentlyContinue
    }

    Write-Host ("Updated successfully to " + $TargetTag + "!") -ForegroundColor Green
} catch {
    Write-Host ("Update failed: " + $_.Exception.Message) -ForegroundColor Red
    if (-not $NoPause) { Read-Host "Press Enter to close" | Out-Null }
    exit 1
} finally {
    Remove-Item -Path $tmpRoot -Recurse -Force -ErrorAction SilentlyContinue
}
