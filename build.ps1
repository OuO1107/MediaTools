# 素材工作台构建脚本
# 本机没有 .NET SDK / Visual Studio，因此沿用与三个旧仓库相同的方式：
# 直接调用 .NET Framework 4.x 的 csc.exe 编译全部源码，不依赖 NuGet、不依赖 MSBuild。
#
# 用法：
#   powershell -ExecutionPolicy Bypass -File .\build.ps1
#
# 产物：
#   dist\素材工作台.exe
#   dist\scripts\*.py
#   dist\VERSION.txt

$ErrorActionPreference = 'Stop'

$root = Split-Path -Parent $MyInvocation.MyCommand.Path
$root = (Resolve-Path -LiteralPath $root).ProviderPath
$srcRoot = Join-Path $root 'src'
$dist = Join-Path $root 'dist'
$manifest = Join-Path $root 'src\MediaTools.App\app.manifest'
$icon = Join-Path $root 'assets\app.ico'
$scriptSource = Join-Path $root 'src\MediaTools.Modules\Scripts'
$outCompile = Join-Path $dist 'MediaTools.build.exe'
$outName = (-join ([char[]](0x7D20, 0x6750, 0x5DE5, 0x4F5C, 0x53F0))) + '.exe'
$out = Join-Path $dist $outName

$windowsDir = $env:WINDIR
if ([string]::IsNullOrWhiteSpace($windowsDir)) { $windowsDir = $env:SystemRoot }
if ([string]::IsNullOrWhiteSpace($windowsDir)) { $windowsDir = 'C:\Windows' }
$framework = Join-Path $windowsDir 'Microsoft.NET\Framework64\v4.0.30319'
$wpf = Join-Path $framework 'WPF'
$csc = Join-Path $framework 'csc.exe'

if (-not (Test-Path -LiteralPath $csc)) {
    throw "找不到 C# 编译器：$csc`n此脚本需要 .NET Framework 4.x。若你已安装 .NET 10 SDK，也可改用 dotnet build MediaTools.sln。"
}

# 收集全部源码：Core -> Modules -> App
$sources = @()
foreach ($project in @('MediaTools.Core', 'MediaTools.Modules', 'MediaTools.App')) {
    $dir = Join-Path $srcRoot $project
    if (Test-Path -LiteralPath $dir) {
        $sources += @(Get-ChildItem -LiteralPath $dir -Filter '*.cs' -File -Recurse |
            Sort-Object FullName |
            ForEach-Object { $_.FullName })
    }
}

if ($sources.Count -eq 0) { throw "没有找到任何 .cs 源文件。" }
Write-Host "编译 $($sources.Count) 个源文件…" -ForegroundColor Cyan

New-Item -ItemType Directory -Force -Path $dist | Out-Null
Remove-Item -LiteralPath $outCompile -Force -ErrorAction SilentlyContinue

$compilerArgs = @(
    '/nologo',
    '/target:winexe',
    '/platform:x64',
    '/optimize+',
    '/codepage:65001',
    ('/win32manifest:' + $manifest),
    ('/out:' + $outCompile),
    '/reference:System.dll',
    '/reference:System.Core.dll',
    '/reference:System.Drawing.dll',
    '/reference:System.Runtime.Serialization.dll',
    '/reference:System.Windows.Forms.dll',
    ('/reference:' + (Join-Path $framework 'System.Xaml.dll')),
    ('/reference:' + (Join-Path $wpf 'WindowsBase.dll')),
    ('/reference:' + (Join-Path $wpf 'PresentationCore.dll')),
    ('/reference:' + (Join-Path $wpf 'PresentationFramework.dll'))
)
if (Test-Path -LiteralPath $icon) {
    $compilerArgs += ('/win32icon:' + $icon)
}
$compilerArgs += $sources

& $csc @compilerArgs
$exit = $LASTEXITCODE
if ($null -eq $exit) { $exit = 0 }
if ($exit -ne 0 -or -not (Test-Path -LiteralPath $outCompile)) {
    throw "编译失败，退出码 $exit。请查看上面的错误信息。"
}

$packageOut = $out
try {
    Copy-Item -LiteralPath $outCompile -Destination $out -Force -ErrorAction Stop
}
catch {
    $fallback = 'MediaTools.new.exe'
    $packageOut = Join-Path $dist $fallback
    Copy-Item -LiteralPath $outCompile -Destination $packageOut -Force
    Write-Warning "主程序正在运行，无法覆盖。已生成 $fallback，退出程序后手动替换。"
}
Remove-Item -LiteralPath $outCompile -Force -ErrorAction SilentlyContinue

# 随程序分发 Python 脚本
$scriptTarget = Join-Path $dist 'scripts'
New-Item -ItemType Directory -Force -Path $scriptTarget | Out-Null
if (Test-Path -LiteralPath $scriptSource) {
    # 注意：通配符必须用 -Path，-LiteralPath 不做通配展开
    Copy-Item -Path (Join-Path $scriptSource '*.py') -Destination $scriptTarget -Force
    Write-Host "已复制 $((Get-ChildItem -Path $scriptTarget -Filter '*.py').Count) 个 Python 脚本。" -ForegroundColor Cyan
}

$hash = (Get-FileHash -LiteralPath $packageOut -Algorithm SHA256).Hash
Set-Content -LiteralPath (Join-Path $dist 'VERSION.txt') -Encoding UTF8 -Value @(
    "素材工作台 1.0.0",
    ("Built: " + (Get-Date -Format 'yyyy-MM-dd HH:mm:ss zzz')),
    ("File: " + (Split-Path -Leaf $packageOut)),
    "SHA256: $hash"
)

Write-Host ""
Write-Host "构建完成：$packageOut" -ForegroundColor Green
Write-Host "脚本目录：$scriptTarget" -ForegroundColor Green
Write-Host "（准确模式与剪映转换需要 Python，请把 python.exe 加入 PATH 或在设置页指定。）"
