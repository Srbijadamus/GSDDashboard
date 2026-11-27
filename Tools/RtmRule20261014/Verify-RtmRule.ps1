# Verify-RtmRule.ps1
# Point-5 verification for the RTM rule run 2026-10-14.
#   A) /health 200
#   B) login as DEV KID S69307 (never S60028) then GET /api/wic/conflicts?from&to
#   C) DB check: IsOnSite=1 WicShiftEntries rows >= 2026-10-14 whose stored
#      WorkingShift is NOT contained in the resolved centre window ("outside centre hours"),
#      plus the subset whose agent-shift intersection is empty (cannot be trimmed).
# READ-ONLY.
param(
    [string] $BaseUrl = 'http://127.0.0.1:5000',
    [string] $From    = '2026-10-14',
    [string] $To      = '2026-10-30',
    [string] $OutFile = 'C:\GSDDashboard_secure\.tmp-rtmrule-20261014\verify.txt'
)
$ErrorActionPreference = 'Stop'
. 'C:\GSDDashboard_secure\Tools\RtmRule20261014\RtmRule.Common.ps1'

$log = New-Object System.Collections.ArrayList
function P([string]$s = '') { [void]$log.Add($s); Write-Host $s }

# ---------- A) health ----------
P "=== /health ($BaseUrl) ==="
$health = $null
try { $health = (Invoke-WebRequest -Uri "$BaseUrl/health" -UseBasicParsing -TimeoutSec 30).StatusCode } catch { $health = $_.Exception.Message }
P "  /health -> $health"

# ---------- B) conflicts API (login S69307, DEV; S60028 never used) ----------
P ""
P "=== /api/wic/conflicts ($From .. $To) ==="
$conflictsJson = $null
try {
    $session = New-Object Microsoft.PowerShell.Commands.WebRequestSession
    $body = @{ kid = 'S69307' } | ConvertTo-Json
    $login = Invoke-RestMethod -Uri "$BaseUrl/api/auth/login" -Method Post -ContentType 'application/json' -Body $body -WebSession $session -TimeoutSec 60
    P ("  login S69307 -> role={0} employeeId={1}" -f $login.role, $login.employeeId)
    $resp = Invoke-RestMethod -Uri "$BaseUrl/api/wic/conflicts?from=$From&to=$To" -WebSession $session -TimeoutSec 90
    $conflictsJson = $resp
    $items = @($resp)
    if ($resp -is [System.Array]) { $items = @($resp) }
    elseif ($resp.PSObject.Properties['conflicts']) { $items = @($resp.conflicts) }
    elseif ($resp.PSObject.Properties['items']) { $items = @($resp.items) }
    P ("  conflicts payload type = {0}" -f $resp.GetType().Name)
    P ("  conflict count         = {0}" -f $items.Count)
    if ($items.Count -gt 0) { P ($resp | ConvertTo-Json -Depth 6) }
} catch {
    P ("  conflicts call FAILED: {0}" -f $_.Exception.Message)
}

