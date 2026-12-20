<#
.SYNOPSIS
    打一个“复制到任何干净 Windows 电脑就能直接跑”的完整自包含目录。

.DESCRIPTION
    与旧流程的区别（也是本脚本存在的理由）：
      1. **缺件必红**：5 个 FFmpeg shared DLL、官方 orientation.onnx、老板键小进程、应用图标
         任一缺失就显式报错并给出补齐办法，绝不静默产出半残包（干净电脑上会表现成
         “准确模式全变待确认”这种极难排查的故障）。
      2. **最小运行库**：ffmpeg-shared 只出 avcodec-62 / avformat-62 / avutil-60 /
         swscale-9 / swresample-6 五个 DLL，剔除 avfilter-11（94,231,040 B）与
         avdevice-62（6,109,184 B），净省 100,340,224 B（95.7 MiB）。
      3. **自包含**：self-contained + WindowsAppSDKSelfContained，目标机不需要预装
         .NET 运行时或 Windows App SDK。
      4. **可核对**：输出 SHA256SUMS.txt 与 build-report.txt，逐项列出字节数与哈希。

.PARAMETER OutputDirectory
    出包目录。默认 <仓库根>\dist\studio-clean-<yyyyMMdd-HHmmss>。

.PARAMETER ValidateOnly
    只做原料校验并打印清单，不执行 dotnet publish。

.PARAMETER SkipHashCheck
    跳过 SHA-256 逐文件校验（仅用于临时调试，正式出包不要用）。

.EXAMPLE
    pwsh -NoProfile -File tools/package_studio_clean.ps1
