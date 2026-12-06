param([int[]]$WorkerCounts = @(1, 4))
$ErrorActionPreference = 'Stop'
$workerText = $WorkerCounts -join ','
$script = @'
$taskDirectory='D:\muse\MediaTools-fastsort-1206'
$run=Join-Path $taskDirectory 'measurements\move-all618-w32'
$runner=Join-Path $taskDirectory 'move-benchmark\FastSortBenchmark.dll'
$assembly=Join-Path $taskDirectory 'move\winui\src\MediaTools.Services\bin\x64\Debug\net10.0\MediaTools.Services.dll'
$initial=Join-Path $taskDirectory 'measurements\move-initial-w32'
if(Test-Path -LiteralPath $initial){throw '首轮归档目录已存在，拒绝重复调优。'}
New-Item -ItemType Directory -Path $initial | Out-Null
foreach($name in @('timing.json','service-output.txt','fixture.json','assemblies.json')){Copy-Item -LiteralPath (Join-Path $run $name) -Destination (Join-Path $initial $name)}
$restoreLog=[Collections.Generic.List[object]]::new()
foreach($workers in @(WORKERS_VALUE)){
    $timingPath=Join-Path $run 'timing.json'
    $timing=Get-Content -LiteralPath $timingPath -Raw -Encoding UTF8 | ConvertFrom-Json
    if(!$timing.Success -or $timing.RenameFiles -ne 480 -or $timing.SourceMediaRemaining -ne 0){throw '上轮未完整完成，拒绝自动恢复。'}
    $record=Get-Content -LiteralPath $timing.Result.LocationRecordPath -Raw -Encoding UTF8 | ConvertFrom-Json
    foreach($item in $record.Files){
        if(!$item.Copied -or $item.MoveMethod -ne 'Rename' -or $item.Error){throw '动作不是完整rename，停止恢复。'}
        if(Test-Path -LiteralPath $item.Source){throw ('源位置冲突，拒绝覆盖：'+$item.Source)}
        [IO.File]::Move($item.Target,$item.Source)
    }
    $restoreLog.Add([pscustomobject]@{At=(Get-Date -Format o);Restored=480;PreviousMilliseconds=$timing.ElapsedMilliseconds;NextWorkers=$workers;Preparation='同一完整夹具仅逆向rename恢复；未清缓存，不含在计时内。'})
    $save=Join-Path $taskDirectory ('measurements\move-restored-w'+$workers)
    if(Test-Path -LiteralPath $save){throw '调优结果目录已存在，拒绝覆盖。'}
    New-Item -ItemType Directory -Path $save | Out-Null
    & 'C:\Program Files\dotnet\dotnet.exe' $runner run $assembly $run $workers
    if($LASTEXITCODE -ne 0){throw '调优实测失败，保留原始结果。'}
    Copy-Item -LiteralPath (Join-Path $run 'timing.json') -Destination (Join-Path $save 'timing.json')
    Copy-Item -LiteralPath (Join-Path $run 'service-output.txt') -Destination (Join-Path $save 'service-output.txt')
}
$restoreLog | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $taskDirectory 'measurements\move-restores.json') -Encoding utf8
'@
& (Join-Path $PSScriptRoot '..\Invoke-Office.ps1') -Script $script.Replace('WORKERS_VALUE', $workerText) -OutputPath (Join-Path $PSScriptRoot 'office-tuning-output.txt')