# ---------- C) DB: rows outside centre hours ----------
P ""
P "=== DB: IsOnSite=1 WicShiftEntries >= $From whose WorkingShift is outside the centre window ==="
$conn = Get-RtmConnection
try {
    $aliases = @{
        'Essen BP1'='DE_Essen_BP1'; 'Essen TK1'='DE_Essen_TK1'; 'Halle'='DE_Halle'; 'Berlin - Gaussstr'='DE_Berlin_Gauss'
        'Furstenwalde'='DE_Furstenwalde'; 'Munchen'='DE_Munchen'; 'Osnabruck'='DE_Osnabruck'; 'Saarbrucken'='DE_Saarbrucken'
        'Demmin - Am Hanseufer'='DE_Demmin_Hanse'; 'Denbosch'='NL_Denbosch'; 'Augsburg'='DE_Augsburg'; 'Bamberg'='DE_Bamberg'
        'Brokdorf'='DE_Brokdorf'; 'Dortmund'='DE_Dortmund'; 'Emmerthal'='DE_Emmerthal'; 'Essenbach'='DE_Essenbach'
        'Grafenrheinfeld'='DE_Grafenrheinfeld'; 'Hamburg'='DE_Hamburg'; 'Hannover'='DE_Hannover'; 'Helmstedt'='DE_Helmstedt'
        'Neu-Isenburg'='DE_NeuIsenburg'; 'Pfaffenhofen'='PFAFFENHOFEN'; 'Potsdam'='DE_Potsdam'; 'Quickborn'='DE_Quickborn'
        'Regensburg'='DE_Regensburg'; 'Rendsburg'='RENDSBURG'; 'Salzgitter'='DE_Salzgitter'; 'Stade'='DE_Stade'
        'Stadland'='DE_Stadland'; 'Zwolle'='NL_Zwolle'; 'Essen (Bruesseler Pl.)'='DE_Essen_BP1'; 'Essen (Brusseler Pl.)'='DE_Essen_BP1'
        'Essen (ThyssenKrupp)'='DE_Essen_TK1'; 'Demmin (Am Hanseufer)'='DE_Demmin_Hanse'; 'Berlin (Koepenicker)'='DE_Berlin_Kopenick'
        'Berlin (Kopenicker)'='DE_Berlin_Kopenick'; 'Berlin - Kopenicker'='DE_Berlin_Kopenick'; 'Berlin - Gaußstr.'='DE_Berlin_Gauss'
        'Berlin - Bruckenstrasse'='DE_Berlin_Kopenick'; 'Essen_BP1'='DE_Essen_BP1'; 'Essen_TK1'='DE_Essen_TK1'
        'Demmin_Wold'='DE_Demmin_Wold'; 'Demmin_Hanse'='DE_Demmin_Hanse'
    }
    $aliasCmp = [System.Collections.Generic.Dictionary[string,string]]::new([System.StringComparer]::OrdinalIgnoreCase)
    foreach ($k in $aliases.Keys) { $aliasCmp[$k] = $aliases[$k] }

    $locations = Invoke-RtmQuery $conn "SELECT Id, LocationCode, DisplayName, LocationCodeLegacy, City FROM WicLocations"
    $allHours  = Invoke-RtmQuery $conn "SELECT Id, LocationCode, DayOfWeek, OpenTime, CloseTime, OpenTime2, CloseTime2, IsClosed, EffectiveFrom, ExceptionDate, ManualChangeAt FROM WicOpeningHours"
    function Resolve-Location([string]$sl) {
        if ([string]::IsNullOrWhiteSpace($sl)) { return $null }
        $hit = $locations | Where-Object { $_.DisplayName -eq $sl -or $_.City -eq $sl } | Select-Object -First 1
        if ($hit) { return $hit }
        $code = $null
        if ($aliasCmp.TryGetValue($sl, [ref]$code)) {
            $hit = $locations | Where-Object { $_.LocationCode -eq $code -or $_.LocationCodeLegacy -eq $code } | Select-Object -First 1
            if ($hit) { return $hit }
        }
        return $null
    }
    function Window([string]$ws) {
        if ([string]::IsNullOrWhiteSpace($ws)) { return $null }
        $m = [regex]::Matches($ws, '\d{1,2}:\d{2}')
        if ($m.Count -lt 2) { return $null }
        return @{ Start = $m[0].Value; End = $m[$m.Count - 1].Value }
    }
    function M([string]$t) { if ([string]::IsNullOrWhiteSpace($t)) { return $null }; $p = $t.Trim().Split(':'); if ($p.Count -lt 2) { return $null }; return ([int]$p[0]) * 60 + ([int]$p[1]) }

    $rows = Invoke-RtmQuery $conn "SELECT Id, EmployeeId, CONVERT(varchar(10),ShiftDate,23) D, SupportLocation, WorkingShift FROM WicShiftEntries WHERE IsOnSite=1 AND ShiftDate >= '$From' ORDER BY ShiftDate, EmployeeId, Id"
    $shifts = Invoke-RtmQuery $conn "SELECT Id, EmployeeId, CONVERT(varchar(10),ShiftDate,23) D, ShiftStart, ShiftEnd, SourceModule, ManualChangeBy FROM ShiftEntries WHERE ShiftDate >= '$From'"
    $shiftByKey = @{}
    foreach ($s in $shifts) { $shiftByKey["$($s.EmployeeId)|$($s.D)"] = $s }

    $outside = New-Object System.Collections.ArrayList
    $empty   = New-Object System.Collections.ArrayList
    $unknown = New-Object System.Collections.ArrayList
    $total = 0
    foreach ($r in $rows) {
        $total++
        $d = [datetime]$r.D
        $loc = Resolve-Location ([string]$r.SupportLocation)
        if (-not $loc) { $unknown.Add([pscustomobject]@{ Id = $r.Id; Emp = $r.EmployeeId; Date = $r.D; Centre = $r.SupportLocation; WS = $r.WorkingShift; Why = 'CENTRE_UNRESOLVED' }) | Out-Null; continue }
        $cw = Get-DutyWindow (Get-ResolvedHours $allHours $loc.LocationCode $loc.LocationCodeLegacy $d)
        if (-not $cw) { $unknown.Add([pscustomobject]@{ Id = $r.Id; Emp = $r.EmployeeId; Date = $r.D; Centre = $r.SupportLocation; WS = $r.WorkingShift; Why = 'CLOSED_OR_NO_HOURS' }) | Out-Null; continue }
        $cur = Window ([string]$r.WorkingShift)
        if (-not $cur) { continue }
        if (((M $cur.Start) -lt (M $cw.Start)) -or ((M $cur.End) -gt (M $cw.End))) {
            $sh = $shiftByKey["$($r.EmployeeId)|$($r.D)"]
            $aw = if ($sh) { Window ("$($sh.ShiftStart)-$($sh.ShiftEnd)") } else { $null }
            $ix = if ($aw) { Get-Intersection $aw.Start $aw.End $cw.Start $cw.End } else { $null }
            $rec = [pscustomobject]@{
                Id = $r.Id; Emp = $r.EmployeeId; Date = $r.D; Centre = $r.SupportLocation
                WS = [string]$r.WorkingShift; CentreWindow = "$($cw.Start)-$($cw.End)"
                AgentShift = if ($aw) { "$($aw.Start)-$($aw.End)" } else { '' }
                Correct = if ($ix) { "$($ix.Start)-$($ix.End)" } else { '' }
                ShiftManual = if ($sh) { [string]$sh.ManualChangeBy } else { '' }
                ShiftSM = if ($sh) { [string]$sh.SourceModule } else { '' }
            }
            if ($ix) { $outside.Add($rec) | Out-Null } else { $empty.Add($rec) | Out-Null }
        }
    }
    P ("  IsOnSite=1 rows >= {0} checked : {1}" -f $From, $total)
    P ("  OUTSIDE centre window, trimmable : {0}" -f $outside.Count)
    foreach ($r in $outside) { P ("    Id={0,-6} emp={1} {2} centre=[{3}] WS={4} centreWin={5} agent={6} correct={7} mcb=[{8}]" -f $r.Id, $r.Emp, $r.Date, $r.Centre, $r.WS, $r.CentreWindow, $r.AgentShift, $r.Correct, $r.ShiftManual) }
    P ("  OUTSIDE, no intersection (RTM list) : {0}" -f $empty.Count)
    foreach ($r in $empty) { P ("    Id={0,-6} emp={1} {2} centre=[{3}] WS={4} centreWin={5} agent={6} mcb=[{7}]" -f $r.Id, $r.Emp, $r.Date, $r.Centre, $r.WS, $r.CentreWindow, $r.AgentShift, $r.ShiftManual) }
    P ("  centre unresolved / closed : {0}" -f $unknown.Count)
    foreach ($r in $unknown) { P ("    Id={0,-6} emp={1} {2} centre=[{3}] WS={4} why={5}" -f $r.Id, $r.Emp, $r.Date, $r.Centre, $r.WS, $r.Why) }

    # window-limited variant (14.10-30.10) for the task's stated check
    P ""
    P "=== same check limited to $From .. $To (as stated in the task) ==="
    $rowsW = Invoke-RtmQuery $conn "SELECT Id, EmployeeId, CONVERT(varchar(10),ShiftDate,23) D, SupportLocation, WorkingShift FROM WicShiftEntries WHERE IsOnSite=1 AND ShiftDate BETWEEN '$From' AND '$To' ORDER BY ShiftDate, EmployeeId, Id"
    $outW = 0; $emptyW = 0
    foreach ($r in $rowsW) {
        $d = [datetime]$r.D
        $loc = Resolve-Location ([string]$r.SupportLocation)
        if (-not $loc) { continue }
        $cw = Get-DutyWindow (Get-ResolvedHours $allHours $loc.LocationCode $loc.LocationCodeLegacy $d)
        if (-not $cw) { continue }
        $cur = Window ([string]$r.WorkingShift); if (-not $cur) { continue }
        if (((M $cur.Start) -lt (M $cw.Start)) -or ((M $cur.End) -gt (M $cw.End))) {
            $sh = $shiftByKey["$($r.EmployeeId)|$($r.D)"]
            $aw = if ($sh) { Window ("$($sh.ShiftStart)-$($sh.ShiftEnd)") } else { $null }
            $ix = if ($aw) { Get-Intersection $aw.Start $aw.End $cw.Start $cw.End } else { $null }
            if ($ix) { $outW++ } else { $emptyW++ }
        }
    }
    P ("  rows in window                : {0}" -f $rowsW.Rows.Count)
    P ("  outside, trimmable            : {0}" -f $outW)
    P ("  outside, no intersection      : {0}" -f $emptyW)
}
finally { $conn.Close() }

$dir = Split-Path -Parent $OutFile
if (-not (Test-Path -LiteralPath $dir)) { New-Item -ItemType Directory -Path $dir -Force | Out-Null }
($log -join "`r`n") | Set-Content -LiteralPath $OutFile -Encoding UTF8
Write-Host "WROTE $OutFile"
