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
        $task = Get-ScheduledTask -TaskName StudioUpdateInstall -ErrorAction SilentlyContinue
        $info = Get-ScheduledTaskInfo -TaskName StudioUpdateInstall -ErrorAction SilentlyContinue
        $file = Get-Item 'C:\MediaToolsQA\evidence\update-result.json' -ErrorAction SilentlyContinue
        [ordered]@{
            task = if ($task) { $task.State.ToString() } else { 'missing' }
            actions = if ($task) { $task.Actions | Select-Object Execute, Arguments } else { $null }
            info = if ($info) { $info | Select-Object LastRunTime, LastTaskResult } else { $null }
            file = if ($file) { $file | Select-Object Length, LastWriteTime } else { $null }
            processes = @(Get-CimInstance Win32_Process | Where-Object { $_.CommandLine -match 'guest-update\.ps1' } | Select-Object ProcessId, CommandLine)
            updateProcesses = @(Get-Process TiWorker, TrustedInstaller, MoUsoCoreWorker, wuauclt -ErrorAction SilentlyContinue | Select-Object Id, ProcessName, CPU)
            download = @(Get-ChildItem 'C:\Windows\SoftwareDistribution\Download' -Recurse -File -ErrorAction SilentlyContinue | Measure-Object Length -Sum | Select-Object Count, Sum)
            content = if ($file) { [System.IO.File]::ReadAllText('C:\MediaToolsQA\evidence\update-result.json') } else { $null }
        } | ConvertTo-Json -Depth 6
    }
    Set-Content -LiteralPath (Join-Path $Root 'update-state.json') -Value $result -Encoding UTF8
    Write-Output $result
}
finally {
    Remove-PSSession $session
}
