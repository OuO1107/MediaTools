[CmdletBinding()]
param(
    [string]$VMName = 'StudioReproR2',
    [string]$Root = 'D:\muse\MediaTools-studio-ui\winui\evidence\studio-repair-1210-r2\vm',
    [string]$Installer = 'D:\muse\MediaTools-studio-ui\winui\evidence\studio-repair-1210-r2\vm\windowsappruntimeinstall-2.7.2-x64.exe',
    [string]$GuestInstaller = 'C:\MediaToolsQA\windowsappruntimeinstall.exe'
)

$ErrorActionPreference = 'Stop'
$log = Join-Path $Root 'install-runtime.log'
function Write-Log([string]$message) {
    $line = '{0} {1}' -f (Get-Date -Format 'yyyy-MM-dd HH:mm:ss'), $message
    Add-Content -LiteralPath $log -Value $line -Encoding utf8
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
    $before = Invoke-Command -Session $session -ScriptBlock {
        Get-AppxPackage | Where-Object { $_.Name -like '*WindowsAppRuntime*' } | Select-Object Name, Version, PackageFullName
    }
    Write-Log ("before: " + (($before | ForEach-Object { "$($_.Name)=$($_.Version)" }) -join '; '))

    Copy-Item -ToSession $session -Path $Installer -Destination $GuestInstaller -Force
    Write-Log 'installer copied'

    $taskName = 'InstallWinAppRuntime272'
    $start = Invoke-Command -Session $session -ScriptBlock {
        param($taskName, $guestInstaller)
        $existing = Get-ScheduledTask -TaskName $taskName -ErrorAction SilentlyContinue
        if ($existing) { Unregister-ScheduledTask -TaskName $taskName -Confirm:$false }
        $action = New-ScheduledTaskAction -Execute 'cmd.exe' -Argument "/c `"$guestInstaller`" --quiet > C:\MediaToolsQA\runtime-install.log 2>&1"
        $principal = New-ScheduledTaskPrincipal -UserId 'qa' -LogonType Interactive -RunLevel Highest
        $settings = New-ScheduledTaskSettingsSet -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries -ExecutionTimeLimit (New-TimeSpan -Minutes 10)
        Register-ScheduledTask -TaskName $taskName -Action $action -Principal $principal -Settings $settings -Force | Out-Null
        Start-ScheduledTask -TaskName $taskName
        'started'
    } -ArgumentList $taskName, $GuestInstaller
    Write-Log "installer task: $start"

    $deadline = (Get-Date).AddSeconds(240)
    while ((Get-Date) -lt $deadline) {
        Start-Sleep -Seconds 5
        $state = Invoke-Command -Session $session -ScriptBlock {
            param($taskName)
            $task = Get-ScheduledTask -TaskName $taskName -ErrorAction SilentlyContinue
            $info = Get-ScheduledTaskInfo -TaskName $taskName -ErrorAction SilentlyContinue
            [ordered]@{
                state = if ($task) { $task.State.ToString() } else { 'missing' }
                result = if ($info) { $info.LastTaskResult } else { $null }
            }
        } -ArgumentList $taskName
        Write-Log ("poll: " + ($state | ConvertTo-Json -Compress))
        if ($state.state -eq 'Ready') { break }
    }

    $after = Invoke-Command -Session $session -ScriptBlock {
        Get-AppxPackage | Where-Object { $_.Name -like '*WindowsAppRuntime*' } | Select-Object Name, Version, PackageFullName
        if (Test-Path 'C:\MediaToolsQA\runtime-install.log') { Get-Content 'C:\MediaToolsQA\runtime-install.log' -Tail 20 }
    }
    $after | Format-List | Out-String | Add-Content -LiteralPath $log -Encoding utf8
    Write-Log ("after: " + (($after | Where-Object { $_.Name } | ForEach-Object { "$($_.Name)=$($_.Version)" }) -join '; '))

    Invoke-Command -Session $session -ScriptBlock {
        param($taskName)
        Unregister-ScheduledTask -TaskName $taskName -Confirm:$false -ErrorAction SilentlyContinue
    } -ArgumentList $taskName
}
finally {
    Remove-PSSession $session
}
