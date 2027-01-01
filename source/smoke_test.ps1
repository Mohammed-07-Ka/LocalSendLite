$ErrorActionPreference = "Stop"
$appDir = Split-Path -Parent $PSScriptRoot
$exe = Join-Path $appDir "LocalSendLite.exe"

if (-not (Test-Path $exe)) { throw "LocalSendLite.exe not found at $exe. Run source\build.bat first." }

# 1. StagingHelper: fresh timestamps, duplicate filename isolation, untouched originals, cleanup
$asm = [System.Reflection.Assembly]::LoadFile($exe)
$stagingType = $asm.GetType("LocalSendLite.Program+StagingHelper")
$stageMethod = $stagingType.GetMethod("StageWithFreshTimestamps")
$cleanupMethod = $stagingType.GetMethod("Cleanup")

$tmp = Join-Path $env:TEMP ("lsl_smoke_stage_" + [guid]::NewGuid().ToString("N"))
$sub1 = Join-Path $tmp "a"
$sub2 = Join-Path $tmp "b"
$folder = Join-Path $tmp "Folder"
New-Item -ItemType Directory -Path $sub1, $sub2, $folder -Force | Out-Null
$f1 = Join-Path $sub1 "photo.jpg"
$f2 = Join-Path $sub2 "photo.jpg"
$f3 = Join-Path $folder "doc.pdf"
[System.IO.File]::WriteAllBytes($f1, [byte[]](1, 2, 3))
[System.IO.File]::WriteAllBytes($f2, [byte[]](4, 5, 6, 7))
[System.IO.File]::WriteAllBytes($f3, [byte[]](8, 9, 10))
$oldDt = [DateTime]::new(2026, 12, 15, 10, 0, 0, [DateTimeKind]::Utc)
foreach ($f in @($f1, $f2, $f3)) {
    [System.IO.File]::SetCreationTimeUtc($f, $oldDt)
    [System.IO.File]::SetLastWriteTimeUtc($f, $oldDt)
}

$nowBefore = [DateTime]::UtcNow.AddSeconds(-2)
$res = $stageMethod.Invoke($null, @([string[]]@($f1, $f2, $folder), [long]10, $null))
if (-not $res.Staged -or $res.SendPaths.Length -ne 3) { throw "Staging failed!" }
$stagedDoc = Join-Path $res.SendPaths[2] "doc.pdf"
foreach ($sp in @($res.SendPaths[0], $res.SendPaths[1], $stagedDoc)) {
    if ((Get-Item $sp).LastWriteTimeUtc -lt $nowBefore) { throw "Staged file timestamp is not fresh: $sp" }
}
if ((Get-Item $res.SendPaths[0]).Length -ne 3 -or (Get-Item $res.SendPaths[1]).Length -ne 4) { throw "Duplicate filename collision!" }
if ((Get-Item $f1).LastWriteTimeUtc -ne $oldDt -or (Get-Item $f2).LastWriteTimeUtc -ne $oldDt -or (Get-Item $f3).LastWriteTimeUtc -ne $oldDt) {
    throw "Original file timestamp was modified!"
}
$cleanupMethod.Invoke($null, @($res.RootDir))
if (Test-Path $res.RootDir) { throw "Staging folder was not deleted!" }

# Early cancellation stops before copying any files
$cancelFn = [Func[bool]]{ return $true }
$cancelRes = $stageMethod.Invoke($null, @([string[]]@($f1, $f2, $folder), [long]10, $cancelFn))
if ($cancelRes.Staged -or -not [string]::IsNullOrEmpty($cancelRes.RootDir)) { throw "Cancelled staging should abort immediately!" }

Remove-Item $tmp -Recurse -Force -ErrorAction SilentlyContinue
Write-Host "PASS: StagingHelper (including early cancel)" -ForegroundColor Green

