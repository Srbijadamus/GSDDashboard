# Test-ShiftUnfixAcceptance.ps1
#
# STEP 3 acceptance for the 2026-10-14 SHIFT_MISMATCH label correction (Tools\ShiftUnfix).
#
# Proves on the RUNNING API + LIVE database that the label correction did what it should:
#
#   A) a FREED row (ManualChangeBy cleared, SourceModule='SHIFT_FIX 2026-10-14') is a normal
#      automatic row again: POST /api/roster/generate with Overwrite=true REPLACES it;
#   B) a row that is still somebody's manual decision (RTM/S60028) is NOT replaced even when
#      the run targets ITS OWN centre with Overwrite=true - the manual marker overrules the
#      same-centre exception;
#   C) /health stays 200 after the write.
#
# SAFETY: the affected employee/date blocks (ShiftEntries + WicShiftEntries) are snapshotted
# to the backup directory BEFORE the write, and restored in ONE transaction afterwards.
# Only the single freed row is written (one-day range). The script REFUSES to run when the
# row is not in the freed state, and it verifies the restore row-for-row.
#
# Login KID is a DEV KID. The RTM KID S60028 is NEVER used as a login.
#
# Usage:
#   pwsh -File Tools\ShiftUnfix\Test-ShiftUnfixAcceptance.ps1

[CmdletBinding()]
param(
    [string] $ConnectionString = "Server=localhost\SQLEXPRESS;Database=GSDDashboard;Integrated Security=true;TrustServerCertificate=yes;",
    [string] $BaseUrl   = 'http://localhost:5000',
    [string] $LoginKid  = 'S69307',
    [int]    $FreedSeId  = 56839,     # 9125519 2026-10-15 Stadland (freed: ManualChangeBy NULL)
    [int]    $ManualSeId = 56825,     # 9117836 2026-10-15 Trier    (still S60028)
    [string] $TestStart = '07:00',
    [string] $TestEnd   = '15:00',
    [string] $TraceMarker = 'SHIFT_FIX 2026-10-14',
    [string] $BackupRoot = 'C:\GSDDashboard_secure\task-backups',
    [string] $OutDir    = 'C:\GSDDashboard_secure\.tmp-shiftunfix'
)

$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Data
[Console]::OutputEncoding = [System.Text.Encoding]::UTF8
if (-not (Test-Path $OutDir)) { New-Item -ItemType Directory -Force -Path $OutDir | Out-Null }

$report = New-Object System.Collections.ArrayList
function P([string]$s = '') { [void]$report.Add($s); Write-Host $s }

$conn = New-Object System.Data.SqlClient.SqlConnection($ConnectionString)
$conn.Open()

function Get-Table([string]$sql, $pars = $null, $tx = $null) {
    $cmd = $conn.CreateCommand(); $cmd.CommandText = $sql; $cmd.CommandTimeout = 600
    if ($tx) { $cmd.Transaction = $tx }
    if ($pars) { foreach ($pv in $pars.GetEnumerator()) { $pp = $cmd.CreateParameter(); $pp.ParameterName = $pv.Key; $pp.Value = $pv.Value; [void]$cmd.Parameters.Add($pp) } }
    $t = New-Object System.Data.DataTable
    $rdr = $cmd.ExecuteReader(); $t.Load($rdr); $rdr.Close()
    return ,$t
}
function Exec([string]$sql, $pars = $null, $tx = $null) {
    $cmd = $conn.CreateCommand(); $cmd.CommandText = $sql; $cmd.CommandTimeout = 600
    if ($tx) { $cmd.Transaction = $tx }
    if ($pars) { foreach ($pv in $pars.GetEnumerator()) { $pp = $cmd.CreateParameter(); $pp.ParameterName = $pv.Key; $pp.Value = $pv.Value; [void]$cmd.Parameters.Add($pp) } }
    return $cmd.ExecuteNonQuery()
}
function Table-Text($t) {
    $sb = New-Object System.Text.StringBuilder
    foreach ($r in ($t.Rows | Sort-Object Id)) {
        $vals = foreach ($c in $t.Columns) { $v = $r[$c]; if ($v -is [System.DBNull]) { '<null>' } else { ([string]$v) } }
        [void]$sb.AppendLine(($vals -join '|'))
    }
    return $sb.ToString()
}

