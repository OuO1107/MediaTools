[CmdletBinding()]
param(
    [string]$VMName = 'StudioReproR2',
    [string]$Root = 'D:\muse\MediaTools-studio-ui\winui\evidence\studio-repair-1210-r2\vm',
    [string]$HostOut = 'D:\muse\MediaTools-studio-ui\winui\evidence\studio-repair-1210-r2\vm\vm-diff-dev.json'
)

$ErrorActionPreference = 'Stop'
$log = Join-Path $Root 'run-vm-diff.log'
function Write-Log([string]$message) {
    Add-Content -LiteralPath $log -Value ('{0} {1}' -f (Get-Date -Format 'yyyy-MM-dd HH:mm:ss'), $message) -Encoding utf8
}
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
    Write-Log 'session ok'
    Copy-Item -ToSession $session -Path (Join-Path $Root 'collect-vm-diff.ps1') -Destination 'C:\MediaToolsQA\collect-vm-diff.ps1' -Force
    Write-Log 'collector copied'
    $guestOut = 'C:\MediaToolsQA\evidence\vm-diff.json'
    Invoke-Command -Session $session -ScriptBlock {
        param($guestOut)
        & powershell.exe -NoProfile -ExecutionPolicy Bypass -File 'C:\MediaToolsQA\collect-vm-diff.ps1' -Out $guestOut
    } -ArgumentList $guestOut
    Write-Log 'collector ran'
    if (Test-Path $HostOut) { Remove-Item -LiteralPath $HostOut -Force }
    Copy-Item -FromSession $session -Path $guestOut -Destination $HostOut -Force
    Write-Log ("copied to " + $HostOut)
    Get-Item -LiteralPath $HostOut | Select-Object FullName, Length, LastWriteTime
}
catch {
    Write-Log ("ERROR: " + $_.Exception.ToString())
    throw
}
finally {
    Remove-PSSession $session
}
