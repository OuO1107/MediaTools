[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)][string]$AppDir,
    [Parameter(Mandatory = $true)][string]$OutDir,
    [int]$WaitSeconds = 25,
    [switch]$NoPin
)

$ErrorActionPreference = 'Stop'
$OutDir = [System.IO.Path]::GetFullPath($OutDir)
New-Item -ItemType Directory -Force -Path $OutDir | Out-Null
$steps = Join-Path $OutDir 'steps.log'
function Step([string]$message) {
    Add-Content -LiteralPath $steps -Value ('{0} {1}' -f (Get-Date -Format 'O'), $message) -Encoding utf8
}
Step 'start'
Add-Type -AssemblyName System.Drawing
Add-Type -AssemblyName System.Windows.Forms
$source = @'
using System;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Text;

public static class StudioCapture
{
    [StructLayout(LayoutKind.Sequential)] public struct RECT { public int Left, Top, Right, Bottom; }
    public delegate bool EnumProc(IntPtr h, IntPtr p);
    [DllImport("user32.dll")] public static extern bool EnumWindows(EnumProc cb, IntPtr p);
    [DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern int GetWindowText(IntPtr h, StringBuilder text, int max);
    [DllImport("user32.dll")] public static extern bool IsWindowVisible(IntPtr h);
    [DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr h, out RECT r);
    [DllImport("user32.dll")] public static extern bool GetClientRect(IntPtr h, out RECT r);
    [DllImport("user32.dll")] public static extern bool SetWindowPos(IntPtr h, IntPtr after, int x, int y, int cx, int cy, uint flags);
    [DllImport("user32.dll")] public static extern bool PrintWindow(IntPtr h, IntPtr hdc, uint flags);
    [DllImport("user32.dll")] public static extern bool SetProcessDpiAwarenessContext(IntPtr value);
    [DllImport("user32.dll")] public static extern uint GetDpiForWindow(IntPtr h);

    public static IntPtr FindWindow(uint pid, string title)
    {
        IntPtr found = IntPtr.Zero;
        EnumWindows((h, p) =>
        {
            uint owner;
            GetWindowThreadProcessId(h, out owner);
            if (owner != pid || !IsWindowVisible(h)) return true;
            var text = new StringBuilder(256);
            GetWindowText(h, text, text.Capacity);
            if (text.ToString() == title) { found = h; return false; }
            return true;
        }, IntPtr.Zero);
        return found;
    }

    public static IntPtr FindMainWindow(uint pid)
    {
        IntPtr best = IntPtr.Zero;
        long bestArea = 0;
        EnumWindows((h, p) =>
        {
            uint owner;
            GetWindowThreadProcessId(h, out owner);
            if (owner != pid || !IsWindowVisible(h)) return true;
            RECT r;
            if (!GetWindowRect(h, out r)) return true;
            long area = (long)(r.Right - r.Left) * (r.Bottom - r.Top);
            if (area > bestArea) { bestArea = area; best = h; }
            return true;
        }, IntPtr.Zero);
        return best;
    }

    public static int[] GetWindowBounds(IntPtr hwnd)
    {
        RECT r;
        GetWindowRect(hwnd, out r);
        return new[] { r.Left, r.Top, r.Right, r.Bottom };
    }

    public static int[] GetClientSize(IntPtr hwnd)
    {
        RECT r;
        GetClientRect(hwnd, out r);
        return new[] { r.Right - r.Left, r.Bottom - r.Top };
    }

}
'@
Add-Type -TypeDefinition $source -ReferencedAssemblies 'System.Drawing'
Step 'type-ok'

[StudioCapture]::SetProcessDpiAwarenessContext([IntPtr](-4)) | Out-Null
$AppDir = [System.IO.Path]::GetFullPath($AppDir)
$diag = Join-Path $OutDir 'diagnostics'
New-Item -ItemType Directory -Force -Path $diag | Out-Null

Get-Process MediaTools.WinUI -ErrorAction SilentlyContinue | Stop-Process -Force
Start-Sleep -Milliseconds 500

$exe = Join-Path $AppDir 'MediaTools.WinUI.exe'
if (-not (Test-Path -LiteralPath $exe)) { throw "missing $exe" }
$start = New-Object System.Diagnostics.ProcessStartInfo
$start.FileName = $exe
$start.WorkingDirectory = $AppDir
$start.UseShellExecute = $false
$start.EnvironmentVariables['MEDIATOOLS_DIAGNOSTICS_DIRECTORY'] = $diag
$process = [System.Diagnostics.Process]::Start($start)

$deadline = (Get-Date).AddSeconds($WaitSeconds)
$hwnd = [IntPtr]::Zero
while ((Get-Date) -lt $deadline -and -not $process.HasExited) {
    $hwnd = [StudioCapture]::FindMainWindow([uint32]$process.Id)
    if ($hwnd -ne [IntPtr]::Zero) { break }
    Start-Sleep -Milliseconds 250
}
if ($hwnd -eq [IntPtr]::Zero) {
    $process.Kill()
    throw "window not found: $exe"
}
Step "window-found $($hwnd.ToInt64())"

# Pin to a known position inside the 1024x768 screen unless testing the app's own default size.
if (-not $NoPin) {
    [StudioCapture]::SetWindowPos($hwnd, [IntPtr]::Zero, 40, 40, 900, 650, 0x0010) | Out-Null
}
Start-Sleep -Seconds 8

$bounds = [StudioCapture]::GetWindowBounds($hwnd)
$clientSize = [StudioCapture]::GetClientSize($hwnd)
$rectLeft = [int]$bounds[0]
$rectTop = [int]$bounds[1]
$rectRight = [int]$bounds[2]
$rectBottom = [int]$bounds[3]
$width = [Math]::Max(1, $rectRight - $rectLeft)
$height = [Math]::Max(1, $rectBottom - $rectTop)

# PrintWindow (PW_RENDERFULLCONTENT=2)
$print = New-Object System.Drawing.Bitmap($width, $height, [System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
$printPath = Join-Path $OutDir 'window-printwindow.png'
$printOk = $false
$g = [System.Drawing.Graphics]::FromImage($print)
try {
    $hdc = $g.GetHdc()
    $printOk = [StudioCapture]::PrintWindow($hwnd, $hdc, 2)
    $g.ReleaseHdc($hdc)
} finally { $g.Dispose() }
$print.Save($printPath, [System.Drawing.Imaging.ImageFormat]::Png)
Step 'print-saved'

# Screen capture (GDI)
$screen = New-Object System.Drawing.Bitmap($width, $height, [System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
$screenPath = Join-Path $OutDir 'window-screen.png'
$g = [System.Drawing.Graphics]::FromImage($screen)
try { $g.CopyFromScreen($rectLeft, $rectTop, 0, 0, $screen.Size) } finally { $g.Dispose() }
$screen.Save($screenPath, [System.Drawing.Imaging.ImageFormat]::Png)
Step 'screen-saved'
$print.Dispose(); $screen.Dispose()
Step 'bitmaps-disposed'

$dpi = [StudioCapture]::GetDpiForWindow($hwnd)
Step "dpi $dpi"

$markers = @()
$log = Get-ChildItem -LiteralPath $diag -Filter 'startup-*.log' -File -ErrorAction SilentlyContinue | Select-Object -First 1
if ($log) { $markers = @(Get-Content -LiteralPath $log.FullName | Where-Object { $_ -match 'Studio\.' }) }
Step "markers $($markers.Count)"

$result = Join-Path $OutDir 'result.txt'
"started=$(Get-Date -Format 'yyyy-MM-dd HH:mm:ss zzz')" | Set-Content -LiteralPath $result -Encoding utf8
"appDir=$AppDir" | Add-Content -LiteralPath $result -Encoding utf8
"pid=$($process.Id)" | Add-Content -LiteralPath $result -Encoding utf8
"hwnd=$($hwnd.ToInt64())" | Add-Content -LiteralPath $result -Encoding utf8
"dpi=$dpi" | Add-Content -LiteralPath $result -Encoding utf8
"windowRect=$rectLeft,$rectTop,$rectRight,$rectBottom" | Add-Content -LiteralPath $result -Encoding utf8
"clientSize=$($clientSize[0]),$($clientSize[1])" | Add-Content -LiteralPath $result -Encoding utf8
"printWindowOk=$printOk" | Add-Content -LiteralPath $result -Encoding utf8
"printWindow=$printPath" | Add-Content -LiteralPath $result -Encoding utf8
"screen=$screenPath" | Add-Content -LiteralPath $result -Encoding utf8
$markers | Add-Content -LiteralPath $result -Encoding utf8
if ($log) { "diagnosticsFile=$($log.FullName)" | Add-Content -LiteralPath $result -Encoding utf8 }
Step 'result-written'
"done $(Get-Date -Format 'O') pid=$($process.Id) printOk=$printOk" |
    Set-Content -LiteralPath (Join-Path $OutDir 'done.txt') -Encoding utf8
Step 'done-written'

$process.CloseMainWindow() | Out-Null
Step 'close-sent'
if (-not $process.WaitForExit(6000)) { $process.Kill() }
Step 'closed'
