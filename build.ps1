# ==============================================================
# 素材工作台构建脚本
#
# 用法：
#   powershell -ExecutionPolicy Bypass -File .\build.ps1
#   powershell -ExecutionPolicy Bypass -File .\build.ps1 -Configuration Debug
#
# 产物：
#   dist\素材工作台.exe      单文件应用（默认 **self-contained**：自带 .NET 运行时，
#                            目标机器无需安装任何东西；-FrameworkDependent 可切回瘦身版）
#   dist\scripts\*.py       三个 Python 脚本（准确模式 / 剪映转换用）
#   dist\VERSION.txt         版本、SHA256、构建时间
#   dist\build-report.txt    本次构建的关键校验结果
#
# ------------------------------------------------------------------
# 为什么换掉旧实现（决策 C）
#
# 旧脚本走 C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe，
# 也就是 .NET Framework 4.x 的 C# 5 编译器。它不是「过时」，是<b>有害</b>：
#   · 它完全不处理 XAML。Themes/*.xaml 不会被编译成 BAML，
#     产物里一个 .baml 都没有。
#   · 而 ThemeLoader.NewDictionary() 用
#     pack://application:,,,/{程序集名};component/Themes/{file}
#     加载主题字典 —— 找不到 BAML 就启动即崩。
# 换句话说旧脚本「能编译通过」这件事本身就是假阳性。
# 旧实现已归档到 tools\archive\legacy-csharp-compiler.ps1.txt（改成 .txt 是为了
# 防止有人误执行；内容一字未改，只是加了这几行说明）。
# ==============================================================

[CmdletBinding()]
param(
    # 默认 Release：产物是发布用的
    [ValidateSet('Debug', 'Release')]
    [string]$Configuration = 'Release',

    # 跳过主题 Key 校验（仅调试时用；CI 与正式构建都不要跳）
    [switch]$SkipThemeKeyCheck,

    # 切回 framework-dependent（产物约 0.7MB，但目标机器必须先装 .NET 10 Desktop Runtime）。
    # 默认走 self-contained：交付给用户的是「双击就能跑」的 exe，不需要任何前置安装。
    [switch]$FrameworkDependent
)

$ErrorActionPreference = 'Stop'

$root = Split-Path -Parent $MyInvocation.MyCommand.Path
$root = (Resolve-Path -LiteralPath $root).ProviderPath
$dist = Join-Path $root 'dist'
$project = Join-Path $root 'src\MediaTools.App\MediaTools.App.csproj'
$solution = Join-Path $root 'MediaTools.sln'
$scriptSource = Join-Path $root 'src\MediaTools.Modules\Scripts'
$verifyScript = Join-Path $root 'tools\verify-theme-keys.ps1'

# ==============================================================
#  0. 前置检查
# ==============================================================

$dotnet = Get-Command dotnet -ErrorAction SilentlyContinue
if ($null -eq $dotnet) {
    throw @"
找不到 dotnet 命令。本脚本需要 .NET 10 SDK。

安装：
  winget install Microsoft.DotNet.SDK.10

装完确认：
  dotnet --version        # 应输出 10.0.x
  dotnet build MediaTools.sln -c Release

旧版脚本（tools\archive\legacy-csharp-compiler.ps1.txt）已停用 ——
它不处理 XAML，产物没有 BAML，启动时会因主题字典加载失败而崩溃。
"@
}

if (-not (Test-Path -LiteralPath $project)) { throw "找不到项目文件：$project" }

$version = (& dotnet --version).Trim()
Write-Host "使用 .NET SDK $version" -ForegroundColor Cyan
$major = [int]($version.Split('.')[0])
if ($major -lt 10) {
    throw "需要 .NET 10 SDK，当前是 $version。目标框架是 net10.0-windows，SDK 10 以下无法构建。"
}

# ==============================================================
#  1. 编译
# ==============================================================

Write-Host ""
Write-Host "[1/4] 编译（$Configuration）…" -ForegroundColor Cyan

