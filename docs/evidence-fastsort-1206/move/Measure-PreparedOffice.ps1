param([string]$Label = 'move-all618-w32', [int]$Workers = 32)
$ErrorActionPreference = 'Stop'
if ($Label -notmatch '^move-[a-zA-Z0-9-]+$') { throw '夹具标签不合法。' }
$script = @'
$taskDirectory='D:\muse\MediaTools-fastsort-1206'
$run=Join-Path $taskDirectory 'measurements\LABEL_VALUE'
if(Test-Path -LiteralPath (Join-Path $run 'timing.json')){throw '此夹具已经测过，拒绝重复整理后报空批成绩。'}
$fixture=Get-Content -LiteralPath (Join-Path $run 'fixture.json') -Raw -Encoding UTF8 | ConvertFrom-Json
if($fixture.TestFiles -ne 618 -or $fixture.TotalBytes -ne 21969559816){throw '夹具不是固定618文件。'}
$assembly=Join-Path $taskDirectory 'move\winui\src\MediaTools.Services\bin\x64\Debug\net10.0\MediaTools.Services.dll'
$runner=Join-Path $taskDirectory 'move-benchmark\FastSortBenchmark.dll'
@($assembly,$runner) | ForEach-Object {Get-FileHash -LiteralPath $_ | Select-Object Path,Hash} | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $run 'assemblies.json') -Encoding utf8
& 'C:\Program Files\dotnet\dotnet.exe' $runner run $assembly $run WORKER_VALUE
if($LASTEXITCODE -ne 0){throw '移动版正式计时失败，保留原始失败数据。'}
Get-Content -LiteralPath (Join-Path $run 'timing.json') -Raw -Encoding UTF8
'@
$script = $script.Replace('LABEL_VALUE', $Label).Replace('WORKER_VALUE', $Workers.ToString())
& (Join-Path $PSScriptRoot '..\Invoke-Office.ps1') -Script $script -OutputPath (Join-Path $PSScriptRoot "$Label-output.txt")
