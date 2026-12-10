[CmdletBinding()]
param(
    [string]$VMName = 'StudioReproR2',
    [string]$Root = 'D:\muse\MediaTools-studio-ui\winui\evidence\studio-repair-1210-r2\vm',
    [string]$GuestApp = 'C:\MediaToolsQA\app074446',
    [string]$RunName = 'run-074446',
    [ValidateSet('Highest', 'Limited')][string]$RunLevel = 'Highest',
    [switch]$TransparencyOff,
    [switch]$NoPin,
    [int]$TimeoutSeconds = 180
)

$ErrorActionPreference = 'Stop'
$log = Join-Path $Root "run-test-$RunName.log"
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

$guestOut = "C:\MediaToolsQA\evidence\$RunName"
$taskName = "StudioTest-$RunName"
$session = New-PSSession -VMName $VMName -Credential $credential
try {
    Write-Log "session ok, app=$GuestApp out=$guestOut"
    $result = Invoke-Command -Session $session -ScriptBlock {
        param($taskName, $guestApp, $guestOut, $runLevel, $transparencyOff, $noPin)
        if ($transparencyOff) {
            Set-ItemProperty -Path 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize' -Name EnableTransparency -Value 0 -Type DWord -Force
        }
        $existing = Get-ScheduledTask -TaskName $taskName -ErrorAction SilentlyContinue
        if ($existing) { Unregister-ScheduledTask -TaskName $taskName -Confirm:$false }
        if (Test-Path $guestOut) { Remove-Item -LiteralPath $guestOut -Recurse -Force }
        New-Item -ItemType Directory -Force -Path $guestOut | Out-Null
        $action = New-ScheduledTaskAction -Execute 'powershell.exe' -Argument (
            '-NoProfile -ExecutionPolicy Bypass -File C:\MediaToolsQA\run-studio-test.ps1 ' +
            "-AppDir `"$guestApp`" -OutDir `"$guestOut`" -WaitSeconds 25" +
            $(if ($noPin) { ' -NoPin' } else { '' }))
        $principal = New-ScheduledTaskPrincipal -UserId 'qa' -LogonType Interactive -RunLevel $runLevel
        $settings = New-ScheduledTaskSettingsSet -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries -ExecutionTimeLimit (New-TimeSpan -Minutes 5)
        Register-ScheduledTask -TaskName $taskName -Action $action -Principal $principal -Settings $settings -Force | Out-Null
        Start-ScheduledTask -TaskName $taskName
        [ordered]@{ task = $taskName; started = $true }
    } -ArgumentList $taskName, $GuestApp, $guestOut, $RunLevel, [bool]$TransparencyOff, [bool]$NoPin
    Write-Log ("task started: " + ($result | ConvertTo-Json -Compress))

    $done = $false
    $deadline = (Get-Date).AddSeconds($TimeoutSeconds)
    while ((Get-Date) -lt $deadline) {
        Start-Sleep -Seconds 5
        $state = Invoke-Command -Session $session -ScriptBlock {
            param($taskName, $guestOut)
            $task = Get-ScheduledTask -TaskName $taskName -ErrorAction SilentlyContinue
            $info = Get-ScheduledTaskInfo -TaskName $taskName -ErrorAction SilentlyContinue
            $proc = Get-Process MediaTools.WinUI -ErrorAction SilentlyContinue | Select-Object -First 1
            [ordered]@{
                state = if ($task) { $task.State.ToString() } else { 'missing' }
                lastResult = if ($info) { $info.LastTaskResult } else { $null }
                done = Test-Path (Join-Path $guestOut 'done.txt')
                processSession = if ($proc) { $proc.SessionId } else { $null }
            }
        } -ArgumentList $taskName, $guestOut
        Write-Log ("poll: " + ($state | ConvertTo-Json -Compress))
        if ($state.done) { $done = $true; break }
    }
    if (-not $done) { Write-Log 'TIMEOUT waiting for done.txt' }

    $hostOut = Join-Path $Root "guest-evidence\$RunName"
    if (Test-Path $hostOut) { Remove-Item -LiteralPath $hostOut -Recurse -Force }
    New-Item -ItemType Directory -Force -Path (Split-Path $hostOut) | Out-Null
    Copy-Item -FromSession $session -Path $guestOut -Destination $hostOut -Recurse -Force
    Write-Log "evidence copied to $hostOut"

    Invoke-Command -Session $session -ScriptBlock {
        param($taskName)
        Unregister-ScheduledTask -TaskName $taskName -Confirm:$false -ErrorAction SilentlyContinue
    } -ArgumentList $taskName
}
finally {
    Remove-PSSession $session
}
