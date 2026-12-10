[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$AppDir,
    [Parameter(Mandatory)][string]$OutDir,
    [ValidateSet('off', 'passive', 'probe')][string]$Mode = 'passive',
    [string]$InitialRect,
    [switch]$KeepRunning
)
$ErrorActionPreference = 'Stop'
$AppDir = [IO.Path]::GetFullPath($AppDir)
$OutDir = [IO.Path]::GetFullPath($OutDir)
$entryLog = $OutDir + '.collect-entry.' + [Guid]::NewGuid().ToString('N') + '.log'
New-Item -ItemType Directory -Path (Split-Path -Parent $OutDir) -Force | Out-Null
function Write-CollectStage([string]$Message) {
    $line = '{0} pid={1} {2}' -f [DateTimeOffset]::Now.ToString('O'), $PID, $Message
    Add-Content -LiteralPath $entryLog -Value $line -Encoding UTF8
    Write-Output $line
}
Write-CollectStage "COLLECT-ENTRY ps=$($PSVersionTable.PSVersion) mode=$Mode out=$OutDir"
try {
if (Test-Path -LiteralPath $OutDir) { throw "证据目录已存在，拒绝覆盖：$OutDir" }
$exe = Join-Path $AppDir 'MediaTools.WinUI.exe'
if (-not (Test-Path -LiteralPath $exe)) { throw "主程序缺失：$exe" }
if (Get-ChildItem -LiteralPath $AppDir -Filter safe-mode.ini -Recurse -File) { throw '包内禁止带 safe-mode.ini' }
if (Get-Process -Name MediaTools.WinUI -ErrorAction SilentlyContinue) { throw '已有 Studio 进程，请先由其所有者退出；脚本不杀既有进程' }
$principal = [Security.Principal.WindowsPrincipal]::new([Security.Principal.WindowsIdentity]::GetCurrent())
if ($principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) { throw '应用取证须用普通用户执行；仅 trace-render.ps1 提权' }
New-Item -ItemType Directory -Path $OutDir | Out-Null
$diag = Join-Path $OutDir 'diagnostics'
New-Item -ItemType Directory -Path $diag | Out-Null
Write-CollectStage 'COLLECT-PREFLIGHT-OK'
Add-Type -AssemblyName System.Drawing
if (-not ('StudioRenderCapture' -as [type])) {
    Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;
public static class StudioRenderCapture
{
    [StructLayout(LayoutKind.Sequential)] public struct Rect { public int Left, Top, Right, Bottom; }
    public delegate bool EnumProc(IntPtr hwnd, IntPtr parameter);
    [DllImport("user32.dll")] public static extern bool EnumWindows(EnumProc callback, IntPtr parameter);
    [DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint processId);
    [DllImport("user32.dll")] public static extern bool IsWindowVisible(IntPtr hwnd);
    [DllImport("user32.dll")] public static extern bool IsIconic(IntPtr hwnd);
    [DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr hwnd, out Rect rect);
    [DllImport("user32.dll")] public static extern bool PrintWindow(IntPtr hwnd, IntPtr dc, uint flags);
    [DllImport("user32.dll")] public static extern bool SetProcessDpiAwarenessContext(IntPtr value);
    [DllImport("user32.dll")] public static extern uint GetDpiForWindow(IntPtr hwnd);
    [DllImport("user32.dll")] public static extern IntPtr GetForegroundWindow();
    [DllImport("dwmapi.dll")] public static extern int DwmGetWindowAttribute(IntPtr hwnd, int attribute, out int value, int size);
    public static IntPtr Find(uint target)
    {
        IntPtr found = IntPtr.Zero;
        long area = 0;
        EnumWindows((hwnd, parameter) => {
            uint owner;
            GetWindowThreadProcessId(hwnd, out owner);
            Rect rect;
            if (owner == target && IsWindowVisible(hwnd) && GetWindowRect(hwnd, out rect)) {
                long candidate = (long)(rect.Right - rect.Left) * (rect.Bottom - rect.Top);
                if (candidate > area) { area = candidate; found = hwnd; }
            }
            return true;
        }, IntPtr.Zero);
        return found;
    }
}
'@
}
[StudioRenderCapture]::SetProcessDpiAwarenessContext([IntPtr](-4)) | Out-Null
Write-CollectStage 'COLLECT-CAPTURE-API-READY'
$manifest = [ordered]@{
    started = [DateTimeOffset]::UtcNow.ToOffset([TimeSpan]::FromHours(8)).ToString('O')
    machine = $env:COMPUTERNAME; mode = $Mode; appDir = $AppDir
    exeSha256 = (Get-FileHash -LiteralPath $exe).Hash
    managedSha256 = (Get-FileHash -LiteralPath (Join-Path $AppDir 'MediaTools.WinUI.dll')).Hash
    qpcStart = [Diagnostics.Stopwatch]::GetTimestamp(); qpcFrequency = [Diagnostics.Stopwatch]::Frequency
    foregroundBefore = [StudioRenderCapture]::GetForegroundWindow().ToInt64()
    captures = @(); errors = @()
}
$process = $null
try {
    Write-CollectStage 'COLLECT-APP-START-BEGIN'
    $start = [Diagnostics.ProcessStartInfo]::new($exe)
    $start.WorkingDirectory = $AppDir
    $start.UseShellExecute = $false
    $start.EnvironmentVariables['MEDIATOOLS_DIAGNOSTICS_DIRECTORY'] = $diag
    $start.EnvironmentVariables['MEDIATOOLS_RENDER_DIAGNOSTICS'] = $Mode
    $start.EnvironmentVariables.Remove('MEDIATOOLS_INITIAL_RECT')
    if ($InitialRect) { $start.EnvironmentVariables['MEDIATOOLS_INITIAL_RECT'] = $InitialRect }
    $process = [Diagnostics.Process]::Start($start)
    $manifest.pid = $process.Id
    Write-CollectStage "COLLECT-APP-START-END appPid=$($process.Id)"
    $deadline = [DateTime]::UtcNow.AddSeconds(25)
    $hwnd = [IntPtr]::Zero
    while ([DateTime]::UtcNow -lt $deadline -and -not $process.HasExited) {
        $hwnd = [StudioRenderCapture]::Find([uint32]$process.Id)
        if ($hwnd -ne [IntPtr]::Zero) { break }
        Start-Sleep -Milliseconds 200
    }
    if ($hwnd -eq [IntPtr]::Zero) { throw '25秒内没有找到本次进程可见主窗口' }
    $manifest.hwnd = '0x{0:X}' -f $hwnd.ToInt64()
    Write-CollectStage "COLLECT-WINDOW-FOUND hwnd=$($manifest.hwnd)"
    $watch = [Diagnostics.Stopwatch]::StartNew()
    foreach ($second in @(4, 8, 18)) {
        while ($watch.Elapsed.TotalSeconds -lt $second -and -not $process.HasExited) { Start-Sleep -Milliseconds 200 }
        if ($process.HasExited) { throw "应用提前退出：$($process.ExitCode)" }
        $rect = [StudioRenderCapture+Rect]::new()
        if (-not [StudioRenderCapture]::GetWindowRect($hwnd, [ref]$rect)) { throw '读取窗口边界失败' }
        $width = $rect.Right - $rect.Left
        $height = $rect.Bottom - $rect.Top
        $cloaked = 0
        $cloakResult = [StudioRenderCapture]::DwmGetWindowAttribute($hwnd, 14, [ref]$cloaked, 4)
        $entry = [ordered]@{
            second = $second; qpc = [Diagnostics.Stopwatch]::GetTimestamp()
            time = [DateTimeOffset]::UtcNow.ToOffset([TimeSpan]::FromHours(8)).ToString('O')
            rect = @($rect.Left, $rect.Top, $rect.Right, $rect.Bottom)
            dpi = [StudioRenderCapture]::GetDpiForWindow($hwnd)
            visible = [StudioRenderCapture]::IsWindowVisible($hwnd); iconic = [StudioRenderCapture]::IsIconic($hwnd)
            cloaked = $cloaked; cloakHresult = '0x{0:X8}' -f $cloakResult
        }
        foreach ($kind in @('printwindow', 'screen')) {
            Write-CollectStage "COLLECT-CAPTURE-BEGIN t=$second kind=$kind"
            $image = [Drawing.Bitmap]::new($width, $height, [Drawing.Imaging.PixelFormat]::Format32bppArgb)
            $graphics = [Drawing.Graphics]::FromImage($image)
            try {
                if ($kind -eq 'printwindow') {
                    $dc = $graphics.GetHdc()
                    try { $entry.printWindowOk = [StudioRenderCapture]::PrintWindow($hwnd, $dc, 2) }
                    finally { $graphics.ReleaseHdc($dc) }
                } else { $graphics.CopyFromScreen($rect.Left, $rect.Top, 0, 0, $image.Size) }
                $file = Join-Path $OutDir "t$second-$kind.png"
                $image.Save($file, [Drawing.Imaging.ImageFormat]::Png)
                $entry[$kind] = @{ path = $file; sha256 = (Get-FileHash -LiteralPath $file).Hash }
                Write-CollectStage "COLLECT-CAPTURE-END t=$second kind=$kind sha256=$($entry[$kind].sha256)"
            } finally { $graphics.Dispose(); $image.Dispose() }
        }
        $manifest.captures += $entry
    }
    try { $manifest.modules = @($process.Modules | Where-Object { $_.ModuleName -match 'Microsoft.UI|dcomp|dwm|dxgi|d3d11|WindowsAppRuntime' } | Select-Object ModuleName, FileName, @{n='version';e={$_.FileVersionInfo.FileVersion}}) }
    catch { $manifest.errors += "模块列表：$($_.Exception.Message)" }
    $manifest.processAlive = -not $process.HasExited
    $manifest.status = 'captured'
} catch {
    $manifest.status = 'failed'
    $manifest.errors += $_.Exception.ToString()
    throw
} finally {
    Write-CollectStage 'COLLECT-CLEANUP-BEGIN'
    $manifest.foregroundAfter = [StudioRenderCapture]::GetForegroundWindow().ToInt64()
    $manifest.finished = [DateTimeOffset]::UtcNow.ToOffset([TimeSpan]::FromHours(8)).ToString('O')
    if ($process -and -not $KeepRunning -and -not $process.HasExited) {
        $process.CloseMainWindow() | Out-Null
        if (-not $process.WaitForExit(2000)) { $process.Kill(); $process.WaitForExit(3000) | Out-Null }
    }
    $manifest | ConvertTo-Json -Depth 10 | Set-Content -LiteralPath (Join-Path $OutDir 'manifest.json') -Encoding utf8
    Write-CollectStage "COLLECT-MANIFEST-WRITTEN status=$($manifest.status)"
}
Write-Output (Join-Path $OutDir 'manifest.json')
Write-CollectStage 'COLLECT-DONE'
} catch {
    Write-CollectStage "COLLECT-ERROR $($_.Exception.ToString())"
    throw
}
