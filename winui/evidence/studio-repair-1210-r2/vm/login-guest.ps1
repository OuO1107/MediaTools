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
if ([string]::IsNullOrEmpty($password)) { throw 'answer XML 里没有本地账号密码。' }

$cimVm = Get-CimInstance -Namespace root\virtualization\v2 -ClassName Msvm_ComputerSystem -Filter "ElementName='$VMName'"
$keyboard = Get-CimAssociatedInstance -InputObject $cimVm -ResultClassName Msvm_Keyboard
if (-not $keyboard) { throw '找不到 Msvm_Keyboard。' }
$typed = Invoke-CimMethod -InputObject $keyboard -MethodName TypeText -Arguments @{ AsciiText = $password }
Start-Sleep -Milliseconds 500
$enter = Invoke-CimMethod -InputObject $keyboard -MethodName TypeKey -Arguments @{ KeyCode = [uint16]13 }
[ordered]@{ typed = $typed.ReturnValue; enter = $enter.ReturnValue; at = (Get-Date -Format 'yyyy-MM-dd HH:mm:ss') } | ConvertTo-Json
