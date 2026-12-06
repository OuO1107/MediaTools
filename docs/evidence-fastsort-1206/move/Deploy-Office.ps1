param([switch]$UpdateExisting)
$ErrorActionPreference = 'Stop'
$project = (Resolve-Path (Join-Path $PSScriptRoot '..\..\..')).Path
$allowed = @(
    'src/MediaTools.Modules/Sorter/SorterService.cs',
    'src/MediaTools.Modules/Sorter/SortManifestSession.cs',
    'winui/src/MediaTools.WinUI/Ingest/CardIngestService.cs',
    'winui/src/MediaTools.WinUI/Ingest/IngestBatchProcessor.cs',
    'winui/src/MediaTools.WinUI/Pages/IngestPage.xaml.cs'
)
$archivePath = Join-Path $PSScriptRoot ('runs\move-patch-' + (Get-Date -Format 'yyyyMMdd-HHmmss') + '.zip')
New-Item -ItemType Directory -Force -Path (Split-Path $archivePath) | Out-Null
$archive = [IO.Compression.ZipFile]::Open($archivePath, [IO.Compression.ZipArchiveMode]::Create)
try {
    foreach ($relative in $allowed) {
        [IO.Compression.ZipFileExtensions]::CreateEntryFromFile($archive, (Join-Path $project $relative), $relative) | Out-Null
    }
    $benchmark = Join-Path $project 'docs\evidence-fastsort-1206\benchmark\bin\Release\net10.0-windows'
    if (!$UpdateExisting) {
        foreach ($name in @('FastSortBenchmark.dll', 'FastSortBenchmark.runtimeconfig.json', 'FastSortBenchmark.deps.json')) {
            [IO.Compression.ZipFileExtensions]::CreateEntryFromFile($archive, (Join-Path $benchmark $name), "benchmark/$name") | Out-Null
        }
    }
} finally { $archive.Dispose() }
$suffix = if ($UpdateExisting) { '-final' } else { '' }
$allowed | ForEach-Object { [pscustomobject]@{ File = $_; Hash = (Get-FileHash -LiteralPath (Join-Path $project $_)).Hash } } |
    ConvertTo-Json | Set-Content -LiteralPath (Join-Path $PSScriptRoot "source-hashes-local$suffix.json") -Encoding utf8
& scp -q $archivePath 'office:D:/muse/MediaTools-fastsort-1206/move-patch.zip'
if ($LASTEXITCODE -ne 0) { throw '移动版补丁传输失败。' }
$script = @'
$taskDirectory='D:\muse\MediaTools-fastsort-1206'
$source=Join-Path $taskDirectory 'move'
if(UPDATE_VALUE){
    if(!(Test-Path -LiteralPath $source)){throw '移动版源码目录不存在，不能更新。'}
    $initial=Join-Path $taskDirectory 'move-initial-assemblies'
    if(Test-Path -LiteralPath $initial){throw '首轮程序集已归档，拒绝重复更新并覆盖来源。'}
    New-Item -ItemType Directory -Path $initial | Out-Null
    Get-ChildItem -LiteralPath (Join-Path $source 'winui\src\MediaTools.Services\bin\x64\Debug\net10.0') -File | Copy-Item -Destination $initial
    Copy-Item -LiteralPath (Join-Path $taskDirectory 'move-source-hashes.json') -Destination (Join-Path $taskDirectory 'move-initial-source-hashes.json')
}else{
    if(Test-Path -LiteralPath $source){throw '移动版源码目录已存在，拒绝覆盖。'}
    Copy-Item -LiteralPath (Join-Path $taskDirectory 'baseline') -Destination $source -Recurse
}
$allowed=@('src/MediaTools.Modules/Sorter/SorterService.cs','src/MediaTools.Modules/Sorter/SortManifestSession.cs','winui/src/MediaTools.WinUI/Ingest/CardIngestService.cs','winui/src/MediaTools.WinUI/Ingest/IngestBatchProcessor.cs','winui/src/MediaTools.WinUI/Pages/IngestPage.xaml.cs')
Add-Type -AssemblyName System.IO.Compression.FileSystem
$zip=[IO.Compression.ZipFile]::OpenRead((Join-Path $taskDirectory 'move-patch.zip'))
try{
    foreach($entry in $zip.Entries){
        if($entry.FullName -in $allowed){$target=Join-Path $source $entry.FullName}
        elseif($entry.FullName -in @('benchmark/FastSortBenchmark.dll','benchmark/FastSortBenchmark.runtimeconfig.json','benchmark/FastSortBenchmark.deps.json')){$target=Join-Path $taskDirectory ('move-'+$entry.FullName)}
        else{throw ('未授权补丁项：'+$entry.FullName)}
        [IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($target)) | Out-Null
        [IO.Compression.ZipFileExtensions]::ExtractToFile($entry,$target,$true)
    }
}finally{$zip.Dispose()}
$allowed | ForEach-Object{[pscustomobject]@{File=$_;Hash=(Get-FileHash -LiteralPath (Join-Path $source $_)).Hash}} | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $taskDirectory 'move-source-hashes.json') -Encoding utf8
Push-Location $source
try{
    & 'C:\Program Files\dotnet\dotnet.exe' build winui\MediaTools.WinUI.sln -c Debug -p:Platform=x64 --nologo -v:minimal 2>&1 | Tee-Object -FilePath (Join-Path $taskDirectory 'office-moveSUFFIX_VALUE-build.txt')
    if($LASTEXITCODE -ne 0){throw '办公室移动版构建失败，不修改配置绕过。'}
}finally{Pop-Location}
'@
$script = $script.Replace('UPDATE_VALUE', '$' + $UpdateExisting.IsPresent.ToString().ToLowerInvariant()).Replace('SUFFIX_VALUE', $suffix)
& (Join-Path $PSScriptRoot '..\Invoke-Office.ps1') -Script $script -OutputPath (Join-Path $PSScriptRoot "office-deploy$suffix-build.txt")
