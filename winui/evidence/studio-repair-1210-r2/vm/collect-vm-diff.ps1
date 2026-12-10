[CmdletBinding()]
param(
    [string]$Out = 'C:\MediaToolsQA\evidence\vm-diff.json'
)

$ErrorActionPreference = 'Continue'
$result = [ordered]@{ collectedAt = (Get-Date -Format 'yyyy-MM-dd HH:mm:ss zzz'); computer = $env:COMPUTERNAME; user = $env:USERNAME }

try {
    $os = Get-CimInstance Win32_OperatingSystem
    $cv = Get-ItemProperty 'HKLM:\SOFTWARE\Microsoft\Windows NT\CurrentVersion'
    $result.os = [ordered]@{
        caption = $os.Caption; version = $os.Version; build = $os.BuildNumber;
        ubr = $cv.UBR; displayVersion = $cv.DisplayVersion; currentBuild = $cv.CurrentBuild;
        architecture = $os.OSArchitecture; installDate = $os.InstallDate
    }
} catch { $result.osError = $_.Exception.Message }

try {
    $cs = Get-CimInstance Win32_ComputerSystem
    $cpu = Get-CimInstance Win32_Processor | Select-Object -First 1
    $result.computer = [ordered]@{
        manufacturer = $cs.Manufacturer; model = $cs.Model;
        memoryGB = [math]::Round($cs.TotalPhysicalMemory / 1GB, 2);
        logicalProcessors = $cs.NumberOfLogicalProcessors; cpu = $cpu.Name
    }
} catch { $result.computerError = $_.Exception.Message }

try {
    $result.video = @(Get-CimInstance Win32_VideoController | Select-Object Name, DriverVersion, Status, CurrentHorizontalResolution, CurrentVerticalResolution, VideoModeDescription)
    $result.monitor = @(Get-CimInstance Win32_DesktopMonitor | Select-Object Name, ScreenWidth, ScreenHeight)
} catch { $result.videoError = $_.Exception.Message }

try {
    $desktop = Get-ItemProperty 'HKCU:\Control Panel\Desktop'
    $personalize = Get-ItemProperty 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize'
    $dwmUser = Get-ItemProperty 'HKCU:\Software\Microsoft\Windows\DWM'
    $result.display = [ordered]@{
        logPixels = $desktop.LogPixels; win8DpiScaling = $desktop.Win8DpiScaling;
        appsUseLightTheme = $personalize.AppsUseLightTheme; systemUsesLightTheme = $personalize.SystemUsesLightTheme;
        enableTransparency = $personalize.EnableTransparency;
        colorPrevalence = $dwmUser.ColorPrevalence; enableWindowColorization = $dwmUser.EnableWindowColorization
    }
} catch { $result.displayError = $_.Exception.Message }

try {
    $dwm = Get-ItemProperty 'HKLM:\SOFTWARE\Microsoft\Windows\Dwm'
    $values = [ordered]@{}
    foreach ($p in $dwm.PSObject.Properties) {
        if ($p.Name -like 'PS*') { continue }
        if ($p.Value -is [byte[]]) { continue }
        $values[$p.Name] = [string]$p.Value
    }
    $result.dwmRegistry = $values
} catch { $result.dwmRegistryError = $_.Exception.Message }

try {
    $result.war = @(Get-AppxPackage | Where-Object { $_.Name -like '*WindowsAppRuntime*' } |
        Select-Object Name, Version, Architecture, PackageFullName)
} catch { $result.warError = $_.Exception.Message }

try {
    $dotnet = 'C:\Program Files\dotnet\dotnet.exe'
    if (Test-Path $dotnet) {
        $result.dotnetRuntimes = @(& $dotnet --list-runtimes)
        $result.windowsDesktopRuntimes = @(Get-ChildItem 'C:\Program Files\dotnet\shared\Microsoft.WindowsDesktop.App' -ErrorAction SilentlyContinue | Select-Object -ExpandProperty Name)
    }
} catch { $result.dotnetError = $_.Exception.Message }

try {
    $uninstall = @()
    foreach ($path in @('HKLM:\Software\Microsoft\Windows\CurrentVersion\Uninstall\*', 'HKLM:\Software\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall\*')) {
        $uninstall += Get-ItemProperty $path -ErrorAction SilentlyContinue | Where-Object { $_.DisplayName -match 'Visual C\+\+' } | Select-Object DisplayName, DisplayVersion
    }
    $result.vcpp = @($uninstall)
} catch { $result.vcppError = $_.Exception.Message }

try {
    $result.hotfix = @(Get-HotFix | Sort-Object InstalledOn -Descending | Select-Object -First 10 HotFixID, InstalledOn)
} catch { $result.hotfixError = $_.Exception.Message }

try {
    $dwm = Get-Process dwm -ErrorAction SilentlyContinue | Select-Object -First 1
    if ($dwm) {
        $mods = @()
        foreach ($name in 'dwmcore.dll', 'dcomp.dll', 'd3d11.dll', 'dxgi.dll') {
            $m = $dwm.Modules | Where-Object { $_.ModuleName -ieq $name } | Select-Object -First 1
            if ($m) { $mods += [ordered]@{ name = $name; path = $m.FileName; version = $m.FileVersionInfo.FileVersion } }
        }
        $result.dwmProcess = [ordered]@{ id = $dwm.Id; sessionId = $dwm.SessionId; modules = $mods }
    }
} catch { $result.dwmProcessError = $_.Exception.Message }

try {
    if (Get-Command Get-MpComputerStatus -ErrorAction SilentlyContinue) {
        $mp = Get-MpComputerStatus
        $result.defender = [ordered]@{
            amServiceEnabled = $mp.AMServiceEnabled; realTimeProtectionEnabled = $mp.RealTimeProtectionEnabled;
            antivirusSignatureVersion = $mp.AntivirusSignatureVersion; quickScanAge = $mp.QuickScanAge
        }
    }
} catch { $result.defenderError = $_.Exception.Message }

try {
    $roots = @((Join-Path $env:LOCALAPPDATA 'MediaTools'), (Join-Path $env:APPDATA 'MediaTools'))
    $files = @()
    foreach ($root in $roots) {
        if (Test-Path $root) {
            $files += Get-ChildItem $root -Recurse -File -ErrorAction SilentlyContinue |
                Select-Object -First 200 FullName, Length, LastWriteTime
        }
    }
    $result.appDataFiles = @($files)
} catch { $result.appDataError = $_.Exception.Message }

$dir = Split-Path -Parent $Out
if ($dir) { New-Item -ItemType Directory -Force -Path $dir | Out-Null }
$result | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath $Out -Encoding UTF8
Get-Item -LiteralPath $Out | Select-Object FullName, Length
