param([switch]$MoveOnly, [string]$Destination = 'office-results')
$ErrorActionPreference = 'Stop'
$archiveName = 'office-evidence-' + (Get-Date -Format 'yyyyMMdd-HHmmss-fff') + '.zip'
$script = @'
$taskDirectory = 'D:\muse\MediaTools-fastsort-1206'
$measurements = Join-Path $taskDirectory 'measurements'
$files = [Collections.Generic.List[string]]::new()
foreach ($name in @('office-baseline-build.txt', 'office-current-build.txt', 'office-move-build.txt', 'office-move-final-build.txt',
    'move-source-hashes.json', 'move-initial-source-hashes.json', 'move-final-source-comparison.json')) {
    $path = Join-Path $taskDirectory $name
    if (Test-Path -LiteralPath $path) { $files.Add($path) }
}
foreach ($file in Get-ChildItem -LiteralPath $measurements -File) {
    if (MOVE_ONLY -and $file.Name -notlike 'move-*' -and $file.Name -ne 'all618-input.txt') { continue }
    if ($file.Name -like '*-timing.json' -or $file.Name -like '*-assembly.json' -or
        $file.Name -like '*-input.txt' -or $file.Name -eq 'continuation.txt' -or $file.Name -eq 'move-restores.json') { $files.Add($file.FullName) }
}
foreach ($directory in Get-ChildItem -LiteralPath $measurements -Directory) {
    if (MOVE_ONLY -and $directory.Name -notlike 'move-*') { continue }
    foreach ($name in @('fixture.json', 'timing.json', 'service-output.txt', 'assemblies.json')) {
        $path = Join-Path $directory.FullName $name
        if (Test-Path -LiteralPath $path) { $files.Add($path) }
    }
    $timingPath = Join-Path $directory.FullName 'timing.json'
    if (Test-Path -LiteralPath $timingPath) {
        $timing = Get-Content -LiteralPath $timingPath -Raw -Encoding UTF8 | ConvertFrom-Json
        foreach ($path in @($timing.Result.LocationRecordPath, $timing.Result.ReportPath)) {
            if ($path -and $path.StartsWith($measurements + '\', [StringComparison]::OrdinalIgnoreCase) -and
                (Test-Path -LiteralPath $path) -and !$files.Contains($path)) { $files.Add($path) }
        }
    }
}
Add-Type -AssemblyName System.IO.Compression
Add-Type -AssemblyName System.IO.Compression.FileSystem
$archivePath = Join-Path $measurements 'ARCHIVE_NAME'
$archive = [IO.Compression.ZipFile]::Open($archivePath, [IO.Compression.ZipArchiveMode]::Create)
try {
    foreach ($path in $files) {
        $relative = $path.Substring($taskDirectory.Length + 1).Replace('\', '/')
        $entry = $archive.CreateEntry($relative, [IO.Compression.CompressionLevel]::Fastest)
        $sourceStream = [IO.FileStream]::new($path, [IO.FileMode]::Open, [IO.FileAccess]::Read, [IO.FileShare]::ReadWrite)
        try {
            $targetStream = $entry.Open()
            try { $sourceStream.CopyTo($targetStream) } finally { $targetStream.Dispose() }
        } finally { $sourceStream.Dispose() }
    }
} finally { $archive.Dispose() }
[pscustomobject]@{Archive=$archivePath; Files=$files.Count; Bytes=(Get-Item -LiteralPath $archivePath).Length} |
    ConvertTo-Json -Compress
'@
$script = $script.Replace('ARCHIVE_NAME', $archiveName)
$script = $script.Replace('MOVE_ONLY', '$' + $MoveOnly.IsPresent.ToString().ToLowerInvariant())
$metadata = & (Join-Path $PSScriptRoot 'Invoke-Office.ps1') -Script $script
$localArchive = Join-Path $PSScriptRoot ('runs\' + $archiveName)
& scp -q ('office:D:/muse/MediaTools-fastsort-1206/measurements/' + $archiveName) $localArchive
if ($LASTEXITCODE -ne 0) { throw '取回办公室证据失败。' }
Add-Type -AssemblyName System.IO.Compression.FileSystem
$output = Join-Path $PSScriptRoot $Destination
[IO.Compression.ZipFile]::ExtractToDirectory($localArchive, $output, $true)
$metadata
