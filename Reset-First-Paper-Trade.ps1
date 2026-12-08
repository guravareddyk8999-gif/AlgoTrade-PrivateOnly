# Run only after stopping the backend, in the existing project root.
# This deliberately clears the single-trade experimental automated journal and its event history.
$ErrorActionPreference = 'Stop'
$root = $PSScriptRoot
$project = Join-Path $root 'api\AlgoTrader.Api.csproj'
if (!(Test-Path -LiteralPath $project)) { throw 'Extract this script into the AlgoTrader.V7.3 root first.' }
if (Get-NetTCPConnection -LocalPort 5075 -State Listen -ErrorAction SilentlyContinue) { throw 'Stop the backend on port 5075 before resetting.' }
$path = Join-Path $root 'api\data\research-paper.json'
if (!(Test-Path -LiteralPath $path)) { throw 'No automated paper journal found. Nothing changed.' }
$j = Get-Content -LiteralPath $path -Raw | ConvertFrom-Json
if ($null -ne $j.Active) { throw 'An active position exists. Close it using the app, then stop the backend. Nothing changed.' }
if (@($j.Closed).Count -ne 1) { throw 'Expected exactly one closed automated paper trade. Nothing changed.' }
$legacyPath = Join-Path $root 'api\data\paper.json'
if (Test-Path -LiteralPath $legacyPath) {
    $legacy = Get-Content -LiteralPath $legacyPath -Raw | ConvertFrom-Json
    if ($null -ne $legacy.Active) { throw 'A legacy position is active. Nothing changed.' }
}
Write-Host 'This clears the one closed test trade AND all automated scan/entry/exit events from the initial run.'
Write-Host 'Market archives, backtests, credentials and legacy journal will not be changed.'
if ((Read-Host 'Type RESET to confirm') -cne 'RESET') { Write-Host 'Cancelled. Nothing changed.'; exit 0 }
$tmp = "$path.reset.tmp"
[System.IO.File]::WriteAllText($tmp, '{"Active":null,"Closed":[],"Events":[]}', [System.Text.UTF8Encoding]::new($false))
[System.IO.File]::Replace($tmp, $path, "$path.bak")
# Remove any stale temporary journal from the same stopped process.
if (Test-Path -LiteralPath "$path.tmp") { Remove-Item -LiteralPath "$path.tmp" }
Write-Host 'Reset complete. On restart the automated journal is empty; first-entry rules apply.'
