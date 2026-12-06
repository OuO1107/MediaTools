param([string]$Label = (Get-Date -Format 'yyyyMMdd-HHmmss'))
$ErrorActionPreference = 'Stop'
$project = (Resolve-Path (Join-Path $PSScriptRoot '..\..\..')).Path
$assemblyPath = Join-Path $project 'winui\src\MediaTools.Services\bin\x64\Debug\net10.0\MediaTools.Services.dll'
$root = Join-Path $PSScriptRoot "runs\cross-device-$Label"
if (Test-Path -LiteralPath $root) { throw '夹具已存在，拒绝覆盖。' }
[IO.Directory]::CreateDirectory($root) | Out-Null
# 保持所有测试文件在本项目下；只用管理共享提供不同设备命名空间，不修改共享配置。
$smb = '\\localhost\' + $root.Substring(0, 1) + '$\' + $root.Substring(3)
$checks = [Collections.Generic.List[object]]::new()
function Check([bool]$Condition, [string]$Message) {
    $checks.Add([pscustomobject]@{ Success = $Condition; Message = $Message })
    if (!$Condition) { throw $Message }
}
$assembly = [Reflection.Assembly]::LoadFrom($assemblyPath)
$service = $assembly.GetType('MediaTools.Modules.Sorter.SorterService', $true)
$outcomeType = $assembly.GetType('MediaTools.Modules.Sorter.ExtensionSortOutcome', $true)
$flags = [Reflection.BindingFlags]'Static,NonPublic'
$move = $service.GetMethod('MoveToDestination', $flags)
$rename = $service.GetMethod('Rename', $flags)
function Invoke-Move([string]$Source, [string]$Target) {
    $outcome = [Activator]::CreateInstance($outcomeType, [object[]]@($Source, $Target))
    $errorText = ''
    try { $move.Invoke($null, [object[]]@($Source, $Target, $outcome)) | Out-Null }
    catch { $errorText = $_.Exception.ToString() }
    [pscustomobject]@{ Outcome = $outcome; Error = $errorText }
}
$failure = ''
try {
    Check ([IO.Directory]::Exists($smb)) '本进程可访问项目内SMB测试路径'
    $source = Join-Path $root 'a.jpg'; $target = Join-Path $smb 'moved.jpg'
    [IO.File]::WriteAllText($source, '跨设备成功')
    $nativeError = $rename.Invoke($null, [object[]]@([string]$source, [string]$target))
    Check ($nativeError -eq 17) '本地→SMB明确返回ERROR_NOT_SAME_DEVICE(17)，实际触发跨设备分支'
    $result = Invoke-Move $source $target
    Check (!$result.Error -and $result.Outcome.MoveMethod -eq 'CopyDelete' -and !(Test-Path -LiteralPath $source) -and [IO.File]::ReadAllText($target) -eq '跨设备成功') '复制删源成功，最终只留一份'
    $source = Join-Path $root 'conflict.jpg'; $target = Join-Path $smb 'exists.jpg'
    [IO.File]::WriteAllText($source, '源文件'); [IO.File]::WriteAllText($target, '已有同名')
    $result = Invoke-Move $source $target
    Check ($result.Error.Length -gt 0 -and (Test-Path -LiteralPath $source) -and [IO.File]::ReadAllText($target) -eq '已有同名') '跨设备目标冲突无覆盖，源保留'
    $source = Join-Path $root 'readonly.jpg'; $target = Join-Path $smb 'rollback.jpg'
    [IO.File]::WriteAllText($source, '只读源')
    [IO.File]::SetAttributes($source, [IO.FileAttributes]::ReadOnly)
    $result = Invoke-Move $source $target
    Check ($result.Error.Contains('跨卷移动失败') -and !$result.Outcome.RetainedCopy -and (Test-Path -LiteralPath $source) -and !(Test-Path -LiteralPath $target)) '源删除失败已报错，并撤回本次目标'
    [IO.File]::SetAttributes($source, [IO.FileAttributes]::Normal)
    $source = Join-Path $root 'locked.jpg'; $target = Join-Path $smb 'locked-target.jpg'
    [IO.File]::WriteAllText($source, '占用源')
    $held = [IO.FileStream]::new($source, [IO.FileMode]::Open, [IO.FileAccess]::ReadWrite, [IO.FileShare]::None)
    try {
        $result = Invoke-Move $source $target
        Check ($result.Error.Length -gt 0 -and (Test-Path -LiteralPath $source) -and !(Test-Path -LiteralPath $target)) '源占用已报错，源保留且无目标残留'
    } finally { $held.Dispose() }
    Check (@(Get-ChildItem -LiteralPath $root -File -Filter '*.tmp').Count -eq 0) '跨设备失败清理完全部自建临时件'
} catch { $failure = $_.Exception.ToString() }
$report = [pscustomobject]@{ At = (Get-Date -Format o); Host = $env:COMPUTERNAME; Success = !$failure; Checks = $checks; Failure = $failure; Root = $root; Smb = $smb; AssemblyHash = (Get-FileHash -LiteralPath $assemblyPath).Hash; Note = '本地到SMB真实错误17路径，未改变共享配置；不是两块物理磁盘吞吐测试。' }
$report | ConvertTo-Json -Depth 8 | Tee-Object -FilePath (Join-Path $PSScriptRoot "cross-device-$Label.json")
if ($failure) { throw $failure }