$stamp = Get-Date -Format 'yyyyMMdd-HHmmss'
$root  = Join-Path $BackupRoot ("shift-unfix-acceptance-{0}" -f $stamp)
New-Item -ItemType Directory -Force -Path $root | Out-Null

$freed  = Get-Table "SELECT * FROM ShiftEntries WHERE Id=$FreedSeId"
$manual = Get-Table "SELECT * FROM ShiftEntries WHERE Id=$ManualSeId"
if ($freed.Rows.Count -ne 1)  { throw "Freed row $FreedSeId not found." }
if ($manual.Rows.Count -ne 1) { throw "Manual row $ManualSeId not found." }
$fr = $freed.Rows[0]; $mr = $manual.Rows[0]
if (-not [string]::IsNullOrEmpty([string]$fr.ManualChangeBy) -or $fr.SourceModule -ne $TraceMarker) { throw "REFUSED: row $FreedSeId is not in the freed state (ManualChangeBy='$($fr.ManualChangeBy)', SourceModule='$($fr.SourceModule)')." }
if ($mr.ManualChangeBy -ne 'S60028') { throw "REFUSED: row $ManualSeId is not the RTM manual row (ManualChangeBy='$($mr.ManualChangeBy)')." }

$freeEmp = [string]$fr.EmployeeId; $freeDate = ([datetime]$fr.ShiftDate).ToString('yyyy-MM-dd'); $freeCentre = [string]$fr.AgentTask
$manEmp  = [string]$mr.EmployeeId; $manDate  = ([datetime]$mr.ShiftDate).ToString('yyyy-MM-dd');  $manCentre  = [string]$mr.AgentTask

$locCode  = (Get-Table "SELECT TOP 1 LocationCode FROM WicLocations WHERE DisplayName=@dn" @{ '@dn' = $freeCentre }).Rows[0][0]
$locCodeM = (Get-Table "SELECT TOP 1 LocationCode FROM WicLocations WHERE DisplayName=@dn" @{ '@dn' = $manCentre }).Rows[0][0]
if (-not $locCode)  { throw "No WicLocations row for centre '$freeCentre'." }
if (-not $locCodeM) { throw "No WicLocations row for centre '$manCentre'." }

P "SHIFT_MISMATCH LABEL CORRECTION - STEP 3 ACCEPTANCE"
P "generated     : $(Get-Date -Format 'yyyy-MM-dd HH:mm:ss')"
P "api           : $BaseUrl   (login $LoginKid; S60028 never used)"
P "backup dir    : $root"
P "freed row     : SeId=$FreedSeId emp=$freeEmp date=$freeDate centre=$freeCentre (ManualChangeBy=NULL, SourceModule='$TraceMarker')"
P "manual row    : SeId=$ManualSeId emp=$manEmp date=$manDate centre=$manCentre (ManualChangeBy=S60028)"
P "test write    : one generator call for the freed row, $TestStart-$TestEnd; the row is restored afterwards."
P ""

