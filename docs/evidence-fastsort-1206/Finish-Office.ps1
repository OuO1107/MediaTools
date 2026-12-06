param([int]$BaselineProcessId = 14312)
$ErrorActionPreference = 'Stop'
$taskDirectory = $PSScriptRoot
$dotnet = 'C:\Program Files\dotnet\dotnet.exe'
$log = Join-Path $taskDirectory 'measurements\continuation.txt'
Start-Transcript -Path $log -Force
try {
    $baselineProcess = Get-Process -Id $BaselineProcessId -ErrorAction SilentlyContinue
    if ($baselineProcess) { $baselineProcess.WaitForExit() }
    $baselineTiming = Join-Path $taskDirectory 'measurements\baseline-all618-w32\timing.json'
    if (!(Test-Path -LiteralPath $baselineTiming)) { throw '基线进程退出但未生成计时，停止后续比较。' }
    $current = Join-Path $taskDirectory 'current'
    if (Test-Path -LiteralPath $current) { throw '改后目录已存在，拒绝覆盖未知构建。' }
    Copy-Item -LiteralPath (Join-Path $taskDirectory 'baseline') -Destination $current -Recurse
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    $allowed = @(
        'src/MediaTools.Modules/Sorter/SorterService.cs',
        'src/MediaTools.Modules/Sorter/SortManifestSession.cs',
        'winui/src/MediaTools.WinUI/Ingest/CardIngestService.cs',
        'winui/src/MediaTools.WinUI/Ingest/IngestBatchProcessor.cs',
        'winui/src/MediaTools.WinUI/Pages/IngestPage.xaml.cs'
    )
    $zip = [IO.Compression.ZipFile]::OpenRead((Join-Path $taskDirectory 'current-five-files.zip'))
    try {
        if ($zip.Entries.Count -ne 5) { throw '生产补丁文件数不是五个。' }
        foreach ($entry in $zip.Entries) {
            if ($entry.FullName -notin $allowed) { throw ('未授权文件：' + $entry.FullName) }
            [IO.Compression.ZipFileExtensions]::ExtractToFile($entry, (Join-Path $current $entry.FullName), $true)
        }
    } finally { $zip.Dispose() }
    [IO.Compression.ZipFile]::ExtractToDirectory((Join-Path $taskDirectory 'office-benchmark-v2.zip'),
        (Join-Path $taskDirectory 'benchmark'), $true)
    Push-Location $current
    try {
        & $dotnet build winui\MediaTools.WinUI.sln -c Debug -p:Platform=x64 --nologo -v:minimal 2>&1 |
            Tee-Object -FilePath (Join-Path $taskDirectory 'office-current-build.txt')
        if ($LASTEXITCODE -ne 0) { throw '办公室改后构建失败，保留原输出，不改配置。' }
    } finally { Pop-Location }
    # 每轮独立进程并串行执行，构建和不同版本的文件 I/O 不得重叠。
    $pwsh = (Get-Process -Id $PID).Path
    $failed = $false
    foreach ($measurement in @(@('current','all618'), @('wpf','all618'), @('current','photos270'), @('wpf','photos270'))) {
        & $pwsh -NoLogo -NoProfile -File (Join-Path $taskDirectory 'Measure-Office.ps1') -Version $measurement[0] -Set $measurement[1] -Workers 32
        if ($LASTEXITCODE -ne 0) { $failed = $true }
    }
    if ($failed) { throw '至少一轮返回失败，须检查各自 timing.json，不能以中断值计算提速。' }
} finally { Stop-Transcript }
