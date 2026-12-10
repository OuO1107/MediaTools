[CmdletBinding()]
param(
    [string]$VMName = 'StudioReproR2',
    [string]$Root = 'D:\muse\MediaTools-studio-ui\winui\evidence\studio-repair-1210-r2\vm',
    [string]$WindowsIso = 'D:\muse\MediaTools-qa-baseline\installers\Win11_Chinese_Simplified_x64.iso',
    [string]$AnswerIsoSource = 'D:\muse\MediaTools-qa-baseline\vm\answer-autounattend.iso',
    [int]$MemoryGB = 4,
    [int]$VhdGB = 64
)

$ErrorActionPreference = 'Stop'
$identity = [Security.Principal.WindowsIdentity]::GetCurrent()
$principal = [Security.Principal.WindowsPrincipal]::new($identity)
if (-not $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
    throw '必须以管理员身份运行。'
}
if (Get-VM -Name $VMName -ErrorAction SilentlyContinue) {
    throw "VM $VMName 已存在，拒绝覆盖。"
}
if (-not (Test-Path -LiteralPath $WindowsIso)) { throw "缺少 Windows ISO：$WindowsIso" }
if (-not (Test-Path -LiteralPath $AnswerIsoSource)) { throw "缺少 answer ISO：$AnswerIsoSource" }

New-Item -ItemType Directory -Force -Path $Root | Out-Null
$answerIso = Join-Path $Root 'answer-autounattend.iso'
if (-not (Test-Path -LiteralPath $answerIso)) {
    Copy-Item -LiteralPath $AnswerIsoSource -Destination $answerIso
}
$vhd = Join-Path $Root "$VMName.vhdx"
if (Test-Path -LiteralPath $vhd) { throw "VHDX 已存在，拒绝覆盖：$vhd" }

$log = Join-Path $Root 'create-vm.log'
function Write-Log([string]$message) {
    $line = '{0} {1}' -f (Get-Date -Format 'yyyy-MM-dd HH:mm:ss'), $message
    Add-Content -LiteralPath $log -Value $line -Encoding utf8
    Write-Output $line
}

Write-Log "创建动态 VHDX $vhd ($VhdGB GB)"
New-VHD -Path $vhd -SizeBytes ($VhdGB * 1GB) -Dynamic | Out-Null

Write-Log "创建 VM $VMName"
New-VM -Name $VMName -Generation 2 -MemoryStartupBytes ($MemoryGB * 1GB) -VHDPath $vhd -Path $Root | Out-Null
Set-VM -Name $VMName -ProcessorCount 2 -DynamicMemory $false -AutomaticCheckpointsEnabled $false -CheckpointType Standard

Add-VMDvdDrive -VMName $VMName -Path $WindowsIso | Out-Null
Add-VMDvdDrive -VMName $VMName -Path $answerIso | Out-Null
$winDvd = Get-VMDvdDrive -VMName $VMName | Where-Object { $_.Path -eq $WindowsIso } | Select-Object -First 1
if (-not $winDvd) { throw 'Windows ISO 光驱未挂上。' }
Set-VMFirmware -VMName $VMName -FirstBootDevice $winDvd -EnableSecureBoot Off

Write-Log '启动 VM'
Start-VM -Name $VMName | Out-Null

$status = [ordered]@{
    vm = $VMName
    root = $Root
    vhd = $vhd
    windowsIso = $WindowsIso
    answerIso = $answerIso
    memoryGB = $MemoryGB
    vhdGB = $VhdGB
    started = (Get-Date -Format 'yyyy-MM-dd HH:mm:ss zzz')
    state = (Get-VM -Name $VMName).State.ToString()
}
$status | ConvertTo-Json -Depth 4 | Set-Content -LiteralPath (Join-Path $Root 'create-vm.json') -Encoding utf8
$status | ConvertTo-Json -Depth 4
