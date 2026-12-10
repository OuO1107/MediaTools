[CmdletBinding()]
param(
    [string]$VMName = 'StudioReproR2',
    [string]$Root = '[LOCAL_PATH]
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
    Invoke-Command -Session $session -ScriptBlock {
        $path = '[LOCAL_USER_PATH]
        Remove-Item -LiteralPath $path -Force -ErrorAction SilentlyContinue
        [ordered]@{ path = $path; exists = Test-Path $path } | ConvertTo-Json
    }
}
finally {
    Remove-PSSession $session
}
