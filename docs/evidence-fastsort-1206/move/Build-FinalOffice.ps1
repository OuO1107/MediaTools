$ErrorActionPreference = 'Stop'
$expected = [Convert]::ToBase64String([Text.Encoding]::UTF8.GetBytes((Get-Content -LiteralPath (Join-Path $PSScriptRoot 'source-hashes-local-final.json') -Raw)))
$script = @'
$taskDirectory='D:\muse\MediaTools-fastsort-1206'
$source=Join-Path $taskDirectory 'move'
$expected=[Text.Encoding]::UTF8.GetString([Convert]::FromBase64String('EXPECTED_VALUE')) | ConvertFrom-Json
$comparison=foreach($item in $expected){
    $actual=(Get-FileHash -LiteralPath (Join-Path $source $item.File)).Hash
    [pscustomobject]@{File=$item.File;Expected=$item.Hash;Actual=$actual;Equal=($actual -eq $item.Hash)}
}
$comparison | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $taskDirectory 'move-final-source-comparison.json') -Encoding utf8
if(@($comparison | Where-Object {!$_.Equal}).Count -ne 0){throw '更新后源码不一致，不允许继续构建或用旧产物计时。'}
Push-Location $source
try{
    & 'C:\Program Files\dotnet\dotnet.exe' build winui\MediaTools.WinUI.sln -c Debug -p:Platform=x64 --nologo -v:minimal 2>&1 | Tee-Object -FilePath (Join-Path $taskDirectory 'office-move-final-build.txt')
    if($LASTEXITCODE -ne 0){throw '最终办公室构建失败，未修改配置。'}
}finally{Pop-Location}
'@
& (Join-Path $PSScriptRoot '..\Invoke-Office.ps1') -Script $script.Replace('EXPECTED_VALUE', $expected) -OutputPath (Join-Path $PSScriptRoot 'office-final-build.txt')