# --nologo + 最小日志；警告不隐藏，末尾统一汇报
#
# --no-incremental 是**必须**的，不是优化选项：
#   · 分析器与 IDE 风格规则的诊断只在「真正编译」时产出；
#   · 增量构建遇到「输出比输入新」会整段跳过 CSC，于是汇报「0 个警告」——
#     明明代码里有 60 条（39 条 IDE0005 冗余 using + 6 条 CA2101 封送 + 15 条死成员）；
#   · MediaTools.App.csproj 的注释里写着「查警告请用全量重建（build.ps1 走的就是全量）」，
#     但本脚本此前并未传这个开关 —— 注释与实现不符，这里补上。
# 代价：构建时间从约 1s 涨到约 5s。作为门禁值得。
& dotnet build $solution -c $Configuration --nologo -v minimal --no-incremental
if ($LASTEXITCODE -ne 0) {
    throw "编译失败，退出码 $LASTEXITCODE。请查看上面的错误信息。"
}

# ==============================================================
#  2. 主题 Key 校验（架构决策 B）
#
#  必须在编译之后跑：它校验的是 Themes/Light.xaml 与 Dark.xaml 的
#  x:Key 集合是否一一对应。这个前提一旦破了，切主题后某些资源会
#  静默解析不到 —— 不报错，只是界面局部变回 WPF 默认外观。
# ==============================================================

Write-Host ""
if ($SkipThemeKeyCheck) {
    Write-Host "[2/4] 主题 Key 校验：已跳过（-SkipThemeKeyCheck）" -ForegroundColor Yellow
    $themeCheckResult = 'SKIPPED (-SkipThemeKeyCheck)'
} else {
    Write-Host "[2/4] 主题 Key 校验…" -ForegroundColor Cyan
    & powershell -ExecutionPolicy Bypass -File $verifyScript
    $checkExit = $LASTEXITCODE
    if ($null -eq $checkExit) { $checkExit = 0 }
    if ($checkExit -ne 0) {
        throw "主题 Key 校验失败（退出码 $checkExit）。Light / Dark 的 Key 集合必须严格一致 —— 详见上面的明细。"
    }
    $themeCheckResult = 'PASSED'
}

# ==============================================================
#  3. 发布单文件
#
#  默认 self-contained（2026-10-19 起）：
#  · 单文件：用户桌面上只有一个 exe，不用解释「哪个才是主程序」
#  · 自带运行时：目标机器**不需要**装 .NET —— 这是「无需额外配置即可运行」的前提。
#    代价是体积从 0.7MB 涨到约 60-150MB（WPF 运行时本身就大）。
#  · IncludeNativeLibrariesForSelfExtract：WPF 有一批原生 DLL，不加这个参数
#    它们会散落在 exe 旁边，单文件就名不副实了。
#  · EnableCompressionInSingleFile：压缩后体积大约减半，代价是首次启动多几百毫秒。
#  · -FrameworkDependent 可切回瘦身版（0.7MB），适合本机已装运行时的场景。
# ==============================================================

Write-Host ""
Write-Host "[3/4] 发布单文件到 dist\…" -ForegroundColor Cyan

New-Item -ItemType Directory -Force -Path $dist | Out-Null

$selfContained = if ($FrameworkDependent) { 'false' } else { 'true' }
$selfContainedLabel = if ($FrameworkDependent) {
    'false（需要目标机器装 .NET 10 Desktop Runtime）'
} else {
    'true（自带 .NET 运行时，目标机器无需安装任何东西）'
}

