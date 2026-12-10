[CmdletBinding()]
param(
    [string]$VMName = 'StudioReproR2',
    [string]$Root = 'D:\muse\MediaTools-studio-ui\winui\evidence\studio-repair-1210-r2\vm',
    [string]$AppDir = 'C:\MediaToolsQA\app074446'
)

$ErrorActionPreference = 'Stop'
$out = Join-Path $Root 'guest-modules.txt'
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
    $taskName = 'CheckStudioModules'
    Invoke-Command -Session $session -ScriptBlock {
        param($taskName, $appDir)
        Get-Process MediaTools.WinUI -ErrorAction SilentlyContinue | Stop-Process -Force
        $existing = Get-ScheduledTask -TaskName $taskName -ErrorAction SilentlyContinue
        if ($existing) { Unregister-ScheduledTask -TaskName $taskName -Confirm:$false }
        $action = New-ScheduledTaskAction -Execute 'cmd.exe' -Argument "/c start `"`" `"$appDir\MediaTools.WinUI.exe`""
        $principal = New-ScheduledTaskPrincipal -UserId 'qa' -LogonType Interactive -RunLevel Limited
        Register-ScheduledTask -TaskName $taskName -Action $action -Principal $principal -Force | Out-Null
        Start-ScheduledTask -TaskName $taskName
    } -ArgumentList $taskName, $AppDir
    Start-Sleep -Seconds 6
    $lines = Invoke-Command -Session $session -ScriptBlock {
        $p = Get-Process MediaTools.WinUI -ErrorAction SilentlyContinue | Select-Object -First 1
        if (-not $p) { return 'process missing' }
        $names = 'Microsoft.UI.Xaml.dll','Microsoft.UI.Xaml.Controls.dll','Microsoft.WindowsAppRuntime.dll','Microsoft.UI.Composition.OSSupport.dll','dcompi.dll','dwmcorei.dll','d3d11.dll','d3d10warp.dll','dxgi.dll'
        foreach ($name in $names) {
            $m = $p.Modules | Where-Object { $_.ModuleName -ieq $name } | Select-Object -First 1
            if ($m) { "$name=$($m.FileName)" } else { "$name=MISSING" }
        }
    }
    $lines | Set-Content -LiteralPath $out -Encoding utf8
    Invoke-Command -Session $session -ScriptBlock {
        param($taskName)
        Get-Process MediaTools.WinUI -ErrorAction SilentlyContinue | Stop-Process -Force
        Unregister-ScheduledTask -TaskName $taskName -Confirm:$false -ErrorAction SilentlyContinue
    } -ArgumentList $taskName
}
finally {
    Remove-PSSession $session
}
