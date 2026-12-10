[CmdletBinding()]
param(
    [string]$VMName = 'StudioReproR2',
    [string]$Root = 'D:\muse\MediaTools-studio-ui\winui\evidence\studio-repair-1210-r2\vm',
    [string]$WindowsIso = 'D:\muse\MediaTools-qa-baseline\installers\Win11_Chinese_Simplified_x64.iso'
)

$ErrorActionPreference = 'Stop'
$log = Join-Path $Root 'configure-vm.log'
function Write-Log([string]$message) {
    $line = '{0} {1}' -f (Get-Date -Format 'yyyy-MM-dd HH:mm:ss'), $message
    Add-Content -LiteralPath $log -Value $line -Encoding utf8
}

try {
    $vm = Get-VM -Name $VMName
    Write-Log "VM=$($vm.Name) state=$($vm.State) gen=$($vm.Generation) path=$($vm.Path)"

    Set-VM -Name $VMName -ProcessorCount 2
    Set-VMMemory -VMName $VMName -DynamicMemoryEnabled $false
    Write-Log 'CPU=2, dynamic memory=off'

    Set-VM -Name $VMName -AutomaticCheckpointsEnabled $false
    Write-Log 'automatic checkpoints=off'

    $answerIso = Join-Path $Root 'answer-autounattend.iso'
    $existing = @(Get-VMDvdDrive -VMName $VMName)
    if (-not ($existing | Where-Object { $_.Path -eq $WindowsIso })) {
        Add-VMDvdDrive -VMName $VMName -Path $WindowsIso | Out-Null
        Write-Log "added dvd $WindowsIso"
    }
    if (-not ($existing | Where-Object { $_.Path -eq $answerIso })) {
        Add-VMDvdDrive -VMName $VMName -Path $answerIso | Out-Null
        Write-Log "added dvd $answerIso"
    }

    $winDvd = Get-VMDvdDrive -VMName $VMName | Where-Object { $_.Path -eq $WindowsIso } | Select-Object -First 1
    if (-not $winDvd) { throw 'Windows ISO 光驱未挂上。' }
    Set-VMFirmware -VMName $VMName -FirstBootDevice $winDvd -EnableSecureBoot Off
    Write-Log 'boot order=Windows ISO first, secure boot=off'

    Start-VM -Name $VMName | Out-Null
    Start-Sleep -Seconds 3
    $vm = Get-VM -Name $VMName
    Write-Log "started state=$($vm.State) cpu=$($vm.ProcessorCount) mem=$($vm.MemoryStartup) dynamic=$($vm.DynamicMemoryEnabled)"
    Write-Log ("dvd=" + (($vm.DVDDrives | ForEach-Object { $_.Path }) -join ' | '))
}
catch {
    Write-Log ("ERROR: " + $_.Exception.ToString())
    throw
}