# 2. SendPayload.FromPaths returns immediately with SizePending=True for folders
$payloadType = $asm.GetType("LocalSendLite.Program+SendPayload")
$tmpDir = Join-Path $env:TEMP ("lsl_smoke_size_" + [guid]::NewGuid().ToString("N"))
New-Item -ItemType Directory -Path $tmpDir -Force | Out-Null
[System.IO.File]::WriteAllBytes((Join-Path $tmpDir "x.bin"), [byte[]](1, 2, 3, 4, 5))
$p = $payloadType.GetMethod("FromPaths").Invoke($null, @(,[string[]]@($tmpDir)))
if (-not $p.SizePending) { throw "Expected SizePending=True for folder payload!" }
$argsArr = [object[]]@([string[]]@($tmpDir), 0, [long]0)
$payloadType.GetMethod("PopulateTotals").Invoke($null, $argsArr) | Out-Null
if ($argsArr[1] -ne 1 -or $argsArr[2] -ne 5) { throw "PopulateTotals returned wrong values!" }
Remove-Item $tmpDir -Recurse -Force -ErrorAction SilentlyContinue
Write-Host "PASS: SendPayload async folder sizing" -ForegroundColor Green

# 3. End-to-end --test mode: Arabic + English multi-line clipboard copy, received timestamp fix,
#    and verifying a watched file whose CreationTimeUtc is > 90s old stays untouched.
$testDir = Join-Path $env:TEMP ("lsl_smoke_recv_" + [guid]::NewGuid().ToString("N"))
New-Item -ItemType Directory -Path $testDir -Force | Out-Null
$oldRecv = Join-Path $testDir "old_dec.pdf"
$staleWatched = Join-Path $testDir "stale_browser.zip"
$staleOldUtc = [DateTime]::new(2026, 12, 1, 9, 0, 0, [DateTimeKind]::Utc)

$pyScript = Join-Path $testDir "fake_cli.py"
$fakeCli = Join-Path $testDir "fake_cli.cmd"
$pyCode = @"
import ctypes, os, sys, time
from datetime import datetime, timezone
sys.stdout.reconfigure(encoding='utf-8')
print("Alias: TestPC", flush=True)
print("Port: 53317", flush=True)
print(r"Destination: $testDir", flush=True)
time.sleep(0.25)

# Create stale watched file AFTER FileSystemWatcher starts, with CreationTimeUtc = 5 min ago (>90s)
stale = r"$staleWatched"
with open(stale, "wb") as f:
    f.write(b"stale")
dec_stale = datetime(2026, 12, 1, 9, 0, 0, tzinfo=timezone.utc).timestamp()
os.utime(stale, (dec_stale, dec_stale))
five_min_ago_ft = int((time.time() - 300 + 11644473600) * 10000000)
class FILETIME(ctypes.Structure):
    _fields_ = [("low", ctypes.c_uint32), ("high", ctypes.c_uint32)]
ft = FILETIME(five_min_ago_ft & 0xFFFFFFFF, five_min_ago_ft >> 32)
h = ctypes.windll.kernel32.CreateFileW(stale, 0x0100, 7, None, 3, 0x80, None)
ctypes.windll.kernel32.SetFileTime(h, ctypes.byref(ft), None, None)
ctypes.windll.kernel32.CloseHandle(h)

p = r"$oldRecv"
with open(p, "wb") as f:
    f.write(b"abc")
