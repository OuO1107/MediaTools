# 启动并取证：窗口矩形截图 + 进程模块归属 + 首帧诊断标记。
# 只用于本机开发验证；不接触 MTQA 虚拟机。
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)][string]$Exe,
    [Parameter(Mandatory = $true)][string]$OutDir,
    [int]$WaitSeconds = 25,
    [switch]$KeepRunning,
    [switch]$StartMinimized,
    [string]$WindowTitle = '素材工作台'
)

$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Drawing
Add-Type -AssemblyName System.Windows.Forms
Add-Type -TypeDefinition @'
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;
public static class Win32 {
    [StructLayout(LayoutKind.Sequential)] public struct RECT { public int Left, Top, Right, Bottom; }
    [DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr h, out RECT r);
    [DllImport("user32.dll")] public static extern bool SetWindowPos(IntPtr h, IntPtr after, int x, int y, int cx, int cy, uint flags);
    [DllImport("user32.dll")] public static extern bool GetClientRect(IntPtr h, out RECT r);
    [DllImport("user32.dll")] public static extern uint GetDpiForWindow(IntPtr h);
    [DllImport("user32.dll")] public static extern bool SetProcessDpiAwarenessContext(IntPtr value);
    [DllImport("user32.dll")] public static extern bool EnumWindows(EnumProc callback, IntPtr param);
    [DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern int GetWindowText(IntPtr h, StringBuilder text, int max);
    [DllImport("user32.dll")] public static extern bool IsWindowVisible(IntPtr h);
    [DllImport("user32.dll")] public static extern bool IsIconic(IntPtr h);
    public delegate bool EnumProc(IntPtr h, IntPtr param);
    public static IntPtr FindWindow(uint pid, string title) {
        IntPtr found = IntPtr.Zero;
        EnumWindows((h, p) => {
            uint owner; GetWindowThreadProcessId(h, out owner);
            if (owner != pid || !IsWindowVisible(h)) return true;
            var text = new StringBuilder(256);
            GetWindowText(h, text, text.Capacity);
            if (text.ToString() == title) { found = h; return false; }
            return true;
        }, IntPtr.Zero);
        return found;
    }
    public static readonly IntPtr Top = IntPtr.Zero;
    public const uint NoActivate = 0x0010, ShowWindow = 0x0040, NoZOrder = 0x0004;
}
'@
[Win32]::SetProcessDpiAwarenessContext([IntPtr](-4)) | Out-Null

$resolved = (Resolve-Path -LiteralPath $Exe).ProviderPath
$root = Split-Path -Parent $resolved
$OutDir = [System.IO.Path]::GetFullPath($OutDir)
New-Item -ItemType Directory -Force -Path $OutDir | Out-Null
$diag = Join-Path $OutDir 'diagnostics'
New-Item -ItemType Directory -Force -Path $diag | Out-Null

$start = New-Object System.Diagnostics.ProcessStartInfo
$start.FileName = $resolved
$start.WorkingDirectory = $root
$start.UseShellExecute = $false
if ($StartMinimized) { $start.WindowStyle = [System.Diagnostics.ProcessWindowStyle]::Minimized }
$start.Environment['MEDIATOOLS_DIAGNOSTICS_DIRECTORY'] = $diag
$process = [System.Diagnostics.Process]::Start($start)

$deadline = (Get-Date).AddSeconds($WaitSeconds)
$hwnd = [IntPtr]::Zero
while ((Get-Date) -lt $deadline -and -not $process.HasExited) {
    $candidate = [Win32]::FindWindow([uint32]$process.Id, $WindowTitle)
    if ($candidate -ne [IntPtr]::Zero) {
        $hwnd = $candidate
        break
    }
    Start-Sleep -Milliseconds 250
}
if ($hwnd -eq [IntPtr]::Zero) {
    $process.Kill($true)
    throw "窗口未出现：$resolved"
}

Start-Sleep -Seconds 3
if ($StartMinimized) {
    $report = [ordered]@{
        started  = (Get-Date -Format 'yyyy-MM-dd HH:mm:ss zzz')
        pid      = $process.Id
        hwnd     = $hwnd.ToInt64()
        minimized = [Win32]::IsIconic($hwnd)
        visible   = [Win32]::IsWindowVisible($hwnd)
        modules   = @()
        diagnostics = @()
    }
    $log = Get-ChildItem -LiteralPath $diag -Filter 'startup-*.log' -File -ErrorAction SilentlyContinue | Select-Object -First 1
    if ($log) { $report.diagnostics = @(Get-Content -LiteralPath $log.FullName | Where-Object { $_ -match 'Studio\.' }) }
    $report | ConvertTo-Json -Depth 6 | Set-Content -LiteralPath (Join-Path $OutDir 'report-minimized.json') -Encoding utf8
    $process.CloseMainWindow() | Out-Null
    if (-not $process.WaitForExit(4000)) { $process.Kill($true) }
    $report | ConvertTo-Json -Depth 6
    return
}
$screen = [System.Windows.Forms.Screen]::PrimaryScreen.Bounds
$scale = [Win32]::GetDpiForWindow($hwnd) / 96.0
$width = [Math]::Min([int](1180 * $scale), $screen.Width - [int](80 * $scale))
$height = [Math]::Min([int](800 * $scale), $screen.Height - [int](120 * $scale))
[Win32]::SetWindowPos($hwnd, [Win32]::Top, 40, 40, $width, $height, [Win32]::NoActivate) | Out-Null
Start-Sleep -Seconds 2

$rect = New-Object Win32+RECT
[Win32]::GetWindowRect($hwnd, [ref]$rect) | Out-Null
$left = [Math]::Max(0, $rect.Left); $top = [Math]::Max(0, $rect.Top)
$right = [Math]::Min($screen.Right, $rect.Right); $bottom = [Math]::Min($screen.Bottom, $rect.Bottom)
$bmp = New-Object System.Drawing.Bitmap(($right - $left), ($bottom - $top))
$graphics = [System.Drawing.Graphics]::FromImage($bmp)
$graphics.CopyFromScreen($left, $top, 0, 0, $bmp.Size)
$graphics.Dispose()
$shot = Join-Path $OutDir 'window.png'
$bmp.Save($shot, [System.Drawing.Imaging.ImageFormat]::Png)
$bmp.Dispose()

$modules = @()
foreach ($name in 'coreclr.dll', 'hostfxr.dll', 'hostpolicy.dll', 'Microsoft.UI.Xaml.dll', 'Microsoft.WindowsAppRuntime.dll') {
    $module = $process.Modules | Where-Object { $_.ModuleName -ieq $name } | Select-Object -First 1
    $modules += [ordered]@{ name = $name; path = if ($module) { $module.FileName } else { $null } }
}
$foreign = @($process.Modules | Where-Object {
    $_.FileName -match '\\WindowsApps\\|\\dotnet\\shared\\|\\Program Files\\WindowsAppRuntime'
} | ForEach-Object { [ordered]@{ name = $_.ModuleName; path = $_.FileName } })

$report = [ordered]@{
    started      = (Get-Date -Format 'yyyy-MM-dd HH:mm:ss zzz')
    pid          = $process.Id
    hwnd         = $hwnd.ToInt64()
    dpi          = [Win32]::GetDpiForWindow($hwnd)
    windowRect   = @($rect.Left, $rect.Top, $rect.Right, $rect.Bottom)
    captureRect  = @($left, $top, $right, $bottom)
    screenshot   = $shot
    modules      = $modules
    foreignRuntimeModules = $foreign
    diagnostics  = @()
}
$log = Get-ChildItem -LiteralPath $diag -Filter 'startup-*.log' -File -ErrorAction SilentlyContinue | Select-Object -First 1
if ($log) {
    $report.diagnostics = @(Get-Content -LiteralPath $log.FullName | Where-Object { $_ -match 'Studio\.' })
    $report.diagnosticsFile = $log.FullName
}
$report | ConvertTo-Json -Depth 6 | Set-Content -LiteralPath (Join-Path $OutDir 'report.json') -Encoding utf8

if (-not $KeepRunning) {
    $process.CloseMainWindow() | Out-Null
    if (-not $process.WaitForExit(8000)) { $process.Kill($true) }
}

[pscustomobject]@{
    shot = $shot
    report = (Join-Path $OutDir 'report.json')
    markers = ($report.diagnostics -join ' | ')
    modules = (($modules | ForEach-Object { "$($_.name)=$($_.path)" }) -join ' ; ')
} | Format-List