#>
[CmdletBinding()]
param(
    [string]$OutputDirectory = '',
    [string]$BuildConfiguration = 'Release',
    [string]$Version = '',
    [string]$ApplicationManifest = '',
    [switch]$ValidateOnly,
    [switch]$SkipHashCheck
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

function Write-Step ([string]$Text) { Write-Host "== $Text" -ForegroundColor Cyan }
function Write-Ok ([string]$Text) { Write-Host "   OK  $Text" -ForegroundColor Green }
function Write-Bad ([string]$Text) { Write-Host "   !!  $Text" -ForegroundColor Red }

$script:Problems = New-Object System.Collections.Generic.List[string]

# ---------------------------------------------------------------- 路径与常量
$repoRoot = Split-Path -Parent $PSScriptRoot
if (-not (Test-Path (Join-Path $repoRoot 'winui/MediaTools.WinUI.sln'))) {
    throw "找不到仓库根目录（应在 <repo>/tools/ 下运行）：$PSScriptRoot"
}
$winUiDir = Join-Path $repoRoot 'winui/src/MediaTools.WinUI'
$assetsDir = Join-Path $winUiDir 'Assets'
$projectFile = Join-Path $winUiDir 'MediaTools.WinUI.csproj'

# 最小必需 FFmpeg 8.0.1 shared 运行库。顺序与 FastKeyframeExtractor.Libraries 一致。
$ffmpegDlls = @('avcodec-62.dll', 'avformat-62.dll', 'avutil-60.dll', 'swscale-9.dll', 'swresample-6.dll')
# 明确禁止出包的多余运行库（本工程从不建滤镜图、不采集设备）。
$forbiddenDlls = @('avfilter-11.dll', 'avdevice-62.dll')

$required = @()
foreach ($dll in $ffmpegDlls) {
    $required += [pscustomobject]@{
        Path     = Join-Path $assetsDir "ffmpeg-shared\$dll"
        Display  = "FFmpeg 运行库 $dll"
        SumsFile = Join-Path $assetsDir 'ffmpeg-shared\SHA256SUMS.txt'
        Name     = $dll
    }
}
$required += [pscustomobject]@{
    Path     = Join-Path $assetsDir 'Models\orientation.onnx'
    Display  = 'AI 方向模型 orientation.onnx'
    SumsFile = Join-Path $assetsDir 'Models\SHA256SUMS.txt'
    Name     = 'orientation.onnx'
}
$required += [pscustomobject]@{
    Path     = Join-Path $assetsDir 'MediaTools.ico'
    Display  = '应用图标 MediaTools.ico'
    SumsFile = $null
    Name     = 'MediaTools.ico'
}
$fontFiles = @(
    'HarmonyOS_Sans_SC_Thin.ttf',
    'HarmonyOS_Sans_SC_Light.ttf',
    'HarmonyOS_Sans_SC_Regular.ttf',
    'HarmonyOS_Sans_SC_Medium.ttf',
    'HarmonyOS_Sans_SC_Bold.ttf',
    'HarmonyOS_Sans_SC_Black.ttf',
    'LICENSE.txt'
)
foreach ($fontFile in $fontFiles) {
    $required += [pscustomobject]@{
        Path     = Join-Path $assetsDir "Fonts\$fontFile"
        Display  = "内置字体资产 $fontFile"
        SumsFile = Join-Path $assetsDir 'Fonts\SHA256SUMS.txt'
        Name     = $fontFile
    }
}

# ---------------------------------------------------------------- 1. 校验原料
Write-Step '1/5 校验随包原料（缺任一即终止，不出半残包）'

foreach ($item in $required) {
    if (-not (Test-Path -LiteralPath $item.Path)) {
        $hint = if ($item.SumsFile) { "按 $item.SumsFile 校验后补齐" } else { '从仓库 Assets 目录补齐' }
        $script:Problems.Add("缺少 $($item.Display)：$($item.Path)（$hint）")
        Write-Bad "缺少 $($item.Display)"
    }
    else {
        Write-Ok ("{0}  {1:N0} B" -f $item.Display, (Get-Item -LiteralPath $item.Path).Length)
    }
}

foreach ($dll in $forbiddenDlls) {
    $path = Join-Path $assetsDir "ffmpeg-shared\$dll"
    if (Test-Path -LiteralPath $path) {
        Write-Host "   注意：源目录仍有 $dll，本脚本不会打包它（净省体积）。" -ForegroundColor DarkYellow
    }
}

if ($script:Problems.Count -gt 0) {
    Write-Host ''
    Write-Bad '原料不齐，已终止出包。缺少项：'
    foreach ($problem in $script:Problems) { Write-Host "     - $problem" -ForegroundColor Red }
    throw "出包中止：缺少 $($script:Problems.Count) 项必需原料。"
}

# ---------------------------------------------------------------- 2. 校验哈希
Write-Step '2/5 校验 SHA-256（对照各目录的 SHA256SUMS.txt）'
if ($SkipHashCheck) {
    Write-Host '   已按 -SkipHashCheck 跳过哈希校验（仅调试用）。' -ForegroundColor DarkYellow
}
else {
    foreach ($group in ($required | Where-Object { $_.SumsFile } | Group-Object SumsFile)) {
        if (-not (Test-Path -LiteralPath $group.Name)) {
            $script:Problems.Add("缺少校验清单：$($group.Name)")
            continue
        }
        $expected = @{}
        foreach ($line in Get-Content -LiteralPath $group.Name) {
            if ($line -match '^\s*([0-9a-fA-F]{64})\s+\*?(.+?)\s*$') {
                $expected[$Matches[2]] = $Matches[1].ToLowerInvariant()
            }
        }
        foreach ($item in $group.Group) {
            if (-not $expected.ContainsKey($item.Name)) {
                $script:Problems.Add("$($group.Name) 中没有 $($item.Name) 的校验值")
                continue
            }
            $actual = (Get-FileHash -LiteralPath $item.Path -Algorithm SHA256).Hash.ToLowerInvariant()
            if ($actual -ne $expected[$item.Name]) {
                $script:Problems.Add("$($item.Name) 哈希不符：实际 $actual，清单 $($expected[$item.Name])")
                Write-Bad "$($item.Name) 哈希不符"
            }
            else { Write-Ok "$($item.Name) SHA-256 一致" }
        }
    }
    if ($script:Problems.Count -gt 0) {
        Write-Host ''
        foreach ($problem in $script:Problems) { Write-Host "     - $problem" -ForegroundColor Red }
        throw '出包中止：哈希校验不通过。'
    }
}

if ($ValidateOnly) {
    Write-Host ''
    Write-Ok '原料校验通过（-ValidateOnly：未执行 dotnet publish）。'
    exit 0
}

# ---------------------------------------------------------------- 3. 发布
if ([string]::IsNullOrWhiteSpace($OutputDirectory)) {
    $OutputDirectory = Join-Path $repoRoot ("dist/studio-clean-" + (Get-Date -Format 'yyyyMMdd-HHmmss'))
}
$OutputDirectory = [System.IO.Path]::GetFullPath($OutputDirectory)
if (Test-Path -LiteralPath $OutputDirectory) {
    throw "输出目录已存在，拒绝覆盖旧包：$OutputDirectory"
}
. (Join-Path $PSScriptRoot 'studio_publish_directory.ps1')
New-StudioPublishDirectory -Path $OutputDirectory

Write-Step "3/5 发布自包含程序 → $OutputDirectory"
$publishArgs = @(
    'publish', $projectFile,
    '-c', $BuildConfiguration,
    '-r', 'win-x64',
    '--self-contained', 'true',
    '-p:Platform=x64',
    '-p:WindowsAppSDKSelfContained=true',
    # 自包含必须同时关掉 Windows App SDK 引导器：留着它会在启动时去激活系统里的
    # WindowsAppRuntime 框架包，与本目录自带的 WinUI 运行时混用，进程会卡死在
    # `new Window()`（无窗口、无异常、诊断日志停在 App.MainWindow.begin）。
    '-p:WindowsAppSdkBootstrapInitialize=false',
    '-p:PublishSingleFile=false',
    '-p:DebugType=None',
    '-p:GenerateDocumentationFile=false',
    # 单节点 + 不复用节点：发布结果可复现，也不会在受限环境里因为启动常驻 MSBuild 节点而失败。
    '-m:1', '-nodeReuse:false',
    '-o', $OutputDirectory
)
if (-not [string]::IsNullOrWhiteSpace($Version)) {
    if ($Version -notmatch '^\d+\.\d+\.\d+$') { throw "版本号格式无效：$Version" }
    $publishArgs += @(
        "-p:Version=$Version",
        "-p:VersionPrefix=$Version",
        "-p:AssemblyVersion=$Version.0",
        "-p:FileVersion=$Version.0"
    )
}
if (-not [string]::IsNullOrWhiteSpace($ApplicationManifest)) {
    $manifestPath = [System.IO.Path]::GetFullPath($ApplicationManifest)
    if (-not (Test-Path -LiteralPath $manifestPath -PathType Leaf)) { throw "找不到应用清单：$manifestPath" }
    $publishArgs += "-p:ApplicationManifest=$manifestPath"
}
& dotnet @publishArgs
if ($LASTEXITCODE -ne 0) { throw "dotnet publish 失败，退出码 $LASTEXITCODE" }
Write-Ok 'dotnet publish 完成'

# WinUI 3 的 dotnet publish 不会把本工程的 resources.pri 与编译后的 .xbf 带进 -o 目录
# （它们只在 bin\<Platform>\<Configuration>\<tfm>\<rid> 里），漏掉时程序一启动就在
# AccentResources 读 App.Resources 时抛「Sequence contains no matching element」直接退出。
# 这里从同一次发布的构建输出原样补齐，缺一个都不出包。
$releaseOutput = Join-Path $winUiDir "bin/x64/$BuildConfiguration/net10.0-windows10.0.26100.0/win-x64"
$appPri = Join-Path $releaseOutput 'MediaTools.WinUI.pri'
if (-not (Test-Path -LiteralPath $appPri)) { throw "构建输出里找不到 MediaTools.WinUI.pri：$appPri" }
Copy-Item -LiteralPath $appPri -Destination $OutputDirectory -Force
$xbfFiles = @(Get-ChildItem -LiteralPath $releaseOutput -Recurse -Filter '*.xbf' -File -ErrorAction SilentlyContinue)
if ($xbfFiles.Count -eq 0) { throw "构建输出里找不到任何 .xbf：$releaseOutput" }
foreach ($xbf in $xbfFiles) {
    $relative = [System.IO.Path]::GetRelativePath($releaseOutput, $xbf.FullName)
    $target = Join-Path $OutputDirectory $relative
    $parent = Split-Path -Parent $target
    if (-not (Test-Path -LiteralPath $parent)) { New-Item -ItemType Directory -Path $parent -Force | Out-Null }
    Copy-Item -LiteralPath $xbf.FullName -Destination $target -Force
}
Write-Ok "补齐 WinUI 资源：MediaTools.WinUI.pri + $($xbfFiles.Count) 个 .xbf"

# ---------------------------------------------------------------- 4. 清理与门禁
Write-Step '4/5 清理调试物 + 复核随包件'
$junk = @('DirectML.pdb', 'DirectML.Debug.dll', 'DirectML.Debug.pdb', 'onnxruntime.lib',
    'Microsoft.WindowsAppRuntime.Bootstrap.pdb')
foreach ($name in $junk) {
    $path = Join-Path $OutputDirectory $name
    if (Test-Path -LiteralPath $path) { Remove-Item -LiteralPath $path -Force; Write-Host "   已移除调试物 $name" }
}
Get-ChildItem -LiteralPath $OutputDirectory -Filter '*.pdb' -File -ErrorAction SilentlyContinue |
    Where-Object { $_.Name -like 'DirectML*' } |
    ForEach-Object { Remove-Item -LiteralPath $_.FullName -Force }

$problems = New-Object System.Collections.Generic.List[string]
if (Get-ChildItem -LiteralPath $OutputDirectory -Filter '*.py' -Recurse -File) {
    $problems.Add('生产包不能包含 Python 脚本')
}
if (@(Get-ChildItem -LiteralPath $OutputDirectory -Filter 'safe-mode.ini' -Recurse -File).Count -gt 0) {
    $problems.Add('出包禁止包含 safe-mode.ini')
}
foreach ($dll in $ffmpegDlls) {
    $path = Join-Path $OutputDirectory "ffmpeg-shared\$dll"
    if (-not (Test-Path -LiteralPath $path)) { $problems.Add("出包缺少 ffmpeg-shared\$dll") }
}
foreach ($dll in $forbiddenDlls) {
    $path = Join-Path $OutputDirectory "ffmpeg-shared\$dll"
    if (Test-Path -LiteralPath $path) { $problems.Add("出包不该含 ffmpeg-shared\$dll（多余 95.7 MiB）") }
}
$modelOut = Join-Path $OutputDirectory 'Assets\Models\orientation.onnx'
if (-not (Test-Path -LiteralPath $modelOut)) { $problems.Add('出包缺少 Assets\Models\orientation.onnx') }
$bossKey = Join-Path $OutputDirectory 'bosskey-agent\MediaTools.BossKeyAgent.exe'
if (-not (Test-Path -LiteralPath $bossKey)) { $problems.Add('出包缺少 bosskey-agent\MediaTools.BossKeyAgent.exe') }
$agentCore = Join-Path $OutputDirectory 'bosskey-agent\coreclr.dll'
if (-not (Test-Path -LiteralPath $agentCore)) { $problems.Add('出包缺少 bosskey-agent\coreclr.dll（守护进程又变成框架依赖，干净机会弹缺 .NET）') }
$icon = Join-Path $OutputDirectory 'Assets\MediaTools.ico'
if (-not (Test-Path -LiteralPath $icon)) { $problems.Add('出包缺少 Assets\MediaTools.ico') }
foreach ($fontFile in $fontFiles) {
    $fontOut = Join-Path $OutputDirectory "Assets\Fonts\$fontFile"
    if (-not (Test-Path -LiteralPath $fontOut)) { $problems.Add("出包缺少 Assets\Fonts\$fontFile") }
}
foreach ($runtime in @('coreclr.dll', 'hostfxr.dll', 'hostpolicy.dll', 'Microsoft.UI.Xaml.dll', 'Microsoft.WindowsAppRuntime.dll')) {
    if (-not (Test-Path -LiteralPath (Join-Path $OutputDirectory $runtime))) {
        $problems.Add("出包缺少 $runtime（主程序不是自包含，干净机需要预装 .NET / Windows App Runtime）")
    }
}
if (-not (Test-Path -LiteralPath (Join-Path $OutputDirectory 'MediaTools.WinUI.exe'))) {
    $problems.Add('出包缺少 MediaTools.WinUI.exe')
}
if (-not (Test-Path -LiteralPath (Join-Path $OutputDirectory 'MediaTools.WinUI.pri'))) {
    $problems.Add('出包缺少 MediaTools.WinUI.pri（WinUI 资源索引，缺了程序启动即崩）')
}
foreach ($xbf in @('App.xbf', 'MainWindow.xbf', 'Pages\HomePage.xbf', 'Themes\StudioTokens.xbf')) {
    if (-not (Test-Path -LiteralPath (Join-Path $OutputDirectory $xbf))) {
        $problems.Add("出包缺少 $xbf（编译后的 XAML，缺了对应页面白屏或启动崩溃）")
    }
}
# 干净电脑上没有这两个 exe 也必须能整理：它们绝不能是运行前提。
foreach ($exe in @('ffmpeg.exe', 'ffprobe.exe')) {
    if (Test-Path -LiteralPath (Join-Path $OutputDirectory $exe)) {
        Write-Host "   注意：出包里带了 $exe；整理流程不依赖它，可自行删除。" -ForegroundColor DarkYellow
    }
}

$shippedDlls = @(Get-ChildItem -LiteralPath (Join-Path $OutputDirectory 'ffmpeg-shared') -Filter '*.dll' -File -ErrorAction SilentlyContinue)
if ($shippedDlls.Count -ne $ffmpegDlls.Count) {
    $problems.Add("ffmpeg-shared 应恰好 $($ffmpegDlls.Count) 个 DLL，实际 $($shippedDlls.Count) 个")
}

if ($problems.Count -gt 0) {
    Write-Host ''
    foreach ($problem in $problems) { Write-Host "     - $problem" -ForegroundColor Red }
    throw "出包中止：成品复核不通过（$($problems.Count) 项）。"
}
Write-Ok '成品复核通过：5 个 FFmpeg DLL / 模型 / 老板键 / 图标 / 主程序 齐备'

# ---------------------------------------------------------------- 5. 清单与报告
Write-Step '5/5 生成 SHA256SUMS.txt 与 build-report.txt'
Assert-StudioPublishIntegrity -Path $OutputDirectory
$files = Get-ChildItem -LiteralPath $OutputDirectory -Recurse -File |
    Sort-Object FullName
$lines = foreach ($file in $files) {
    $relative = [System.IO.Path]::GetRelativePath($OutputDirectory, $file.FullName) -replace '\\', '/'
    "$((Get-FileHash -LiteralPath $file.FullName -Algorithm SHA256).Hash.ToLowerInvariant())  $relative"
}
Set-Content -LiteralPath (Join-Path $OutputDirectory 'SHA256SUMS.txt') -Value $lines -Encoding utf8NoBOM

$totalBytes = ($files | Measure-Object -Property Length -Sum).Sum
$ffmpegBytes = ($shippedDlls | Measure-Object -Property Length -Sum).Sum
$report = @()
$report += "出包时间：$(Get-Date -Format 'yyyy-MM-dd HH:mm:ss')"
$report += "仓库根：$repoRoot"
$report += "出包目录：$OutputDirectory"
$report += "配置：$BuildConfiguration / win-x64 / self-contained / WindowsAppSDKSelfContained=true"
if (-not [string]::IsNullOrWhiteSpace($Version)) { $report += "版本：$Version" }
$report += "文件数：$($files.Count)"
$report += ("总字节：{0:N0}（{1:N1} MiB）" -f $totalBytes, ($totalBytes / 1MB))
$report += ("ffmpeg-shared：{0} 个 DLL，{1:N0} B（{2:N1} MiB）" -f $shippedDlls.Count, $ffmpegBytes, ($ffmpegBytes / 1MB))
$report += '最小必需运行库：' + ($ffmpegDlls -join '、')
$report += '已剔除：avfilter-11.dll（94,231,040 B）、avdevice-62.dll（6,109,184 B），净省 100,340,224 B（95.7 MiB）'
$report += '主程序自带 .NET、Windows App SDK。方向整理可使用随包库。视频 LUT 抽帧需要 FFmpeg，相机时间码读取需要 ffprobe，加密草稿需要兼容的剪映组件。'
$report += '自包含核对：主程序 coreclr/hostfxr/hostpolicy/Microsoft.UI.Xaml/Microsoft.WindowsAppRuntime 与 bosskey-agent\coreclr 均在包内。'
$report += '整理记录位置：%LOCALAPPDATA%\MediaTools\sorter-state\<rootKey>\{batches,reports,locations}'
$report += '素材盘内部夹：0 个（不再生成 _orientation_sort_batches / _orientation_sort_reports / _extension_sort_results）'
$report += ''
$report += '随包件哈希：'
foreach ($item in $required) {
    $outPath = switch ($item.Name) {
        'orientation.onnx' { Join-Path $OutputDirectory 'Assets\Models\orientation.onnx' }
        'MediaTools.ico' { Join-Path $OutputDirectory 'Assets\MediaTools.ico' }
        { $fontFiles -contains $_ } { Join-Path $OutputDirectory "Assets\Fonts\$($item.Name)" }
        default { Join-Path $OutputDirectory "ffmpeg-shared\$($item.Name)" }
    }
    if (Test-Path -LiteralPath $outPath) {
        $report += ("  {0}  {1}  {2:N0} B" -f (Get-FileHash -LiteralPath $outPath -Algorithm SHA256).Hash.ToLowerInvariant(), $item.Name, (Get-Item -LiteralPath $outPath).Length)
    }
}
Set-Content -LiteralPath (Join-Path $OutputDirectory 'build-report.txt') -Value $report -Encoding utf8NoBOM

Write-Host ''
Write-Ok '干净自包含安装包已生成'
Write-Host "   目录：$OutputDirectory"
Write-Host ("   总计：{0:N0} 个文件，{1:N1} MiB" -f $files.Count, ($totalBytes / 1MB))
Write-Host ("   ffmpeg-shared：{0} 个 DLL，{1:N1} MiB" -f $shippedDlls.Count, ($ffmpegBytes / 1MB))
Write-Host '   复制整个目录到任意干净 Windows 10/11 x64 电脑即可运行。'
