# 首轮/修复后共用：只启动现有产物并采证，不构建、不改设置、不自动结束进程。
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)]
    [string]$ExePath,
    [ValidateRange(5, 60)]
    [int]$ObserveSeconds = 10
)

$ErrorActionPreference = 'Stop'
$taskId = 'tid-xc-winui-startcrash-1129'
$exe = (Resolve-Path -LiteralPath $ExePath).Path
$exeDirectory = Split-Path -Parent $exe
if (@(Get-Process -Name 'MediaTools.WinUI' -ErrorAction SilentlyContinue).Count -gt 0) {
    throw '已有 MediaTools.WinUI 进程。请先手动退出，避免新旧实例影响观察；脚本不结束进程。'
}
$winuiRoot = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '..\..')).Path
$stamp = [DateTimeOffset]::UtcNow.ToOffset([TimeSpan]::FromHours(8)).ToString('yyyyMMdd-HHmmss-fffffff')
$output = Join-Path $winuiRoot ('artifacts\' + $taskId + '\run-' + $stamp)
New-Item -ItemType Directory -Path $output | Out-Null

$hashes = @()
foreach ($name in @('MediaTools.WinUI.exe', 'MediaTools.WinUI.dll', 'MediaTools.Shared.dll', 'MediaTools.Services.dll', 'MediaTools.Windows.dll')) {
    $path = Join-Path $exeDirectory $name
    if (-not (Test-Path -LiteralPath $path -PathType Leaf)) {
        throw ('产物缺失，尚未启动：' + $path)
    }
    $hash = Get-FileHash -LiteralPath $path -Algorithm SHA256
    $hashes += [ordered]@{ name = $name; sha256 = $hash.Hash }
}

$startedAt = [DateTimeOffset]::UtcNow.ToOffset([TimeSpan]::FromHours(8)).ToString('o')
# 直接持有 CreateProcess 返回的进程句柄，避免进程很快退出时再按 PID 打开句柄而丢退出码。
$startInfo = New-Object System.Diagnostics.ProcessStartInfo
$startInfo.FileName = $exe
$startInfo.WorkingDirectory = $exeDirectory
$startInfo.UseShellExecute = $false
$process = [System.Diagnostics.Process]::Start($startInfo)
if ($null -eq $process) { throw '未取得新进程对象，无法采证。' }
$deadline = [DateTime]::UtcNow.AddSeconds($ObserveSeconds)
$windowSeen = $false
$lastWindow = [long]0
$measurementErrors = @()
do {
    $process.Refresh()
    if ($process.HasExited) { break }
    try {
        $lastWindow = $process.MainWindowHandle.ToInt64()
        if ($lastWindow -ne 0) { $windowSeen = $true }
    }
    catch {
        $measurementErrors += $_.Exception.ToString()
    }
    Start-Sleep -Milliseconds 200
} while ([DateTime]::UtcNow -lt $deadline)

$process.Refresh()
$exited = $process.HasExited
$exitCode = $null
$exitHex = $null
if ($exited) {
    $process.WaitForExit()
    $exitCode = $process.ExitCode
    $exitHex = '0x' + [BitConverter]::ToUInt32([BitConverter]::GetBytes([int]$exitCode), 0).ToString('X8')
}
else {
    $lastWindow = $process.MainWindowHandle.ToInt64()
}

$sinks = @(
    [ordered]@{ name = 'local'; path = (Join-Path ([Environment]::GetFolderPath('LocalApplicationData')) 'MediaTools.WinUI\StartupDiagnostics') },
    [ordered]@{ name = 'temp'; path = (Join-Path ([IO.Path]::GetTempPath()) 'MediaTools.WinUI-StartupDiagnostics') }
)
$collected = @()
foreach ($sink in $sinks) {
    if (-not (Test-Path -LiteralPath $sink.path -PathType Container)) { continue }
    $filter = 'startup-*-p' + $process.Id + '.log'
    foreach ($file in @(Get-ChildItem -LiteralPath $sink.path -Filter $filter -File)) {
        $target = Join-Path $output ($sink.name + '-' + $file.Name)
        Copy-Item -LiteralPath $file.FullName -Destination $target
        $collected += [ordered]@{ sink = $sink.name; file = [IO.Path]::GetFileName($target); sha256 = (Get-FileHash -LiteralPath $target -Algorithm SHA256).Hash }
    }
}

$verdict = 'WINDOW_OBSERVED_NAVIGATION_PENDING'
if ($exited) { $verdict = 'FAIL_PROCESS_EXITED' }
elseif ($lastWindow -eq 0) { $verdict = 'FAIL_NO_MAIN_WINDOW' }
$result = [ordered]@{
    task_id = $taskId
    started_at = $startedAt
    finished_at = [DateTimeOffset]::UtcNow.ToOffset([TimeSpan]::FromHours(8)).ToString('o')
    executable = $exe
    working_directory = $exeDirectory
    observation_seconds = $ObserveSeconds
    process_id = $process.Id
    process_exited = $exited
    exit_code_signed = $exitCode
    exit_code_hex = $exitHex
    window_seen = $windowSeen
    final_main_window_handle = ('0x' + $lastWindow.ToString('X'))
    verdict = $verdict
    file_hashes = $hashes
    traces = $collected
    measurement_errors = $measurementErrors
    not_verified = @('窗口真实可见与截图', '五页可导航', 'Windows 事件/转储中的原生异常', '退出观察窗口之后是否仍稳定')
}
$result | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath (Join-Path $output 'result.json') -Encoding UTF8
Write-Output ('VERDICT=' + $verdict)
Write-Output ('EVIDENCE=' + $output)
if ($collected.Count -eq 0) { Write-Warning '两个候选目录均无该 PID 日志；不能据此直接认定业务根因。' }
if (-not $exited) { Write-Output ('进程仍在运行，未自动结束。请实看窗口并逐页导航，截图后手动退出。PID=' + $process.Id) }
if ($verdict -ne 'WINDOW_OBSERVED_NAVIGATION_PENDING') { exit 1 }
exit 0
