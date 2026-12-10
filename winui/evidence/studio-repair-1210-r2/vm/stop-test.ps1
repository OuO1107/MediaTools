[CmdletBinding()]
param(
    [string]$VMName = 'StudioReproR2',
    [string]$Root = 'D:\muse\MediaTools-studio-ui\winui\evidence\studio-repair-1210-r2\vm',
    [string]$TaskName = 'StudioTest-run-074446'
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
        param($taskName)
        Stop-ScheduledTask -TaskName $taskName -ErrorAction SilentlyContinue
        Get-CimInstance Win32_Process |
            Where-Object { $_.CommandLine -match 'run-studio-test\.ps1' } |
            ForEach-Object { Stop-Process -Id $_.ProcessId -Force -ErrorAction SilentlyContinue }
        Get-Process MediaTools.WinUI -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue
        [ordered]@{
            powershell = @(Get-Process powershell -ErrorAction SilentlyContinue | Select-Object Id, SessionId)
            mediaTools = @(Get-Process MediaTools.WinUI -ErrorAction SilentlyContinue | Select-Object Id, SessionId)
        } | ConvertTo-Json -Depth 4
    } -ArgumentList $TaskName
}
finally {
    Remove-PSSession $session
}
