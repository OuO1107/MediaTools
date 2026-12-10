[CmdletBinding()]
param(
    [string]$VMName = 'StudioReproR2',
    [string]$Root = 'D:\muse\MediaTools-studio-ui\winui\evidence\studio-repair-1210-r2\vm',
    [string]$Path = 'C:\MediaToolsQA\evidence\run-074446'
)

$ErrorActionPreference = 'Stop'
Start-Transcript -Path (Join-Path $Root 'guest-read.log') -Force | Out-Null
try {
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
        param($path)
        if (Test-Path $path) {
            Get-ChildItem $path -Recurse -File | Select-Object FullName, Length, LastWriteTime
        }
        else { "MISSING $path" }
    } -ArgumentList $Path
    Invoke-Command -Session $session -ScriptBlock {
        param($path)
        Get-ChildItem $path -Recurse -File -ErrorAction SilentlyContinue |
            Where-Object { $_.Extension -in '.txt', '.json', '.log', '.xml' } |
            ForEach-Object {
            "===== $($_.FullName) ====="
            Get-Content -LiteralPath $_.FullName -Raw -ErrorAction SilentlyContinue
        }
    } -ArgumentList $Path
}
finally {
    Remove-PSSession $session
}
}
finally {
    Stop-Transcript | Out-Null
}