# ---------------------------------------------------------------------------
# 0) snapshot the affected employee/date blocks
# ---------------------------------------------------------------------------
$seSnap  = Get-Table "SELECT * FROM ShiftEntries WHERE (EmployeeId=@e AND ShiftDate=@d) OR (EmployeeId=@e2 AND ShiftDate=@d2) ORDER BY Id" @{ '@e'=$freeEmp; '@d'=$freeDate; '@e2'=$manEmp; '@d2'=$manDate }
$wicSnap = Get-Table "SELECT * FROM WicShiftEntries WHERE (EmployeeId=@e AND ShiftDate=@d) OR (EmployeeId=@e2 AND ShiftDate=@d2) ORDER BY Id" @{ '@e'=$freeEmp; '@d'=$freeDate; '@e2'=$manEmp; '@d2'=$manDate }
$batchBefore = [int](Get-Table "SELECT ISNULL(MAX(Id),0) AS M FROM RosterBatches").Rows[0][0]
$seSnap  | Export-Csv (Join-Path $root 'snapshot-ShiftEntries.csv')  -NoTypeInformation -Encoding UTF8
$wicSnap | Export-Csv (Join-Path $root 'snapshot-WicShiftEntries.csv') -NoTypeInformation -Encoding UTF8
$seTextBefore  = Table-Text $seSnap
$wicTextBefore = Table-Text $wicSnap
$hashSe  = (Get-FileHash (Join-Path $root 'snapshot-ShiftEntries.csv')  -Algorithm SHA256).Hash
$hashWic = (Get-FileHash (Join-Path $root 'snapshot-WicShiftEntries.csv') -Algorithm SHA256).Hash
P "=== 0) SNAPSHOT (before any write) ==="
P ("  ShiftEntries   rows: {0}   sha256={1}" -f $seSnap.Rows.Count, $hashSe)
P ("  WicShiftEntries rows: {0}   sha256={1}" -f $wicSnap.Rows.Count, $hashWic)
P ("  RosterBatches max Id before: {0}" -f $batchBefore)
P ""

# ---------------------------------------------------------------------------
# 1) login
# ---------------------------------------------------------------------------
$session = New-Object Microsoft.PowerShell.Commands.WebRequestSession
$login = Invoke-RestMethod -Uri "$BaseUrl/api/auth/login" -Method Post -ContentType 'application/json' `
    -Body (@{ kid = $LoginKid } | ConvertTo-Json) -WebSession $session -TimeoutSec 60
P "=== 1) LOGIN ==="
P ("  {0} -> role={1} employeeId={2}" -f $login.kid, $login.role, $login.employeeId)
P ""

# ---------------------------------------------------------------------------
# 2) A) generate WITH Overwrite for the FREED row -> it MUST be replaced
# ---------------------------------------------------------------------------
$bodyA = @{
    employeeId = $freeEmp; dateFrom = $freeDate; dateTo = $freeDate
    shiftStart = $TestStart; shiftEnd = $TestEnd; agentTask = 'WIC'
    locationCode = [string]$locCode; overwrite = $true; workingDays = @(0,1,2,3,4,5,6)
} | ConvertTo-Json
$genA = Invoke-RestMethod -Uri "$BaseUrl/api/roster/generate" -Method Post -ContentType 'application/json' `
    -Body $bodyA -WebSession $session -TimeoutSec 300
