[CmdletBinding()]
param(
    [string]$VMName = 'StudioReproR2',
    [string]$Root = 'D:\muse\MediaTools-studio-ui\winui\evidence\studio-repair-1210-r2\vm',
    [string]$WindowsIso = 'D:\muse\MediaTools-qa-baseline\installers\Win11_Chinese_Simplified_x64.iso'
)

$ErrorActionPreference = 'Stop'
$log = Join-Path $Root 'attach-answer-vhd.log'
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

$answerIso = Join-Path $Root 'answer-autounattend.iso'
foreach ($dvd in @(Get-VMDvdDrive -VMName $VMName)) {
    if ($dvd.Path -eq $answerIso) {
        Remove-VMDvdDrive -VMName $VMName -ControllerNumber $dvd.ControllerNumber -ControllerLocation $dvd.ControllerLocation
        Write-Log "removed answer DVD $($dvd.Path)"
    }
}

$answerVhd = Join-Path $Root 'answer.vhdx'
$existing = @(Get-VMHardDiskDrive -VMName $VMName)
if (-not ($existing | Where-Object { $_.Path -eq $answerVhd })) {
    Add-VMHardDiskDrive -VMName $VMName -Path $answerVhd -ControllerType SCSI -ControllerNumber 0 -ControllerLocation 2
    Write-Log "added answer VHD $answerVhd"
}

$winDvd = Get-VMDvdDrive -VMName $VMName | Where-Object { $_.Path -eq $WindowsIso } | Select-Object -First 1
Set-VMFirmware -VMName $VMName -FirstBootDevice $winDvd -EnableSecureBoot Off
Write-Log 'boot order=Windows ISO first'

Get-VMHardDiskDrive -VMName $VMName | Select-Object ControllerType,ControllerNumber,ControllerLocation,Path | Format-Table -AutoSize | Out-String | Add-Content -LiteralPath $log
Get-VMDvdDrive -VMName $VMName | Select-Object ControllerNumber,ControllerLocation,Path | Format-Table -AutoSize | Out-String | Add-Content -LiteralPath $log
