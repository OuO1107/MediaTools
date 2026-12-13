# 独立真机验收入口：只启动指定隔离包，只操作该 PID 的真实 UIA 控件。
[CmdletBinding()]
param(
    [ValidateSet('Launch','State','Invoke','Value','Select','Toggle','Expand','Pattern','Click','Press','Resize','Drag','Scroll','Close')][string]$Action = 'State',
    [string]$Id,
    [string]$Text,
    [int]$Width = 1200,
    [int]$Height = 820,
    [string]$Label = 'state',
    [switch]$Screenshot,
    [string]$PatternName = 'Invoke',
    [string]$PatternAction = 'Invoke',
    [string]$ShotName = 'capture',
    [string]$PackagePath = 'evidence\\ui-package-clean-20261213-live1',
    [string]$TestRootPath = 'evidence\\ui-run-20261213-142427-381\\live1-8f7217dea4bf4fecab9a4c161e0dca6a\\isolated-state',
    [string]$SessionFilePath = 'session.json',
    [int]$X = -1,
    [int]$Y = -1,
    [int]$MoveX = -1,
    [int]$MoveY = -1,
    [int]$ScrollAmount = 620,
    [switch]$Activate,
    [switch]$RevertTestSettings,
    [switch]$AllowEmptySettings,
    [string]$PhotoSessionFile
)
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName UIAutomationClient
$project = 'D:\muse\MediaTools-debug'
$package = Join-Path $project $PackagePath
$testRoot = Join-Path $project $TestRootPath
$evidence = Join-Path $project 'evidence\live-acceptance-20261213'
$null = New-Item -ItemType Directory -Path $evidence -Force
$sessionFile = Join-Path $evidence $SessionFilePath
$photoSessionPath = if ($PhotoSessionFile) { Join-Path $evidence $PhotoSessionFile } else { $sessionFile }
$utf8 = [Text.UTF8Encoding]::new($false)
function Log([string]$message) {
    [IO.File]::AppendAllText((Join-Path $evidence 'actions.log'), ((Get-Date).ToString('yyyy-MM-dd HH:mm:ss.fff zzz') + ' ' + $message + [Environment]::NewLine), $utf8)
}
function Find-Element([string]$automationId) {
    $condition = [System.Windows.Automation.PropertyCondition]::new([System.Windows.Automation.AutomationElement]::AutomationIdProperty, $automationId)
    $found = @($script:window.FindAll([System.Windows.Automation.TreeScope]::Descendants, $condition))
    if ($found.Count -ne 1) { throw "控件 $automationId 匹配数=$($found.Count)，拒绝猜测。" }
    return $found[0]
}
try {
    if ($Action -eq 'Launch') {
        $exe = Join-Path $package 'MediaTools.WinUI.exe'
        foreach ($path in @($exe,$testRoot,(Join-Path $testRoot 'Local\MediaTools.WinUI'))) {
            if (-not (Test-Path -LiteralPath $path)) { throw "必需路径缺失：$path" }
        }
        $settingsPath = Join-Path $testRoot 'Local\MediaTools.WinUI\settings.json'
        if (-not (Test-Path -LiteralPath $settingsPath) -and -not $AllowEmptySettings) { throw "缺少隔离settings：$settingsPath" }
        if ((Test-Path -LiteralPath $settingsPath -PathType Leaf) -and ((Get-Item -LiteralPath $settingsPath).Length -eq 0) -and -not $AllowEmptySettings) { throw 'TestRoot settings为空文件，必须显式允许空文件测试。' }
        $existing = @(Get-Process -Name 'MediaTools.WinUI' -ErrorAction SilentlyContinue | Where-Object { $_.Path -eq $exe })
        if ($existing.Count) { throw "此包已有实例 PID=$($existing.Id -join ',')；不接管未知隔离状态的实例。" }
        $environment = [ordered]@{
            MEDIATOOLS_TEST_ROOT = $testRoot
            MEDIATOOLS_SORTER_STATE = Join-Path $testRoot 'sorter-state'
            MEDIA_TOOLS_DRAFT_ROOT = Join-Path $testRoot 'Drafts'
            MEDIA_TOOLS_DISABLE_UPDATES = '1'
            MEDIA_TOOLS_TEST_NO_BOSSKEY = '1'
            MEDIATOOLS_DIAGNOSTICS_DIRECTORY = Join-Path $testRoot 'StartupDiagnostics'
        }
        $start = [Diagnostics.ProcessStartInfo]::new($exe)
        $start.UseShellExecute = $false
        $start.CreateNoWindow = $true
        $start.WorkingDirectory = $package
        foreach ($key in $environment.Keys) { $start.Environment[$key] = $environment[$key] }
        $process = [Diagnostics.Process]::Start($start)
        $session = [ordered]@{ started=(Get-Date).ToString('yyyy-MM-dd HH:mm:ss.fff zzz'); pid=$process.Id; exe=$exe; exeSha256=(Get-FileHash -LiteralPath $exe -Algorithm SHA256).Hash; environment=$environment }
        $settingsPath = Join-Path $testRoot 'Local\MediaTools.WinUI\settings.json'
        $session['settingsPath'] = $settingsPath
        $session['originalSettings'] = [Convert]::ToBase64String([IO.File]::ReadAllBytes($settingsPath))
        [IO.File]::WriteAllText($sessionFile, ($session | ConvertTo-Json -Depth 6), $utf8)
        if ($photoSessionPath -ne $sessionFile) { [IO.File]::WriteAllText($photoSessionPath, ($session | ConvertTo-Json -Depth 6), $utf8) }
        Log "启动隔离程序 PID=$($process.Id); UseShellExecute=false; TestRoot=$testRoot"
        $deadline = [DateTimeOffset]::Now.AddSeconds(45)
        do {
            $process.Refresh()
            if ($process.HasExited) { throw "隔离包退出 code=$($process.ExitCode)" }
            if ($process.MainWindowHandle -ne 0) {
                $script:window = [System.Windows.Automation.AutomationElement]::FromHandle($process.MainWindowHandle)
                $condition = [System.Windows.Automation.PropertyCondition]::new([System.Windows.Automation.AutomationElement]::AutomationIdProperty, 'NavHome')
                $nav = $window.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $condition)
                if ($nav -and $nav.Current.IsEnabled -and -not $nav.Current.IsOffscreen) { break }
            }
            Start-Sleep -Milliseconds 400
        } while ([DateTimeOffset]::Now -lt $deadline)
        if (-not $nav -or -not $nav.Current.IsEnabled) { throw '45 秒内未等到真实 NavHome 就绪。' }
        Log "真实 NavHome 已出现且启用 hwnd=$($process.MainWindowHandle)"
    } else {
        $session = Get-Content -LiteralPath $photoSessionPath -Raw | ConvertFrom-Json
        $process = Get-Process -Id $session.pid -ErrorAction Stop
        if ($process.Path -ne $session.exe) { throw 'PID 与验收包路径不符。' }
        $script:window = [System.Windows.Automation.AutomationElement]::FromHandle($process.MainWindowHandle)
    }
    if ($Action -in @('Invoke','Value','Select','Toggle','Expand','Pattern','Click') -or ($Action -eq 'State' -and $Id)) {
        $element = Find-Element $Id
        if (-not $element.Current.IsEnabled) { throw "控件不可用：$Id" }
        if ($Activate) {
            Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;
public static class LiveWindowActivation {
    [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr h);
}
'@
            [void][LiveWindowActivation]::SetForegroundWindow($process.MainWindowHandle)
            Start-Sleep -Milliseconds 250
        }
        switch ($Action) {
            Invoke {
                $invoke = $null
                if ($element.TryGetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern,[ref]$invoke)) { $invoke.Invoke() }
                else {
                    $toggle = $element.GetCurrentPattern([System.Windows.Automation.TogglePattern]::Pattern)
                    if ($toggle.Current.ToggleState -ne [System.Windows.Automation.ToggleState]::On) { $toggle.Toggle() }
                }
            }
            Press {
                Add-Type -AssemblyName System.Windows.Forms
                if (-not $Activate) { throw '真实键盘输入须先指定 -Activate' }
                $keys = @{ enter='{ENTER}'; space=' '; escape='{ESC}'; left='{LEFT}'; right='{RIGHT}'; 'ctrl+k'='^k' }
                if (-not $keys.ContainsKey($Text.ToLowerInvariant())) { throw "未批准的测试按键：$Text" }
                [Windows.Forms.SendKeys]::SendWait($keys[$Text.ToLowerInvariant()])
                Log "Press key=$Text activate=true"
                Start-Sleep -Milliseconds 500
            }
            Click {
                Add-Type -AssemblyName System.Windows.Forms
                $rect = $element.Current.BoundingRectangle
                if ($rect.IsEmpty -or $rect.Width -le 1 -or $rect.Height -le 1 -or $element.Current.IsOffscreen) { throw "目标控件不可见：$Id" }
                if (-not $Activate) { throw '精确真实坐标点击须先指定 -Activate' }
                Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;
public static class LiveClickInput {
    [DllImport("user32.dll")] public static extern void mouse_event(uint flags, uint dx, uint dy, uint data, UIntPtr extra);
}
'@
                $sx=[int][Math]::Round($rect.Left+$rect.Width/2);$sy=[int][Math]::Round($rect.Top+$rect.Height/2)
                [System.Windows.Forms.Cursor]::Position=[Drawing.Point]::new($sx,$sy)
                [LiveClickInput]::mouse_event(0x0002,0,0,0,[UIntPtr]::Zero)
                [LiveClickInput]::mouse_event(0x0004,0,0,0,[UIntPtr]::Zero)
                Log "Click id=$Id screen=$sx,$sy activate=true"
            }
            Pattern {
                $pattern = switch ($PatternName) {
                    Invoke { $element.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern) }
                    Toggle { $element.GetCurrentPattern([System.Windows.Automation.TogglePattern]::Pattern) }
                    SelectionItem { $element.GetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern) }
                    Radio { $element.GetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern) }
                    default { throw "不支持的显式 Pattern：$PatternName" }
                }
                switch ($PatternAction) {
                    Invoke { $pattern.Invoke() }
                    Toggle { $pattern.Toggle() }
                    Select { $pattern.Select() }
                    default { throw "不支持的 Pattern 操作：$PatternAction" }
                }
            }
            Value { $element.GetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern).SetValue($Text) }
            Select { $element.GetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern).Select() }
            Toggle { $element.GetCurrentPattern([System.Windows.Automation.TogglePattern]::Pattern).Toggle() }
            Expand { $element.GetCurrentPattern([System.Windows.Automation.ExpandCollapsePattern]::Pattern).Expand() }
        }
        Log "$Action id=$Id text=$Text"
        Start-Sleep -Milliseconds 650
    }
    if ($Action -eq 'Scroll') {
        $scroll = Find-Element $Id
        $scrollPattern = $scroll.GetCurrentPattern([System.Windows.Automation.ScrollPattern]::Pattern)
        if ($ScrollAmount -gt 0) { $scrollPattern.Scroll([System.Windows.Automation.ScrollAmount]::NoAmount,[System.Windows.Automation.ScrollAmount]::LargeIncrement) }
        else { $scrollPattern.Scroll([System.Windows.Automation.ScrollAmount]::NoAmount,[System.Windows.Automation.ScrollAmount]::LargeDecrement) }
        Log "Scroll id=$Id amount=$ScrollAmount"
        Start-Sleep -Milliseconds 650
    }
    if ($Action -eq 'Drag') {
        if (@($X,$Y,$MoveX,$MoveY | Where-Object { $_ -lt 0 }).Count -gt 0) { throw 'Drag 需要四个正屏幕坐标。' }
        Add-Type -AssemblyName System.Windows.Forms
        [System.Windows.Forms.Cursor]::Position = [Drawing.Point]::new($X,$Y)
        [System.Windows.Forms.SendKeys]::SendWait('')
        Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;
public static class LiveDragInput {
    [DllImport("user32.dll")] public static extern void mouse_event(uint flags, uint dx, uint dy, uint data, UIntPtr extra);
}
'@
        [LiveClickInput]::mouse_event(0x0002,0,0,0,[UIntPtr]::Zero)
        [System.Windows.Forms.Cursor]::Position = [Drawing.Point]::new($MoveX,$MoveY)
        [LiveClickInput]::mouse_event(0x0004,0,0,0,[UIntPtr]::Zero)
        Log "Drag from=$X,$Y to=$MoveX,$MoveY"
        Start-Sleep -Milliseconds 500
    }
    if ($Action -eq 'Resize') {
        Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;
public static class LiveWindowSize {
    [DllImport("user32.dll")] public static extern bool SetWindowPos(IntPtr h, IntPtr after, int x, int y, int width, int height, uint flags);
}
'@
        if (-not [LiveWindowSize]::SetWindowPos($process.MainWindowHandle,[IntPtr]::Zero,40,40,$Width,$Height,0x0014)) { throw '调整窗口尺寸失败。' }
        Log "Resize width=$Width height=$Height"
        Start-Sleep -Milliseconds 700
    }
    if ($RevertTestSettings) {
        [IO.File]::WriteAllBytes($session.settingsPath,[Convert]::FromBase64String($session.originalSettings))
        Log 'RevertTestSettings: 恢复隔离启动前的 TestRoot 设置备份。'
    }
    if ($Action -eq 'Close') {
        $null = $process.CloseMainWindow()
        Log "发送正常关闭 PID=$($process.Id)"
        return
    }
    $nodes = @($window.FindAll([System.Windows.Automation.TreeScope]::Descendants,[System.Windows.Automation.Condition]::TrueCondition))
    $breadcrumb = @($nodes | Where-Object { $_.Current.AutomationId -eq 'BreadcrumbText' }) | Select-Object -First 1
    Write-Output "breadcrumb=$(if($breadcrumb){$breadcrumb.Current.Name}else{'missing'})"
    $rows = @(foreach ($node in $nodes) {
        $current = $node.Current
        $r = $current.BoundingRectangle
        $value = $null
        try { $value = $node.GetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern).Current.Value } catch {}
        [ordered]@{ id=$current.AutomationId; type=$current.ControlType.ProgrammaticName; name=$current.Name; enabled=$current.IsEnabled; offscreen=$current.IsOffscreen; bounds=@($r.X,$r.Y,$r.Width,$r.Height); value=$value }
    })
    $safeLabel = [regex]::Replace($Label,'[^a-zA-Z0-9._-]','_')
    $path = Join-Path $evidence ((Get-Date).ToString('HHmmss-fff') + '-' + $safeLabel + '-uia.json')
    $snapshot = [ordered]@{ at=(Get-Date).ToString('yyyy-MM-dd HH:mm:ss.fff zzz'); pid=$process.Id; hwnd=$process.MainWindowHandle.ToInt64(); title=$process.MainWindowTitle; window=@($window.Current.BoundingRectangle.X,$window.Current.BoundingRectangle.Y,$window.Current.BoundingRectangle.Width,$window.Current.BoundingRectangle.Height); nodes=$rows }
    [IO.File]::WriteAllText($path,($snapshot | ConvertTo-Json -Depth 8),$utf8)
    Write-Output "pid=$($process.Id) hwnd=$($process.MainWindowHandle) nodes=$($rows.Count) evidence=$path"
    if ($Screenshot) {
            $capturePath = Join-Path $evidence ([regex]::Replace($ShotName,'[^a-zA-Z0-9._-]','_') + '.png')
        $oldEncoding = [Console]::OutputEncoding
        try {
            [Console]::OutputEncoding = $utf8
            $OutputEncoding = $utf8
            $captureArgs = @{ pid=$process.Id; window_id=$process.MainWindowHandle.ToInt64(); session='mt-live-1213'; include_accessibility_tree=$false; screenshot_out_file=$capturePath; max_image_dimension=1800 } | ConvertTo-Json -Compress
            $capture = $captureArgs | & 'D:\muse\cua-driver\cua-driver.cmd' call get_window_state
            [IO.File]::WriteAllText((Join-Path $evidence ($safeLabel + '-capture.json')),($capture -join [Environment]::NewLine),$utf8)
            Write-Output "capture=$capturePath"
        } finally { [Console]::OutputEncoding = $oldEncoding }
    }
    $rows | Where-Object { $_.id -or ($_.type -eq 'ControlType.Text' -and $_.name) } | ForEach-Object { Write-Output "id=[$($_.id)] type=$($_.type) name=[$($_.name)] enabled=$($_.enabled) off=$($_.offscreen) value=[$($_.value)]" }
} catch {
    Log "失败 action=$Action id=$Id error=$($_.Exception.Message)"
    throw
}