$rowA = (Get-Table "SELECT * FROM ShiftEntries WHERE Id=$FreedSeId").Rows[0]
$replacedA   = ([int]$genA.replaced -ge 1)
$shiftChangedA = ("$($rowA.ShiftStart)-$($rowA.ShiftEnd)" -eq "$TestStart-$TestEnd")
P "=== 2) A) FREED ROW - generator WITH Overwrite (its own centre $freeCentre) ==="
P ("  batch {0}: created={1} replaced={2} collisions={3}" -f $genA.batchId, $genA.created, $genA.replaced, $genA.collisions)
P ("  row {0} now: {1}-{2} type={3} AutoGenerated={4} ManualChangeBy={5} SourceModule={6} SourceId={7}" -f `
    $FreedSeId, $rowA.ShiftStart, $rowA.ShiftEnd, $rowA.ShiftType, $rowA.AutoGenerated, $rowA.ManualChangeBy, $rowA.SourceModule, $rowA.SourceId)
P ("  RESULT: replaced={0} shift-now-{1}={2} manual-still-cleared={3}" -f $replacedA, "$TestStart-$TestEnd", $shiftChangedA, ([string]::IsNullOrEmpty([string]$rowA.ManualChangeBy)))
P ""

# ---------------------------------------------------------------------------
# 3) B) generate WITH Overwrite for the RTM MANUAL row at ITS OWN centre -> refused
# ---------------------------------------------------------------------------
$bodyB = @{
    employeeId = $manEmp; dateFrom = $manDate; dateTo = $manDate
    shiftStart = $TestStart; shiftEnd = $TestEnd; agentTask = 'WIC'
    locationCode = [string]$locCodeM; overwrite = $true; workingDays = @(0,1,2,3,4,5,6)
} | ConvertTo-Json
$previewB = Invoke-RestMethod -Uri "$BaseUrl/api/roster/preview" -Method Post -ContentType 'application/json' `
    -Body $bodyB -WebSession $session -TimeoutSec 300
$genB = Invoke-RestMethod -Uri "$BaseUrl/api/roster/generate" -Method Post -ContentType 'application/json' `
    -Body $bodyB -WebSession $session -TimeoutSec 300
$rowB = (Get-Table "SELECT * FROM ShiftEntries WHERE Id=$ManualSeId").Rows[0]
$collB = @($previewB.collisions | Where-Object { $_.date -eq $manDate })
$collProtected = ($collB.Count -ge 1) -and (@($collB | Where-Object { $_.protected }).Count -eq $collB.Count)
$refusedB = ([int]$genB.replaced -eq 0) -and ($null -ne $rowB.ManualChangeBy) -and ("$($rowB.ShiftStart)-$($rowB.ShiftEnd)" -eq "$($mr.ShiftStart)-$($mr.ShiftEnd)")
P "=== 3) B) RTM MANUAL ROW - generator WITH Overwrite (its own centre $manCentre) ==="
P ("  preview : replaceCount={0} collisions={1} collision-protected={2}" -f $previewB.replaceCount, $previewB.collisions.Count, $collProtected)
P ("  generate: batch {0} created={1} replaced={2}" -f $genB.batchId, $genB.created, $genB.replaced)
P ("  row {0} now: {1}-{2} type={3} ManualChangeBy={4} SourceId={5}" -f `
    $ManualSeId, $rowB.ShiftStart, $rowB.ShiftEnd, $rowB.ShiftType, $rowB.ManualChangeBy, $rowB.SourceId)
P ("  RESULT: refused={0} (replaced=0, marker kept, shift kept)" -f $refusedB)
P ""

# ---------------------------------------------------------------------------
# 4) /health after the write
# ---------------------------------------------------------------------------
$health = $null
try { $health = (Invoke-WebRequest -Uri "$BaseUrl/health" -UseBasicParsing -TimeoutSec 30).StatusCode } catch { $health = $_.Exception.Message }
P "=== 4) /health ==="
P ("  {0}/health -> {1}" -f $BaseUrl, $health)
P ""

