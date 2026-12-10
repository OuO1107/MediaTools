[CmdletBinding()]
param(
    [string]$VMName = 'StudioReproR2',
    [string]$Root = 'D:\muse\MediaTools-studio-ui\winui\evidence\studio-repair-1210-r2\vm'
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
    $result = Invoke-Command -Session $session -ScriptBlock {
        Get-NetAdapter | Select-Object Name, Status, LinkSpeed
        Get-NetIPConfiguration | Select-Object InterfaceAlias, IPv4Address, IPv4DefaultGateway, DNSServer
        Test-NetConnection www.microsoft.com -Port 443 -InformationLevel Detailed
    } | Out-String
    Set-Content -LiteralPath (Join-Path $Root 'check-net.log') -Value $result -Encoding UTF8
    Write-Output $result
}
finally {
    Remove-PSSession $session
}
