[CmdletBinding()]
param(
    [string]$VMName = 'StudioReproR2',
    [string]$Root = 'D:\muse\MediaTools-studio-ui\winui\evidence\studio-repair-1210-r2\vm'
)

$ErrorActionPreference = 'Stop'
$log = Join-Path $Root 'boot-iso.log'
function Write-Log([string]$message) {
    $line = '{0} {1}' -f (Get-Date -Format 'yyyy-MM-dd HH:mm:ss'), $message
    Add-Content -LiteralPath $log -Value $line -Encoding utf8
}

try {
    $vm = Get-VM -Name $VMName
    if ($vm.State -ne 'Off') {
        Write-Log "stopping state=$($vm.State)"
        Stop-VM -Name $VMName -TurnOff -Force
        Start-Sleep -Seconds 2
    }
    Start-VM -Name $VMName
    Write-Log 'started, waiting for boot prompt'
    Start-Sleep -Seconds 2
    $cimVm = Get-CimInstance -Namespace root\virtualization\v2 -ClassName Msvm_ComputerSystem -Filter "ElementName='$VMName'"
    $keyboard = Get-CimAssociatedInstance -InputObject $cimVm -ResultClassName Msvm_Keyboard
    if (-not $keyboard) { throw '找不到 Msvm_Keyboard。' }
    for ($i = 0; $i -lt 8; $i++) {
        $result = Invoke-CimMethod -InputObject $keyboard -MethodName TypeKey -Arguments @{ KeyCode = [uint16]13 }
        Write-Log "TypeKey Enter #$i return=$($result.ReturnValue)"
        Start-Sleep -Milliseconds 700
    }
    Start-Sleep -Seconds 8
    $vhd = Get-Item -LiteralPath (Join-Path $Root "$VMName.vhdx")
    $vm = Get-VM -Name $VMName
    Write-Log "after keys state=$($vm.State) uptime=$($vm.Uptime) vhdBytes=$($vhd.Length) vhdTime=$($vhd.LastWriteTime)"
}
catch {
    Write-Log ("ERROR: " + $_.Exception.ToString())
    throw
}
