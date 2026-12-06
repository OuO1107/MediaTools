param([int]$PriorProcessId = 32876,
    [ValidateSet('all618', 'photos270')][string]$Set = 'photos270',
    [int[]]$WorkerCounts = @(1, 4))
$ErrorActionPreference = 'Stop'
$taskDirectory = $PSScriptRoot
$prior = Get-Process -Id $PriorProcessId -ErrorAction SilentlyContinue
if ($prior) { $prior.WaitForExit() }
$pwsh = (Get-Process -Id $PID).Path
$failed = $false
foreach ($workers in $WorkerCounts) {
    & $pwsh -NoLogo -NoProfile -File (Join-Path $taskDirectory 'Measure-Office.ps1') -Version current -Set $Set -Workers $workers
    if ($LASTEXITCODE -ne 0) { $failed = $true }
}
if ($failed) { throw '并发对照有失败，不能使用中断值作为成绩。' }
