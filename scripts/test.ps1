param(
    [string]$Configuration = "Release",
    [string]$Filter = ""
)

$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $PSScriptRoot
$runner = Join-Path $root "tests\LabelPrintCounter.TestRunner\LabelPrintCounter.TestRunner.csproj"

Write-Host "Running tests via LabelPrintCounter.TestRunner ($Configuration) ..."
if ([string]::IsNullOrWhiteSpace($Filter)) {
    dotnet run --project $runner -c $Configuration
} else {
    dotnet run --project $runner -c $Configuration -- $Filter
}
exit $LASTEXITCODE
