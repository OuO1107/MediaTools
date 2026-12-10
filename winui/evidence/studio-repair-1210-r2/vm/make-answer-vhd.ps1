[CmdletBinding()]
param(
    [string]$Root = 'D:\muse\MediaTools-studio-ui\winui\evidence\studio-repair-1210-r2\vm',
    [string]$AnswerIso = 'D:\muse\MediaTools-studio-ui\winui\evidence\studio-repair-1210-r2\vm\answer-autounattend.iso'
)

$ErrorActionPreference = 'Stop'
$vhd = Join-Path $Root 'answer.vhdx'
if (Test-Path -LiteralPath $vhd) { Remove-Item -LiteralPath $vhd -Force }

$image = Get-DiskImage -ImagePath $AnswerIso -ErrorAction SilentlyContinue
if (-not $image -or -not $image.Attached) { Mount-DiskImage -ImagePath $AnswerIso -Access ReadOnly | Out-Null }
Start-Sleep -Milliseconds 500
$volume = Get-DiskImage -ImagePath $AnswerIso | Get-Volume
$source = "$($volume.DriveLetter):"

New-VHD -Path $vhd -SizeBytes 64MB -Dynamic | Out-Null
$disk = Mount-VHD -Path $vhd -Passthru
try {
    Initialize-Disk -Number $disk.DiskNumber -PartitionStyle MBR -ErrorAction Stop
    $partition = New-Partition -DiskNumber $disk.DiskNumber -UseMaximumSize -AssignDriveLetter
    Format-Volume -Partition $partition -FileSystem FAT32 -NewFileSystemLabel 'ANSWER' -Confirm:$false | Out-Null
    $target = "$($partition.DriveLetter):"
    Copy-Item -LiteralPath (Join-Path $source 'autounattend.xml') -Destination $target
    Copy-Item -LiteralPath (Join-Path $source 'mtqa-post.ps1') -Destination $target
    Write-Output "answer VHD ready: $vhd -> $target"
    Get-ChildItem $target | Select-Object Name,Length | Format-Table -AutoSize
}
finally {
    Dismount-VHD -Path $vhd
    Dismount-DiskImage -ImagePath $AnswerIso -ErrorAction SilentlyContinue
}
