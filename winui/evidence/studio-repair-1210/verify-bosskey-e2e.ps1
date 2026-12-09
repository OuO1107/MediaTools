# 老板键端到端：主程序启动 → 计划任务拉起 bosskey-agent → 握手/注册 → 应用日志两条记录。
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)][string]$Exe,
    [Parameter(Mandatory = $true)][string]$OutDir,
    [int]$TimeoutSeconds = 35
)

$ErrorActionPreference = 'Stop'
$OutDir = [System.IO.Path]::GetFullPath($OutDir)
New-Item -ItemType Directory -Force -Path $OutDir | Out-Null
$diag = Join-Path $OutDir 'diagnostics'
New-Item -ItemType Directory -Force -Path $diag | Out-Null

Get-Process MediaTools.BossKeyAgent -ErrorAction SilentlyContinue | Stop-Process -Force
Get-Process MediaTools.WinUI -ErrorAction SilentlyContinue | Stop-Process -Force
Start-Sleep -Milliseconds 800

$logFile = Join-Path $env:APPDATA ('MediaTools\logs\' + (Get-Date -Format 'yyyy-MM-dd') + '.log')
$before = 0
if (Test-Path -LiteralPath $logFile) { $before = (Get-Content -LiteralPath $logFile).Count }

$psi = New-Object System.Diagnostics.ProcessStartInfo
$psi.FileName = (Resolve-Path -LiteralPath $Exe).ProviderPath
$psi.WorkingDirectory = Split-Path -Parent $psi.FileName
$psi.UseShellExecute = $false
$psi.Environment['MEDIATOOLS_DIAGNOSTICS_DIRECTORY'] = $diag
$app = [System.Diagnostics.Process]::Start($psi)

$agent = $null
$deadline = (Get-Date).AddSeconds($TimeoutSeconds)
while ((Get-Date) -lt $deadline) {
    $agent = Get-Process MediaTools.BossKeyAgent -ErrorAction SilentlyContinue | Select-Object -First 1
    if ($agent) { break }
    Start-Sleep -Milliseconds 400
}

$agentInfo = $null
if ($agent) {
    $core = $agent.Modules | Where-Object { $_.ModuleName -ieq 'coreclr.dll' } | Select-Object -First 1
    $cmd = (Get-CimInstance Win32_Process -Filter "ProcessId=$($agent.Id)").CommandLine
    $agentInfo = [ordered]@{
        pid = $agent.Id
        startTime = $agent.StartTime.ToString('yyyy-MM-dd HH:mm:ss')
        coreclr = if ($core) { $core.FileName } else { $null }
        commandLine = $cmd
    }
}
Start-Sleep -Seconds 4

$lines = @()
if (Test-Path -LiteralPath $logFile) {
    $lines = @(Get-Content -LiteralPath $logFile | Select-Object -Skip $before)
}
$bossLines = @($lines | Where-Object { $_ -match '老板键|握手|热键' })
$report = [ordered]@{
    at = (Get-Date -Format 'yyyy-MM-dd HH:mm:ss zzz')
    appPid = $app.Id
    appAlive = -not $app.HasExited
    agent = $agentInfo
    appLog = $logFile
    newAppLogLines = $lines
    bossLogLines = $bossLines
    handshakeLogged = [bool]($bossLines | Where-Object { $_ -match '握手成功' })
    hotkeyLogged = [bool]($bossLines | Where-Object { $_ -match '热键注册成功' })
}
$report | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath (Join-Path $OutDir 'bosskey-e2e.json') -Encoding utf8

$app.CloseMainWindow() | Out-Null
if (-not $app.WaitForExit(10000)) { $app.Kill($true) }
Start-Sleep -Seconds 2
Get-Process MediaTools.BossKeyAgent -ErrorAction SilentlyContinue | Stop-Process -Force
$report | ConvertTo-Json -Depth 8
