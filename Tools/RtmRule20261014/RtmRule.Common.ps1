# RtmRule.Common.ps1
# Shared helpers for the RTM rule correction run of 2026-10-14.
# READ-ONLY helpers here; each Apply-PointN.ps1 opens its own transaction.
$ErrorActionPreference = 'Stop'
. 'C:\GSDDashboard_secure\Tools\LiveDataTargets.ps1'

$script:RtmTraceModule   = 'RTM_RULE 2026-10-14'
$script:RtmProtectedKid  = 'S60028'    # RTM - NEVER written, never used as a session KID
$script:RtmDevKid        = 'S69307'    # our DEV KID - only ever CLEARED, never set
$script:RtmRuleFrom      = [datetime]'2026-10-15'
$script:RtmRuleTo        = [datetime]'2027-02-28'
$script:RtmToday         = [datetime]'2026-10-14'

function Get-RtmConnection {
    $t = Get-LiveDataTargets | Where-Object Name -eq 'GSDDashboard'
    $conn = New-Object System.Data.SqlClient.SqlConnection($t.Connection)
    $conn.Open()
    return $conn
}

function Invoke-RtmQuery($conn, [string]$sql) {
    $cmd = $conn.CreateCommand(); $cmd.CommandText = $sql; $cmd.CommandTimeout = 300
    $r = $cmd.ExecuteReader()
    $dt = New-Object System.Data.DataTable
    $dt.Load($r)
    return ,$dt
}

function Get-RtmSql([string]$t) { return $t.Replace("'", "''") }

function Get-Minutes([string]$t) { $p = $t.Split(':'); return ([int]$p[0]) * 60 + ([int]$p[1]) }
function Get-HHmm([int]$m) { return ('{0:00}:{1:00}' -f ([math]::Floor($m / 60)), ($m % 60)) }
function Get-Intersection($aS, $aE, $cS, $cE) {
    if ([string]::IsNullOrWhiteSpace($aS) -or [string]::IsNullOrWhiteSpace($aE) -or
        [string]::IsNullOrWhiteSpace($cS) -or [string]::IsNullOrWhiteSpace($cE)) { return $null }
    $s = [math]::Max((Get-Minutes $aS), (Get-Minutes $cS))
    $e = [math]::Min((Get-Minutes $aE), (Get-Minutes $cE))
    if ($e -le $s) { return $null }
    return @{ Start = (Get-HHmm $s); End = (Get-HHmm $e) }
}

# Resolve the opening-hours row for a location code / legacy code on a date:
# exception row for the date wins, else the weekday pattern with the newest EffectiveFrom.
function Get-ResolvedHours($allHours, [string]$locationCode, [string]$legacyCode, [datetime]$date) {
    $dow = [int]$date.DayOfWeek
    $ex = $allHours | Where-Object {
        $_.LocationCode -eq $locationCode -or ($legacyCode -and $_.LocationCode -eq $legacyCode)
    } | Where-Object {
        -not [string]::IsNullOrEmpty([string]$_.ExceptionDate) -and ([datetime]$_.ExceptionDate).Date -eq $date.Date
    } | Sort-Object { if ([string]::IsNullOrEmpty([string]$_.ManualChangeAt)) { [datetime]::MinValue } else { [datetime]$_.ManualChangeAt } } -Descending
    if ($ex) { return @($ex)[0] }
    $pat = $allHours | Where-Object {
        $_.LocationCode -eq $locationCode -or ($legacyCode -and $_.LocationCode -eq $legacyCode)
    } | Where-Object {
        [string]::IsNullOrEmpty([string]$_.ExceptionDate) -and
        $_.DayOfWeek -eq $dow -and
        ([string]::IsNullOrEmpty([string]$_.EffectiveFrom) -or ([datetime]$_.EffectiveFrom).Date -le $date.Date)
    } | Sort-Object { if ([string]::IsNullOrEmpty([string]$_.EffectiveFrom)) { [datetime]::MinValue } else { [datetime]$_.EffectiveFrom } } -Descending
    if ($pat) { return @($pat)[0] }
    return $null
}

function Get-DutyWindow($row) {
    if (-not $row -or $row.IsClosed) { return $null }
    $s = @($row.OpenTime, $row.OpenTime2) | Where-Object { -not [string]::IsNullOrWhiteSpace([string]$_) } | Select-Object -First 1
    $e = @($row.CloseTime2, $row.CloseTime) | Where-Object { -not [string]::IsNullOrWhiteSpace([string]$_) } | Select-Object -First 1
    if (-not $s -or -not $e) { return $null }
    return @{ Start = ([string]$s).Trim(); End = ([string]$e).Trim() }
}

# Load the WIC centre reference data once.
function Get-RtmCentreData($conn) {
    $locations = Invoke-RtmQuery $conn "SELECT Id, LocationCode, DisplayName, LocationCodeLegacy, IsActive FROM WicLocations"
    $allHours  = Invoke-RtmQuery $conn "SELECT Id, LocationCode, DayOfWeek, OpenTime, CloseTime, OpenTime2, CloseTime2, IsClosed, EffectiveFrom, ExceptionDate, ManualChangeAt FROM WicOpeningHours"
    $byName = @{}
    foreach ($l in $locations) { $byName[[string]$l.DisplayName] = $l }
    return @{ Locations = $locations; Hours = $allHours; ByName = $byName }
}

# Intersection of an agent shift with the centre resolved for a SupportLocation name on a date.
function Get-CentreIntersection($centreData, [string]$supportLocation, [string]$agentStart, [string]$agentEnd, [datetime]$date) {
    $loc = $centreData.ByName[[string]$supportLocation]
    if (-not $loc) { return @{ Ok = $false; Reason = "centre '$supportLocation' not found in WicLocations"; Window = $null; Intersection = $null } }
    $cw = Get-DutyWindow (Get-ResolvedHours $centreData.Hours $loc.LocationCode $loc.LocationCodeLegacy $date)
    if (-not $cw) { return @{ Ok = $false; Reason = "no opening window for '$supportLocation' on $($date.ToString('yyyy-MM-dd'))"; Window = $null; Intersection = $null } }
    $ix = Get-Intersection $agentStart $agentEnd $cw.Start $cw.End
    return @{ Ok = $true; Reason = ''; Window = $cw; Intersection = $ix; Loc = $loc }
}

# Backup folder for a point: C:\ProgramData\PulseRollback\rtm-rule-<stamp>\<point>\
function New-RtmBackupDir([string]$root, [string]$pointLabel) {
    $dir = Join-Path (Join-Path $root $pointLabel) ''
    if (Test-Path -LiteralPath (Join-Path $root $pointLabel)) { throw "Backup directory already exists: $dir" }
    New-Item -ItemType Directory -Path (Join-Path $root $pointLabel) -Force | Out-Null
    return (Join-Path $root $pointLabel)
}

function Write-RtmHashManifest([string]$dir) {
    $lines = New-Object System.Collections.ArrayList
    foreach ($f in (Get-ChildItem -LiteralPath $dir -File | Where-Object { $_.Name -ne 'SHA256SUMS.txt' } | Sort-Object Name)) {
        $h = (Get-FileHash -LiteralPath $f.FullName -Algorithm SHA256).Hash
        [void]$lines.Add("$h  $($f.Name)")
    }
    ($lines -join "`r`n") | Set-Content -LiteralPath (Join-Path $dir 'SHA256SUMS.txt') -Encoding UTF8
}
