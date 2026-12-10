[CmdletBinding()]
param(
    [Parameter(Mandatory)][ValidateSet('start', 'stop')][string]$Action,
    [Parameter(Mandatory)][string]$OutDir
)
$ErrorActionPreference = 'Stop'
$OutDir = [IO.Path]::GetFullPath($OutDir)
$principal = [Security.Principal.WindowsPrincipal]::new([Security.Principal.WindowsIdentity]::GetCurrent())
if (-not $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) { throw '仅系统 ETW 采集需要管理员；应用取证仍须普通用户' }
New-Item -ItemType Directory -Path $OutDir -Force | Out-Null
$stateFile = Join-Path $OutDir 'trace-state.json'
$log = Join-Path $OutDir 'wpr.log'
if ($Action -eq 'start') {
    if (Test-Path -LiteralPath $stateFile) { throw '已有会话记录，拒绝重复开启' }
    $instance = 'StudioC3-' + [Guid]::NewGuid().ToString('N')
    $scratch = Join-Path $OutDir 'scratch'
    New-Item -ItemType Directory -Path $scratch | Out-Null
    $state = [ordered]@{ instance = $instance; started = [DateTimeOffset]::UtcNow.ToOffset([TimeSpan]::FromHours(8)).ToString('O'); status = 'starting' }
    $state | ConvertTo-Json | Set-Content -LiteralPath $stateFile -Encoding utf8
    & wpr.exe -start XAMLActivity -start DesktopComposition -start GPU -filemode -recordtempto $scratch -instancename $instance *> $log
    $result = $LASTEXITCODE
    $state.status = if ($result -eq 0) { 'recording' } else { 'start-failed' }
    $state.exitCode = $result
    $state | ConvertTo-Json | Set-Content -LiteralPath $stateFile -Encoding utf8
    if ($result -ne 0) { throw "WPR 启动失败，退出码 $result；不取消其他会话，见 $log" }
} else {
    $state = Get-Content -LiteralPath $stateFile -Raw | ConvertFrom-Json
    if ($state.status -ne 'recording') { throw "会话不是 recording：$($state.status)" }
    $etl = Join-Path $OutDir 'render.etl'
    if (Test-Path -LiteralPath $etl) { throw 'ETL 已存在，拒绝覆盖' }
    & wpr.exe -stop $etl 'Studio修C3 PID与HWND见同次manifest' -skipPdbGen -instancename $state.instance *>> $log
    $result = $LASTEXITCODE
    $state.status = if ($result -eq 0) { 'stopped' } else { 'stop-failed' }
    $state.exitCode = $result
    $state | Add-Member -NotePropertyName finished -NotePropertyValue ([DateTimeOffset]::UtcNow.ToOffset([TimeSpan]::FromHours(8)).ToString('O'))
    $state | ConvertTo-Json | Set-Content -LiteralPath $stateFile -Encoding utf8
    if ($result -ne 0) { throw "WPR 停止失败，退出码 $result；不得改用全局 cancel，保留日志" }
}
Get-Content -LiteralPath $log -Tail 10
