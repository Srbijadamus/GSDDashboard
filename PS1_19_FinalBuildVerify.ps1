# PS1_19_FinalBuildVerify.ps1
# Build frontend + backend, deploy, run comprehensive verification.
# No here-strings. No Unicode.

$frontendDir = "C:\GSDDashboard\Frontend"
$backendDir  = "C:\GSDDashboard\Backend"
$wwwroot     = "C:\GSDDashboard\Backend\wwwroot"
$baseUrl     = "http://localhost:5000"
$tunnelUrl   = "https://8nh5k5g1-5000.euw.devtunnels.ms"

Write-Host ""
Write-Host "=== PS1_19: Final Build + Verification ===" -ForegroundColor Yellow

# -- 0. Deploy sentinel: pause the watchdog for the entire build+verify --------
# The watchdog (C:\HealthCheck\watchdog_gsd_backend.ps1) checks for this file at
# the top of every loop and will NOT relaunch the exe while it exists, so it can
# never resurrect the old exe mid-copy. It auto-ignores a sentinel older than
# 30 minutes, so a crash here can never leave the backend down indefinitely.
# The finally block at the end of this script always removes it.

$sentinel   = "C:\HealthCheck\DEPLOY_IN_PROGRESS"
$serverProc = $null
New-Item -Path $sentinel -ItemType File -Force | Out-Null
Write-Host "Watchdog sentinel created: $sentinel" -ForegroundColor Cyan
Write-Host "  (watchdog paused; stale valve auto-resumes after 30 min)" -ForegroundColor DarkCyan

