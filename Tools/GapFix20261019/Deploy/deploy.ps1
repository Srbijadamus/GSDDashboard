param(
    [string]$Source          = 'C:\GSDDashboard_staging\Backend\bin\Release\net8.0',
    [string]$LiveRelease     = 'C:\GSDDashboard\Backend\bin\Release\net8.0',
    [string]$LiveRootWwwroot = 'C:\GSDDashboard\Backend\wwwroot',
    [string]$RuntimeConfig   = 'C:\ProgramData\PulseBackend\backend.json',
    [string]$Sentinel        = 'C:\HealthCheck\DEPLOY_IN_PROGRESS',
    [string]$SnapshotRoot    = 'C:\ProgramData\PulseRollback',
    [string]$ExpectedDllSha256 = 'BC2AFF51C6768DFBAB4BB26C96F8A729774C4B66692D55EF1B9FB570842860ED',
    [string]$OutDir          = 'C:\GSDDashboard_secure\Tools\GapFix20261019\Deploy',
    [int]$Port               = 5000
)
# ONE-SHOT live deploy: read actual live hash -> snapshot -> sentinel -> stop the verified
# port-5000 owner -> copy new binaries (appsettings*.json preserved) -> remove sentinel ->
# let the watchdog start the new build -> /health 200 within 90s. On failure the SAME script
# restores the snapshot and lets the watchdog bring the OLD build back up.
$ErrorActionPreference = 'Stop'

function Sha([string]$p) { (Get-FileHash -LiteralPath $p -Algorithm SHA256).Hash }

function Wait-Health([int]$seconds, [string]$label) {
    for ($i = 0; $i -lt $seconds; $i++) {
        try {
            $r = Invoke-WebRequest -Uri "http://127.0.0.1:$Port/health" -UseBasicParsing -TimeoutSec 3
            if ($r.StatusCode -eq 200) { Write-Output "[$label] health 200 after $($i + 1)s"; return $true }
        } catch {}
        Start-Sleep -Seconds 1
    }
    Write-Output "[$label] health NOT 200 within $seconds s"
    return $false
}

function Get-PortOwner([int]$port) {
    $c = Get-NetTCPConnection -LocalPort $port -State Listen -ErrorAction SilentlyContinue | Select-Object -First 1
    if (!$c) { return $null }
    Get-CimInstance Win32_Process -Filter "ProcessId=$($c.OwningProcess)" -ErrorAction SilentlyContinue
}

if (!(Test-Path -LiteralPath $OutDir)) { New-Item -ItemType Directory -Path $OutDir -Force | Out-Null }

# ── 1. Precondition: the live DLL is the expected (previous) build ────────────────
$liveDll = Join-Path $LiveRelease 'GSDDashboard.API.dll'
$before = Sha $liveDll
Write-Output "live DLL before : $before"
if ($before -ne $ExpectedDllSha256) { throw "PRECONDITION FAILED: live DLL is $before, expected $ExpectedDllSha256 — live changed, abort." }
Write-Output 'precondition    : OK'

# ── 2. Snapshot (live Release + both static roots + runtime config) ──────────────
$snapshot = Join-Path $SnapshotRoot "gapfix-$(Get-Date -Format 'yyyyMMdd-HHmmss')"
New-Item -ItemType Directory -Path $snapshot -Force | Out-Null
$captures = @(
    @{ Name = 'release';         Path = $LiveRelease },
    @{ Name = 'release-wwwroot'; Path = (Join-Path $LiveRelease 'wwwroot') },
    @{ Name = 'wwwroot';         Path = $LiveRootWwwroot }
)
foreach ($c in $captures) {
    $dest = Join-Path $snapshot $c.Name
    New-Item -ItemType Directory -Path $dest -Force | Out-Null
    Copy-Item -Path (Join-Path $c.Path '*') -Destination $dest -Recurse -Force
}
Copy-Item -LiteralPath $RuntimeConfig -Destination (Join-Path $snapshot 'backend.json') -Force
Write-Output "snapshot        : $snapshot"

# ── 3. Sentinel (pause the watchdog for the whole stop -> copy window) ────────────
New-Item -ItemType File -Path $Sentinel -Force | Out-Null
Write-Output "sentinel        : created"

