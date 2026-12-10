[CmdletBinding()]
param(
    [string]$Root = 'D:\muse\MediaTools-studio-ui\winui\evidence\studio-repair-1210-r2\vm',
    [string]$WindowsIso = 'D:\muse\MediaTools-qa-baseline\installers\Win11_Chinese_Simplified_x64.iso',
    [string]$AnswerIso = 'D:\muse\MediaTools-studio-ui\winui\evidence\studio-repair-1210-r2\vm\answer-autounattend.iso',
    [int]$ImageIndex = 4,
    [int]$VhdGB = 64
)

$ErrorActionPreference = 'Stop'
$log = Join-Path $Root 'apply-image.log'
function Write-Log([string]$message) {
    $line = '{0} {1}' -f (Get-Date -Format 'yyyy-MM-dd HH:mm:ss'), $message
    Add-Content -LiteralPath $log -Value $line -Encoding utf8
    Write-Output $line
}

$vhd = Join-Path $Root 'StudioReproR2-os.vhdx'
if (Test-Path -LiteralPath $vhd) { throw "目标 VHD 已存在，拒绝覆盖：$vhd" }

$winImage = Get-DiskImage -ImagePath $WindowsIso -ErrorAction SilentlyContinue
if (-not $winImage -or -not $winImage.Attached) { Mount-DiskImage -ImagePath $WindowsIso -Access ReadOnly | Out-Null }
$answerImage = Get-DiskImage -ImagePath $AnswerIso -ErrorAction SilentlyContinue
if (-not $answerImage -or -not $answerImage.Attached) { Mount-DiskImage -ImagePath $AnswerIso -Access ReadOnly | Out-Null }
Start-Sleep -Seconds 1
$winVolume = Get-DiskImage -ImagePath $WindowsIso | Get-Volume
$answerVolume = Get-DiskImage -ImagePath $AnswerIso | Get-Volume
$installEsd = "$($winVolume.DriveLetter):\sources\install.esd"
$answerXml = "$($answerVolume.DriveLetter):\autounattend.xml"
$postScript = "$($answerVolume.DriveLetter):\mtqa-post.ps1"
if (-not (Test-Path -LiteralPath $installEsd)) { throw "缺少 $installEsd" }

Write-Log "创建 $vhd ($VhdGB GB)"
New-VHD -Path $vhd -SizeBytes ($VhdGB * 1GB) -Dynamic | Out-Null
$disk = Mount-VHD -Path $vhd -Passthru
try {
    Initialize-Disk -Number $disk.DiskNumber -PartitionStyle GPT -ErrorAction Stop
    $efi = New-Partition -DiskNumber $disk.DiskNumber -Size 300MB -GptType '{c12a7328-f81f-11d2-ba4b-00a0c93ec93b}' -AssignDriveLetter
    Format-Volume -Partition $efi -FileSystem FAT32 -NewFileSystemLabel 'System' -Confirm:$false | Out-Null
    $msr = New-Partition -DiskNumber $disk.DiskNumber -Size 16MB -GptType '{e3c9e316-0b5c-4db8-817d-f92df00215ae}'
    $windows = New-Partition -DiskNumber $disk.DiskNumber -UseMaximumSize -AssignDriveLetter
    Format-Volume -Partition $windows -FileSystem NTFS -NewFileSystemLabel 'Windows' -Confirm:$false | Out-Null
    $efiLetter = "$($efi.DriveLetter):"
    $windowsLetter = "$($windows.DriveLetter):"
    Write-Log "EFI=$efiLetter Windows=$windowsLetter"

    $scratch = Join-Path $Root 'dism-scratch'
    New-Item -ItemType Directory -Force -Path $scratch | Out-Null
    Write-Log "DISM apply index=$ImageIndex"
    & dism.exe /Apply-Image /ImageFile:$installEsd /Index:$ImageIndex /ApplyDir:$windowsLetter\ /ScratchDir:$scratch
    if ($LASTEXITCODE -ne 0) { throw "DISM Apply-Image 失败：$LASTEXITCODE" }
    Write-Log 'DISM apply done'

    Write-Log 'bcdboot'
    & bcdboot.exe "$windowsLetter\Windows" /s $efiLetter /f UEFI
    if ($LASTEXITCODE -ne 0) { throw "bcdboot 失败：$LASTEXITCODE" }
    Write-Log 'bcdboot done'

    $panther = Join-Path "$windowsLetter\" 'Windows\Panther'
    New-Item -ItemType Directory -Force -Path $panther | Out-Null
    $xml = Get-Content -LiteralPath $answerXml -Raw
    $xml = $xml -replace '<ComputerName>MediaToolsQA</ComputerName>', '<ComputerName>StudioReproR2</ComputerName>'
    $xml = $xml -replace 'cmd /c for %i in \(D E F G H I J\) do @if exist %i:\\mtqa-post\.ps1 powershell -NoProfile -WindowStyle Hidden -ExecutionPolicy Bypass -File %i:\\mtqa-post\.ps1',
        'powershell -NoProfile -WindowStyle Hidden -ExecutionPolicy Bypass -File C:\MediaToolsQA\mtqa-post.ps1'
    Set-Content -LiteralPath (Join-Path $panther 'unattend.xml') -Value $xml -Encoding UTF8
    $qaDir = Join-Path "$windowsLetter\" 'MediaToolsQA'
    New-Item -ItemType Directory -Force -Path $qaDir | Out-Null
    Copy-Item -LiteralPath $postScript -Destination (Join-Path $qaDir 'mtqa-post.ps1')
    Write-Log 'unattend.xml + post script staged'
}
finally {
    Dismount-VHD -Path $vhd
    Dismount-DiskImage -ImagePath $WindowsIso -ErrorAction SilentlyContinue
    Dismount-DiskImage -ImagePath $AnswerIso -ErrorAction SilentlyContinue
}
Write-Log "done: $vhd"
