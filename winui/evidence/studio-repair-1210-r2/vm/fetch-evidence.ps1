[CmdletBinding()]
param(
    [string]$VMName = 'StudioReproR2',
    [string]$Root = 'D:\muse\MediaTools-studio-ui\winui\evidence\studio-repair-1210-r2\vm',
    [string]$GuestPath = 'C:\MediaToolsQA\evidence\run-074446',
    [string]$HostPath = 'D:\muse\MediaTools-studio-ui\winui\evidence\studio-repair-1210-r2\vm\guest-evidence\run-074446'
)

$ErrorActionPreference = 'Stop'
$answerIso = Join-Path $Root 'answer-autounattend.iso'
$image = Get-DiskImage -ImagePath $answerIso -ErrorAction SilentlyContinue
if (-not $image -or -not $image.Attached) { Mount-DiskImage -ImagePath $answerIso -Access ReadOnly | Out-Null }
Start-Sleep -Milliseconds 500
$volume = Get-DiskImage -ImagePath $answerIso | Get-Volume
[xml]$xml = Get-Content -LiteralPath "$($volume.DriveLetter):\autounattend.xml" -Raw
Dismount-DiskImage -ImagePath $answerIso -ErrorAction SilentlyContinue
$password = [string]$xml.unattend.settings.component.UserAccounts.LocalAccounts.LocalAccount.Password.Value
$credential = [PSCredential]::new('qa', (ConvertTo-SecureString $password -AsPlainText -Force))
$session = New-PSSession -VMName $VMName -Credential $credential
try {
    if (Test-Path $HostPath) { Remove-Item -LiteralPath $HostPath -Recurse -Force }
    New-Item -ItemType Directory -Force -Path (Split-Path $HostPath) | Out-Null
    Copy-Item -FromSession $session -Path $GuestPath -Destination $HostPath -Recurse -Force
    Get-ChildItem $HostPath -Recurse -File | Select-Object FullName, Length, LastWriteTime
}
finally {
    Remove-PSSession $session
}
