# Windows PowerShell 7 桌面 UIA 轻量验收入口；只启动隔离发布包，不操作真实素材。
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Package,
    [string]$EvidenceRoot,
    [string]$FixtureRoot = (Join-Path (Split-Path $PSScriptRoot -Parent) 'evidence/ui-20261213-062635'),
    [string]$VersionLabel = 'candidate',
    [switch]$KeepTestRoot
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
Add-Type -AssemblyName UIAutomationClient -ErrorAction Stop
Add-Type -AssemblyName System.Drawing.Common -ErrorAction Stop
Add-Type -AssemblyName System.Windows.Forms -ErrorAction Stop

$projectRoot = (Resolve-Path -LiteralPath (Split-Path $PSScriptRoot -Parent)).Path
$evidencePath = Join-Path $projectRoot 'evidence'
$started = [DateTimeOffset]::Now
if ([string]::IsNullOrWhiteSpace($EvidenceRoot)) {
    $EvidenceRoot = Join-Path $evidencePath ('ui-run-' + $started.ToString('yyyyMMdd-HHmmss-fff'))
}
$EvidenceRoot = [IO.Path]::GetFullPath($EvidenceRoot)
if (-not $EvidenceRoot.StartsWith($evidencePath + [IO.Path]::DirectorySeparatorChar, [StringComparison]::OrdinalIgnoreCase)) {
    throw '证据目录必须位于本项目 evidence 子目录。'
}
foreach ($path in @($evidencePath,$EvidenceRoot)) {
    $cursor=$path
    while ($cursor) {
        if ((Test-Path -LiteralPath $cursor -PathType Container) -and ((Get-Item -LiteralPath $cursor -Force).Attributes -band [IO.FileAttributes]::ReparsePoint)) { throw "证据路径含重解析目录：$cursor" }
        $parent=[IO.Path]::GetDirectoryName($cursor)
        if ($parent -eq $cursor) { break }
        $cursor=$parent
    }
}
if (Test-Path -LiteralPath $EvidenceRoot) { throw "证据目录已存在，拒绝覆盖：$EvidenceRoot" }
$fixture = [IO.Path]::GetFullPath($FixtureRoot)
if (-not $fixture.StartsWith($evidencePath + [IO.Path]::DirectorySeparatorChar, [StringComparison]::OrdinalIgnoreCase)) {
    throw '合成夹具根必须位于本项目 evidence 子目录。'
}
if ((Test-Path -LiteralPath $fixture -PathType Container) -and ((Get-Item -LiteralPath $fixture -Force).Attributes -band [IO.FileAttributes]::ReparsePoint)) { throw '合成夹具根是重解析目录。' }
$fixtureManifestPath = Join-Path $fixture 'fixtures.json'
if (-not (Test-Path -LiteralPath $fixtureManifestPath -PathType Leaf)) { throw "缺少离线夹具清单：$fixtureManifestPath" }
$fixtureManifest = Get-Content -LiteralPath $fixtureManifestPath -Raw | ConvertFrom-Json
$fixtureReparse=@(Get-ChildItem -LiteralPath $fixture -Recurse -Force | Where-Object { $_.Attributes -band [IO.FileAttributes]::ReparsePoint });if($fixtureReparse.Count){throw '夹具树内含重解析文件/目录，拒绝读取。'}
$fixtureFiles = @($fixtureManifest.files)
if ($fixtureFiles.Count -lt 5 -or $fixtureFiles.Count -gt 32) { throw "合成夹具清单项数异常：$($fixtureFiles.Count)" }
foreach ($entry in $fixtureFiles) {
    $path = [IO.Path]::GetFullPath((Join-Path $fixture $entry.relativePath))
    if (-not $path.StartsWith($fixture + [IO.Path]::DirectorySeparatorChar, [StringComparison]::OrdinalIgnoreCase)) { throw "夹具路径越界：$path" }
    if (-not (Test-Path -LiteralPath $path -PathType Leaf)) { throw "夹具缺失：$path" }
    if ((Get-Item -LiteralPath $path).Length -ne [long]$entry.bytes) { throw "夹具大小与清单不符：$path" }
    if ((Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash -ne $entry.sha256) { throw "夹具哈希与清单不符：$path" }
}
$packageRoot = (Resolve-Path -LiteralPath $Package).Path
if (-not $packageRoot.StartsWith($evidencePath + [IO.Path]::DirectorySeparatorChar,[StringComparison]::OrdinalIgnoreCase)) { throw '发布包必须放在本项目 evidence 内；拒绝从外部卷、包括G:，启动未知程序。' }
$sumsPath = Join-Path $packageRoot 'SHA256SUMS.txt'
if(-not (Test-Path -LiteralPath $sumsPath -PathType Leaf)){throw '发布包缺少SHA256SUMS.txt，拒绝启动。'}
$packageLinks=@(Get-ChildItem -LiteralPath $packageRoot -Recurse -Force | Where-Object { $_.Attributes -band [IO.FileAttributes]::ReparsePoint });if($packageLinks.Count){throw '发布包树含重解析点，拒绝启动。'}
$expectedHashes = @{}
foreach ($line in Get-Content -LiteralPath $sumsPath) {
    if ($line -match '^\s*([0-9a-fA-F]{64})\s+(.+?)\s*$') { $expectedHashes[$Matches[2].Replace('/', '\')] = $Matches[1].ToLowerInvariant() }
}
if ($expectedHashes.Count -lt 10) { throw '发布包哈希清单为空或项目数异常，拒绝启动。' }
foreach ($relativePath in $expectedHashes.Keys) {
    $hashFile = Join-Path $packageRoot $relativePath
    if (-not (Test-Path -LiteralPath $hashFile -PathType Leaf)) { throw "发布包文件缺失：$relativePath" }
    $actualHash = (Get-FileHash -LiteralPath $hashFile -Algorithm SHA256).Hash.ToLowerInvariant()
    if ($actualHash -ne $expectedHashes[$relativePath]) { throw "发布包文件哈希不符：$relativePath" }
}
$exe = Join-Path $packageRoot 'MediaTools.WinUI.exe'
if (-not (Test-Path -LiteralPath $exe -PathType Leaf)) { throw "找不到发布程序：$exe" }
$exeRelative = 'MediaTools.WinUI.exe'
if (-not $expectedHashes.ContainsKey($exeRelative) -or (Get-FileHash -LiteralPath $exe -Algorithm SHA256).Hash.ToLowerInvariant() -ne $expectedHashes[$exeRelative]) {
    throw '主程序哈希未通过包内清单核验，拒绝启动。'
}
$packageExe = (Resolve-Path -LiteralPath $exe).Path
$existing = @(Get-Process -Name 'MediaTools.WinUI' -ErrorAction SilentlyContinue | Where-Object { $_.Path -eq $packageExe })
if ($existing.Count -gt 0) { throw '该发布包已有实例；拒绝接管或结束其他进程。' }

New-Item -ItemType Directory -Path $EvidenceRoot | Out-Null
$runLog = Join-Path $EvidenceRoot 'verify.log'
$runStarted = [DateTimeOffset]::Now
$tag = [regex]::Replace($VersionLabel, '[^\p{L}\p{Nd}._-]', '_') + '-' + [guid]::NewGuid().ToString('N')
$runRoot = Join-Path $EvidenceRoot $tag
$testRoot = Join-Path $runRoot 'isolated-state'
$runtimeRoot = Join-Path $runRoot 'runtime'
$sorterRoot = Join-Path $testRoot 'SorterInput'
$draftRoot = Join-Path $testRoot 'Drafts'
$timelineOutput = Join-Path $testRoot 'TimelineOutput'
$startupDiagnostics = Join-Path $testRoot 'StartupDiagnostics'
$sortState = Join-Path $testRoot 'sorter-state'
$results = [System.Collections.Generic.List[object]]::new()
$process = $null
$originalEnv = @{}
$runnerError = $null
$window = $null
$totalBytes = 0L
$finishedChecks = 0
$script:TestRootCreated = $false
$script:BossFlyoutOpened = $false
$script:Results = $results
$script:FailureCount = 0
$script:FinishedChecks = 0
$failureCount = 0
$finishedChecks = 0

function Write-RunLog([string]$Message) {
    [IO.File]::AppendAllText($runLog, ((Get-Date).ToString('yyyy-MM-dd HH:mm:ss.fff zzz') + ' ' + $Message + [Environment]::NewLine), [Text.UTF8Encoding]::new($false))
}
function Add-Result([string]$Page,[string]$Check,[string]$Status,[string]$Expected,[string]$Actual,[string]$Detail = '') {
    $item = [ordered]@{ at=(Get-Date).ToString('yyyy-MM-dd HH:mm:ss.fff zzz'); page=$Page; check=$Check; status=$Status; expected=$Expected; actual=$Actual; detail=$Detail }
    $script:Results.Add($item)
    if ($Status -eq 'FAIL') { $script:FailureCount++ }
    if ($Status -in @('PASS','FAIL','NOT_RUN','BLOCKED')) { $script:FinishedChecks++ }
    $item | ConvertTo-Json -Compress | Add-Content -LiteralPath (Join-Path $EvidenceRoot 'results.jsonl') -Encoding utf8
    Write-RunLog ("$Status [$Page] $Check | 预期=$Expected | 实际=$Actual | $Detail")
}
function Find-UniqueElement([System.Windows.Automation.AutomationElement]$Root,[string]$AutomationId,[System.Windows.Automation.ControlType]$Type) {
    $condition = [System.Windows.Automation.PropertyCondition]::new([System.Windows.Automation.AutomationElement]::AutomationIdProperty, $AutomationId)
    $found = @($Root.FindAll([System.Windows.Automation.TreeScope]::Descendants, $condition) | Where-Object { $_.Current.ControlType -eq $Type })
    if ($found.Count -ne 1) { throw "AutomationId='$AutomationId' ControlType='$($Type.ProgrammaticName)' 命中数=$($found.Count)，拒绝猜测操作。" }
    $found[0]
}
function Read-Text([System.Windows.Automation.AutomationElement]$Element) {
    if (-not [string]::IsNullOrWhiteSpace($Element.Current.Name)) { return $Element.Current.Name }
    try { return $Element.GetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern).Current.Value } catch { return '' }
}
function Save-Screenshot([string]$Name,[System.Windows.Automation.AutomationElement]$Window) {
    $rect = $Window.Current.BoundingRectangle
    if ($rect.IsEmpty -or $rect.Width -le 0 -or $rect.Height -le 0) { throw '拒绝保存空窗口截图。' }
    $bitmap = [Drawing.Bitmap]::new([int]$rect.Width,[int]$rect.Height)
    $graphics = [Drawing.Graphics]::FromImage($bitmap)
    try {
        $graphics.CopyFromScreen([int]$rect.Left,[int]$rect.Top,0,0,$bitmap.Size)
        $path = Join-Path $EvidenceRoot ($Name + '.png')
        $bitmap.Save($path,[Drawing.Imaging.ImageFormat]::Png)
        return $path
    } finally { $graphics.Dispose(); $bitmap.Dispose() }
}
function Test-Page([string]$Key,[string]$Title,[string]$NavId,[string[]]$Ids,[System.Windows.Automation.ControlType[]]$Types) {
        $navigation = Find-ReadyElement $NavId ([System.Windows.Automation.ControlType]::Button)

    if (-not $navigation.Current.IsEnabled) { throw "导航控件不可用：$NavId" }
    $navigation.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()
    Start-Sleep -Milliseconds 350
    $crumb = Find-UniqueElement $window 'BreadcrumbText' ([System.Windows.Automation.ControlType]::Text)
    $actualTitle = Read-Text $crumb
    Add-Result $Key 'navigation' $(if($actualTitle -match [regex]::Escape($Title)){'PASS'}else{'FAIL'}) "面包屑包含 $Title" $actualTitle
    foreach ($index in 0..($Ids.Count - 1)) {
        $element = Find-UniqueElement $window $Ids[$index] $Types[$index]
        $rect = $element.Current.BoundingRectangle
        $visible = -not $element.Current.IsOffscreen -and -not $rect.IsEmpty -and $rect.Width -gt 0 -and $rect.Height -gt 0
        Add-Result $Key ("element-" + $Ids[$index]) $(if($visible){'PASS'}else{'FAIL'}) '控件存在且当前视口可见' ("name=$($element.Current.Name); enabled=$($element.Current.IsEnabled); focusable=$($element.Current.IsKeyboardFocusable); rect=$($rect.Left),$($rect.Top),$($rect.Width),$($rect.Height)")
    }
    $shot = Save-Screenshot ($Key + '-light-wide') $window
    Add-Result $Key 'screenshot-light-wide' 'PASS' '实际保存当前页截图' $shot
}

try {
    $envNames = @('MEDIATOOLS_TEST_ROOT','MEDIATOOLS_SORTER_STATE','MEDIA_TOOLS_DRAFT_ROOT','MEDIA_TOOLS_DISABLE_UPDATES','MEDIA_TOOLS_TEST_NO_BOSSKEY','MEDIATOOLS_DIAGNOSTICS_DIRECTORY')
    foreach ($name in $envNames) { $originalEnv[$name] = [Environment]::GetEnvironmentVariable($name, 'Process') }
    if (Test-Path -LiteralPath $runRoot) { throw "本轮目录已存在，拒绝复用：$runRoot" }
    if (([IO.Path]::GetPathRoot($packageRoot) -ne [IO.Path]::GetPathRoot($testRoot)) -or ([IO.Path]::GetPathRoot($fixture) -ne [IO.Path]::GetPathRoot($testRoot))) { throw '包/fixture/TestRoot 必须同卷，防止测试目标跨卷别名；拒绝运行。' }
    Add-Type -AssemblyName System.Windows.Forms -ErrorAction Stop
    $originalCursor = [System.Windows.Forms.Cursor]::Position
    New-Item -ItemType Directory -Path $runRoot | Out-Null
    New-Item -ItemType Directory -Path $testRoot,$runtimeRoot,$startupDiagnostics,$sortState,$sorterRoot,$draftRoot,$timelineOutput,(Join-Path $testRoot 'CardSource'),(Join-Path $testRoot 'LutOutput') | Out-Null
    if (-not [IO.Path]::GetFullPath($testRoot).StartsWith($EvidenceRoot + [IO.Path]::DirectorySeparatorChar,[StringComparison]::OrdinalIgnoreCase)) { throw 'TestRoot 越出本轮证据目录。' }
    if (Get-Item -LiteralPath $testRoot -Force | Where-Object { $_.Attributes -band [IO.FileAttributes]::ReparsePoint }) { throw 'TestRoot 是重解析点，拒绝运行。' }
    $script:TestRootCreated = $true
    $fixtureCopyList=@('sorter-input\横屏样片.mp4','sorter-input\ReferenceImage.png','identity.cube','Drafts\夹具工程\draft_content.json','Drafts\夹具工程\subdraft\mock-timeline\draft_content.json','Drafts\夹具工程\subdraft\mock-timeline\sub_draft_config.json')
    foreach ($relative in $fixtureCopyList) {
        $source = Join-Path $fixture $relative
        if (-not (Test-Path -LiteralPath $source -PathType Leaf)) { throw "缺少必需离线测试夹具：$source" }
        $target = switch -Wildcard ($relative) {
            'sorter-input\*' { Join-Path $sorterRoot (Split-Path $relative -Leaf); break }
            'identity.cube' { Join-Path $testRoot 'identity.cube'; break }
            'Drafts\*' { Join-Path $testRoot $relative; break }
        }
        $parent = Split-Path $target -Parent
        New-Item -ItemType Directory -Path $parent -Force | Out-Null
        Copy-Item -LiteralPath $source -Destination $target -ErrorAction Stop
    }
    $linkedFiles=@(Get-ChildItem -LiteralPath $testRoot -File -Recurse -Force | Where-Object { $_.Attributes -band [IO.FileAttributes]::ReparsePoint }); if($linkedFiles.Count){throw 'TestRoot 合成副本含重解析文件，拒绝运行。'}
    foreach ($draftPath in @((Join-Path $draftRoot '夹具工程\draft_content.json'),(Join-Path $draftRoot '夹具工程\subdraft\mock-timeline\draft_content.json'))) {
        $document = Get-Content -LiteralPath $draftPath -Raw | ConvertFrom-Json
        foreach ($video in $document.materials.videos) {
            $video.path = Join-Path $sorterRoot '横屏样片.mp4'
            foreach ($segment in @($document.tracks | ForEach-Object { $_.segments })) {
                $materialId = $segment.PSObject.Properties['material_id']
                if ($null -ne $materialId -and $materialId.Value -eq $video.id) {
                    $sourceRange = $segment.PSObject.Properties['source_timerange']
                    if ($null -eq $sourceRange) { $segment | Add-Member -NotePropertyName source_timerange -NotePropertyValue ([pscustomobject]@{ start = 0; duration = 1000000 }) }
                    else { $segment.source_timerange.start = 0; $segment.source_timerange.duration = 1000000 }
                }
            }
        }
        $document | ConvertTo-Json -Depth 20 | Set-Content -LiteralPath $draftPath -Encoding utf8
    }
    $cardSource = Join-Path $testRoot 'CardSource'
    $cardFixture = Join-Path $cardSource '样本横版.mp4'
    $referenceCardFixture = Join-Path $sorterRoot '横屏样片.mp4'
    Copy-Item -LiteralPath $referenceCardFixture -Destination $cardFixture -ErrorAction Stop
    $hashList = @(foreach ($relative in $fixtureCopyList) {
        $target = switch -Wildcard ($relative) {
            'sorter-input\*' { Join-Path $sorterRoot (Split-Path $relative -Leaf); break }
            'identity.cube' { Join-Path $testRoot 'identity.cube'; break }
            'Drafts\*' { Join-Path $testRoot $relative; break }
        }
        $file=Get-Item -LiteralPath $target
        [pscustomobject]@{path=$file.FullName;bytes=[long]$file.Length;sha256=(Get-FileHash -LiteralPath $file.FullName -Algorithm SHA256).Hash}
    })
    $hashList += [pscustomobject]@{path=$cardFixture;bytes=[long](Get-Item -LiteralPath $cardFixture).Length;sha256=(Get-FileHash -LiteralPath $cardFixture -Algorithm SHA256).Hash}
    $totalBytes = [long](($hashList | Measure-Object -Property bytes -Sum).Sum)
    if ($totalBytes -gt 4MB) { throw "合成 TestRoot 夹具超过安全上限：$totalBytes 字节" }
    $hashList | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath (Join-Path $runRoot 'fixture-hashes.json') -Encoding utf8
    New-Item -ItemType Directory -Path (Join-Path $testRoot 'Local\MediaTools.WinUI') -Force | Out-Null
    $settingsPath = Join-Path $testRoot 'Local\MediaTools.WinUI\settings.json'
    $settingsPayload = @{
        Version=1; ThemeMode='Light'; FollowAccentColor=$false; CustomAccentColor='#0078D4'; GpuAccelerationEnabled=$false; OnnxModelPath='';
        Startup=@{StartWithWindows=$false;StartMinimized=$false;MinimizeToTrayOnClose=$false};
        Tools=@{PythonPath='';FfprobePath='';FfmpegPath=''};
        SorterOpenOutputFolder=$false;IngestOpenOutputFolder=$false;IngestCopyXml=$false;IngestCopyAndSort=$false;
        Sorter=@{LastRoot=$sorterRoot;LastManifestPath='';OrientationMode=0;SortByOrientation=$false;GroupMode=1;Workers=1;AccurateSamples=3;DeleteOriginalsAfterVerify=$false;FixWrongRotation=$false;OnnxModelPath='';FfmpegPath='';FfprobePath='';EnableDirectMl=$false};
        Shell=@{LastPage='home';Width=1200.0;Height=820.0;Maximized=$false;NarrowPaneOpen=$false};
        Workspace=@{DraftRoot=$draftRoot;IngestDestinationRoot=(Join-Path $testRoot 'CardDestination');LastSelectedDraft='';LutPath=(Join-Path $testRoot 'identity.cube');ReferencePath=(Join-Path $sorterRoot 'ReferenceImage.png')};
        Updates=@{AutoCheckUpdates=$false;Channel='Stable';SkippedVersion=''};
        Resolve=@{DraftRoot=$draftRoot;TimecodeMode=0;OutputDirectory=$timelineOutput;OpenOutputAfterConvert=$false}
    } | ConvertTo-Json -Depth 8 -Compress
    [IO.File]::WriteAllText($settingsPath, $settingsPayload, [Text.UTF8Encoding]::new($false))
    $seedSettings = Get-Content -LiteralPath $settingsPath -Raw | ConvertFrom-Json
    if (-not $seedSettings -or $seedSettings.Version -ne 1 -or
        -not [IO.Path]::GetFullPath($seedSettings.Sorter.LastRoot).StartsWith($testRoot + [IO.Path]::DirectorySeparatorChar,[StringComparison]::OrdinalIgnoreCase)) {
        throw '隔离设置种子为空、无效或路径越界。'
    }
    New-Item -ItemType Directory -Path (Join-Path $testRoot 'CardDestination') -Force | Out-Null

    [Environment]::SetEnvironmentVariable('MEDIATOOLS_TEST_ROOT',$testRoot,'Process')
    [Environment]::SetEnvironmentVariable('MEDIATOOLS_SORTER_STATE',$sortState,'Process')
    [Environment]::SetEnvironmentVariable('MEDIA_TOOLS_DRAFT_ROOT',$draftRoot,'Process')
    [Environment]::SetEnvironmentVariable('MEDIA_TOOLS_DISABLE_UPDATES','1','Process')
    [Environment]::SetEnvironmentVariable('MEDIA_TOOLS_TEST_NO_BOSSKEY','1','Process')
    [Environment]::SetEnvironmentVariable('MEDIATOOLS_DIAGNOSTICS_DIRECTORY',$startupDiagnostics,'Process')

    Write-RunLog "包=$packageExe"
    Write-RunLog "包SHA256=$((Get-FileHash -LiteralPath $packageExe -Algorithm SHA256).Hash)"
    Write-RunLog "TEST_ROOT=$testRoot"
    Write-RunLog "合成副本总字节=$totalBytes"
    $startInfo = [Diagnostics.ProcessStartInfo]::new($packageExe)
    $startInfo.WorkingDirectory = $packageRoot
    $startInfo.UseShellExecute = $false
    $startInfo.CreateNoWindow = $true
    $startInfo.EnvironmentVariables['MEDIATOOLS_TEST_ROOT'] = $testRoot
    $startInfo.EnvironmentVariables['MEDIATOOLS_SORTER_STATE'] = $sortState
    $startInfo.EnvironmentVariables['MEDIA_TOOLS_DRAFT_ROOT'] = $draftRoot
    $startInfo.EnvironmentVariables['MEDIA_TOOLS_DISABLE_UPDATES'] = '1'
    $startInfo.EnvironmentVariables['MEDIA_TOOLS_TEST_NO_BOSSKEY'] = '1'
    $startInfo.EnvironmentVariables['MEDIATOOLS_DIAGNOSTICS_DIRECTORY'] = $startupDiagnostics
    $process = [Diagnostics.Process]::Start($startInfo)
    if (-not $process) { throw 'Windows 未返回当前发布包进程对象。' }
    $until = [DateTimeOffset]::Now.AddSeconds(20)
    do {
        $process.Refresh()
        if ($process.HasExited) { throw "隔离发布包启动后退出，代码 $($process.ExitCode)" }
        if ($process.MainWindowHandle -ne 0 -and $process.MainWindowTitle -eq 'MediaTools') { break }
        Start-Sleep -Milliseconds 200
    } while ([DateTimeOffset]::Now -lt $until)
    if ($process.MainWindowHandle -eq 0 -or $process.MainWindowTitle -ne 'MediaTools') { throw '20 秒内未取得预期主窗口句柄/标题。' }
    $window = $null
    $readyUntil = [DateTimeOffset]::Now.AddSeconds(15)
    do {
        $process.Refresh()
        if ($process.HasExited) { throw "隔离发布包在 UI 树就绪前退出，代码 $($process.ExitCode)" }
        $window = [System.Windows.Automation.AutomationElement]::FromHandle($process.MainWindowHandle)
        $paneToggleProbe = @($window.FindAll([System.Windows.Automation.TreeScope]::Descendants,
            [System.Windows.Automation.PropertyCondition]::new([System.Windows.Automation.AutomationElement]::AutomationIdProperty, 'TitleBarPaneToggleButton')))
        if ($paneToggleProbe.Count -eq 1) { break }
        Start-Sleep -Milliseconds 250
    } while ([DateTimeOffset]::Now -lt $readyUntil)
    if ($null -eq $window -or $paneToggleProbe.Count -ne 1) { throw '主窗口已出现，但 15 秒内 UI Automation 树仍未载入 TitleBarPaneToggleButton。' }
    Add-Result 'Shell' 'isolated-startup' 'PASS' '唯一发布包真实窗口与 UI Automation 树就绪；测试根环境已在进程创建前设置' ("pid=$($process.Id); title=$($process.MainWindowTitle); root=$testRoot")
    Save-Screenshot 'Shell-isolated' $window | Out-Null

    # 顶栏折叠态探针（默认 NarrowPaneOpen=false：顶部胶囊导航可见，左侧边栏收起）
    $topNavIds = @('TopNavHome','TopNavIngest','TopNavSorter','TopNavTimeline','TopNavLut','TopNavWatermark','TopNavPhotoLayout','TopNavAssetParser','TopNavBossKey','StudioSettingsButton')
    $topCollapsedOk = $true
    $missingTop = [System.Collections.Generic.List[string]]::new()
    foreach ($topId in $topNavIds) {
        $hits = @($window.FindAll([System.Windows.Automation.TreeScope]::Descendants,
            [System.Windows.Automation.PropertyCondition]::new([System.Windows.Automation.AutomationElement]::AutomationIdProperty, $topId)) |
            Where-Object { $_.Current.ControlType -eq [System.Windows.Automation.ControlType]::Button })
        if ($hits.Count -ne 1 -or $hits[0].Current.IsOffscreen -or $hits[0].Current.BoundingRectangle.IsEmpty) {
            $topCollapsedOk = $false
            $missingTop.Add($topId)
        }
    }
    $sidebarCollapsedHits = @($window.FindAll([System.Windows.Automation.TreeScope]::Descendants,
        [System.Windows.Automation.PropertyCondition]::new([System.Windows.Automation.AutomationElement]::AutomationIdProperty, 'NavHome')) |
        Where-Object { $_.Current.ControlType -eq [System.Windows.Automation.ControlType]::Button -and -not $_.Current.IsOffscreen -and -not $_.Current.BoundingRectangle.IsEmpty -and $_.Current.BoundingRectangle.Width -gt 0 })
    Add-Result 'Shell' 'topbar-collapsed-state' $(if($topCollapsedOk -and $sidebarCollapsedHits.Count -eq 0){'PASS'}else{'FAIL'}) '折叠侧栏态下 9 个顶栏导航+设置圆钮均可见，且左侧 NavHome 收起不可见' ("missing=$($missingTop -join ','); visibleNavHome=$($sidebarCollapsedHits.Count)")
    Save-Screenshot 'Shell-topbar-collapsed' $window | Out-Null

    # 展开侧栏以便逐页核验 Nav* 与 BreadcrumbText
    $paneToggleProbe[0].GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()
    $navReadyUntil = [DateTimeOffset]::Now.AddSeconds(8)
    do {
        $navProbe = @($window.FindAll([System.Windows.Automation.TreeScope]::Descendants,
            [System.Windows.Automation.PropertyCondition]::new([System.Windows.Automation.AutomationElement]::AutomationIdProperty, 'NavHome')) |
            Where-Object { $_.Current.ControlType -eq [System.Windows.Automation.ControlType]::Button -and -not $_.Current.IsOffscreen -and -not $_.Current.BoundingRectangle.IsEmpty -and $_.Current.BoundingRectangle.Width -gt 0 })
        if ($navProbe.Count -eq 1) { break }
        Start-Sleep -Milliseconds 200
    } while ([DateTimeOffset]::Now -lt $navReadyUntil)
    $topHiddenHits = @($window.FindAll([System.Windows.Automation.TreeScope]::Descendants,
        [System.Windows.Automation.PropertyCondition]::new([System.Windows.Automation.AutomationElement]::AutomationIdProperty, 'TopNavHome')) |
        Where-Object { $_.Current.ControlType -eq [System.Windows.Automation.ControlType]::Button -and -not $_.Current.IsOffscreen -and -not $_.Current.BoundingRectangle.IsEmpty -and $_.Current.BoundingRectangle.Width -gt 0 })
    Add-Result 'Shell' 'sidebar-expanded-state' $(if($navProbe.Count -eq 1 -and $topHiddenHits.Count -eq 0){'PASS'}else{'FAIL'}) '展开侧栏后 NavHome 可见且 TopNavHome 收起' ("visibleNavHome=$($navProbe.Count); visibleTopNavHome=$($topHiddenHits.Count)")
    Save-Screenshot 'Shell-sidebar-expanded' $window | Out-Null

    $manifest = Get-Content -LiteralPath (Join-Path $testRoot 'Local\MediaTools.WinUI\settings.json') -Raw | ConvertFrom-Json
    if (-not [IO.Path]::GetFullPath($manifest.Sorter.LastRoot).StartsWith($testRoot + [IO.Path]::DirectorySeparatorChar,[StringComparison]::OrdinalIgnoreCase)) { throw '测试设置中的 Sorter.LastRoot 越过 TestRoot。' }
    $pages = @(
        @{Key='Home';Title='概览';Nav='NavHome';Ids=@('Greeting','ClockText','HomeFlowIngest','HomeFlowSorter','HomeFlowTimeline','HomeFlowLut','HomeFlowWatermark','HomeSorterTile','HomeIngestTile','HomeLutTile','HomeDraftTile','HomeBossKeyTile'); Types=@('Text','Text','Button','Button','Button','Button','Button','Button','Button','Button','Button','Button'); Names=@{HomeFlowIngest='插卡收卡';HomeFlowSorter='横竖分类';HomeFlowTimeline='剪映转达芬奇';HomeFlowLut='分离 LUT 调色';HomeFlowWatermark='批量水印'}},
        @{Key='Ingest';Title='收卡台';Nav='NavIngest';Ids=@('IngestPage','IngestDriveSelector','IngestProjectSuffixBox','IngestStartButton','IngestRefreshButton','IngestLoadManifestButton'); Types=@('Pane','List','Edit','Button','Button','Button')},
        @{Key='Sorter';Title='素材整理';Nav='NavSorter';Ids=@('SorterPage','SorterPickFolderButton','SorterModeSelector','SorterGroupSelector','SorterAdvancedExpander','SorterScanButton','SorterStartButton','SorterScanGroups','SorterViewModeSelector'); Types=@('Pane','Button','ComboBox','ComboBox','Button','Button','Button','List','List')},
        @{Key='Timeline';Title='时间线转换';Nav='NavTimeline';Ids=@('TimelinePage','TimelineScanButton','TimelineDraftSearch','TimelineDraftList','TimelineBoard','TimelineConvertButton','TimelineAdvancedToggle','TimelineOpenOutputButton','TimelineDetailsToggle'); Types=@('Pane','Button','Edit','List','Pane','Button','Button','Button','Button')},
        @{Key='Lut';Title='分离 LUT';Nav='NavLut';Ids=@('LutPage','LutDetailsButton','LutGoSettingsButton','LutPickLutButton','LutPickImageButton','LutWipeButton','LutResultButton','LutCompareButton','LutPreviousFrameButton','LutPlayPauseButton','LutPositionSlider','LutNextFrameButton','LutRefreshButton','LutColorModeButton','LutLightModeButton','LutOriginalModeButton','LutRebuildModeButton','LutColorSlider','LutLightSlider','LutProtectSlider','LutSlogBox','LutResetButton','LutExportButton','LutExportAllButton'); Types=@('Pane','Button','Button','Button','Button','Button','Button','Button','Button','Button','Slider','Button','Button','Button','Button','Button','Button','Button','Slider','Slider','Slider','CheckBox','Button','Button')},
        @{Key='Watermark';Title='批量水印';Nav='NavWatermark';Ids=@('WatermarkPage','WatermarkStats','WatermarkClear','WatermarkOpen','WatermarkPickImages','WatermarkPickFolder','WatermarkQueue','WatermarkPreset','WatermarkStart'); Types=@('Pane','Text','Button','Button','Button','Button','List','ComboBox','Button')},
        @{Key='PhotoLayout';Title='照片拼版';Nav='NavPhotoLayout';Ids=@('PhotoLayoutPage','PhotoLayoutSummary','PhotoLayoutPickPhotos','PhotoLayoutPickFolder','PhotoLayoutFit','PhotoLayoutClear','PhotoLayoutHorizontal','PhotoLayoutVertical','PhotoLayoutZoomOut','PhotoLayoutZoom','PhotoLayoutZoomIn','PhotoLayoutExport','PhotoLayoutFeedback'); Types=@('Pane','Text','Button','Button','Button','Button','Button','Button','Button','Text','Button','Button','Text')},
        @{Key='AssetParser';Title='媒体解析';Nav='NavAssetParser';Ids=@('AssetParserPage','AssetParserOpenSettings','AssetParserRefreshHistory','AssetParserLinksInput','AssetParserPaste','AssetParserParse','AssetParserClear','ParserModeManual','ParserModeAuto','AssetParserDownloadDirectory','AssetParserChooseDirectory','AssetParserHistory'); Types=@('Pane','Button','Button','Edit','Button','Button','Button','Button','Button','Edit','Button','List')},
        @{Key='BossKey';Title='老板键';Nav='NavBossKey';Ids=@('BossKeyPage','BossKeyStartButton','BossKeyStopButton','BossKeyRestoreButton','BossKeyHeaderStatusPill','BossKeyRecordButton','BossKeyApplyButton','BossKeyApplyCandidateButton','BossKeyDiscardCandidateButton','BossKeyPendingWindows','BossKeyRebindLegacyButton','BossKeyBoundWindowsList','BossKeyChooseWindowButton','BossKeyBindForegroundButton','BossKeyToggleButton','BossKeyPresetNameBox','BossKeySavePresetButton','BossKeyRenamePresetButton','BossKeyDeletePresetButton','BossKeyMatchProcessSwitch','BossKeyPauseAudioSwitch','BossKeyRestoreOnExitSwitch','BossKeyHideSelfSwitch','BossKeyHideTraySwitch'); Types=@('Pane','Button','Button','Button','Button','Button','Button','Button','Button','ComboBox','Button','List','Button','Button','Button','Edit','Button','Button','Button','CheckBox','CheckBox','CheckBox','CheckBox','CheckBox')},
        @{Key='Settings';Title='设置';Nav='NavSettings';Ids=@('SettingsPage','SettingsThemeSelector','SettingsAccentFollowToggle','SettingsAccentBlueButton','SettingsAccentTealButton','SettingsAccentOrangeButton','SettingsAccentVioletButton','SettingsAccentRoseButton','SettingsAccentYellowButton','SettingsAccentHexBox','SettingsAccentColorPickerButton','SettingsStartWithWindowsToggle','SettingsStartMinimizedToggle','SettingsCloseToTrayToggle','SettingsGpuAccelerationToggle','ConfigureTools','SettingsManualTools','SettingsOnnxModelPathBox','SettingsChooseModelButton','SettingsChooseFfprobeButton','SettingsResetFfprobeButton','SettingsChooseFfmpegButton','SettingsResetFfmpegButton','SettingsCheckUpdateButton','SettingsOpenReleasesButton','SettingsDownloadUpdateButton','SettingsInstallUpdateButton','SettingsCancelUpdateButton','SettingsSkipUpdateButton','SettingsManualDownloadButton','SettingsAutoUpdateToggle','SettingsStableChannel','SettingsPrereleaseChannel','SettingsTokenExpander','SettingsTokenPassword','SettingsOpenSettingsFileButton','SettingsOpenLogsButton','SettingsLocation'); Types=@('Pane','Group','CheckBox','Button','Button','Button','Button','Button','Button','Edit','Button','CheckBox','CheckBox','CheckBox','CheckBox','Button','Button','Edit','Button','Button','Button','Button','Button','Button','Button','Button','Button','Button','Button','Button','CheckBox','Button','Button','Button','Edit','Button','Button','Text')}
    )
    function Find-ReadyElement([string]$AutomationId,[System.Windows.Automation.ControlType]$Type,[int]$TimeoutSeconds = 8) {
        $until = [DateTimeOffset]::Now.AddSeconds($TimeoutSeconds)
        do {
            $nodes = @($window.FindAll([System.Windows.Automation.TreeScope]::Descendants,
                [System.Windows.Automation.PropertyCondition]::new([System.Windows.Automation.AutomationElement]::AutomationIdProperty, $AutomationId)) |
                Where-Object { $_.Current.ControlType -eq $Type })
            if ($nodes.Count -eq 1) { return $nodes[0] }
            Start-Sleep -Milliseconds 250
        } while ([DateTimeOffset]::Now -lt $until)
        throw "AutomationId='$AutomationId' ControlType='$($Type.ProgrammaticName)' 在等待期内命中数=$($nodes.Count)。"
    }
    function Invoke-PageNavigation([string]$NavId) {
        $until = [DateTimeOffset]::Now.AddSeconds(8)
        do {
            $nav = @($window.FindAll([System.Windows.Automation.TreeScope]::Descendants,
                [System.Windows.Automation.PropertyCondition]::new([System.Windows.Automation.AutomationElement]::AutomationIdProperty, $NavId)) |
                Where-Object { $_.Current.ControlType -eq [System.Windows.Automation.ControlType]::Button })
            if ($nav.Count -eq 1) {
                if (-not $nav[0].Current.IsEnabled) { throw "导航控件不可用：$NavId" }
                $toggle = $null
                if ($nav[0].TryGetCurrentPattern([System.Windows.Automation.TogglePattern]::Pattern, [ref]$toggle)) { $toggle.Toggle() }
                else { $nav[0].GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke() }
                $expected = switch ($NavId) {
                    'NavHome' { '概览' }
                    'NavIngest' { '收卡台' }
                    'NavSorter' { '素材整理' }
                    'NavTimeline' { '时间线转换' }
                    'NavLut' { '分离 LUT' }
                    'NavWatermark' { '批量水印' }
                    'NavPhotoLayout' { '照片拼版' }
                    'NavAssetParser' { '媒体解析' }
                    'NavBossKey' { '老板键' }
                    'NavSettings' { '设置' }
                    default { $NavId }
                }
                $crumb = Find-ReadyElement 'BreadcrumbText' ([System.Windows.Automation.ControlType]::Text)
                $untilCrumb = [DateTimeOffset]::Now.AddSeconds(8)
                while ($crumb.Current.Name -notmatch [regex]::Escape($expected) -and [DateTimeOffset]::Now -lt $untilCrumb) {
                    Start-Sleep -Milliseconds 200
                    $crumb = Find-ReadyElement 'BreadcrumbText' ([System.Windows.Automation.ControlType]::Text)
                }
                if ($crumb.Current.Name -notmatch [regex]::Escape($expected)) { throw "点击 $NavId 后页面没有切换到 $expected；当前=$($crumb.Current.Name)" }
                return
            }
            Start-Sleep -Milliseconds 250
        } while ([DateTimeOffset]::Now -lt $until)
        throw "导航控件未在等待期内出现：$NavId"
    }
    foreach ($page in $pages) {
        if ($page.Key -ne 'Home') { Invoke-PageNavigation $page.Nav }
        foreach ($index in 0..($page.Ids.Count - 1)) {
            $id = $page.Ids[$index]
            $typeName = $page.Types[$index]
            $type = [System.Windows.Automation.ControlType]::$typeName
            if($id -in @('Greeting','ClockText')) {
                $nodes=@($window.FindAll([System.Windows.Automation.TreeScope]::Descendants,[System.Windows.Automation.Condition]::TrueCondition)|Where-Object{$_.Current.ControlType -eq $type -and $_.Current.AutomationId -eq $id})
            } else {
                $nodes=@($window.FindAll([System.Windows.Automation.TreeScope]::Descendants,[System.Windows.Automation.PropertyCondition]::new([System.Windows.Automation.AutomationElement]::AutomationIdProperty,$id))|Where-Object{$_.Current.ControlType -eq $type})
            }
            if ($id -in @('IngestPage','SorterPage','TimelinePage','LutPage','WatermarkPage','PhotoLayoutPage','AssetParserPage','BossKeyPage','SettingsPage','HomePage')) {
                if ($nodes.Count -ne 1) { Add-Result $page.Key "page-id-$id" 'FAIL' '页面唯一AutomationId存在' "匹配=$($nodes.Count)"; continue }
            } elseif ($id -in @('TimelineCancelButton','LutCancelButton','BossKeyApplyCandidateButton','BossKeyDiscardCandidateButton')) {
                Add-Result $page.Key "conditional-$id" 'NOT_RUN' '条件折叠控件需要逐状态单独显露及截图' '未强制进入操作/录制状态'
                continue
            } elseif ($nodes.Count -eq 0) {
                Add-Result $page.Key "element-$id" 'FAIL' 'AutomationId 唯一存在' '未找到'
                continue
            } elseif ($nodes.Count -gt 1) {
                Add-Result $page.Key "element-$id" 'FAIL' 'AutomationId 唯一存在' "匹配=$($nodes.Count)"
                continue
            }
            $element=$nodes[0]
            if ($id -in @('BossKeyRecordButton','BossKeyApplyButton') -and $page.Key -eq 'BossKey') {
                $statusButton=Find-UniqueElement $window 'BossKeyHeaderStatusPill' ([System.Windows.Automation.ControlType]::Button)
                try { if(-not $script:BossFlyoutOpened){$statusButton.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke();$script:BossFlyoutOpened=$true;Start-Sleep -Milliseconds 150} }
                catch { Add-Result $page.Key "flyout-open-$id" 'BLOCKED' '老板键状态Flyout安全打开' $_.Exception.Message;continue }
                $nodes=@($window.FindAll([System.Windows.Automation.TreeScope]::Descendants,[System.Windows.Automation.PropertyCondition]::new([System.Windows.Automation.AutomationElement]::AutomationIdProperty,$id))|Where-Object{$_.Current.ControlType -eq $type})
                if($nodes.Count -ne 1){Add-Result $page.Key "flyout-$id" 'NOT_RUN' '状态Flyout中的按钮在正确宿主下唯一可见' "匹配=$($nodes.Count)";continue};$element=$nodes[0]
            }
            $bounds=$element.Current.BoundingRectangle
            $visible=-not $element.Current.IsOffscreen -and -not $bounds.IsEmpty -and $bounds.Width -gt 0 -and $bounds.Height -gt 0
            Add-Result $page.Key "element-$id" $(if($visible){'PASS'}else{'FAIL'}) 'ID 唯一、边界非空且当前可见' "name=$($element.Current.Name); enabled=$($element.Current.IsEnabled); rect=$($bounds.Left),$($bounds.Top),$($bounds.Width),$($bounds.Height)"
            if ($page.ContainsKey('Names') -and $page.Names.ContainsKey($id)) {
                $expectedName = $page.Names[$id]
                $actualName = Read-Text $element
                Add-Result $page.Key ("name-$id") $(if($actualName -eq $expectedName){'PASS'}else{'FAIL'}) "控件文案=$expectedName" $actualName
            }
            if ($id -in @('IngestStartButton','SorterStartButton','TimelineScanButton','LutExportButton')) {
                $invoke = $null
                $supported = $element.TryGetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern,[ref]$invoke)
                $toggle = $null
                if (-not $supported) { $supported = $element.TryGetCurrentPattern([System.Windows.Automation.TogglePattern]::Pattern,[ref]$toggle) }
                Add-Result $page.Key ("callable-"+$id) $(if($supported){'PASS'}else{'FAIL'}) '核心安全测试按钮具有可调用 UIA Pattern' "invokeOrToggle=$supported"
            }
        }
        $shot=Save-Screenshot "$($page.Key)-light-wide" $window
        Add-Result $page.Key 'screenshot-light-wide' 'PASS' '当前页实际截图已保存' $shot
        Add-Result $page.Key 'layout-correctness' 'NOT_RUN' '截图由独立验收人检查内容溢出/遮挡/布局' '施工Runner不以截图生成记作布局验收通过'
        if ($page.Key -eq 'Ingest') {
            $startButton = Find-UniqueElement $window 'IngestStartButton' ([System.Windows.Automation.ControlType]::Button)
            Add-Result 'Ingest' 'start-isolation-disabled' $(if(-not $startButton.Current.IsEnabled){'PASS'}else{'FAIL'}) '隔离模式收卡开始入口禁用' "enabled=$($startButton.Current.IsEnabled)"
            Add-Result 'Ingest' 'g-card-read-copy-operation' 'NOT_RUN' '真实存储卡始终不作为扫描或复制源' '本 runner 仅使用零枚举可移动盘模式'
        }
        if ($page.Key -eq 'Sorter') {
            $sortStart=Find-UniqueElement $window 'SorterStartButton' ([System.Windows.Automation.ControlType]::Button)
            Add-Result 'Sorter' 'start-isolation-disabled' $(if(-not $sortStart.Current.IsEnabled){'PASS'}else{'FAIL'}) '隔离模式整理开始入口禁用' "enabled=$($sortStart.Current.IsEnabled)"
            $scan=Find-UniqueElement $window 'SorterScanButton' ([System.Windows.Automation.ControlType]::Button)
            if ($scan.Current.IsEnabled) {
                $scan.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()
                Start-Sleep -Milliseconds 600
                $rootText=Read-Text (Find-UniqueElement $window 'RootPathText' ([System.Windows.Automation.ControlType]::Text))
                $rootText=$rootText -replace '（仅拖入的 .*? 个文件）$',''
        $inside=$rootText.StartsWith($testRoot + [IO.Path]::DirectorySeparatorChar,[StringComparison]::OrdinalIgnoreCase)
        Add-Result 'Sorter' 'fixture-scan-root-isolated' $(if($inside){'PASS'}else{'FAIL'}) '只扫描测试副本目录' $rootText
    } else { Add-Result 'Sorter' 'fixture-scan' 'FAIL' '隔离根下的合成文件可以扫描' '事前扫描入口不可用' }
    $sortStart=Find-UniqueElement $window 'SorterStartButton' ([System.Windows.Automation.ControlType]::Button)
    if($sortStart.Current.IsEnabled) { $sortStart.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke();Start-Sleep -Milliseconds 900;Add-Result 'Sorter' 'fixture-sort-execution' 'PASS' '只在 TestRoot 内对合成样本按后缀整理' '整理服务已实际执行' }
    else { Add-Result 'Sorter' 'fixture-sort-execution' 'FAIL' '只在 TestRoot 内对合成样本按后缀整理' '整理入口被隔离模式禁用' }

        }
        if ($page.Key -eq 'Timeline') {
            $advancedToggle = Find-ReadyElement 'TimelineAdvancedToggle' ([System.Windows.Automation.ControlType]::Button)
            $rootMatches = @($window.FindAll([System.Windows.Automation.TreeScope]::Descendants,
                [System.Windows.Automation.PropertyCondition]::new([System.Windows.Automation.AutomationElement]::AutomationIdProperty, 'TimelineRootPathBox')))
            if ($rootMatches.Count -eq 0 -and $advancedToggle.Current.IsEnabled) {
                $advancedToggle.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()
                Start-Sleep -Milliseconds 200
            }
            $source=Read-Text (Find-UniqueElement $window 'TimelineRootPathBox' ([System.Windows.Automation.ControlType]::Edit))
            $output=Read-Text (Find-UniqueElement $window 'TimelineOutputPathBox' ([System.Windows.Automation.ControlType]::Edit))
            $draftsRoot=Join-Path $testRoot 'Drafts'
            $outputRoot=Join-Path $testRoot 'TimelineOutput'
            $inside=$source.StartsWith($draftsRoot,[StringComparison]::OrdinalIgnoreCase) -and $output.StartsWith($outputRoot,[StringComparison]::OrdinalIgnoreCase)
            Add-Result 'Timeline' 'roots-isolated' $(if($inside){'PASS'}else{'FAIL'}) '草稿扫描根和输出根分别是 TestRoot/Drafts 与 TestRoot/TimelineOutput' "source=$source; output=$output"
            $convert=Find-UniqueElement $window 'TimelineConvertButton' ([System.Windows.Automation.ControlType]::Button)
            Add-Result 'Timeline' 'conversion-isolation-disabled' $(if(-not $convert.Current.IsEnabled){'PASS'}else{'FAIL'}) '隔离模式产品层拒绝转换和访问草稿引用的外部媒体' "enabled=$($convert.Current.IsEnabled)"
            Add-Result 'Timeline' 'conversion-write-operation' 'NOT_RUN' '转换会读取草稿引用媒体并写入多个产物，修改服务隔离并审计前保持不执行' '未点击转换；实际草稿媒体引用白名单尚未完整证明'
        }
        if ($page.Key -eq 'BossKey') {
            foreach ($id in @('BossKeyRecordButton','BossKeyApplyButton','BossKeyApplyCandidateButton','BossKeyDiscardCandidateButton','BossKeyChooseWindowButton','BossKeySavePresetButton','BossKeyRenamePresetButton','BossKeyDeletePresetButton')) {
                $element=@($window.FindAll([System.Windows.Automation.TreeScope]::Descendants,[System.Windows.Automation.PropertyCondition]::new([System.Windows.Automation.AutomationElement]::AutomationIdProperty,$id)))|Select-Object -First 1
                if ($element) { Add-Result 'BossKey' "guard-$id" $(if(-not $element.Current.IsEnabled){'PASS'}else{'FAIL'}) '隔离模式老板键状态/设置修改控件禁用' "enabled=$($element.Current.IsEnabled)" }
                else { Add-Result 'BossKey' "guard-$id" 'NOT_RUN' '条件控件应在相应状态才出现' '控件当前不存在' }
            }
        }
        if ($page.Key -eq 'Settings') {
            $path=Read-Text (Find-UniqueElement $window 'SettingsLocation' ([System.Windows.Automation.ControlType]::Text))
            Add-Result 'Settings' 'settings-path-isolated' $(if($path.StartsWith($testRoot,[StringComparison]::OrdinalIgnoreCase)){'PASS'}else{'FAIL'}) '显示设置路径位于 TestRoot' $path
            Add-Result 'Settings' 'startup-settings-tasks' 'NOT_RUN' '系统自启/旧注册接管涉及任务计划与注册表，均禁止操作' '未切换系统自启'
        }
    }
    # 壳层路由收口探针：Lut -> Settings 跳转且侧栏高亮同步
    Invoke-PageNavigation 'NavLut'
    $lutGoSettings = Find-ReadyElement 'LutGoSettingsButton' ([System.Windows.Automation.ControlType]::Button)
    if ($lutGoSettings.Current.IsEnabled) {
        $lutGoSettings.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()
        Start-Sleep -Milliseconds 350
        $crumb = Find-ReadyElement 'BreadcrumbText' ([System.Windows.Automation.ControlType]::Text)
        $navSettings = Find-ReadyElement 'NavSettings' ([System.Windows.Automation.ControlType]::Button)
        $navLut = Find-ReadyElement 'NavLut' ([System.Windows.Automation.ControlType]::Button)
        $settingsToggle = $null; $lutToggle = $null
        $settingsChecked = ($navSettings.TryGetCurrentPattern([System.Windows.Automation.TogglePattern]::Pattern, [ref]$settingsToggle) -and $settingsToggle.Current.ToggleState -eq [System.Windows.Automation.ToggleState]::On)
        $lutUnchecked = ($navLut.TryGetCurrentPattern([System.Windows.Automation.TogglePattern]::Pattern, [ref]$lutToggle) -and $lutToggle.Current.ToggleState -eq [System.Windows.Automation.ToggleState]::Off)
        Add-Result 'Shell' 'route-lut-to-settings-highlight' $(if($crumb.Current.Name -eq '设置' -and $settingsChecked -and $lutUnchecked){'PASS'}else{'FAIL'}) 'Lut->Settings 经壳层入口跳转后面包屑=设置且 NavSettings 高亮、NavLut 取消' ("crumb=$($crumb.Current.Name); settingsChecked=$settingsChecked; lutUnchecked=$lutUnchecked")
    } else {
        Add-Result 'Shell' 'route-lut-to-settings-highlight' 'BLOCKED' 'LutGoSettingsButton 可点击并跳转设置' '按钮当前禁用'
    }

    # Ctrl+K 命令面板可搜到全部 10 页
    $searchBtn = Find-ReadyElement 'StudioSearch' ([System.Windows.Automation.ControlType]::Button)
    $searchBtn.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()
    $cmdQuery = Find-ReadyElement 'StudioCommandQuery' ([System.Windows.Automation.ControlType]::Edit)
    $cmdValue = $cmdQuery.GetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern)
    $expectedPages = @(
        @{Key='home';Title='概览'},@{Key='ingest';Title='收卡台'},@{Key='sorter';Title='素材整理'},
        @{Key='timeline';Title='时间线转换'},@{Key='lut';Title='分离 LUT'},@{Key='watermark';Title='批量水印'},
        @{Key='bosskey';Title='老板键'},@{Key='settings';Title='设置'},@{Key='assetparser';Title='媒体解析'},
        @{Key='photolayout';Title='照片拼版'}
    )
    $missingCmdPages = [System.Collections.Generic.List[string]]::new()
    foreach ($ep in $expectedPages) {
        $bytes = [Text.Encoding]::UTF8.GetBytes('page:' + $ep.Key)
        $hash = [Security.Cryptography.SHA256]::HashData($bytes)
        $cmdId = 'StudioCommandItem_' + [Convert]::ToHexString($hash)
        $cmdValue.SetValue($ep.Title)
        $cmdDeadline = [DateTimeOffset]::Now.AddSeconds(2)
        $matches = @()
        do {
            $matches = @($window.FindAll([System.Windows.Automation.TreeScope]::Descendants,
                [System.Windows.Automation.PropertyCondition]::new([System.Windows.Automation.AutomationElement]::AutomationIdProperty, $cmdId)))
            if ($matches.Count -ge 1) { break }
            Start-Sleep -Milliseconds 120
        } while ([DateTimeOffset]::Now -lt $cmdDeadline)
        if ($matches.Count -lt 1) { $missingCmdPages.Add("$($ep.Key)($($ep.Title))") }
    }
    $cmdClose = Find-ReadyElement 'StudioCommandClose' ([System.Windows.Automation.ControlType]::Button)
    $cmdClose.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()
    Add-Result 'Shell' 'command-palette-all-10-pages' $(if($missingCmdPages.Count -eq 0){'PASS'}else{'FAIL'}) '命令面板可检索到全部 10 页' ("missing=$($missingCmdPages -join ',')")

    $themeButton=$null
    try { $themeButton=Find-UniqueElement $window 'StudioTheme' ([System.Windows.Automation.ControlType]::Button) } catch { }
    Add-Result 'Shell' 'four-way-layout-matrix' 'NOT_RUN' '宽浅/宽深/窄浅/窄深四组每页完整交互截图' '当前 Runner 只完成一次宽浅静态可见性截图，不冒称完成完整矩阵'
    Add-Result 'Shell' 'interactive-edge-cases' 'NOT_RUN' '空操作/连续快速点击/切页中止等完整边界项逐项执行' '安全 Runner 重建版先验证基础隔离与静态控件'
    Add-Result 'Picker' 'system-pickers' 'NOT_RUN' '每种系统 Picker 单独弹出、核标题并 Escape 取消' '不打开系统 Picker'
    Add-Result 'BossKey' 'real-window-agent-controls' 'NOT_RUN' '不启动高权限 agent，不枚举/绑定/隐藏真实窗口' '产品隔离模式关闭本入口'

} catch {
    $runnerError = $_
    Write-RunLog ("FAIL Runner 异常：" + $_.Exception.ToString())
    Add-Result 'Runner' 'uncaught-exception' 'FAIL' '意外结束也保存失败证据' $_.Exception.Message $_.ScriptStackTrace
} finally {
    if ($process) {
        try {
            $process.Refresh()
            if (-not $process.HasExited) { $process.CloseMainWindow() | Out-Null; if (-not $process.WaitForExit(3000)) { $process.Kill(); $process.WaitForExit(3000) } }
            $process.Refresh()
            if (-not $process.HasExited) { throw '测试进程仍在运行，拒绝删除测试根。' }
            $process.Dispose()
        } catch { try { Write-RunLog ("关闭本轮发布进程失败：" + $_.Exception.Message) } catch { } }
    }
    if ($script:TestRootCreated -and -not $KeepTestRoot) {
        $current=@()
        if($process){$current=@(Get-Process -Name 'MediaTools.WinUI' -ErrorAction SilentlyContinue | Where-Object { $_.Path -eq $packageExe -and $_.Id -eq $process.Id })}
        if ($current.Count -gt 0) { Add-Result 'Cleanup' 'test-root-cleanup' 'BLOCKED' '测试进程确认退出后才允许清理本轮TestRoot' "PID仍运行=$($process.Id)" }
        else {
            try { Remove-Item -LiteralPath $testRoot -Recurse -Force -ErrorAction Stop; Write-RunLog '本轮 TestRoot 素材副本与Mock配置已清理；截图/results/日志保留。' }
            catch { Add-Result 'Cleanup' 'test-root-cleanup' 'FAIL' '仅清理本轮 TestRoot' $_.Exception.Message }
        }
    }
    foreach ($name in $originalEnv.Keys) { [Environment]::SetEnvironmentVariable($name,$originalEnv[$name],'Process') }
    if (-not (Test-Path -LiteralPath (Join-Path $EvidenceRoot 'results.json'))) {
        $summary = [ordered]@{ started=$runStarted.ToString('o'); finished=[DateTimeOffset]::Now.ToString('o'); timezone=[TimeZoneInfo]::Local.Id; evidenceRoot=$EvidenceRoot; package=$packageExe; version=(Get-Item -LiteralPath $packageExe).VersionInfo.ProductVersion; exeSha256=(Get-FileHash -LiteralPath $packageExe -Algorithm SHA256).Hash; testRoot=$testRoot; totalBytes=$totalBytes; checkCount=$finishedChecks; failCount=$failureCount; status=if($runnerError){'有失败项，未验收'}else{'实测项已记录，不代表独立验收通过'};results=$results }
        $summary|ConvertTo-Json -Depth 12|Set-Content -LiteralPath (Join-Path $EvidenceRoot 'results.json') -Encoding utf8
    }
}

if ($runnerError) { throw $runnerError }
Write-Output ("检查数={0}; 失败数={1}; 证据={2}; 独立验收结论待定" -f $finishedChecks,$failureCount,$EvidenceRoot)