# ── 4. Stop the verified port-5000 owner ─────────────────────────────────────────
$proc = Get-PortOwner $Port
if ($proc) {
    if ($proc.ExecutablePath -ne (Join-Path $LiveRelease 'GSDDashboard.API.exe')) {
        Remove-Item -LiteralPath $Sentinel -Force -ErrorAction SilentlyContinue
        throw "Port $Port owner is $($proc.ExecutablePath), not the live executable."
    }
    Stop-Process -Id $proc.ProcessId -Force
    for ($i = 0; $i -lt 20; $i++) {
        Start-Sleep -Milliseconds 500
        if (!(Get-Process -Id $proc.ProcessId -ErrorAction SilentlyContinue)) { break }
    }
    if (Get-Process -Id $proc.ProcessId -ErrorAction SilentlyContinue) { throw 'Live process did not stop.' }
    Write-Output "live process    : stopped (PID $($proc.ProcessId))"
} else {
    Write-Output 'live process    : none listening on port (watchdog will start fresh)'
}

# ── 5. Copy new binaries over the live Release (appsettings*.json preserved) ─────
foreach ($f in (Get-ChildItem -LiteralPath $Source -File)) {
    if ($f.Name -like 'appsettings*.json') { Write-Output "preserved        : $($f.Name)"; continue }
    Copy-Item -LiteralPath $f.FullName -Destination (Join-Path $LiveRelease $f.Name) -Force
}
foreach ($d in (Get-ChildItem -LiteralPath $Source -Directory)) {
    if ($d.Name -eq 'wwwroot') { continue }
    Copy-Item -LiteralPath $d.FullName -Destination (Join-Path $LiveRelease $d.Name) -Recurse -Force
}
$relWww = Join-Path $LiveRelease 'wwwroot'
if (Test-Path -LiteralPath $relWww) { Remove-Item -LiteralPath $relWww -Recurse -Force }
New-Item -ItemType Directory -Path $relWww -Force | Out-Null
Copy-Item -Path (Join-Path $Source 'wwwroot\*') -Destination $relWww -Recurse -Force
if (Test-Path -LiteralPath $LiveRootWwwroot) { Remove-Item -LiteralPath $LiveRootWwwroot -Recurse -Force }
New-Item -ItemType Directory -Path $LiveRootWwwroot -Force | Out-Null
Copy-Item -Path (Join-Path $Source 'wwwroot\*') -Destination $LiveRootWwwroot -Recurse -Force

$newHash = Sha $liveDll
Write-Output "live DLL after  : $newHash"
if ($newHash -eq $before) { throw 'Copy produced no change in the live DLL.' }

# ── 6. Remove sentinel -> watchdog resumes and starts the new build ──────────────
Remove-Item -LiteralPath $Sentinel -Force
Write-Output 'sentinel        : removed'

# ── 7. /health 200 within 90s ────────────────────────────────────────────────────
if (!(Wait-Health 90 'deploy')) {
    Write-Output '!! deploy failed — rolling back from snapshot'
    # Re-pause the watchdog, stop the unhealthy build, restore the snapshot, resume.
    New-Item -ItemType File -Path $Sentinel -Force | Out-Null
    $p = Get-PortOwner $Port
    if ($p) { Stop-Process -Id $p.ProcessId -Force; Start-Sleep -Seconds 2 }
    foreach ($c in $captures) {
        $dest = switch ($c.Name) {
            'release-wwwroot' { $relWww; break }
            'wwwroot'         { $LiveRootWwwroot; break }
            default           { $LiveRelease }
        }
        if (Test-Path -LiteralPath $dest) { Remove-Item -LiteralPath $dest -Recurse -Force }
        New-Item -ItemType Directory -Path $dest -Force | Out-Null
        Copy-Item -Path (Join-Path $snapshot $c.Name '*') -Destination $dest -Recurse -Force
    }
    Copy-Item -LiteralPath (Join-Path $snapshot 'backend.json') -Destination $RuntimeConfig -Force
    Remove-Item -LiteralPath $Sentinel -Force
    $ok = Wait-Health 90 'rollback'
    if (!$ok) { throw 'ROLLBACK FAILED: old build did not come back healthy.' }
    Write-Output "ROLLBACK OK — old build restored from $snapshot"
    $result = @{ outcome = 'rolled-back'; snapshot = $snapshot; beforeDll = $before; attemptedDll = $newHash }
    $result | ConvertTo-Json -Depth 4 | Set-Content -LiteralPath (Join-Path $OutDir 'deploy-receipt.json') -Encoding UTF8
    exit 1
}

Write-Output 'DEPLOY OK — /health 200'
$result = @{
    when = (Get-Date).ToString('o')
    outcome = 'deployed'
    snapshot = $snapshot
    beforeDll = $before
    newDll = $newHash
    source = $Source
}
$result | ConvertTo-Json -Depth 4 | Set-Content -LiteralPath (Join-Path $OutDir 'deploy-receipt.json') -Encoding UTF8
Write-Output "new DLL         : $newHash"
Write-Output "snapshot        : $snapshot"
