param(
    [string]$Snapshot = 'C:\ProgramData\PulseRollback\audit-deploy-20261018',
    [string]$LiveRelease = 'C:\GSDDashboard\Backend\bin\Release\net8.0',
    [string]$LiveRootWwwroot = 'C:\GSDDashboard\Backend\wwwroot',
    [string]$ExpectedDllSha256 = 'BD8F59A47C0F4C9EB21A776ACE4E819454E46B017D7B6008072F83E12FD0282C',
    [string]$OutFile = 'C:\GSDDashboard_secure\Tools\AlUnionFix20261019\Deploy\rollback-receipt.json'
)
$ErrorActionPreference = 'Stop'
function Sha([string]$p) { (Get-FileHash -LiteralPath $p -Algorithm SHA256).Hash }

$before = Sha (Join-Path $LiveRelease 'GSDDashboard.API.dll')
Write-Output "live DLL before rollback : $before"

# 1. Restore release files (appsettings*.json are NEVER replaced — the live connection
#    string / feature flags stay exactly as they are).
foreach ($f in (Get-ChildItem -LiteralPath (Join-Path $Snapshot 'release') -File)) {
    if ($f.Name -like 'appsettings*.json') { Write-Output "preserved: $($f.Name)"; continue }
    Copy-Item -LiteralPath $f.FullName -Destination (Join-Path $LiveRelease $f.Name) -Force
}
# 2. Restore release sub-directories except wwwroot (handled separately).
foreach ($d in (Get-ChildItem -LiteralPath (Join-Path $Snapshot 'release') -Directory)) {
    if ($d.Name -eq 'wwwroot') { continue }
    Copy-Item -LiteralPath $d.FullName -Destination (Join-Path $LiveRelease $d.Name) -Recurse -Force
}
# 3. Restore the release static root (bin\Release\net8.0\wwwroot).
$relWww = Join-Path $LiveRelease 'wwwroot'
if (Test-Path -LiteralPath $relWww) { Remove-Item -LiteralPath $relWww -Recurse -Force }
New-Item -ItemType Directory -Path $relWww -Force | Out-Null
Copy-Item -Path (Join-Path $Snapshot 'release-wwwroot\*') -Destination $relWww -Recurse -Force
# 4. Restore the root static root (Backend\wwwroot).
if (Test-Path -LiteralPath $LiveRootWwwroot) { Remove-Item -LiteralPath $LiveRootWwwroot -Recurse -Force }
New-Item -ItemType Directory -Path $LiveRootWwwroot -Force | Out-Null
Copy-Item -Path (Join-Path $Snapshot 'wwwroot\*') -Destination $LiveRootWwwroot -Recurse -Force

# 5. Verify.
$after = Sha (Join-Path $LiveRelease 'GSDDashboard.API.dll')
Write-Output "live DLL after rollback  : $after"
if ($after -ne $ExpectedDllSha256) { throw "Rollback verification FAILED: $after != $ExpectedDllSha256" }

$receipt = [pscustomobject]@{
    when = (Get-Date).ToString('o')
    snapshot = $Snapshot
    beforeDll = $before
    afterDll = $after
}
$receipt | ConvertTo-Json -Depth 4 | Set-Content -LiteralPath $OutFile -Encoding UTF8
Write-Output "rollback: OK — live DLL = $after"
Write-Output "receipt: $OutFile"
