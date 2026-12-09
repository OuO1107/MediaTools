$ErrorActionPreference = 'Stop'
$output = Join-Path $PSScriptRoot '..\.git\studio-phase6\elevation-probe.json'
$identity = [Security.Principal.WindowsIdentity]::GetCurrent()
$principal = [Security.Principal.WindowsPrincipal]$identity
[pscustomobject]@{
    at = (Get-Date).ToString('o')
    elevated = $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
    compatibilityLayer = $env:__COMPAT_LAYER
    processId = $PID
} | ConvertTo-Json | Set-Content -LiteralPath $output -Encoding utf8
