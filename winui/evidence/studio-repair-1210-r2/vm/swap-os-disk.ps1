[CmdletBinding()]
param(
    [string]$VMName = 'StudioReproR2',
    [string]$Root = 'D:\muse\MediaTools-studio-ui\winui\evidence\studio-repair-1210-r2\vm'
)

$ErrorActionPreference = 'Stop'
$log = Join-Path $Root 'swap-os-disk.log'
function Write-Log([string]$message) {
    $line = '{0} {1}' -f (Get-Date -Format 'yyyy-MM-dd HH:mm:ss'), $message
    Add-Content -LiteralPath $log -Value $line -Encoding utf8
}

$vm = Get-VM -Name $VMName
if ($vm.State -ne 'Off') {
    Write-Log "stopping state=$($vm.State)"
    Stop-VM -Name $VMName -TurnOff -Force
    Start-Sleep -Seconds 2
}

$oldDisk = Join-Path $Root "$VMName.vhdx"
$newDisk = Join-Path $Root "$VMName-os.vhdx"
$answerVhd = Join-Path $Root 'answer.vhdx'
foreach ($disk in @(Get-VMHardDiskDrive -VMName $VMName)) {
    if ($disk.Path -eq $oldDisk -or $disk.Path -eq $answerVhd) {
        Remove-VMHardDiskDrive -VMName $VMName -ControllerType $disk.ControllerType -ControllerNumber $disk.ControllerNumber -ControllerLocation $disk.ControllerLocation
        Write-Log "removed $($disk.Path)"
    }
}
$existing = @(Get-VMHardDiskDrive -VMName $VMName)
if (-not ($existing | Where-Object { $_.Path -eq $newDisk })) {
    Add-VMHardDiskDrive -VMName $VMName -Path $newDisk -ControllerType SCSI -ControllerNumber 0 -ControllerLocation 0
    Write-Log "added $newDisk"
}

$osDisk = Get-VMHardDiskDrive -VMName $VMName | Where-Object { $_.Path -eq $newDisk } | Select-Object -First 1
Set-VMFirmware -VMName $VMName -FirstBootDevice $osDisk -EnableSecureBoot Off
Write-Log 'boot order=OS disk first, secure boot=off'

Start-VM -Name $VMName
Start-Sleep -Seconds 3
$vm = Get-VM -Name $VMName
Write-Log "started state=$($vm.State) uptime=$($vm.Uptime)"
