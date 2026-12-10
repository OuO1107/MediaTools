[CmdletBinding()]
param(
    [string]$VMName = 'StudioReproR2',
    [string]$Out = 'D:\muse\MediaTools-studio-ui\winui\evidence\studio-repair-1210-r2\vm\console.png',
    [int]$Width = 1024,
    [int]$Height = 768
)

$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Drawing
$vmms = Get-CimInstance -Namespace root\virtualization\v2 -ClassName Msvm_VirtualSystemManagementService
$vm = Get-CimInstance -Namespace root\virtualization\v2 -ClassName Msvm_ComputerSystem -Filter "ElementName='$VMName'"
if (-not $vm) { throw "找不到 VM $VMName" }
$result = Invoke-CimMethod -InputObject $vmms -MethodName GetVirtualSystemThumbnailImage -Arguments @{
    TargetSystem = $vm
    WidthPixels  = [uint16]$Width
    HeightPixels = [uint16]$Height
}
if ($result.ReturnValue -ne 0) { throw "GetVirtualSystemThumbnailImage 返回 $($result.ReturnValue)" }
$data = [byte[]]$result.ImageData
if ($data.Length -lt ($Width * $Height * 2)) { throw "缩略图数据不足：$($data.Length) 字节" }
$bitmap = [System.Drawing.Bitmap]::new($Width, $Height, [System.Drawing.Imaging.PixelFormat]::Format24bppRgb)
for ($y = 0; $y -lt $Height; $y++) {
    for ($x = 0; $x -lt $Width; $x++) {
        $offset = (($y * $Width) + $x) * 2
        $value = [int]$data[$offset] -bor ([int]$data[$offset + 1] -shl 8)
        $r = (($value -shr 11) -band 0x1F) * 255 / 31
        $g = (($value -shr 5) -band 0x3F) * 255 / 63
        $b = ($value -band 0x1F) * 255 / 31
        $bitmap.SetPixel($x, $y, [System.Drawing.Color]::FromArgb([int]$r, [int]$g, [int]$b))
    }
}
$bitmap.Save($Out, [System.Drawing.Imaging.ImageFormat]::Png)
$bitmap.Dispose()
Write-Output $Out
