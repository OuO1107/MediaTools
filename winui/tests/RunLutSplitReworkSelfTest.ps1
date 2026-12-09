param([switch]$SkipBuild, [string]$PythonPath, [string]$FFmpegPath)
# 返工自测 B（#4/#5/#6）的唯一入口：构建 → 编译自测 exe → 真跑像素/抽帧/导出。
# 证据全部落在 winui/tests/bin/lut-rework/（bin/ 已 gitignore，不进历史）。
$ErrorActionPreference = 'Stop'
$root = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '../..'))
Set-Location -LiteralPath $root
$output = Join-Path $PSScriptRoot 'bin/lut-rework'
New-Item -ItemType Directory -Path $output -Force | Out-Null
$results = [Collections.Generic.List[object]]::new()

if (!$SkipBuild) {
    $log = & dotnet build 'winui/MediaTools.WinUI.sln' --configuration Debug '-p:Platform=x64' --verbosity minimal '-m:1' 2>&1
    $log | Tee-Object -FilePath (Join-Path $output 'build.log')
    $results.Add(@{ Name = 'Build'; ExitCode = $LASTEXITCODE })
    if ($LASTEXITCODE -ne 0) { throw '构建失败，请查看 build.log，不修改配置绕过。' }
    $summary = ($log | Select-String -Pattern '个警告|个错误' | Select-Object -Last 2) -join ' / '
    Write-Output "构建摘要：$summary"
}

$dotnet = (Get-Command dotnet).Source
$dotnetRoot = Split-Path $dotnet
$version = (& $dotnet --version).Trim()
$compiler = Join-Path $dotnetRoot "sdk/$version/Roslyn/bincore/csc.dll"
$referenceRoot = Get-ChildItem (Join-Path $dotnetRoot 'packs/Microsoft.NETCore.App.Ref') -Directory |
    Where-Object { $_.Name -like '10.*' } | Sort-Object { [Version]$_.Name } -Descending | Select-Object -First 1
if (!$referenceRoot) { throw '缺少 .NET 10 引用程序集，请先安装 .NET 10 SDK。' }
$references = Get-ChildItem (Join-Path $referenceRoot.FullName 'ref/net10.0') -Filter '*.dll' |
    ForEach-Object { '-reference:"' + $_.FullName + '"' }
$sources = @(
    (Join-Path $root 'winui/src/MediaTools.Services/Lut/GpuLutPreviewEngine.cs'),
    (Join-Path $root 'winui/src/MediaTools.Services/Lut/CubeLut.cs'),
    (Join-Path $root 'winui/src/MediaTools.Services/Lut/LutPreviewMapper.cs'),
    (Join-Path $root 'winui/src/MediaTools.Services/Lut/LutDropClassifier.cs'),
    (Join-Path $root 'winui/src/MediaTools.Services/Lut/LutFrameExtraction.cs'),
    (Join-Path $root 'winui/src/MediaTools.Services/Lut/D3D11LutRenderer.cs'),
    (Join-Path $PSScriptRoot 'LutSplitReworkSelfTest.cs')
)
$folder = Join-Path $output 'LutSplitReworkSelfTest'
New-Item -ItemType Directory -Path $folder -Force | Out-Null
$assembly = Join-Path $folder 'LutSplitReworkSelfTest.dll'
$options = @('-nologo', '-nostdlib+', '-target:exe', '-langversion:14', '-nullable:enable', '-unsafe+',
    '-nowarn:1701,1702', '-main:LutSplitReworkSelfTest', ('-out:"' + $assembly + '"')) + $references +
    ($sources | ForEach-Object { '"' + $_ + '"' })
$response = Join-Path $folder 'compile.rsp'
[IO.File]::WriteAllLines($response, $options, [Text.UTF8Encoding]::new($false))
& $dotnet $compiler '-noconfig' "@$response" 2>&1 | Tee-Object -FilePath (Join-Path $folder 'compile.log')
$results.Add(@{ Name = 'SelfTest compile'; ExitCode = $LASTEXITCODE })
if ($LASTEXITCODE -ne 0) { throw '自测编译失败，请查看 compile.log。' }
[IO.File]::WriteAllText((Join-Path $folder 'LutSplitReworkSelfTest.runtimeconfig.json'),
    '{"runtimeOptions":{"tfm":"net10.0","framework":{"name":"Microsoft.NETCore.App","version":"10.0.0"}}}',
    [Text.UTF8Encoding]::new($false))

$python = if ($PythonPath) { [IO.Path]::GetFullPath($PythonPath) } else { (Get-Command python).Source }
$ffmpeg = if ($FFmpegPath) { [IO.Path]::GetFullPath($FFmpegPath) } else { (Get-Command ffmpeg).Source }
if (!$python) { throw '未找到 Python；请用 -PythonPath 指定。' }
if (!$ffmpeg) { throw '未找到 FFmpeg；请用 -FFmpegPath 指定。' }
& $python -c 'import numpy, PIL'
if ($LASTEXITCODE -ne 0) { throw '自测 Python 缺少 numpy/Pillow；请用 -PythonPath 指定已有完整环境，不修改项目配置绕过。' }

$fixture = Join-Path $folder ('evidence-' + [Guid]::NewGuid().ToString('N'))
& $dotnet $assembly $root $fixture $ffmpeg $python 2>&1 | Tee-Object -FilePath (Join-Path $folder 'run.log')
$results.Add(@{ Name = 'SelfTest run'; ExitCode = $LASTEXITCODE })
if ($LASTEXITCODE -ne 0) { throw '自测运行失败，请查看 run.log。' }

@{ At = [DateTimeOffset]::Now.ToString('yyyy-MM-ddTHH:mm:sszzz'); Results = $results; EvidenceRoot = $fixture
   PythonPath = $python; FFmpegPath = $ffmpeg; DesktopWindowStarted = $false
   VisualAcceptance = '未启动桌面 GUI；像素与抽帧由本脚本实测，界面层为源码接线断言' } |
    ConvertTo-Json -Depth 6 | Set-Content -LiteralPath (Join-Path $folder 'results.json') -Encoding utf8
Write-Output "分离 LUT 返工自测通过；证据：$folder"
