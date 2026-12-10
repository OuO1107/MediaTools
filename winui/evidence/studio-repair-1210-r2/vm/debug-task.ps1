[CmdletBinding()]
param(
    [string]$VMName = 'StudioReproR2',
    [string]$Root = 'D:\muse\MediaTools-studio-ui\winui\evidence\studio-repair-1210-r2\vm',
    [string]$TaskName = 'StudioTest-run-074446'
)

$ErrorActionPreference = 'Stop'
$transcript = Join-Path $Root 'debug-task.log'
Start-Transcript -Path $transcript -Force | Out-Null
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
        param($taskName)
        $out = [ordered]@{}
        $out.harness = Get-Item 'C:\MediaToolsQA\run-studio-test.ps1' -ErrorAction SilentlyContinue | Select-Object FullName, Length
        $out.app = Get-ChildItem 'C:\MediaToolsQA\app074446' -File -ErrorAction SilentlyContinue | Select-Object -First 5 Name, Length
        $out.task = Get-ScheduledTask -TaskName $taskName -ErrorAction SilentlyContinue | Select-Object TaskName, State
        $out.actions = (Get-ScheduledTask -TaskName $taskName -ErrorAction SilentlyContinue).Actions | Select-Object Execute, Arguments, WorkingDirectory
        $out.info = Get-ScheduledTaskInfo -TaskName $taskName -ErrorAction SilentlyContinue | Select-Object LastRunTime, LastTaskResult, NextRunTime
        $out.events = @(Get-WinEvent -FilterHashtable @{ LogName = 'Microsoft-Windows-TaskScheduler/Operational'; StartTime = (Get-Date).AddMinutes(-15) } -ErrorAction SilentlyContinue |
            Where-Object { $_.Message -match [regex]::Escape($taskName) } | Select-Object -First 10 TimeCreated, Id, LevelDisplayName, Message)
        $out | ConvertTo-Json -Depth 6
    } -ArgumentList $TaskName

    Write-Output '--- direct harness run (session 0, script error probe only) ---'
    Invoke-Command -Session $session -ScriptBlock {
        & powershell.exe -NoProfile -ExecutionPolicy Bypass -File 'C:\MediaToolsQA\run-studio-test.ps1' `
            -AppDir 'C:\MediaToolsQA\app074446' -OutDir 'C:\MediaToolsQA\evidence\direct-probe' -WaitSeconds 10 2>&1 | Out-String
    }
    Invoke-Command -Session $session -ScriptBlock {
        Get-ChildItem 'C:\MediaToolsQA\evidence\direct-probe' -Recurse -ErrorAction SilentlyContinue | Select-Object FullName, Length
        if (Test-Path 'C:\MediaToolsQA\evidence\direct-probe\report.json') { Get-Content 'C:\MediaToolsQA\evidence\direct-probe\report.json' -Raw }
    }
}
finally {
    Remove-PSSession $session
}
}
finally {
    Stop-Transcript | Out-Null
}
