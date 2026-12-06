param([string]$OutputPath = (Join-Path $PSScriptRoot 'office-progress.json'), [switch]$IncludeDiskCounters)
$ErrorActionPreference = 'Stop'
$script = @'
$taskDirectory = 'D:\muse\MediaTools-fastsort-1206'
$measurements = Join-Path $taskDirectory 'measurements'
$processes = @(Get-CimInstance Win32_Process | Where-Object {
    $_.CommandLine -like '*FastSortBenchmark.dll*' -or $_.CommandLine -like '*Finish-Office.ps1*' -or
    $_.CommandLine -like '*Measure-Office.ps1*' -or $_.CommandLine -like '*Tune-Office.ps1*'
} | Select-Object ProcessId, Name, CommandLine, ReadTransferCount, WriteTransferCount, KernelModeTime, UserModeTime)
$timings = @(Get-ChildItem -LiteralPath $measurements -Filter '*-timing.json' -File | ForEach-Object {
    $value = Get-Content -LiteralPath $_.FullName -Raw -Encoding UTF8 | ConvertFrom-Json
    [pscustomobject]@{File=$_.Name; MeasuredAt=$value.MeasuredAt; ElapsedMilliseconds=$value.ElapsedMilliseconds;
        CpuMilliseconds=$value.CpuMilliseconds; ReadBytes=$value.ReadBytes; WriteBytes=$value.WriteBytes;
        Success=$value.Success; ClassifiedFiles=$value.ClassifiedFiles; ArchivedFiles=$value.ArchivedFiles;
        Errors=@($value.Errors); Failure=$value.Failure; Message=$value.Result.Message;
        LastLog=[string]($value.Logs | Select-Object -Last 1)}
})
$buildPath = Join-Path $taskDirectory 'office-current-build.txt'
$build = if(Test-Path -LiteralPath $buildPath) {
    [string[]]@(Get-Content -LiteralPath $buildPath -Encoding UTF8 -Tail 7 | ForEach-Object { [string]$_ })
} else { @() }
[pscustomobject]@{Host=$env:COMPUTERNAME; Time=(Get-Date -Format o); Processes=$processes; Timings=$timings;
    CurrentBuild=$build; DiskCounters=DISK_COUNTER_EXPRESSION} | ConvertTo-Json -Depth 7 -Compress
'@
$diskExpression = if ($IncludeDiskCounters) {
    '@(Get-CimInstance Win32_PerfFormattedData_PerfDisk_PhysicalDisk | Select-Object Name, DiskReadBytesPersec, DiskWriteBytesPersec, CurrentDiskQueueLength, PercentDiskTime)'
} else { '@()' }
$script = $script.Replace('DISK_COUNTER_EXPRESSION', $diskExpression)
$result = & (Join-Path $PSScriptRoot 'Invoke-Office.ps1') -Script $script -OutputPath $OutputPath
if ($IncludeDiskCounters) {
    $state = $result | ConvertFrom-Json
    [pscustomobject]@{Time=$state.Time; Host=$state.Host; Processes=$state.Processes; DiskCounters=$state.DiskCounters} |
        ConvertTo-Json -Depth 5 -Compress | Add-Content -LiteralPath (Join-Path $PSScriptRoot 'office-perf-samples.jsonl') -Encoding utf8
}
$result
