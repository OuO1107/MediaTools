param([Parameter(Mandatory)][string]$Package)
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName UIAutomationClient
$root = Split-Path $PSScriptRoot
$directory = (Resolve-Path -LiteralPath $Package).Path
$application = Join-Path $directory 'MediaTools.WinUI.exe'
$launcher = Join-Path $directory '素材工作台.exe'
$lite = Test-Path -LiteralPath $launcher
$output = Join-Path $root ('evidence/start-' + (Get-Date -Format 'yyyyMMdd-HHmmss'))
New-Item -ItemType Directory -Path $output | Out-Null
$log = Join-Path $output 'smoke.log'
function Write-SmokeResult([string]$Message) {
    "$(Get-Date -Format o) $Message" | Tee-Object -FilePath $log -Append
}
Write-SmokeResult "程序 $application"
$current = @(Get-Process -Name 'MediaTools.WinUI' -ErrorAction SilentlyContinue | Where-Object { $_.Path -eq $application })
if ($current.Count -gt 1) { throw '当前包有多个实例，无法确认自检对象' }
if ($current.Count -eq 1) { $process = $current[0] }
elseif ($lite) {
    $probe = Start-Process -FilePath $launcher -ArgumentList '--check' -PassThru -Wait -WindowStyle Hidden
    Write-SmokeResult "启动器运行库检测 exit=$($probe.ExitCode)"
    if ($probe.ExitCode) { throw '需要运行库，轻检不触发安装' }
    $entry = Start-Process -FilePath $launcher -WorkingDirectory $directory -WindowStyle Hidden -PassThru -Environment @{ MEDIATOOLS_DIAGNOSTICS_DIRECTORY = $output }
    if (!$entry.WaitForExit(10000) -or $entry.ExitCode) { throw '启动器未能启动主程序' }
    for ($attempt = 0; $attempt -lt 40; $attempt++) {
        $process = Get-Process -Name 'MediaTools.WinUI' -ErrorAction SilentlyContinue | Where-Object { $_.Path -eq $application } | Select-Object -First 1
        if ($process) { break }
        Start-Sleep -Milliseconds 100
    }
    if (!$process) { throw '未找到轻量版主进程' }
}
else {
    $process = Start-Process -FilePath $application -WorkingDirectory $directory -WindowStyle Hidden -PassThru -Environment @{ MEDIATOOLS_DIAGNOSTICS_DIRECTORY = $output }
}
for ($attempt = 0; $attempt -lt 60; $attempt++) {
    Start-Sleep -Milliseconds 250
    $process.Refresh()
    if ($process.HasExited) { throw "程序已退出，退出码 $($process.ExitCode)" }
    if ($process.MainWindowHandle -ne 0 -and $process.MainWindowTitle -eq '素材工作台' -and $process.Responding) { break }
}
Write-SmokeResult "PID=$($process.Id) 句柄=$($process.MainWindowHandle) 标题=$($process.MainWindowTitle) 响应=$($process.Responding)"
if ($process.MainWindowHandle -eq 0 -or $process.MainWindowTitle -ne '素材工作台' -or !$process.Responding) { throw '主窗口未就绪' }
$window = [System.Windows.Automation.AutomationElement]::FromHandle($process.MainWindowHandle)
$pattern = [System.Windows.Automation.TogglePattern]::Pattern
function Get-StudioRail([string]$Page) {
    $condition = [System.Windows.Automation.PropertyCondition]::new([System.Windows.Automation.AutomationElement]::AutomationIdProperty, "Nav$Page")
    $window.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $condition)
}
function Get-StudioAction([string]$Text) {
    $condition = [System.Windows.Automation.PropertyCondition]::new([System.Windows.Automation.AutomationElement]::NameProperty, $Text)
    $window.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $condition)
}
Start-Sleep -Seconds 2
$pages = @('Home','Ingest','Sorter','Timeline','Lut','BossKey','Settings')
$original = $pages | Where-Object { (Get-StudioRail $_).GetCurrentPattern($pattern).Current.ToggleState -eq 'On' } | Select-Object -First 1
try {
    foreach ($page in $pages) {
        $button = Get-StudioRail $page
        $toggle = $button.GetCurrentPattern($pattern)
        if ($toggle.Current.ToggleState -ne 'On') { $toggle.Toggle() }
        Start-Sleep -Milliseconds 700
        $process.Refresh()
        if ($process.HasExited -or !$process.Responding -or $toggle.Current.ToggleState -ne 'On') { throw "$page 未切入或窗口无响应" }
        Write-SmokeResult "$page $($button.Current.Name) 已选中，窗口响应正常"
    }
    if ($lite) {
        $invoke = [System.Windows.Automation.InvokePattern]::Pattern
        $configure = Get-StudioAction '一键配置'
        if (!$configure) { throw '设置页未找到一键配置' }
        $configure.GetCurrentPattern($invoke).Invoke()
        for ($attempt = 0; $attempt -lt 50; $attempt++) {
            Start-Sleep -Milliseconds 200
            if (Get-StudioAction '选择本地目录') { break }
        }
        foreach ($title in '选择本地目录','下载缺失项','取消') {
            $action = Get-StudioAction $title
            if (!$action) { throw "配置弹窗未找到 $title" }
            Write-SmokeResult "配置弹窗 $title 可用=$($action.Current.IsEnabled)"
        }
        $action.GetCurrentPattern($invoke).Invoke()
        Start-Sleep -Milliseconds 600
        if (Get-StudioAction '选择本地目录') { throw '取消后配置弹窗仍在' }
        $process.Refresh()
        foreach ($module in $process.Modules | Where-Object ModuleName -in 'onnxruntime.dll','DirectML.dll','Microsoft.ui.xaml.dll','coreclr.dll') {
            Write-SmokeResult "运行库 $($module.FileName)"
        }
    }
} finally {
    if ($original -and !$process.HasExited) {
        $previous = (Get-StudioRail $original).GetCurrentPattern($pattern)
        if ($previous.Current.ToggleState -ne 'On') { $previous.Toggle() }
    }
}
Start-Sleep -Seconds 1
$process.Refresh()
if ($process.HasExited -or !$process.Responding) { throw '页面切换后程序未响应' }
Write-SmokeResult "已回到 $original，窗口仍响应"
if ($lite -and !$current.Count) {
    $trace = Get-ChildItem -LiteralPath $output -Filter "startup-*-p$($process.Id).log"
    if (!$trace -or !(Select-String -LiteralPath $trace.FullName -SimpleMatch 'App.Settings.end CanSave=True' -Quiet)) { throw '未确认设置可保存' }
    Write-SmokeResult '设置服务可保存，配置弹窗打开及取消正常'
    if (!(Select-String -LiteralPath $trace.FullName -SimpleMatch 'App.TrayAvailable=True' -Quiet)) {
        Write-SmokeResult '托盘未就绪，请查启动日志'
        throw '未确认托盘就绪'
    }
    if (Select-String -LiteralPath $trace.FullName -Pattern 'App.RuntimeFailure|NavigationFailed|UnhandledException|App.Settings.read-only' -Quiet) { throw '启动或切页日志出现错误' }
    Write-SmokeResult '托盘已创建，启动和切页没有报告异常'
}
