$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$root = Split-Path -Parent $PSScriptRoot
$project = Join-Path $root 'winui/src/MediaTools.WinUI/MediaTools.WinUI.csproj'
$stamp = Get-Date -Format 'yyyyMMdd-HHmmss'
$destination = Join-Path $root "dist/studio-lite-$stamp"
$evidence = Join-Path $root "evidence/lite-$stamp"
. (Join-Path $PSScriptRoot 'studio_publish_directory.ps1')
New-StudioPublishDirectory -Path $destination
New-Item -ItemType Directory -Path $evidence | Out-Null
$log = Join-Path $evidence 'publish.log'
"$(Get-Date -Format o) $destination" | Tee-Object -FilePath $log
& dotnet publish $project -c Release -r win-x64 --self-contained false -p:Platform=x64 -p:MediaToolsLite=true -p:WindowsAppSDKSelfContained=false -p:WindowsAppSdkBootstrapInitialize=true -p:DebugType=None -p:GenerateDocumentationFile=false -m:1 -nodeReuse:false -o $destination --nologo -v minimal 2>&1 | Tee-Object -FilePath $log -Append
if ($LASTEXITCODE) { throw "轻量发布失败，详见 $log" }
$compiler = Join-Path $env:WINDIR 'Microsoft.NET/Framework64/v4.0.30319/csc.exe'
$launcher = Join-Path $destination '素材工作台.exe'
$icon = Join-Path $destination 'Assets/MediaTools.ico'
& $compiler /nologo /target:winexe /platform:x64 /optimize+ /codepage:65001 "/win32icon:$icon" "/out:$launcher" (Join-Path $PSScriptRoot 'StudioLauncher.cs') 2>&1 | Tee-Object -FilePath $log -Append
if ($LASTEXITCODE) { throw "启动程序构建失败，详见 $log" }
foreach ($name in 'MediaTools.WinUI.exe','MediaTools.WinUI.pri','MediaTools.WinUI.dll','MediaTools.BossKeyAgent.exe','MediaTools.BossKeyAgent.dll','MediaTools.BossKeyAgent.deps.json','MediaTools.BossKeyAgent.runtimeconfig.json','Microsoft.WindowsAppRuntime.Bootstrap.dll','Assets/MediaTools.ico','Pages/SettingsPage.xbf') {
    if (!(Test-Path -LiteralPath (Join-Path $destination $name) -PathType Leaf)) { throw "轻量包缺少 $name" }
}
Assert-StudioPublishIntegrity -Path $destination
$files = @(Get-ChildItem -LiteralPath $destination -Recurse -File)
$unexpected = $files | Where-Object { $_.Name -match '^(coreclr|hostfxr|DirectML|DirectML\.Debug|onnxruntime|avcodec-\d+)\.dll$|^FFmpeg\.AutoGen|\.(onnx|pdb|lib|py)$|^safe-mode\.ini$' }
if ($unexpected) { throw "轻量包混入其他运行库或调试文件 $($unexpected.Name -join '、')" }
$files | Sort-Object FullName | ForEach-Object {
    $name = [IO.Path]::GetRelativePath($destination, $_.FullName).Replace('\','/')
    "$( (Get-FileHash -LiteralPath $_.FullName).Hash.ToLowerInvariant() )  $name"
} | Set-Content -LiteralPath (Join-Path $evidence 'SHA256SUMS.txt')
$size = ($files | Measure-Object Length -Sum).Sum
[IO.Compression.ZipFile]::CreateFromDirectory($destination,"$destination.zip",[IO.Compression.CompressionLevel]::SmallestSize,$false)
$zip = Get-Item -LiteralPath "$destination.zip"
$archive = [IO.Compression.ZipFile]::OpenRead($zip.FullName)
try {
    if ($archive.Entries.Count -ne $files.Count) { throw '压缩包的文件数与发布目录不一致' }
    foreach ($line in Get-Content -LiteralPath (Join-Path $evidence 'SHA256SUMS.txt')) {
        $hash,$relative = $line -split '  ',2
        $stream = $archive.GetEntry($relative).Open()
        try {
            if ((Get-FileHash -InputStream $stream).Hash -ne $hash) { throw "压缩包校验不一致 $relative" }
        } finally { $stream.Dispose() }
    }
} finally { $archive.Dispose() }
@(
    "$(Get-Date -Format o) $destination"
    "文件数 $($files.Count)  总字节 $size  目录 $([math]::Round($size/1MB,2)) MiB"
    "ZIP $([math]::Round($zip.Length/1MB,2)) MiB  SHA256 $((Get-FileHash -LiteralPath $zip.FullName).Hash)"
    "ZIP 内 $($files.Count) 项 SHA256 与发布目录逐一相符"
    'Windows x64 · .NET 10 · Windows App Runtime 2.7 · 媒体工具及模型按需配置'
) | Tee-Object -FilePath (Join-Path $evidence 'build-report.txt')
