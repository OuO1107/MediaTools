param([ValidateSet('baseline','wpf','current')][string]$Version='baseline',
    [ValidateSet('all618','photos270')][string]$Set='all618', [int]$Workers=32,
    [string]$Label='')
$ErrorActionPreference='Stop'
$projectDirectory=$PSScriptRoot
$batch='F:\小梁素材\视频素材\2612\261205牛仔派对'
$measurementDirectory=Join-Path $projectDirectory 'measurements'
New-Item -ItemType Directory -Force -Path $measurementDirectory | Out-Null
$inventory=Join-Path $measurementDirectory "$Set-input.txt"
if (-not (Test-Path -LiteralPath $inventory)) {
    $inputFiles=Get-ChildItem -LiteralPath $batch -Recurse -File | Sort-Object FullName
    if ($Set -eq 'photos270') { $inputFiles=$inputFiles | Where-Object Extension -in '.ARW','.dng' }
    $expected=if($Set -eq 'all618'){618}else{270}
    if (@($inputFiles).Count -ne $expected) { throw "素材数量变化：$(@($inputFiles).Count)，预期 $expected。" }
    $inputFiles.FullName | Set-Content -LiteralPath $inventory -Encoding utf8
}
$assembly=switch($Version){
    'baseline' { Join-Path $projectDirectory 'baseline\winui\src\MediaTools.Services\bin\x64\Debug\net10.0\MediaTools.Services.dll' }
    'current' { Join-Path $projectDirectory 'current\winui\src\MediaTools.Services\bin\x64\Debug\net10.0\MediaTools.Services.dll' }
    'wpf' { 'D:\muse\MediaTools\src\MediaTools.App\bin\x64\Release\net10.0-windows\win-x64\MediaTools.Modules.dll' }
}
if (!$Label) { $Label="$Version-$Set-w$Workers" }
$run=Join-Path $measurementDirectory $Label
$runner=Join-Path $projectDirectory 'benchmark\FastSortBenchmark.dll'
if (Test-Path -LiteralPath $run) { throw "独立运行目录已经存在：$run" }
Get-FileHash -LiteralPath $assembly | Select-Object Path,Hash | ConvertTo-Json |
    Set-Content -LiteralPath (Join-Path $measurementDirectory "$Label-assembly.json") -Encoding utf8
& dotnet $runner prepare $inventory $run
if ($LASTEXITCODE -ne 0) { throw '准备素材失败；未开始计时。' }
& dotnet $runner run $assembly $run $Workers
$runExit=$LASTEXITCODE
Copy-Item -LiteralPath (Join-Path $run 'timing.json') -Destination (Join-Path $measurementDirectory "$Label-timing.json")
exit $runExit
