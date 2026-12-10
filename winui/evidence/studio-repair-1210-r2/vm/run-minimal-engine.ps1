[CmdletBinding()]
param(
    [string]$VMName = 'StudioReproR2',
    [string]$Root = 'D:\muse\MediaTools-studio-ui\winui\evidence\studio-repair-1210-r2\vm',
    [string]$Engine = 'System',
    [string]$AppDir = 'C:\MediaToolsQA\minimal'
)

$ErrorActionPreference = 'Stop'
$log = Join-Path $Root 'minimal-engine-run.log'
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
    $taskName = 'MinimalEngineTest'
    $result = Invoke-Command -Session $session -ScriptBlock {
        param($taskName, $engine, $appDir)
        Get-Process Minimal.WinUI -ErrorAction SilentlyContinue | Stop-Process -Force
        $existing = Get-ScheduledTask -TaskName $taskName -ErrorAction SilentlyContinue
        if ($existing) { Unregister-ScheduledTask -TaskName $taskName -Confirm:$false }
        $argument = "/c set MINIMAL_COMPOSITION_ENGINE=$engine&& `"$appDir\Minimal.WinUI.exe`""
        $action = New-ScheduledTaskAction -Execute 'cmd.exe' -Argument $argument
        $principal = New-ScheduledTaskPrincipal -UserId 'qa' -LogonType Interactive -RunLevel Limited
        $settings = New-ScheduledTaskSettingsSet -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries -ExecutionTimeLimit (New-TimeSpan -Minutes 2)
        Register-ScheduledTask -TaskName $taskName -Action $action -Principal $principal -Settings $settings -Force | Out-Null
        Start-ScheduledTask -TaskName $taskName
        'started'
    } -ArgumentList $taskName, $Engine, $AppDir
    Write-Log "task: $result"
    Start-Sleep -Seconds 8
    $observed = Invoke-Command -Session $session -ScriptBlock {
        param($taskName, $appDir)
        $logPath = Join-Path $appDir 'minimal-engine.log'
        [ordered]@{
            engineLog = if (Test-Path $logPath) { Get-Content -LiteralPath $logPath -Raw } else { $null }
            process = @(Get-Process Minimal.WinUI -ErrorAction SilentlyContinue | Select-Object Id, SessionId, MainWindowTitle)
            task = Get-ScheduledTask -TaskName $taskName -ErrorAction SilentlyContinue | Select-Object State
        } | ConvertTo-Json -Depth 5
    } -ArgumentList $taskName, $AppDir
    $observed | Add-Content -LiteralPath $log -Encoding utf8
    Write-Log ("observed: " + $observed)
    Invoke-Command -Session $session -ScriptBlock {
        param($taskName)
        Get-Process Minimal.WinUI -ErrorAction SilentlyContinue | Stop-Process -Force
        Unregister-ScheduledTask -TaskName $taskName -Confirm:$false -ErrorAction SilentlyContinue
    } -ArgumentList $taskName
}
finally {
    Remove-PSSession $session
}