# ---------------------------------------------------------------------------
# 5) RESTORE in one transaction and verify row-for-row
# ---------------------------------------------------------------------------
P "=== 5) RESTORE (one transaction) ==="
$restoreOk = $false
$knownBatches = @()
foreach ($g in @($genA, $genB)) { if ($g.batchId) { $knownBatches += [int]$g.batchId } }
$tx = $conn.BeginTransaction()
try {
    # Delete exactly what this acceptance created: rows carrying one of its batch ids,
    # plus the two employee/date blocks (restored verbatim from the snapshot below).
    foreach ($b in $knownBatches) {
        Exec "DELETE FROM ShiftEntries WHERE SourceId=@b" @{ '@b' = $b } $tx | Out-Null
        Exec "UPDATE RosterBatches SET DeletedAt=SYSUTCDATETIME() WHERE Id=@b" @{ '@b' = $b } $tx | Out-Null
    }
    Exec "DELETE FROM WicShiftEntries WHERE (EmployeeId=@e AND ShiftDate=@d) OR (EmployeeId=@e2 AND ShiftDate=@d2)" @{ '@e'=$freeEmp; '@d'=$freeDate; '@e2'=$manEmp; '@d2'=$manDate } $tx | Out-Null
    Exec "DELETE FROM ShiftEntries WHERE Id IN (@a,@c)" @{ '@a'=$FreedSeId; '@c'=$ManualSeId } $tx | Out-Null

    foreach ($t in @(@{ rows = $seSnap; table = 'ShiftEntries' }, @{ rows = $wicSnap; table = 'WicShiftEntries' })) {
        if ($t.rows.Rows.Count -eq 0) { continue }
        Exec "SET IDENTITY_INSERT $($t.table) ON" $null $tx | Out-Null
        foreach ($r in $t.rows.Rows) {
            $cols = @(); $phs = @(); $pars = @{}; $i = 0
            foreach ($c in $t.rows.Columns) {
                $i++
                $cols += "[$($c.ColumnName)]"
                $phs  += ('@p' + $i)
                $pars['@p' + $i] = if ($r[$c] -is [System.DBNull]) { [System.DBNull]::Value } else { $r[$c] }
            }
            Exec ("INSERT INTO $($t.table) (" + ($cols -join ',') + ") VALUES (" + ($phs -join ',') + ")") $pars $tx | Out-Null
        }
        Exec "SET IDENTITY_INSERT $($t.table) OFF" $null $tx | Out-Null
    }
    $tx.Commit()
    $seAfter  = Get-Table "SELECT * FROM ShiftEntries WHERE (EmployeeId=@e AND ShiftDate=@d) OR (EmployeeId=@e2 AND ShiftDate=@d2) ORDER BY Id" @{ '@e'=$freeEmp; '@d'=$freeDate; '@e2'=$manEmp; '@d2'=$manDate }
    $wicAfter = Get-Table "SELECT * FROM WicShiftEntries WHERE (EmployeeId=@e AND ShiftDate=@d) OR (EmployeeId=@e2 AND ShiftDate=@d2) ORDER BY Id" @{ '@e'=$freeEmp; '@d'=$freeDate; '@e2'=$manEmp; '@d2'=$manDate }
    $seSame  = (Table-Text $seAfter)  -eq $seTextBefore
    $wicSame = (Table-Text $wicAfter) -eq $wicTextBefore
    P ("  ShiftEntries identical to snapshot   : {0}  ({1} rows)" -f $seSame, $seAfter.Rows.Count)
    P ("  WicShiftEntries identical to snapshot: {0}  ({1} rows)" -f $wicSame, $wicAfter.Rows.Count)
    P ("  acceptance batches soft-deleted      : {0}" -f (($knownBatches | Sort-Object -Unique) -join ','))
    $restoreOk = $seSame -and $wicSame
} catch {
    $tx.Rollback()
    P ("  RESTORE FAILED AND ROLLED BACK: {0}" -f $_.Exception.Message)
}

# ---------------------------------------------------------------------------
# 6) verdict + report
# ---------------------------------------------------------------------------
P ""
P "=== 6) VERDICT ==="
P ("  A freed row is replaceable again (generator + Overwrite) : {0}" -f $replacedA)
P ("  B RTM-manual row is still refused                        : {0}" -f $refusedB)
P ("  C /health 200                                            : {0}" -f ($health -eq 200))
P ("  D live block restored to the pre-test state              : {0}" -f $restoreOk)
P ""
P "  backup dir: $root"
$report | Set-Content -Path (Join-Path $root 'ACCEPTANCE-REPORT.txt') -Encoding UTF8

$conn.Close()
if (-not ($replacedA -and $refusedB -and $restoreOk -and ($health -eq 200))) { exit 1 }
exit 0
