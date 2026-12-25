<#
.SYNOPSIS
  The Windows checks that only a real machine can answer, in one pass, with one report.

.DESCRIPTION
  Run this on the owner's laptop (or a clean Windows VM) after the installer has been built. It does not
  build anything and needs no developer tools: PowerShell and curl.exe, both of which ship with Windows.

  It answers, in order:
    1. what was installed before this run (version, journal rows, admin token hash);
    2. whether the new installer puts 1.0.0 in place and replaces the OmniLink sidecar;
    3. whether the data survived (same admin token, journal rows not lost);
    4. whether the bridge and the dashboard run from the install directory;
    5. whether anything outlives a hard kill of the bridge - the sidecar fix, on real hardware;
    6. whether the uninstaller leaves the install directory behind (the defect that blocked 1.0.0).

  Every check prints PASS or FAIL and the script exits 1 if any of them failed. Nothing is deleted except
  by the uninstaller itself, and the data directory is never touched.

.PARAMETER Setup
  Path to the setup .exe to install.

.PARAMETER Report
  Where to write the report. Default: Desktop\bridge-gate-report.txt
#>
param(
    [Parameter(Mandatory = $true)][string]$Setup,
    [string]$Report = (Join-Path ([Environment]::GetFolderPath('Desktop')) 'bridge-gate-report.txt')
)

$ErrorActionPreference = 'Continue'
$install = Join-Path $env:LOCALAPPDATA 'InstinctDirectBridgeX'
$data = Join-Path $env:LOCALAPPDATA 'InstinctBridgeX'
$adminTokenFile = Join-Path $data 'dashboard.token'
$results = New-Object System.Collections.Generic.List[string]
$failed = 0

function Say($text) { $text | Tee-Object -FilePath $Report -Append | Write-Host }

function Get-AdminToken {
    # The token file is a DPAPI blob on Windows since 1.12: only the product can read it, so ask it. The
    # plain read stays for an install from before that, and for the first run where the host has not written
    # the protected copy yet.
    $raw = ''
    if (Test-Path $adminTokenFile) { $raw = (Get-Content $adminTokenFile -Raw -ErrorAction SilentlyContinue) }
    if ($raw) {
        $trimmed = $raw.Trim()
        if ($trimmed.Length -ge 32 -and $trimmed -match '^[0-9a-fA-F]+$') { return $trimmed }
    }
    $hostExe = Join-Path $install 'InstinctBridgeX.exe'
    if (Test-Path $hostExe) {
        $asked = (& $hostExe '--print-admin-token' ("--data=" + $data) 2>$null | Select-Object -Last 1)
        if ($asked) { return $asked.Trim() }
    }
    return ''
}
function Check($condition, $name, $detail = '') {
    if ($condition) { $script:results.Add("PASS  $name"); Say ("PASS  " + $name + $(if ($detail) { "  ($detail)" } else { '' })) }
    else { $script:failed++; $script:results.Add("FAIL  $name"); Say ("FAIL  " + $name + $(if ($detail) { "  ($detail)" } else { '' })) }
}
function StopEverything {
    foreach ($name in @('InstinctBridgeX', 'InstinctBridgeXDashboard', 'Bridge.Elevated')) {
        Get-Process $name -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue
    }
    Start-Sleep -Seconds 2
}
function JournalRows {
    # The bridge's own admin API, which is the same evidence the dashboard shows.
    if (-not (Test-Path $adminTokenFile)) { return -1 }
    $token = Get-AdminToken
    try {
        $rows = & curl.exe -sk -H "X-Bridge-Admin-Token: $token" 'https://127.0.0.1:8787/admin/log?limit=1000' | ConvertFrom-Json
        return @($rows).Count
    } catch { return -1 }
}
function StartBridgeAndWait($exe, $seconds = 45) {
    $process = Start-Process -FilePath $exe -PassThru
    for ($i = 0; $i -lt ($seconds * 2); $i++) {
        Start-Sleep -Milliseconds 500
        $code = & curl.exe -sk -o NUL -w "%{http_code}" https://127.0.0.1:8787/health 2>$null
        if ($code -eq '200') { return $process }
    }
    return $process
}

Set-Content -Path $Report -Value ("Instinct Direct Bridge X - Windows gate - " + (Get-Date).ToString('u')) -Encoding UTF8
Say ("installer: " + $Setup)
if (-not (Test-Path $Setup)) { Say "the setup file does not exist"; exit 1 }

Say "== 1. before =="
$oldVersion = '-'
$oldJar = 0
$oldRows = -1
$oldTokenHash = '-'
if (Test-Path (Join-Path $install 'InstinctBridgeX.exe')) {
    $oldVersion = (Get-Item (Join-Path $install 'InstinctBridgeX.exe')).VersionInfo.FileVersion
    $jarPath = Join-Path $install 'omni\omni-sidecar.jar'
    if (Test-Path $jarPath) { $oldJar = (Get-Item $jarPath).Length }
    if (Test-Path $adminTokenFile) { $oldTokenHash = (Get-FileHash $adminTokenFile -Algorithm SHA256).Hash }
    $running = StartBridgeAndWait (Join-Path $install 'InstinctBridgeX.exe')
    Start-Sleep -Seconds 3
    $oldRows = JournalRows
    StopEverything
}
Say ("  installed before: " + $oldVersion)
Say ("  sidecar jar before: " + $oldJar + " bytes")
Say ("  journal rows before: " + $oldRows)

