[CmdletBinding()]
param(
    [string]$VMName = 'StudioReproR2',
    [string]$Root = 'D:\muse\MediaTools-studio-ui\winui\evidence\studio-repair-1210-r2\vm',
    [string]$Zip = 'D:\muse\MediaTools-studio-ui\winui\evidence\studio-repair-1210-r2\vm\studio-074446.zip',
    [string]$Harness = 'D:\muse\MediaTools-studio-ui\winui\evidence\studio-repair-1210-r2\vm\run-studio-test.ps1',
    [string]$GuestZip = 'C:\MediaToolsQA\studio.zip',
    [string]$GuestApp = 'C:\MediaToolsQA\app074446',
    [switch]$SkipZip
)

$ErrorActionPreference = 'Stop'
$log = Join-Path $Root 'copy-to-guest.log'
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
if ([string]::IsNullOrEmpty($password)) { throw 'answer XML 里没有本地账号密码。' }

$credential = [PSCredential]::new('qa', (ConvertTo-SecureString $password -AsPlainText -Force))
$session = New-PSSession -VMName $VMName -Credential $credential
try {
    Write-Log "session ok, copying $Zip"
    Invoke-Command -Session $session -ScriptBlock {
        New-Item -ItemType Directory -Force -Path 'C:\MediaToolsQA' | Out-Null
    }
    if (-not $SkipZip) {
        Copy-Item -ToSession $session -Path $Zip -Destination $GuestZip -Force
        Write-Log 'zip copied'
    }
    Copy-Item -ToSession $session -Path $Harness -Destination 'C:\MediaToolsQA\run-studio-test.ps1' -Force
    Write-Log 'harness copied'
    if (-not $SkipZip) {
        Invoke-Command -Session $session -ScriptBlock {
            param($zip, $app)
            if (Test-Path $app) { Remove-Item -LiteralPath $app -Recurse -Force }
            Expand-Archive -LiteralPath $zip -DestinationPath $app -Force
            Remove-Item -LiteralPath $zip -Force
            $files = Get-ChildItem $app -Recurse -File
            [ordered]@{ app = $app; files = $files.Count; bytes = ($files | Measure-Object Length -Sum).Sum }
        } -ArgumentList $GuestZip, $GuestApp | ConvertTo-Json -Depth 4 | Add-Content -LiteralPath $log -Encoding utf8
        Write-Log 'expanded'
    }
}
finally {
    Remove-PSSession $session
}
