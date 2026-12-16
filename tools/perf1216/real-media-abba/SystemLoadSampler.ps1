param([Parameter(Mandatory)][string]$OutputPath, [Parameter(Mandatory)][string]$StopPath)
$ErrorActionPreference = 'Stop'
$utf8 = [Text.UTF8Encoding]::new($false)
while (-not (Test-Path -LiteralPath $StopPath)) {
    $sample = [ordered]@{ at = [DateTimeOffset]::UtcNow.ToString('o'); cpu = $null; disk = $null; physical_disk = $null }
    try {
        $cpu = Get-CimInstance Win32_PerfFormattedData_PerfOS_Processor -Filter "Name='_Total'" -ErrorAction Stop
        $disk = Get-CimInstance Win32_PerfFormattedData_PerfDisk_LogicalDisk -ErrorAction Stop |
            Where-Object { $_.Name -eq 'D:' } | Select-Object -First 1
        $physical = Get-CimInstance Win32_PerfFormattedData_PerfDisk_PhysicalDisk -ErrorAction Stop |
            Where-Object { $_.Name -match ' D:' } | Select-Object -First 1
        $sample.cpu = [ordered]@{ busy_percent = $cpu.PercentProcessorTime; user_percent = $cpu.PercentUserTime; privileged_percent = $cpu.PercentPrivilegedTime }
        if ($disk) {
            $sample.disk = [ordered]@{ name = $disk.Name; read_bytes_per_sec = $disk.DiskReadBytesPersec;
                write_bytes_per_sec = $disk.DiskWriteBytesPersec; busy_percent = $disk.PercentDiskTime;
                queue_length = $disk.CurrentDiskQueueLength }
        }
        if ($physical) {
            $sample.physical_disk = [ordered]@{ name = $physical.Name; read_bytes_per_sec = $physical.DiskReadBytesPersec;
                write_bytes_per_sec = $physical.DiskWriteBytesPersec; busy_percent = $physical.PercentDiskTime;
                queue_length = $physical.CurrentDiskQueueLength }
        }
    } catch { $sample.error = $_.Exception.Message }
    [IO.File]::AppendAllText($OutputPath, (($sample | ConvertTo-Json -Compress) + [Environment]::NewLine), $utf8)
    Start-Sleep -Milliseconds 250
}
