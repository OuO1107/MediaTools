param([string]$EvidenceDirectory = 'winui/evidence/tid-xc-winui-s5-1127')

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $false
$root = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '../..'))
$output = [IO.Path]::GetFullPath((Join-Path $root $EvidenceDirectory))
if (!$output.StartsWith($root + [IO.Path]::DirectorySeparatorChar, [StringComparison]::OrdinalIgnoreCase)) {
    throw '验收证据必须保存在本项目内。'
}
[IO.Directory]::CreateDirectory($output) | Out-Null
$started = [DateTimeOffset]::Now.ToString('yyyy-MM-dd HH:mm:ss zzz')
$steps = [Collections.Generic.List[object]]::new()

function Invoke-RecordedDotnet([string]$Name, [string[]]$Arguments, [int]$Assertions = 0) {
    $log = Join-Path $output ($Name + '-' + (Get-Date -Format 'yyyyMMdd') + '.txt')
    [IO.File]::WriteAllText($log, ('日期：' + [DateTimeOffset]::Now.ToString('yyyy-MM-dd HH:mm:ss zzz') + [Environment]::NewLine))
    & dotnet @Arguments 2>&1 | Tee-Object -FilePath $log -Append | Out-Host
    $exitCode = $LASTEXITCODE
    $text = [IO.File]::ReadAllText($log)
    $count = ([regex]::Matches($text, '(?m)^PASS ')).Count
    $steps.Add([ordered]@{ name = $Name; command = 'dotnet ' + ($Arguments -join ' '); exitCode = $exitCode; assertions = $count; evidence = $log.Substring($root.Length + 1) })
    if ($exitCode -ne 0 -or ($Assertions -gt 0 -and $count -ne $Assertions)) {
        throw "$Name 验收失败，原始输出已留档。"
    }
}

