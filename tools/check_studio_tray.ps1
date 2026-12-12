param([Parameter(Mandatory)][string]$Package, [IntPtr]$HiddenWindow = 0)
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot
$directory = (Resolve-Path -LiteralPath $Package).Path
$application = Join-Path $directory 'MediaTools.WinUI.exe'
$targets = @(Get-Process -Name 'MediaTools.WinUI' | Where-Object Path -eq $application)
if ($targets.Count -ne 1) { throw '请先用 smoke_studio.ps1 启动唯一的测试实例。' }
$process = $targets[0]
$handle = if ($HiddenWindow -ne [IntPtr]::Zero) { $HiddenWindow } else { $process.MainWindowHandle }
if ($handle -eq [IntPtr]::Zero) { throw '测试主窗未就绪' }
$output = Join-Path $root ('evidence/tray-ui-' + (Get-Date -Format 'yyyyMMdd-HHmmss'))
New-Item -ItemType Directory -Path $output | Out-Null
Write-Host $output
$normalizedPath = [IO.Path]::GetFullPath($application).ToUpperInvariant()
$identityHash = [Security.Cryptography.SHA256]::HashData([Text.Encoding]::UTF8.GetBytes($normalizedPath))
$identityHash[6] = ($identityHash[6] -band 0x0F) -bor 0x80
$identityHash[8] = ($identityHash[8] -band 0x3F) -bor 0x80
$trayRegistrationId = '{' + [Guid]::new([byte[]]$identityHash[0..15]).ToString().ToUpperInvariant() + '}'
function Write-TrayResult([string]$Message) {
    "$(Get-Date -Format o) PID=$($process.Id) $Message" | Tee-Object -FilePath (Join-Path $output 'tray.log') -Append
}
Write-TrayResult "$application hwnd=$handle"
Write-TrayResult "预期托盘标识 $trayRegistrationId"
Add-Type -AssemblyName UIAutomationClient
$sources = @('tests/StudioTrayDesktop.cs','src/MediaTools.Windows/BossKeyNative.cs','src/MediaTools.Windows/BossKeySession.cs','src/MediaTools.Windows/BossKeyProtocol.cs')
Add-Type -Path ($sources | ForEach-Object { Join-Path $root "winui/$_" })
$desktop = [System.Windows.Automation.AutomationElement]::RootElement
$window = [System.Windows.Automation.AutomationElement]::FromHandle($handle)
if ($window.Current.ProcessId -ne $process.Id -or $window.Current.Name -ne '素材工作台') { throw '测试主窗身份不符' }
function Find-TrayElement($Parent, $Property, [string]$Value, $Depth = 'Descendants') {
    $Parent.FindFirst($Depth, [System.Windows.Automation.PropertyCondition]::new($Property, $Value))
}
$className = [System.Windows.Automation.AutomationElement]::ClassNameProperty
$elementName = [System.Windows.Automation.AutomationElement]::NameProperty
function Assert-StudioState([string]$Step, [bool]$Visible, [bool]$Minimized) {
    for ($attempt = 0; $attempt -lt 40; $attempt++) {
        Start-Sleep -Milliseconds 125
        $process.Refresh()
        if ($process.HasExited) { throw "$Step 进程意外退出" }
        $shown = [StudioTrayDesktop]::IsWindowVisible($handle)
        $small = [StudioTrayDesktop]::IsIconic($handle)
        if ($shown -eq $Visible -and $small -eq $Minimized -and $process.Responding) {
            Write-TrayResult "$Step visible=$shown minimized=$small alive=True responding=True"
            return
        }
    }
    throw "$Step 窗口状态不符 visible=$shown minimized=$small"
}
function Get-StudioTrayIcons {
    Start-Sleep -Milliseconds 300
    $registration = @(Get-ChildItem 'HKCU:\Control Panel\NotifyIconSettings' | ForEach-Object { Get-ItemProperty -LiteralPath $_.PSPath } | Where-Object IconGuid -eq $trayRegistrationId)
    if ($registration.Count -ne 1 -or $registration[0].ExecutablePath -ne $application) { throw '托盘注册路径与测试实例不符' }
    $bar = Find-TrayElement $desktop $className 'Shell_TrayWnd' 'Children'
    $icons = @($bar.FindAll('Descendants', [System.Windows.Automation.PropertyCondition]::new($elementName, '素材工作台')))
    $overflow = Find-TrayElement $desktop $className 'TopLevelWindowForOverflowXamlIsland' 'Children'
    if (!$overflow) {
        $expand = Find-TrayElement $bar $elementName '显示隐藏的图标'
        if ($expand) { $expand.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke() }
        Start-Sleep -Milliseconds 450
        $overflow = Find-TrayElement $desktop $className 'TopLevelWindowForOverflowXamlIsland' 'Children'
    }
    if ($overflow) {
        $icons += @($overflow.FindAll('Descendants', [System.Windows.Automation.PropertyCondition]::new($elementName, '素材工作台')))
    }
    $icons = @($icons | Where-Object {
        $bounds = $_.Current.BoundingRectangle
        $_.Current.ClassName -eq 'SystemTray.NormalButton' -and -not $_.Current.IsOffscreen -and
            [double]::IsFinite($bounds.X) -and [double]::IsFinite($bounds.Y) -and
            [double]::IsFinite($bounds.Width) -and [double]::IsFinite($bounds.Height) -and
            $bounds.Width -gt 0 -and $bounds.Height -gt 0
    })
    if ($icons.Count -eq 0) { throw '通知区里没有素材工作台图标' }
    foreach ($icon in $icons) {
        $image = Find-TrayElement $icon ([System.Windows.Automation.AutomationElement]::ClassNameProperty) 'Image'
        if (!$image -or $image.Current.IsOffscreen) { continue }
        $bounds = $image.Current.BoundingRectangle
        $finiteBounds = [double]::IsFinite($bounds.X) -and [double]::IsFinite($bounds.Y) -and
            [double]::IsFinite($bounds.Width) -and [double]::IsFinite($bounds.Height) -and
            $bounds.Width -gt 0 -and $bounds.Height -gt 0
        if (!$finiteBounds) { continue }
        $icon
    }
}
function Invoke-TrayClick($Element, [string]$Action) {
    $target = if ($Element.Current.ClassName -eq 'SystemTray.NormalButton') {
        Find-TrayElement $Element ([System.Windows.Automation.AutomationElement]::ClassNameProperty) 'Image'
    } else { $Element }
    if (!$target -or $target.Current.IsOffscreen) { throw "未找到可见目标 $Action" }
    $bounds = $target.Current.BoundingRectangle
    $point = [System.Windows.Point]::new([int]($bounds.Left + $bounds.Width / 2), [int]($bounds.Top + $bounds.Height / 2))
    if ($Element.Current.IsOffscreen -or !$Element.Current.IsEnabled -or ![StudioTrayDesktop]::SetCursorPos($point.X, $point.Y)) { throw "目标不可点击 $Action" }
    Start-Sleep -Milliseconds 100
    $hit = [System.Windows.Automation.AutomationElement]::FromPoint($point)
    if ($hit.Current.ClassName -in 'TopLevelWindowForOverflowXamlIsland','Shell_TrayWnd','#32768') {
        $hit = Find-TrayElement $hit $elementName $Element.Current.Name
    }
    $actual = [StudioTrayDesktop+Point]::new()
    if (!$hit -or $hit.Current.ProcessId -ne $Element.Current.ProcessId -or !$hit.Current.BoundingRectangle.Contains($point) -or ![StudioTrayDesktop]::GetCursorPos([ref]$actual) -or $actual.Left -ne $point.X -or $actual.Top -ne $point.Y) { throw "落点不在目标 $Action $point $($Element.Current.ClassName)" }
    Write-TrayResult "$Action $($hit.Current.Name) $($hit.Current.ClassName) ($point)"
    [StudioTrayDesktop]::Click(($Action -eq '右键'), ($Action -eq '双击'))
}
function Invoke-StudioMenu([string]$Name) {
    foreach ($icon in (Get-StudioTrayIcons)) {
        Invoke-TrayClick $icon '右键'
        for ($attempt = 0; $attempt -lt 8; $attempt++) {
            Start-Sleep -Milliseconds 100
            $menu = Find-TrayElement $desktop $className '#32768' 'Children'
            if (!$menu -or $menu.Current.ProcessId -ne $process.Id) { continue }
            $show = Find-TrayElement $menu $elementName '显示主窗口'
            $exit = Find-TrayElement $menu $elementName '退出'
            if ($show -and $show.Current.IsEnabled -and $exit -and $exit.Current.IsEnabled) {
                Write-TrayResult '右键菜单显示主窗口、退出均可用'
                Invoke-TrayClick (Find-TrayElement $menu $elementName $Name) '单击'
                return
            }
        }
    }
    throw '目标进程的菜单项未就绪'
}
function Invoke-StudioTrayRestore {
    foreach ($icon in (Get-StudioTrayIcons)) {
        Invoke-TrayClick $icon '双击'
        for ($attempt = 0; $attempt -lt 24; $attempt++) {
            Start-Sleep -Milliseconds 125
            $process.Refresh()
            $restored = !$process.HasExited -and [StudioTrayDesktop]::IsWindowVisible($handle) -and $process.Responding
            if ($restored -and ![StudioTrayDesktop]::IsIconic($handle)) {
                Write-TrayResult '目标托盘图标双击恢复当前 PID'
                return
            }
        }
    }
    throw '未能通过目标托盘图标恢复当前 PID'
}
$dpi = [StudioTrayDesktop]::SetThreadDpiAwarenessContext(-4)
$cursor = [StudioTrayDesktop+Point]::new()
if (![StudioTrayDesktop]::GetCursorPos([ref]$cursor)) { throw '无法保存光标位置' }
try {
    if ($HiddenWindow -ne [IntPtr]::Zero) {
        $menu = Find-TrayElement $desktop $className '#32768' 'Children'
        if ($menu -and $menu.Current.ProcessId -eq $process.Id) {
            Invoke-TrayClick (Find-TrayElement $menu $elementName '显示主窗口') '单击'
        } else {
            Invoke-StudioTrayRestore
        }
        Assert-StudioState '重测前恢复' $true $false
    }
    $pattern = $window.GetCurrentPattern([System.Windows.Automation.WindowPattern]::Pattern)
    if ([StudioTrayDesktop]::IsIconic($handle)) { $pattern.SetWindowVisualState('Normal') }
    Assert-StudioState '初始' $true $false
    Start-Sleep -Milliseconds 500
    $pattern.SetWindowVisualState('Minimized')
    Assert-StudioState '最小化' $true $true
    Start-Sleep -Milliseconds 450
    Invoke-StudioTrayRestore
    Assert-StudioState '从最小化恢复' $true $false
    Write-TrayResult ([StudioTrayDesktop]::CheckBossKey($handle, $process.Id, (Join-Path $output 'isolated')))
    Assert-StudioState '老板键恢复后' $true $false
    if (!$process.CloseMainWindow()) { throw '发送关闭失败' }
    Assert-StudioState '关闭进托盘' $false $false
    Invoke-StudioMenu '显示主窗口'
    Assert-StudioState '菜单恢复' $true $false
    if (!$process.CloseMainWindow()) { throw '第二次发送关闭失败' }
    Assert-StudioState '再次关闭进托盘' $false $false
    Invoke-StudioTrayRestore
    Assert-StudioState '双击恢复' $true $false
    if (!$process.CloseMainWindow()) { throw '退出前发送关闭失败' }
    Assert-StudioState '退出前已收起' $false $false
    Invoke-StudioMenu '退出'
    if (!$process.WaitForExit(10000) -or (Get-Process -Id $process.Id -ErrorAction SilentlyContinue)) { throw '菜单退出后主进程仍存在' }
    Write-TrayResult '菜单退出后原 PID 已消失'
} catch {
    Write-TrayResult $_.Exception.Message
    throw
} finally {
    [void][StudioTrayDesktop]::SetCursorPos($cursor.Left, $cursor.Top)
    [void][StudioTrayDesktop]::SetThreadDpiAwarenessContext($dpi)
}
