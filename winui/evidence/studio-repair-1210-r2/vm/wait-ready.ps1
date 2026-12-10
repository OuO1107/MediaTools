[CmdletBinding()]
param(
    [string]$VMName = 'StudioReproR2',
    [string]$Root = 'D:\muse\MediaTools-studio-ui\winui\evidence\studio-repair-1210-r2\vm',
    [string]$User = 'qa',
    [int]$TimeoutMinutes = 45
)

$ErrorActionPreference = 'Continue'
$log = Join-Path $Root 'wait-ready.log'
$ready = Join-Path $Root 'ready.json'
function Write-Log([string]$message) {
    $line = '{0} {1}' -f (Get-Date -Format 'yyyy-MM-dd HH:mm:ss'), $message
    Add-Content -LiteralPath $log -Value $line -Encoding utf8
}

Remove-Item -LiteralPath $ready -ErrorAction SilentlyContinue
$answerIso = Join-Path $Root 'answer-autounattend.iso'
$image = Get-DiskImage -ImagePath $answerIso -ErrorAction SilentlyContinue
if (-not $image -or -not $image.Attached) { Mount-DiskImage -ImagePath $answerIso -Access ReadOnly | Out-Null }
Start-Sleep -Milliseconds 500
$volume = Get-DiskImage -ImagePath $answerIso | Get-Volume
[xml]$xml = Get-Content -LiteralPath "$($volume.DriveLetter):\autounattend.xml" -Raw
Dismount-DiskImage -ImagePath $answerIso -ErrorAction SilentlyContinue
$Password = [string]$xml.unattend.settings.component.UserAccounts.LocalAccounts.LocalAccount.Password.Value
if ([string]::IsNullOrEmpty($Password)) { throw 'answer XML 里没有本地账号密码。' }
$credential = [PSCredential]::new($User, (ConvertTo-SecureString $Password -AsPlainText -Force))
$deadline = (Get-Date).AddMinutes($TimeoutMinutes)
Write-Log "waiting for $VMName, timeout=$TimeoutMinutes min"

while ((Get-Date) -lt $deadline) {
    $vm = Get-VM -Name $VMName -ErrorAction SilentlyContinue
    if (-not $vm) { Write-Log 'VM missing'; break }
    $session = $null
    try {
        $session = New-PSSession -VMName $VMName -Credential $credential -ErrorAction Stop
        $info = Invoke-Command -Session $session -ScriptBlock {
            if (-not (Test-Path 'C:\MediaToolsQA\post-install.done')) {
                if (Test-Path 'C:\MediaToolsQA\mtqa-post.ps1') {
                    & powershell.exe -NoProfile -ExecutionPolicy Bypass -File 'C:\MediaToolsQA\mtqa-post.ps1' | Out-Null
                }
                New-Item -ItemType Directory -Force -Path 'C:\MediaToolsQA' | Out-Null
                "status=OK`r`nuser=$env:USERNAME`r`ntime=$((Get-Date).ToString('s'))" |
                    Set-Content 'C:\MediaToolsQA\post-install.done' -Encoding utf8
            }
            [ordered]@{
                computer = $env:COMPUTERNAME
                user = $env:USERNAME
                done = Test-Path 'C:\MediaToolsQA\post-install.done'
                os = (Get-CimInstance Win32_OperatingSystem | Select-Object Caption, BuildNumber, Version)
                video = @(Get-CimInstance Win32_VideoController | Select-Object Name, DriverVersion, Status)
                sessionId = (Get-Process -Id $PID).SessionId
            }
        } -ErrorAction Stop
        if ($info.done) {
            $result = [ordered]@{
                vm = $VMName
                readyAt = (Get-Date -Format 'yyyy-MM-dd HH:mm:ss zzz')
                state = $vm.State.ToString()
                guest = $info
            }
            $result | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath $ready -Encoding utf8
            Write-Log "READY computer=$($info.computer) user=$($info.user) os=$($info.os.Caption) build=$($info.os.BuildNumber) video=$($info.video.Name -join ',')"
            break
        }
        Write-Log "session ok but post-install not done yet (state=$($vm.State))"
    }
    catch {
        Write-Log "not ready: $($_.Exception.Message)"
    }
    finally {
        if ($session) { Remove-PSSession $session -ErrorAction SilentlyContinue }
    }
    Start-Sleep -Seconds 30
}

if (-not (Test-Path -LiteralPath $ready)) {
    Write-Log 'TIMEOUT or VM missing'
}