Push-Location $root
try {
    Invoke-RecordedDotnet 'build' @('build', 'winui/MediaTools.WinUI.sln', '--configuration', 'Debug', '-p:Platform=x64', '--verbosity', 'minimal', '-m:1')
    Invoke-RecordedDotnet 'controller' @('run', '--project', 'winui/tests/Stage5BossKeySelfTestRunner/Controller.csproj', '--configuration', 'Debug', '--', (Join-Path $output 'controller-fixtures')) 43
    Invoke-RecordedDotnet 'multi-target' @('run', '--project', 'winui/tests/Stage5BossKeySelfTestRunner/Logic.csproj', '--configuration', 'Debug', '--', (Join-Path $output 'multi-target-fixtures')) 40
    $xamlPath = 'winui/src/MediaTools.WinUI/Pages/BossKeyPage.xaml'
    $pagePath = $xamlPath + '.cs'
    $xaml = [IO.File]::ReadAllText((Join-Path $root $xamlPath))
    $page = [IO.File]::ReadAllText((Join-Path $root $pagePath))
    $desktopPath = 'winui/src/MediaTools.WinUI/Pages/BossKeyPage.Desktop.cs'
    $desktop = [IO.File]::ReadAllText((Join-Path $root $desktopPath))
    [xml]$document = $xaml
    $namespaces = [Xml.XmlNamespaceManager]::new($document.NameTable)
    $namespaces.AddNamespace('x', 'http://schemas.microsoft.com/winfx/2006/xaml')
    $controlColumn = $document.SelectSingleNode('//*[@x:Name="ControlColumn"]', $namespaces)
    $checks = [ordered]@{
        '页面无硬编码颜色' = ($xaml + $page + $desktop -notmatch '#[0-9A-Fa-f]{6,8}|Colors\.(?!Transparent\b)\w+|ColorHelper\.FromArgb')
        '多选列表支持原生勾选与键盘' = ($xaml.Contains('SelectionMode="Multiple"') -and $xaml.Contains('IsMultiSelectCheckBoxEnabled="True"'))
        '已有目标先按身份匹配再回显' = ($page.Contains('BossKeyTargets.Resolve(binding, result.Candidates') -and $page.Contains('WindowPickerList.SelectedItems.Add(binding)'))
        '搜索清空和勾选统计事件已连接' = ($xaml.Contains('OnWindowSearchChanged') -and $xaml.Contains('OnClearWindowSelection') -and $xaml.Contains('OnWindowPickerSelectionChanged'))
        '预设可增删改切并高亮选中' = ($xaml.Contains('OnSavePreset') -and $xaml.Contains('OnRenamePreset') -and $xaml.Contains('OnDeletePreset') -and $xaml.Contains('IsChecked="{Binding IsSelected'))
        '四项隐身保护和进程匹配开关存在' = ($xaml.Contains('PauseAudioSwitch') -and $xaml.Contains('RestoreOnExitSwitch') -and $xaml.Contains('HideSelfSwitch') -and $xaml.Contains('HideTraySwitch') -and $xaml.Contains('MatchProcessSwitch'))
        '键帽14度投影80毫秒6DIP按压' = ($page.Contains('RotationX = 14') -and $page.Contains('FromMilliseconds(80)') -and $page.Contains('pressed ? 6 : 0'))
        '桌面预览186DIP且隐藏缩放位移400毫秒' = ($xaml.Contains('Height="186"') -and $desktop.Contains('new Vector3(.84f, .84f, 1)') -and $desktop.Contains('hidden ? 28 : 0') -and $desktop.Contains('FromMilliseconds(400)'))
        '动效缓存避免看护刷新重复启动' = ($page.Contains('_deskBindings.SequenceEqual(bindings)') -and $page.Contains('_displayedChord == _candidate'))
        '更新前恢复且失败阻止安装接口仍存在' = ([IO.File]::ReadAllText((Join-Path $root 'winui/src/MediaTools.WinUI/StudioUpdateCoordinator.cs')).Contains('restored.HiddenCount != 0'))
        '标准高斯模糊0到6与其余三项同步合成动画' = ($desktop.Contains('new GaussianBlurEffect') -and $desktop.Contains('hidden ? 6 : 0') -and $desktop.Contains('CreateScopedBatch(CompositionBatchTypes.Animation)') -and $desktop.Contains('effect.StartAnimation("Blur.BlurAmount", blur)'))
        '动画采用原型三次贝塞尔曲线' = $desktop.Contains('CreateCubicBezierEasingFunction(new Vector2(.16f, 1), new Vector2(.3f, 1))')
        '缩略图透明留边及换页释放图面' = ($desktop.Contains('const float blurPadding = 18') -and $desktop.Contains('_deskResources[index].Dispose()') -and $page.Contains('Unloaded += (_, _) => { ClearDeskVisuals();'))
        '页头标签标题副标题与生命周期动作' = ($xaml.Contains('Text="05 · BOSS KEY"') -and $xaml.Contains('CharacterSpacing="-30" LineHeight="33"') -and $xaml.Contains('独立提权守护进程，一键隐藏全部已选窗口并静音。') -and $page.Contains('StartButton.Visibility = state.Connected ? Visibility.Collapsed : Visibility.Visible'))
        '右栏仅目标窗口和隐身保护两张卡片' = ($controlColumn.SelectNodes('*[local-name()="Border"]').Count -eq 2 -and $xaml.Contains('退出与隐身保护'))
        '五项开关共用34乘20纯胶囊外观' = (([regex]::Matches($xaml, 'Style="\{StaticResource BossKeyPillSwitchStyle\}"')).Count -eq 5 -and $xaml.Contains('Width="34" Height="20"') -and $xaml.Contains('Width="14" Height="14"'))
        '胶囊保留原生拖动部件与焦点目标' = ($xaml.Contains('x:Name="SwitchThumb"') -and $xaml.Contains('x:Name="SwitchKnob"') -and $xaml.Contains('x:Name="KnobTranslateTransform"') -and $xaml.Contains('Control.IsTemplateFocusTarget="True"'))
        '录制关闭详情层并聚焦页面' = ($page.Contains('DetailsFlyout.Hide();') -and $page.Contains('Focus(FocusState.Programmatic);') -and !$page.Contains('RecordButton.Focus('))
        '目标卡片列表采用原型几何及PID副标题' = ($xaml.Contains('CornerRadius="9" Padding="11,9"') -and $xaml.Contains('Text="{Binding ProcessDetail}"') -and $page.Contains('PID {b.ProcessId}'))
        '多选弹窗50DIP搜索行与内置计数清空完成页脚' = ($xaml.Contains('<RowDefinition Height="50" />') -and $xaml.Contains('Padding="14,10"') -and $xaml.Contains('Content="完成" Click="OnWindowPickerCompleted"') -and $page.Contains('_pickerAccepted = true; WindowPickerDialog.Hide();'))
    }
    foreach ($entry in $checks.GetEnumerator()) { if (!$entry.Value) { throw ('源码检查失败：' + $entry.Key) } }
    $sources = @($xamlPath, $pagePath, $desktopPath, 'winui/src/MediaTools.WinUI/MediaTools.WinUI.csproj', 'winui/src/MediaTools.Windows/BossKeyProtocol.cs', 'winui/src/MediaTools.Windows/BossKeySession.cs', 'winui/src/MediaTools.Windows/BossKeyPreferences.cs', 'winui/src/MediaTools.Windows/BossKeyController.cs', 'winui/src/MediaTools.Windows/BossKeyNative.cs', 'winui/src/MediaTools.BossKeyAgent/BossKeyAgentLoop.cs', 'winui/tests/Stage5BossKeyMultiTargetSelfTest.cs', 'winui/tests/Stage5BossKeySelfTestRunner/Directory.Build.props', 'docs/studio-ui/index.html')
    $hashes = [ordered]@{}
    foreach ($source in $sources) { $hashes[$source] = (Get-FileHash -LiteralPath (Join-Path $root $source) -Algorithm SHA256).Hash }
    $report = [ordered]@{
        started = $started
        finished = [DateTimeOffset]::Now.ToString('yyyy-MM-dd HH:mm:ss zzz')
        branch = (& git branch --show-current)
        result = 'PASS_BUILD_AND_FIXTURES_ONLY'
        steps = $steps.ToArray()
        sourceChecks = $checks
        sourceSha256 = $hashes
        notRun = @('真实WinUI窗口和截图', 'UAC及真实计划任务', 'Win32真实窗口隐藏、静音和恢复', '视觉与HTML原型100%一致性验收')
    }
    $report | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath (Join-Path $output 'result.json') -Encoding utf8
    foreach ($name in @('controller-fixtures', 'multi-target-fixtures')) {
        $target = [IO.Path]::GetFullPath((Join-Path $output $name))
        if (!$target.StartsWith($output + [IO.Path]::DirectorySeparatorChar, [StringComparison]::OrdinalIgnoreCase)) { throw '临时夹具清理路径越界。' }
        if (Test-Path -LiteralPath $target) { Remove-Item -LiteralPath $target -Recurse -Force }
    }
    Write-Output ('通过：构建、43项控制器断言、40项多目标断言和' + $checks.Count + '项源码检查。未启动桌面窗口或提权进程。')
}
finally { Pop-Location }
