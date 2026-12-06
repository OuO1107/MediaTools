# 只给本次子进程注入 Main 前钩子和宿主追踪；不构建、不改设置、不结束被测进程。
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)]
    [string]$ExePath,
    [ValidateRange(5, 60)]
    [int]$ObserveSeconds = 10
)

$ErrorActionPreference = 'Stop'
$hook = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot 'payload\StartupEarlyTrace.dll')).Path
$manifest = Get-Content -LiteralPath (Join-Path $PSScriptRoot 'payload\SHA256.json') -Raw -Encoding UTF8 | ConvertFrom-Json
$actual = (Get-FileHash -LiteralPath $hook -Algorithm SHA256).Hash
if ($actual -ne $manifest.sha256) { throw '诊断钩子校验不符；未启动原程序。' }
$collector = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '..\tid-xc-winui-startcrash-1129\Collect-StartupCrash.ps1')).Path
$exe = (Resolve-Path -LiteralPath $ExePath).Path
$traceEnvironment = [ordered]@{
    DOTNET_STARTUP_HOOKS = $hook
    DOTNET_HOST_TRACE = '1'
    DOTNET_HOST_TRACEFILE = $null
    DOTNET_HOST_TRACE_VERBOSITY = '4'
}
$previous = @{}
foreach ($name in $traceEnvironment.Keys) {
    $previous[$name] = [Environment]::GetEnvironmentVariable($name, 'Process')
}
if (-not [string]::IsNullOrEmpty($previous['DOTNET_STARTUP_HOOKS'])) {
    throw '调用进程已有 DOTNET_STARTUP_HOOKS；拒绝覆盖。请回报此卡点，不清除已有值。'
}

$winuiRoot = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '..\..')).Path
$stamp = [DateTimeOffset]::UtcNow.ToOffset([TimeSpan]::FromHours(8)).ToString('yyyyMMdd-HHmmss-fffffff')
$output = Join-Path $winuiRoot ('artifacts\tid-xc-winui-startcrashfix-1129\run-' + $stamp)
New-Item -ItemType Directory -Path $output | Out-Null
$hostTrace = Join-Path $output 'host-trace.log'
$traceEnvironment['DOTNET_HOST_TRACEFILE'] = $hostTrace
$sinks = @(
    (Join-Path ([Environment]::GetFolderPath('LocalApplicationData')) 'MediaTools.WinUI\StartupDiagnostics'),
    (Join-Path ([IO.Path]::GetTempPath()) 'MediaTools.WinUI-StartupDiagnostics')
)
$writability = @()
foreach ($sink in $sinks) {
    $stream = $null
    try {
        [IO.Directory]::CreateDirectory($sink) | Out-Null
        # 独占新建探测文件，句柄关闭时自动清除；不打开或改写已有日志/设置。
        $testFile = Join-Path $sink ('writecheck-' + [Guid]::NewGuid().ToString('N') + '.tmp')
        $stream = New-Object IO.FileStream($testFile, [IO.FileMode]::CreateNew, [IO.FileAccess]::Write,
            [IO.FileShare]::None, 4096, [IO.FileOptions]::DeleteOnClose)
        $stream.WriteByte(1)
        $stream.Flush($true)
        $writability += [ordered]@{ path = $sink; writable = $true }
    }
    catch {
        $writability += [ordered]@{ path = $sink; writable = $false; error_type = $_.Exception.GetType().FullName; hresult = $_.Exception.HResult }
    }
    finally { if ($null -ne $stream) { $stream.Dispose() } }
}

Write-Output 'TASK=tid-xc-winui-startcrashfix-1129'
Write-Output ('HOOK_SHA256=' + $actual)
Write-Output ('PREAPP_EVIDENCE=' + $output)
$collectorExit = 1
try {
    # 都是 Process 范围，finally 原样恢复；不写注册表或用户/系统环境。
    foreach ($name in $traceEnvironment.Keys) {
        [Environment]::SetEnvironmentVariable($name, $traceEnvironment[$name], 'Process')
    }
    & $collector -ExePath $exe -ObserveSeconds $ObserveSeconds
    # 被调用的是 PowerShell 脚本而非 native exe；用紧邻调用的成功状态保留其 0/1 结论。
    $collectorExit = if ($?) { 0 } else { 1 }
}
finally {
    foreach ($name in $traceEnvironment.Keys) {
        [Environment]::SetEnvironmentVariable($name, $previous[$name], 'Process')
    }
    [ordered]@{
        task_id = 'tid-xc-winui-startcrashfix-1129'
        evidence_root = $output
        finished_at = [DateTimeOffset]::UtcNow.ToOffset([TimeSpan]::FromHours(8)).ToString('o')
        executable = $exe
        hook_sha256 = $actual
        directory_writability = $writability
        host_trace_exists = (Test-Path -LiteralPath $hostTrace -PathType Leaf)
        collector_exit_code = $collectorExit
        not_verified = @('宿主日志不等于 Bootstrap 成功', '没有 preapp 日志不单独定根因', '主窗实显和五页截图仍需人工验收')
    } | ConvertTo-Json -Depth 6 | Set-Content -LiteralPath (Join-Path $output 'preapp-result.json') -Encoding UTF8
}
exit $collectorExit
