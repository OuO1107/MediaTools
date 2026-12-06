param([string]$Label = (Get-Date -Format 'yyyyMMdd-HHmmss'))
$ErrorActionPreference = 'Stop'
$evidence = Split-Path $PSScriptRoot
$run = Join-Path $PSScriptRoot "runs\validation-$Label"
$output = Join-Path $PSScriptRoot "validation-$Label-output.txt"
& dotnet run --project (Join-Path $evidence 'validation\FastSortValidation.csproj') -c Debug -- $run 2>&1 |
    Tee-Object -FilePath $output
$runExit = $LASTEXITCODE
if (Test-Path -LiteralPath (Join-Path $run 'validation.json')) {
    Copy-Item -LiteralPath (Join-Path $run 'validation.json') -Destination (Join-Path $PSScriptRoot "validation-$Label-result.json")
    Copy-Item -LiteralPath (Join-Path $run 'validation.json') -Destination (Join-Path $PSScriptRoot 'validation-result.json')
}
if ($runExit -ne 0) { throw "验证失败，证据保留：$output" }
