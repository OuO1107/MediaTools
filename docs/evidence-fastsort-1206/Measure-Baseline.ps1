param(
    [ValidateSet('sorter', 'plain', 'manifest')][string]$Mode = 'sorter',
    [int]$Count = 1600,
    [string]$SourceDirectory = 'D:\牛仔'
)
$ErrorActionPreference = 'Stop'
$evidenceDirectory = $PSScriptRoot
$projectRoot = [IO.Path]::GetFullPath((Join-Path $evidenceDirectory '..\..'))
$libraryDirectory = Join-Path $evidenceDirectory 'baseline-libs'
if (-not (Test-Path -LiteralPath $libraryDirectory)) {
    New-Item -ItemType Directory -Path $libraryDirectory | Out-Null
    $buildDirectory = Join-Path $projectRoot 'winui\src\MediaTools.Services\bin\x64\Debug\net10.0'
    Copy-Item -LiteralPath (Join-Path $buildDirectory 'MediaTools.Services.dll') -Destination $libraryDirectory
    Copy-Item -LiteralPath (Join-Path $buildDirectory 'MediaTools.Shared.dll') -Destination $libraryDirectory
    Get-FileHash -LiteralPath (Join-Path $libraryDirectory 'MediaTools.Services.dll'), (Join-Path $libraryDirectory 'MediaTools.Shared.dll') |
        Select-Object Algorithm,Hash,Path | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $evidenceDirectory 'baseline-assemblies.json') -Encoding utf8
}
$inventory = Join-Path $evidenceDirectory 'source-photos.txt'
if (-not (Test-Path -LiteralPath $inventory)) {
    Get-ChildItem -LiteralPath $SourceDirectory -File -Filter '*.jpg' | Sort-Object Name |
        ForEach-Object FullName | Set-Content -LiteralPath $inventory -Encoding utf8
}
$benchmarkProject = Join-Path $evidenceDirectory 'benchmark\FastSortBenchmark.csproj'
& dotnet build $benchmarkProject -c Release --nologo -v:minimal
if ($LASTEXITCODE -ne 0) { throw '独立计时工具构建失败。' }
$runner = Join-Path $evidenceDirectory 'benchmark\bin\Release\net10.0\FastSortBenchmark.dll'
& dotnet $runner $Mode $evidenceDirectory $inventory $Count
$benchmarkExitCode = $LASTEXITCODE
$latest = Get-ChildItem -LiteralPath (Join-Path $evidenceDirectory 'runs') -Directory |
    Where-Object Name -Like "*-$Mode" | Sort-Object Name -Descending | Select-Object -First 1
Copy-Item -LiteralPath (Join-Path $latest.FullName 'timing.json') -Destination (Join-Path $evidenceDirectory "$Mode-$Count-timing.json")
Add-Content -LiteralPath (Join-Path $evidenceDirectory 'HANDOFF.md') -Value "`n- $(Get-Date -Format 'yyyy-MM-dd HH:mm:ss zzz') $Mode $Count 文件运行已落盘：$Mode-$Count-timing.json；退出码：$benchmarkExitCode；测试目录：$($latest.FullName)。"
if ($benchmarkExitCode -ne 0) { throw '计时未通过文件数及执行结果检查，失败现场已保存；中断时间不能当作完整整理成绩。' }
