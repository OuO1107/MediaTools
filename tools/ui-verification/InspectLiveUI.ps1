[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Package,
    [Parameter(Mandatory)][string]$TestRoot,
    [Parameter(Mandatory)][string]$EvidenceDirectory
)
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName UIAutomationClient
Add-Type -AssemblyName System.Drawing.Common
Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;
public static class MediaToolsWindowInterop {
    [DllImport("user32.dll")] public static extern bool ShowWindow(IntPtr hwnd, int command);
    [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr hwnd);
    [DllImport("user32.dll")] public static extern bool BringWindowToTop(IntPtr hwnd);
    [DllImport("user32.dll")] public static extern bool SetWindowPos(IntPtr hwnd, IntPtr insertAfter, int x, int y, int width, int height, uint flags);
}
'@
$packageRoot = (Resolve-Path -LiteralPath $Package).Path
$root = [IO.Path]::GetFullPath($TestRoot)
$evidence = [IO.Path]::GetFullPath($EvidenceDirectory)
$expectedEvidence = [IO.Path]::GetFullPath((Join-Path (Split-Path $packageRoot -Parent) 'ui-run-20261213-142427-381'))
$evidencePrefix = [IO.Path]::TrimEndingDirectorySeparator($expectedEvidence) + [IO.Path]::DirectorySeparatorChar
if (-not $root.StartsWith($expectedEvidence + [IO.Path]::DirectorySeparatorChar, [StringComparison]::OrdinalIgnoreCase)) {
    throw '测试根不在已审计的本轮证据目录。'
}
if ((-not $evidence.StartsWith($evidencePrefix, [StringComparison]::OrdinalIgnoreCase)) -and (-not $evidence.Equals($expectedEvidence, [StringComparison]::OrdinalIgnoreCase))) {
    throw 'UIA 证据目录不在本轮 evidence 下。'
}
$startup = Join-Path $root 'StartupDiagnostics'
$env:MEDIATOOLS_TEST_ROOT = $root
$env:MEDIATOOLS_SORTER_STATE = Join-Path $root 'sorter-state'
$env:MEDIA_TOOLS_DRAFT_ROOT = Join-Path $root 'Drafts'
$env:MEDIA_TOOLS_DISABLE_UPDATES = '1'
$env:MEDIA_TOOLS_TEST_NO_BOSSKEY = '1'
$env:MEDIATOOLS_DIAGNOSTICS_DIRECTORY = $startup
$start = [Diagnostics.ProcessStartInfo]::new((Join-Path $packageRoot 'MediaTools.WinUI.exe'))
$start.WorkingDirectory = $packageRoot
$start.UseShellExecute = $false
$start.CreateNoWindow = $false
$start.WindowStyle = [Diagnostics.ProcessWindowStyle]::Normal
$process = [Diagnostics.Process]::Start($start)
if (-not $process) { throw 'Windows 未返回隔离进程。' }
try {
    $until = [DateTimeOffset]::Now.AddSeconds(20)
    do {
        $process.Refresh()
        if ($process.HasExited) { throw "隔离程序启动后退出：$($process.ExitCode)" }
        if ($process.MainWindowHandle -ne 0 -and $process.MainWindowTitle -eq '素材工作台') { break }
        Start-Sleep -Milliseconds 200
    } while ([DateTimeOffset]::Now -lt $until)
    if ($process.MainWindowHandle -eq 0 -or $process.MainWindowTitle -ne '素材工作台') { throw '20 秒内没有取得隔离程序主窗口。' }
    $hwnd = $process.MainWindowHandle
    [void][MediaToolsWindowInterop]::ShowWindow($hwnd, 9)
    [void][MediaToolsWindowInterop]::SetWindowPos($hwnd, [IntPtr]::Zero, 0, 0, 0, 0, 0x0003 -bor 0x0040)
    [void][MediaToolsWindowInterop]::BringWindowToTop($hwnd)
    [void][MediaToolsWindowInterop]::SetForegroundWindow($hwnd)
    Start-Sleep -Milliseconds 400
    $window = [System.Windows.Automation.AutomationElement]::FromHandle($hwnd)
    $lines = [System.Collections.Generic.List[string]]::new()
    $lines.Add("pid=$($process.Id) title=$($process.MainWindowTitle) hwnd=$hwnd root=$root")
    $lines.Add("window-controlType=$($window.Current.ControlType.ProgrammaticName) name=$($window.Current.Name) id=$($window.Current.AutomationId) bounds=$($window.Current.BoundingRectangle)")
    foreach ($scope in @([System.Windows.Automation.TreeScope]::Children,[System.Windows.Automation.TreeScope]::Descendants)) {
        $elements = $window.FindAll($scope, [System.Windows.Automation.Condition]::TrueCondition)
        $lines.Add("scope=$scope count=$($elements.Count)")
        foreach ($element in $elements) {
            if ($element.Current.AutomationId -or $element.Current.Name) {
                $lines.Add("id=[$($element.Current.AutomationId)] type=$($element.Current.ControlType.ProgrammaticName) name=[$($element.Current.Name)] enabled=$($element.Current.IsEnabled) off=$($element.Current.IsOffscreen)")
            }
        }
    }
    [IO.File]::WriteAllLines((Join-Path $evidence 'live-uia-tree.txt'), $lines, [Text.UTF8Encoding]::new($false))
    $rect = $window.Current.BoundingRectangle
    $bitmap = [Drawing.Bitmap]::new([int]$rect.Width, [int]$rect.Height)
    $graphics = [Drawing.Graphics]::FromImage($bitmap)
    try {
        $graphics.CopyFromScreen([int]$rect.Left, [int]$rect.Top, 0, 0, $bitmap.Size)
        $bitmap.Save((Join-Path $evidence 'live-focused.png'), [Drawing.Imaging.ImageFormat]::Png)
    } finally { $graphics.Dispose(); $bitmap.Dispose() }
    $lines | Select-Object -First 25
    Write-Output "UI Automation nodes=$($window.FindAll([System.Windows.Automation.TreeScope]::Descendants, [System.Windows.Automation.Condition]::TrueCondition).Count); evidence=$evidence"
} finally {
    if ($process) {
        $process.Refresh()
        if (-not $process.HasExited) { $process.CloseMainWindow() | Out-Null; if (-not $process.WaitForExit(3000)) { $process.Kill(); $process.WaitForExit() } }
        if (-not $process.HasExited) { throw '隔离进程未退出，拒绝结束检查。' }
        $process.Dispose()
    }
}
