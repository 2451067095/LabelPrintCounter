param(
    [string]$Configuration = "Release"
)

$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $PSScriptRoot
$solution = Join-Path $root "LabelPrintCounter.sln"

Write-Host "Restoring $solution ..."
dotnet restore $solution
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

Write-Host "Building $solution ($Configuration) ..."
dotnet build $solution -c $Configuration --no-restore
exit $LASTEXITCODE
