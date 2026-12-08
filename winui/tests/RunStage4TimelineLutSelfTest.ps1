param([switch]$SkipBuild,[string]$PythonPath)
$ErrorActionPreference = 'Stop'
$root = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '../..'))
Set-Location -LiteralPath $root
$output = Join-Path $PSScriptRoot 'bin/stage4'
New-Item -ItemType Directory -Path $output -Force | Out-Null
$results = [Collections.Generic.List[object]]::new()
if (!$SkipBuild) {
    & dotnet build 'winui/MediaTools.WinUI.sln' --configuration Debug '-p:Platform=x64' --verbosity minimal '-m:1' 2>&1 | Tee-Object -FilePath (Join-Path $output 'build.log')
    $results.Add(@{ Name = 'Build'; ExitCode = $LASTEXITCODE })
    if ($LASTEXITCODE -ne 0) { throw '构建失败，请查看 build.log，不修改配置绕过。' }
}
$dotnet = (Get-Command dotnet).Source
$dotnetRoot = Split-Path $dotnet
$version = (& $dotnet --version).Trim()
$compiler = Join-Path $dotnetRoot "sdk/$version/Roslyn/bincore/csc.dll"
$referenceRoot = Get-ChildItem (Join-Path $dotnetRoot 'packs/Microsoft.NETCore.App.Ref') -Directory | Where-Object { $_.Name -like '10.*' } | Sort-Object { [Version]$_.Name } -Descending | Select-Object -First 1
$references = Get-ChildItem (Join-Path $referenceRoot.FullName 'ref/net10.0') -Filter '*.dll' | ForEach-Object { '-reference:"' + $_.FullName + '"' }
$sources = [Collections.Generic.HashSet[string]]::new()
foreach ($name in @('MediaTools.Shared','MediaTools.Services','MediaTools.Windows')) {
    $project = Join-Path $root "winui/src/$name/$name.csproj"
    [xml]$document = Get-Content -LiteralPath $project -Raw
    foreach ($node in $document.Project.ItemGroup.Compile) {
        if ($node.Include) { $sources.Add([IO.Path]::GetFullPath((Join-Path (Split-Path $project) $node.Include))) | Out-Null }
    }
}
foreach ($folder in @('Settings','Ingest')) { Get-ChildItem (Join-Path $root "winui/src/MediaTools.WinUI/$folder") -Filter '*.cs' | ForEach-Object { $sources.Add($_.FullName) | Out-Null } }
foreach ($name in @('TimelinePageSupport.cs','SorterPageSupport.cs','Stage4Interaction.cs','Stage4DraftDisplay.cs','Stage4Waveform.cs','Stage4CubeMetadata.cs')) { $sources.Add((Join-Path $root "winui/src/MediaTools.WinUI/Pages/$name")) | Out-Null }
$protectedData = Join-Path $env:USERPROFILE '.nuget/packages/system.security.cryptography.protecteddata/10.0.0/lib/net10.0/System.Security.Cryptography.ProtectedData.dll'
if ($env:NUGET_PACKAGES) { $protectedData = Join-Path $env:NUGET_PACKAGES 'system.security.cryptography.protecteddata/10.0.0/lib/net10.0/System.Security.Cryptography.ProtectedData.dll' }
if (!(Test-Path -LiteralPath $protectedData)) { throw '缺少正式工程的 ProtectedData 依赖，请先按原命令构建。' }
$localPython = Join-Path $output 'python/Scripts/python.exe'
$python = if ($PythonPath) { [IO.Path]::GetFullPath($PythonPath) } elseif (Test-Path -LiteralPath $localPython) { $localPython } else { (Get-Command python).Source }
& $python -c 'import numpy, PIL'
if ($LASTEXITCODE -ne 0) { throw '自测 Python 缺少 numpy/Pillow；请用 -PythonPath 指定已有完整环境，不修改项目配置绕过。' }
$ffmpeg = (Get-Command ffmpeg).Source
foreach ($test in @('TimelinePageSupportSelfTest','Stage4TimelineLutSelfTest')) {
    $folder = Join-Path $output $test
    New-Item -ItemType Directory -Path $folder -Force | Out-Null
    $assembly = Join-Path $folder "$test.dll"
    $options = @('-nologo','-nostdlib+','-target:exe','-langversion:14','-nullable:disable','-nowarn:1701,1702',"-main:$test",('-out:"' + $assembly + '"')) + $references + @('-reference:"' + $protectedData + '"') + @($sources | Sort-Object | ForEach-Object { '"' + $_ + '"' }) + @('"' + (Join-Path $PSScriptRoot "$test.cs") + '"')
    $response = Join-Path $folder 'compile.rsp'
    [IO.File]::WriteAllLines($response,$options,[Text.UTF8Encoding]::new($false))
    & $dotnet $compiler '-noconfig' "@$response" 2>&1 | Tee-Object -FilePath (Join-Path $folder 'compile.log')
    $results.Add(@{ Name = "$test compile"; ExitCode = $LASTEXITCODE })
    if ($LASTEXITCODE -ne 0) { throw "$test 编译失败。" }
    Copy-Item -LiteralPath $protectedData -Destination $folder
    [IO.File]::WriteAllText((Join-Path $folder "$test.runtimeconfig.json"),'{"runtimeOptions":{"tfm":"net10.0","framework":{"name":"Microsoft.NETCore.App","version":"10.0.0"}}}',[Text.UTF8Encoding]::new($false))
    $fixture = Join-Path $folder ('fixture-' + [Guid]::NewGuid().ToString('N'))
    [string[]]$arguments = @(if ($test -eq 'TimelinePageSupportSelfTest') { $fixture } else { $root; $fixture; $python; $ffmpeg })
    & $dotnet $assembly @arguments 2>&1 | Tee-Object -FilePath (Join-Path $folder 'run.log')
    $results.Add(@{ Name = "$test run"; ExitCode = $LASTEXITCODE })
    if ($LASTEXITCODE -ne 0) { throw "$test 运行失败。" }
}
@{ At = [DateTimeOffset]::Now.ToString('yyyy-MM-ddTHH:mm:sszzz'); Results = $results; DesktopWindowStarted = $false; EvidenceRoot = $output; PythonPath = $python; VisualAcceptance = '未启动桌面；未验证像素、布局与动效一致性' } | ConvertTo-Json -Depth 6 | Set-Content -LiteralPath (Join-Path $output 'results.json') -Encoding utf8
Write-Output "阶段4构建与自测通过；证据：$output"