try {

# ── 1. npm run build ─────────────────────────────────────────────────────────

Write-Host ""
Write-Host "--- 1. npm run build ---" -ForegroundColor Cyan
Push-Location $frontendDir
npm run build 2>&1 | Write-Host
$buildExit = $LASTEXITCODE
Pop-Location

if ($buildExit -ne 0) {
    Write-Host "FRONTEND BUILD FAILED (exit $buildExit) -- stopping." -ForegroundColor Red
    exit 1
}
Write-Host "Frontend build: SUCCESS" -ForegroundColor Green

# ── 2. Verify wwwroot (vite's outDir writes the build here directly) ────────
# vite.config.ts's build.outDir is '../Backend/wwwroot' (emptyOutDir: true),
# so step 1's `npm run build` already wrote and wiped-then-refilled wwwroot.
# There is no Frontend\dist to check or copy from -- a previous version of
# this script checked/copied dist, which no longer exists, and would have
# left wwwroot deleted (Remove-Item ran, then Copy-Item from a missing dist
# silently failed) on every run. Do not reintroduce a dist-based step.

Write-Host ""
Write-Host "--- 2. Verify wwwroot output ---" -ForegroundColor Cyan
$indexHtml = Join-Path $wwwroot "index.html"
if (-not (Test-Path $indexHtml)) {
    Write-Host "ERROR: index.html not found in $wwwroot" -ForegroundColor Red; exit 1
}
$wwwFiles = Get-ChildItem $wwwroot -Recurse | Measure-Object
Write-Host "wwwroot: $($wwwFiles.Count) files" -ForegroundColor Green

# CARTO key sanity check (defense in depth -- vite.config.ts already aborts
# the build itself if VITE_CARTO_KEY is missing, see 2026-10 watermark incident).
$bundle = Get-ChildItem (Join-Path $wwwroot "assets\index-*.js") -ErrorAction SilentlyContinue |
    Sort-Object LastWriteTime -Descending | Select-Object -First 1
if (-not $bundle) {
    Write-Host "ERROR: no built JS bundle found in $wwwroot\assets" -ForegroundColor Red; exit 1
}
$bundleText = Get-Content $bundle.FullName -Raw
if ($bundleText -notmatch 'cartocdn\.com/[^"'']*key=[^"''&]+') {
    Write-Host "ERROR: built bundle '$($bundle.Name)' has no non-empty CARTO key -- stopping before touching the running backend." -ForegroundColor Red
    exit 1
}
Write-Host "CARTO key check: OK ($($bundle.Name))" -ForegroundColor Green

# ── 3. Stop backend ──────────────────────────────────────────────────────────

Write-Host ""
Write-Host "--- 3. Stop existing GSDDashboard.API process ---" -ForegroundColor Cyan
$proc = Get-Process -Name "GSDDashboard.API" -ErrorAction SilentlyContinue
if ($proc) {
    Stop-Process -Id $proc.Id -Force
    Start-Sleep -Seconds 2
    Write-Host "Stopped PID $($proc.Id)." -ForegroundColor Green
} else {
    Write-Host "No running process." -ForegroundColor DarkGreen
}

# ── 4. (removed) ─────────────────────────────────────────────────────────────
# No copy step needed here -- see the note at step 2. wwwroot already holds
# the verified build from step 1.

# ── 5. Build backend ─────────────────────────────────────────────────────────

Write-Host ""
Write-Host "--- 5. dotnet build -c Release ---" -ForegroundColor Cyan
Push-Location $backendDir
dotnet build --configuration Release 2>&1 | Write-Host
$backendBuild = $LASTEXITCODE
Pop-Location

if ($backendBuild -ne 0) {
    Write-Host "BACKEND BUILD FAILED -- stopping." -ForegroundColor Red; exit 1
}
Write-Host "Backend build: SUCCESS" -ForegroundColor Green

# ── 6. Start server ──────────────────────────────────────────────────────────

Write-Host ""
Write-Host "--- 6. Start server ---" -ForegroundColor Cyan
$serverProc = Start-Process -FilePath "dotnet" `
    -ArgumentList "run", "--project", $backendDir, "--configuration", "Release", "--no-build" `
    -WorkingDirectory $backendDir `
    -PassThru -WindowStyle Hidden
Start-Sleep -Seconds 9
Write-Host "Server PID: $($serverProc.Id)" -ForegroundColor Cyan

# ── 7. API endpoint verification ─────────────────────────────────────────────

Write-Host ""
Write-Host "--- 7. API endpoint verification ---" -ForegroundColor Cyan

$apiTests = @(
    @{ url = "$baseUrl/health";                                                label = "health" },
    @{ url = "$baseUrl/api/wic/locations";                                     label = "wic/locations" },
    @{ url = "$baseUrl/api/wic/forecast?horizon=7";                            label = "wic/forecast?horizon=7" },
    @{ url = "$baseUrl/api/wic/briefing";                                      label = "wic/briefing" },
    @{ url = "$baseUrl/api/wic/substitutes?locationCode=DE~86150~Augsburg~Schaezlerstr.%203&date=2026-06-15"; label = "wic/substitutes (Augsburg)" }
)

$allOk = $true
foreach ($test in $apiTests) {
    try {
        $resp = Invoke-WebRequest -Uri $test.url -Method GET -TimeoutSec 15 -UseBasicParsing
        $status = $resp.StatusCode
        $ok = $status -ge 200 -and $status -lt 300
        if ($ok) { Write-Host ("  {0,-40} HTTP {1}" -f $test.label, $status) -ForegroundColor Green }
        else      { Write-Host ("  {0,-40} HTTP {1}" -f $test.label, $status) -ForegroundColor Yellow; $allOk = $false }
    } catch {
        $statusCode = if ($_.Exception.Response) { [int]$_.Exception.Response.StatusCode } else { $null }
        Write-Host ("  {0,-40} {1}" -f $test.label, $(if ($statusCode) { "HTTP $statusCode" } else { "ERROR: $_" })) -ForegroundColor Red
        $allOk = $false
    }
}

# ── 8. Page verification ─────────────────────────────────────────────────────

Write-Host ""
Write-Host "--- 8. Page (SPA) verification ---" -ForegroundColor Cyan
$pageTests = @(
    @{ url = "$baseUrl/"; label = "/ (overview)" },
    @{ url = "$baseUrl/wic-attendance"; label = "/wic-attendance" }
)
foreach ($test in $pageTests) {
    try {
        $resp = Invoke-WebRequest -Uri $test.url -Method GET -TimeoutSec 10 -UseBasicParsing
        $ct = $resp.Headers["Content-Type"] -join ""
        $isHtml = $ct -like "*html*"
        $status = $resp.StatusCode
        if ($status -ge 200 -and $status -lt 300 -and $isHtml) {
            Write-Host ("  {0,-30} HTTP {1} content-type=text/html" -f $test.label, $status) -ForegroundColor Green
        } else {
            Write-Host ("  {0,-30} HTTP {1} content-type={2}" -f $test.label, $status, $ct) -ForegroundColor Yellow
            $allOk = $false
        }
    } catch {
        Write-Host ("  {0,-30} ERROR: {1}" -f $test.label, $_) -ForegroundColor Red; $allOk = $false
    }
}

# ── 9. Theme check ───────────────────────────────────────────────────────────
# next-themes sets class="dark"|"light" on <html> at runtime via JS hydration,
# not in the static HTML served by the server. Absence of class= in raw HTML
# is expected and is NOT a bug.

Write-Host ""
Write-Host "--- 9. Theme check (ThemeProvider sets class at runtime) ---" -ForegroundColor Cyan
$indexContent = (Invoke-WebRequest -Uri "$baseUrl/" -UseBasicParsing).Content
if ($indexContent -match "<script" -and $indexContent -match "<!DOCTYPE") {
    Write-Host "  SPA shell present (next-themes applies class=dark/light at runtime via JS -- OK)" -ForegroundColor Green
} else {
    Write-Host "  WARNING: unexpected HTML structure" -ForegroundColor Yellow
}

# ── 10. i18n check ───────────────────────────────────────────────────────────
# Matches only the VALUE portion of JSON lines (after ': "') to avoid
# false positives from key names (e.g. "cmdPlaceholder") or substrings
# of German words (e.g. "nan" inside "Listenansicht").

Write-Host ""
Write-Host "--- 10. i18n source check ---" -ForegroundColor Cyan
$i18nPath = "C:\GSDDashboard\Frontend\src\i18n"
$found = $false

# Patterns matched case-insensitively in the VALUE part of JSON
$valuePatterns = @("TODO","FIXME","lorem","undefined","missing")
foreach ($pat in $valuePatterns) {
    $hits = Get-ChildItem $i18nPath -Recurse -Filter "*.json" |
            Select-String -Pattern (': ".*' + [regex]::Escape($pat)) -CaseSensitive:$false
    if ($hits) {
        Write-Host "  WARNING: '$pat' found in i18n values:" -ForegroundColor Yellow
        $hits | ForEach-Object { Write-Host "    $($_.Filename):$($_.LineNumber) $($_.Line.Trim())" }
        $found = $true
    }
}

# "placeholder" -- only flag when the VALUE literally equals "placeholder"
$hits = Get-ChildItem $i18nPath -Recurse -Filter "*.json" |
        Select-String -Pattern ': "placeholder"' -CaseSensitive:$false
if ($hits) {
    Write-Host "  WARNING: 'placeholder' found as a literal value in i18n:" -ForegroundColor Yellow
    $hits | ForEach-Object { Write-Host "    $($_.Filename):$($_.LineNumber) $($_.Line.Trim())" }
    $found = $true
}

# "NaN" -- case-sensitive so it does not match "nan" inside German words
$hits = Get-ChildItem $i18nPath -Recurse -Filter "*.json" |
        Select-String -Pattern '"NaN"' -CaseSensitive
if ($hits) {
    Write-Host "  WARNING: literal NaN found in i18n:" -ForegroundColor Yellow
    $hits | ForEach-Object { Write-Host "    $($_.Filename):$($_.LineNumber) $($_.Line.Trim())" }
    $found = $true
}

if (-not $found) { Write-Host "  No bad patterns found in i18n" -ForegroundColor Green }

# ── Summary ──────────────────────────────────────────────────────────────────

Write-Host ""
if ($allOk) {
    Write-Host "All checks PASSED" -ForegroundColor Green
} else {
    Write-Host "Some checks FAILED -- see output above" -ForegroundColor Red
}

Write-Host ""
Write-Host "=== Tunnel URLs ===" -ForegroundColor Cyan
Write-Host "  $tunnelUrl/"               -ForegroundColor DarkCyan
Write-Host "  $tunnelUrl/wic-attendance" -ForegroundColor DarkCyan
Write-Host "  $tunnelUrl/api/wic/briefing" -ForegroundColor DarkCyan
Write-Host ""
Write-Host "=== PS1_19 complete ===" -ForegroundColor Green

} finally {
    # -- Cleanup: stop the script-started verification server, then remove the ---
    # -- sentinel. Order matters: server first, sentinel second - otherwise the ---
    # -- watchdog could launch the Release exe while this server still holds     ---
    # -- port 5000 (the 2026-09-01 crash-loop). After this, the watchdog is the ---
    # -- single supervisor that brings the final exe up.                         ---
    Write-Host ""
    Write-Host "--- Cleanup: stop script-started server, remove watchdog sentinel ---" -ForegroundColor Cyan
    if ($serverProc) {
        Stop-Process -Id $serverProc.Id -Force -ErrorAction SilentlyContinue
        Write-Host "  Stopped script-started server (dotnet PID $($serverProc.Id))." -ForegroundColor Green
    }
    $apiProc = Get-Process -Name "GSDDashboard.API" -ErrorAction SilentlyContinue
    if ($apiProc) {
        $apiProc | Stop-Process -Force -ErrorAction SilentlyContinue
        Write-Host "  Stopped GSDDashboard.API child process(es)." -ForegroundColor Green
    }
    Start-Sleep -Seconds 2
    Remove-Item -Path $sentinel -Force -ErrorAction SilentlyContinue
    Write-Host "  Sentinel removed. Watchdog is now the sole supervisor and will relaunch the Release exe within ~30s." -ForegroundColor Green
}
