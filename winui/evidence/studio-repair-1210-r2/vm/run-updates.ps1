[CmdletBinding()]
param(
    [string]$VMName = 'StudioReproR2',
    [string]$Root = 'D:\muse\MediaTools-studio-ui\winui\evidence\studio-repair-1210-r2\vm',
    [ValidateSet('search', 'install')][string]$Mode = 'install'
)

$ErrorActionPreference = 'Stop'
$searchOnly = $Mode -eq 'search'
$log = Join-Path $Root 'run-updates.log'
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
    Write-Log ("mode: " + $Mode)
    Copy-Item -ToSession $session -Path (Join-Path $Root 'guest-update.ps1') -Destination 'C:\MediaToolsQA\guest-update.ps1' -Force
    Write-Log 'guest script copied'
    if ($searchOnly) { $taskName = 'StudioUpdateSearch' }
    else { $taskName = 'StudioUpdateInstall' }
    $result = Invoke-Command -Session $session -ScriptBlock {
        param($taskName, $mode)
        $existing = Get-ScheduledTask -TaskName $taskName -ErrorAction SilentlyContinue
        if ($existing) { Unregister-ScheduledTask -TaskName $taskName -Confirm:$false }
        Remove-Item 'C:\MediaToolsQA\evidence\update-result.json' -Force -ErrorAction SilentlyContinue
        $argument = '-NoProfile -ExecutionPolicy Bypass -File C:\MediaToolsQA\guest-update.ps1 -Mode ' + $mode
        $action = New-ScheduledTaskAction -Execute 'powershell.exe' -Argument $argument
        $principal = New-ScheduledTaskPrincipal -UserId 'qa' -LogonType Interactive -RunLevel Highest
        $settings = New-ScheduledTaskSettingsSet -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries -ExecutionTimeLimit (New-TimeSpan -Minutes 90)
        Register-ScheduledTask -TaskName $taskName -Action $action -Principal $principal -Settings $settings -Force | Out-Null
        Start-ScheduledTask -TaskName $taskName
        'started'
    } -ArgumentList $taskName, $Mode
    Write-Log ("task: " + $result)
    Write-Output $result

    $deadline = (Get-Date).AddMinutes(95)
    while ((Get-Date) -lt $deadline) {
        Start-Sleep -Seconds 15
        $state = Invoke-Command -Session $session -ScriptBlock {
            param($taskName)
            $task = Get-ScheduledTask -TaskName $taskName -ErrorAction SilentlyContinue
            $info = Get-ScheduledTaskInfo -TaskName $taskName -ErrorAction SilentlyContinue
            [ordered]@{
                state = if ($task) { $task.State.ToString() } else { 'missing' }
                result = if ($info) { $info.LastTaskResult } else { $null }
                done = Test-Path 'C:\MediaToolsQA\evidence\update-result.json'
            }
        } -ArgumentList $taskName
        Write-Log ("poll: " + ($state | ConvertTo-Json -Compress))
        Write-Output ($state | ConvertTo-Json -Compress)
        if ($state.done) { break }
    }

    if ($searchOnly) { $hostOut = Join-Path $Root 'update-search.json' }
    else { $hostOut = Join-Path $Root 'update-install.json' }
    if (Test-Path $hostOut) { Remove-Item -LiteralPath $hostOut -Force }
    Copy-Item -FromSession $session -Path 'C:\MediaToolsQA\evidence\update-result.json' -Destination $hostOut -Force
    Write-Log ("result copied: " + $hostOut)
    Get-Item -LiteralPath $hostOut | Select-Object FullName, Length, LastWriteTime

    Invoke-Command -Session $session -ScriptBlock {
        param($taskName)
        Unregister-ScheduledTask -TaskName $taskName -Confirm:$false -ErrorAction SilentlyContinue
    } -ArgumentList $taskName
}
catch {
    Write-Log ("ERROR: " + $_.Exception.ToString())
    throw
}
finally {
    Remove-PSSession $session
}