$publishArgs = @(
    'publish', $project,
    '-c', $Configuration,
    '-r', 'win-x64',
    '--self-contained', $selfContained,
    '-p:PublishSingleFile=true',
    '-p:IncludeNativeLibrariesForSelfExtract=true',
    '-p:EnableCompressionInSingleFile=true',
    # 调试符号单独输出，不塞进单文件里 —— 用户不需要，体积省 30%
    '-p:DebugType=none',
    '-p:PublishTrimmed=false',
    # 关掉 XML 文档生成：Directory.Build.props 里为了启用 IDE0005（冗余 using 检查）
    # 打开了 GenerateDocumentationFile，那会让 publish 顺带把 MediaTools.*.xml
    # 一起丢进 dist\。产物清单要保持「一个 exe + scripts\」，所以发布时显式关掉。
    '-p:GenerateDocumentationFile=false',
    '-o', $dist,
    '--nologo', '-v', 'minimal'
)
& dotnet @publishArgs
if ($LASTEXITCODE -ne 0) {
    throw "发布失败，退出码 $LASTEXITCODE。"
}

# 随程序分发 Python 脚本
$scriptTarget = Join-Path $dist 'scripts'
New-Item -ItemType Directory -Force -Path $scriptTarget | Out-Null
if (Test-Path -LiteralPath $scriptSource) {
    # 注意：通配符必须用 -Path，-LiteralPath 不做通配展开
    Copy-Item -Path (Join-Path $scriptSource '*.py') -Destination $scriptTarget -Force
    Write-Host "已复制 $((Get-ChildItem -Path $scriptTarget -Filter '*.py').Count) 个 Python 脚本。" -ForegroundColor Cyan
}

# 主程序名固定为中文，但 publish 产物名跟随 AssemblyName，直接找 exe 即可
$exe = Get-ChildItem -LiteralPath $dist -Filter '*.exe' -File |
    Where-Object { $_.Name -notlike '*.publishing*' } |
    Select-Object -First 1
if ($null -eq $exe) {
    throw "发布成功但 dist 里没有 exe，请检查 publish 输出。"
}

# ==============================================================
#  4. 产物清单与校验
# ==============================================================

Write-Host ""
Write-Host "[4/4] 生成产物清单…" -ForegroundColor Cyan

$hash = (Get-FileHash -LiteralPath $exe.FullName -Algorithm SHA256).Hash
$sizeMb = [math]::Round($exe.Length / 1MB, 2)

Set-Content -LiteralPath (Join-Path $dist 'VERSION.txt') -Encoding UTF8 -Value @(
    "素材工作台 1.0.0",
    ("Built:   " + (Get-Date -Format 'yyyy-MM-dd HH:mm:ss zzz')),
    ("SDK:     .NET " + $version),
    ("Config:  " + $Configuration),
    ("File:    " + $exe.Name),
    ("Size:    " + $sizeMb + " MB"),
    ("SHA256:  " + $hash)
)

# 构建报告：把关键校验结果落到文件里，出问题时不用复现就能看到当时的状态
Set-Content -LiteralPath (Join-Path $dist 'build-report.txt') -Encoding UTF8 -Value @(
    ("Built:          " + (Get-Date -Format 'yyyy-MM-dd HH:mm:ss zzz')),
    ("SDK:            .NET " + $version),
    ("Configuration:  " + $Configuration),
    ("Target:         net10.0-windows (win-x64)"),
    ("SelfContained:  " + $selfContainedLabel),
    ("PublishSingleFile: true"),
    ("UAC:            requireAdministrator（整体提权，未改动）"),
    ("ThemeKeyCheck:  " + $themeCheckResult),
    ("Artifact:       " + $exe.Name + "  (" + $sizeMb + " MB)"),
    ("SHA256:         " + $hash)
)

Write-Host ""
Write-Host "构建完成。" -ForegroundColor Green
Write-Host "  主程序：$($exe.FullName)" -ForegroundColor Green
Write-Host "  脚本：  $scriptTarget" -ForegroundColor Green
Write-Host "  报告：  $(Join-Path $dist 'build-report.txt')" -ForegroundColor Green
Write-Host ""
Write-Host "提示：准确模式与剪映转换需要 Python，请把 python.exe 加入 PATH 或在设置页指定。" -ForegroundColor DarkGray