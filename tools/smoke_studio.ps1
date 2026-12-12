param([Parameter(Mandatory)][string]$Package)
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName UIAutomationClient
$root = Split-Path $PSScriptRoot
$directory = (Resolve-Path -LiteralPath $Package).Path
$application = Join-Path $directory 'MediaTools.WinUI.exe'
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