Say "== 2. install the new build over it =="
Start-Process -FilePath $Setup -ArgumentList '/S' -Wait
Start-Sleep -Seconds 3
Check (Test-Path $install) 'the install directory exists after installing'
$expected = '1.0.0.0'
foreach ($name in @('InstinctBridgeX.exe', 'InstinctBridgeXDashboard.exe', 'Bridge.Elevated.exe')) {
    $path = Join-Path $install $name
    $version = if (Test-Path $path) { (Get-Item $path).VersionInfo.FileVersion } else { 'missing' }
    Say ("  " + $name + " " + $version)
    Check ($version -eq $expected) ("$name reports 1.0.0.0") $version
}
$newJar = 0
$jarPath = Join-Path $install 'omni\omni-sidecar.jar'
if (Test-Path $jarPath) { $newJar = (Get-Item $jarPath).Length }
Say ("  sidecar jar after: " + $newJar + " bytes")
Check ($newJar -gt 0) 'the OmniLink sidecar jar is present' ($newJar.ToString() + ' bytes')
$newTokenHash = if (Test-Path $adminTokenFile) { (Get-FileHash $adminTokenFile -Algorithm SHA256).Hash } else { '-' }
Check ($oldTokenHash -eq '-' -or $newTokenHash -eq $oldTokenHash) 'the admin token survived the install'

Say "== 3. run it from the install =="
$bridge = StartBridgeAndWait (Join-Path $install 'InstinctBridgeX.exe')
Start-Sleep -Seconds 3
$health = & curl.exe -sk -o NUL -w "%{http_code}" https://127.0.0.1:8787/health 2>$null
Check ($health -eq '200') 'the installed host answers /health over TLS' $health
$newRows = JournalRows
Say ("  journal rows after: " + $newRows)
Check ($oldRows -le 0 -or $newRows -ge $oldRows) 'no journal row was lost' ("before " + $oldRows + ", after " + $newRows)
$omni = & curl.exe -sk -H ("X-Bridge-Admin-Token: " + (Get-AdminToken)) https://127.0.0.1:8787/admin/omni/status 2>$null
Say ("  omni status: " + $omni)

$dashboard = Join-Path $install 'InstinctBridgeXDashboard.exe'
if (Test-Path $dashboard) {
    $dash = Start-Process -FilePath $dashboard -PassThru
    Start-Sleep -Seconds 8
    Check (-not $dash.HasExited) 'the dashboard is still running after 8 seconds'
    try {
        Add-Type -AssemblyName System.Windows.Forms, System.Drawing
        $bounds = [System.Windows.Forms.Screen]::PrimaryScreen.Bounds
        $bitmap = New-Object System.Drawing.Bitmap $bounds.Width, $bounds.Height
        $graphics = [System.Drawing.Graphics]::FromImage($bitmap)
        $graphics.CopyFromScreen($bounds.Location, [System.Drawing.Point]::Empty, $bounds.Size)
        $shot = Join-Path ([Environment]::GetFolderPath('Desktop')) 'bridge-dashboard.png'
        $bitmap.Save($shot, [System.Drawing.Imaging.ImageFormat]::Png)
        Say ("  screenshot: " + $shot)
    } catch { Say ("  screenshot failed: " + $_.Exception.Message) }
    Stop-Process -Id $dash.Id -Force -ErrorAction SilentlyContinue
}

Say "== 4. nothing outlives a hard kill of the bridge =="
Stop-Process -Id $bridge.Id -Force -ErrorAction SilentlyContinue
Start-Sleep -Seconds 4
$left = @(Get-Process -ErrorAction SilentlyContinue | Where-Object { $_.Path -like "$install*" })
Check ($left.Count -eq 0) 'no process from the install directory outlived the bridge' (($left | ForEach-Object { $_.ProcessName + '(' + $_.Id + ')' }) -join ', ')

Say "== 5. uninstall leaves nothing behind =="
$uninstaller = Join-Path $install 'Uninstall.exe'
Check (Test-Path $uninstaller) 'the uninstaller exists'
if (Test-Path $uninstaller) {
    Start-Process -FilePath $uninstaller -ArgumentList '/S' -Wait
    Start-Sleep -Seconds 4
    Check (-not (Test-Path $install)) 'the install directory is gone'
    if (Test-Path $install) {
        $remaining = @(Get-ChildItem $install -Recurse -Force -ErrorAction SilentlyContinue | ForEach-Object { $_.FullName.Substring($install.Length) })
        Say ("  left behind: " + ($remaining -join ', '))
        $running = @(Get-Process -ErrorAction SilentlyContinue | Where-Object { $_.Path -like "$install*" } | ForEach-Object { $_.ProcessName + '(' + $_.Id + ')' })
        Say ("  still running: " + ($running -join ', '))
    }
    Check (Test-Path $data) 'the data directory was kept'
}

Say ""
if ($failed -eq 0) { Say "RESULT: all checks passed"; exit 0 }
Say ("RESULT: " + $failed + " check(s) failed - the report above names them")
exit 1
