param([Parameter(Mandatory)][string]$OutDir)
$ErrorActionPreference = 'Continue'
$root = Split-Path -Parent $PSScriptRoot
$log = Join-Path $OutDir 'fw-passive-collect.log'
$done = Join-Path $OutDir 'fw-passive-collect.done'
function Write-Step($message) { "$(Get-Date -Format o) $message" | Out-File -FilePath $log -Append -Encoding utf8 }
Write-Step 'FW-STEP-START passive-collect'
try {
    & "$PSHOME/powershell.exe" -NoProfile -ExecutionPolicy Bypass -File "$root/collect-render.ps1" -AppDir "$root/../../../dist/studio-clean-20261210-145153" -OutDir "$OutDir/app" -Mode passive 2>&1 | ForEach-Object { Write-Step $_ }
    Write-Step "FW-STEP-EXIT $LASTEXITCODE"
    "$LASTEXITCODE" | Out-File -FilePath $done -Encoding ascii
} catch {
    Write-Step ('FW-STEP-ERROR: ' + $_.Exception.Message)
    '-1' | Out-File -FilePath $done -Encoding ascii
}
Write-Step 'FW-STEP-DONE'