dec_ts = datetime(2026, 12, 20, 12, 0, 0, tzinfo=timezone.utc).timestamp()
os.utime(p, (dec_ts, dec_ts))
time.sleep(0.3)
print("\x1b[32mR\x1b[0m Mi: Received 1 file (3 B, took 0.1s)", flush=True)
time.sleep(0.5)
print("\x1b[32mR\x1b[0m Mi: Message received", flush=True)
print("  Smoke Test Arabic", flush=True)
print("  " + "\u0645\u0631\u062d\u0628\u0627", flush=True)
time.sleep(0.5)
"@
[System.IO.File]::WriteAllText($pyScript, $pyCode, (New-Object System.Text.UTF8Encoding($false)))
[System.IO.File]::WriteAllText($fakeCli, "@echo off`r`npython `"$pyScript`"`r`n", [System.Text.Encoding]::ASCII)

Add-Type -AssemblyName System.Windows.Forms
$hadText = $false; $origClip = ""
try { if ([System.Windows.Forms.Clipboard]::ContainsText()) { $hadText = $true; $origClip = [System.Windows.Forms.Clipboard]::GetText() } } catch {}
try {
    $proc = Start-Process -FilePath $exe -ArgumentList "--test", "--cli", $fakeCli, "--watch", $testDir -PassThru
    $proc.WaitForExit(10000) | Out-Null

    $expectedArabic = ([string][char]0x0645 + [char]0x0631 + [char]0x062D + [char]0x0628 + [char]0x0627)
    $clip = [System.Windows.Forms.Clipboard]::GetText()
    if ($clip -ne ("Smoke Test Arabic`r`n" + $expectedArabic)) { throw "Clipboard mismatch: $clip" }
    $fi = Get-Item $oldRecv
    if ([Math]::Abs(($fi.CreationTimeUtc - $fi.LastWriteTimeUtc).TotalSeconds) -ge 2) {
        throw "Received file timestamp was not updated!"
    }
    if ((Get-Item $staleWatched).LastWriteTimeUtc -ne $staleOldUtc) {
        throw "Watched stale file (>90s CreationTimeUtc) timestamp was modified!"
    }
} finally {
    if ($hadText) { try { [System.Windows.Forms.Clipboard]::SetText($origClip) } catch {} }
    else { try { [System.Windows.Forms.Clipboard]::Clear() } catch {} }
    Remove-Item $testDir -Recurse -Force -ErrorAction SilentlyContinue
}
Write-Host "PASS: Receive timestamp fix + Arabic clipboard + stale watched file untouched" -ForegroundColor Green

# 4. ParseLatestReleaseJson: detects newer stable version + .zip asset + digest, rejects drafts/prereleases/equal/older
$ctxType = $asm.GetType("LocalSendLite.Program+LiteContext")
$parseMethod = $ctxType.GetMethod("ParseLatestReleaseJson")
$sha = "A" * 64
$newerJson = '{"tag_name":"v1.3.0","draft":false,"prerelease":false,"html_url":"https://github.com/Mohammed-07-Ka/LocalSendLite/releases/tag/v1.3.0","assets":[{"name":"LocalSendLite-v1.3.0.zip","digest":"sha256:' + $sha.ToLower() + '","browser_download_url":"https://github.com/Mohammed-07-Ka/LocalSendLite/releases/download/v1.3.0/LocalSendLite-v1.3.0.zip"}]}'
$upd = $parseMethod.Invoke($null, @([string]$newerJson, [string]"1.2.1"))
if ($null -eq $upd -or $upd.VersionTag -ne "v1.3.0" -or -not $upd.ZipDownloadUrl.EndsWith("LocalSendLite-v1.3.0.zip") -or $upd.ZipSha256 -ne $sha) {
    throw "ParseLatestReleaseJson failed to detect newer version or digest!"
}
foreach ($skipJson in @(
    '{"tag_name":"v1.2.1","draft":false,"prerelease":false,"assets":[]}',
    '{"tag_name":"v1.1.9","draft":false,"prerelease":false,"assets":[]}',
    '{"tag_name":"v1.3.0-beta.1","draft":false,"prerelease":false,"assets":[]}',
    '{"tag_name":"v1.3.0","draft":true,"prerelease":false,"assets":[]}',
    '{"tag_name":"v1.3.0","draft":false,"prerelease":true,"assets":[]}'
)) {
    if ($null -ne $parseMethod.Invoke($null, @([string]$skipJson, [string]"1.2.1"))) {
        throw "ParseLatestReleaseJson should ignore: $skipJson"
    }
}
Write-Host "PASS: GitHub release update parser" -ForegroundColor Green

# 5. update.ps1 refuses non-GitHub download URLs
$updateScript = Join-Path $PSScriptRoot "update.ps1"
$rejected = $false
try {
    & $updateScript -DownloadUrl "https://example.com/evil.zip" -TargetTag "v9.9.9" -NoPause | Out-Null
} catch {
    if ($_.Exception.Message -like "*unexpected URL*") { $rejected = $true }
}
if (-not $rejected) { throw "update.ps1 did not reject an untrusted URL!" }
Write-Host "PASS: update.ps1 URL allowlist guard" -ForegroundColor Green
