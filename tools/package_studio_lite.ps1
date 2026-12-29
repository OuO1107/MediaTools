$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$windowsRoot = [Environment]::GetFolderPath([Environment+SpecialFolder]::Windows)
if ([string]::IsNullOrWhiteSpace($windowsRoot) -or !(Test-Path -LiteralPath $windowsRoot -PathType Container)) { throw '无法确定有效的 Windows 目录。' }
$env:SystemRoot = $windowsRoot
$env:WINDIR = $windowsRoot
if ([string]::IsNullOrWhiteSpace($env:COMSPEC) -or !(Test-Path -LiteralPath $env:COMSPEC -PathType Leaf)) { $env:COMSPEC = Join-Path $windowsRoot 'System32/cmd.exe' }
if ([string]::IsNullOrWhiteSpace($env:USERPROFILE)) { $env:USERPROFILE = [Environment]::GetFolderPath([Environment+SpecialFolder]::UserProfile) }
if ([string]::IsNullOrWhiteSpace($env:LOCALAPPDATA)) { $env:LOCALAPPDATA = [Environment]::GetFolderPath([Environment+SpecialFolder]::LocalApplicationData) }
if ([string]::IsNullOrWhiteSpace($env:APPDATA)) { $env:APPDATA = [Environment]::GetFolderPath([Environment+SpecialFolder]::ApplicationData) }
if ([string]::IsNullOrWhiteSpace($env:TEMP) -or !(Test-Path -LiteralPath $env:TEMP -PathType Container)) { $env:TEMP = [IO.Path]::GetTempPath() }
if ([string]::IsNullOrWhiteSpace($env:TMP) -or !(Test-Path -LiteralPath $env:TMP -PathType Container)) { $env:TMP = $env:TEMP }
if ([string]::IsNullOrWhiteSpace($env:PATH)) { $env:PATH = Join-Path $windowsRoot 'System32' }
elseif (($env:PATH -split ';') -notcontains (Join-Path $windowsRoot 'System32')) { $env:PATH = "$env:PATH;$(Join-Path $windowsRoot 'System32')" }
$root = Split-Path -Parent $PSScriptRoot
$project = Join-Path $root 'winui/src/MediaTools.WinUI/MediaTools.WinUI.csproj'
$props = Get-Content -LiteralPath (Join-Path $root 'winui/Directory.Build.props') -Raw
$versionMatch = [regex]::Match($props, '<VersionPrefix>(?<version>[^<]+)</VersionPrefix>')
if (!$versionMatch.Success) { throw '无法读取 Directory.Build.props 中的 VersionPrefix。' }
$expectedVersion = $versionMatch.Groups['version'].Value
$stamp = Get-Date -Format 'yyyyMMdd-HHmmss'
$destination = Join-Path $root "dist/studio-lite-$expectedVersion-$stamp"
$evidence = Join-Path $root "evidence/lite-$stamp"
. (Join-Path $PSScriptRoot 'studio_publish_directory.ps1')
New-StudioPublishDirectory -Path $destination
New-Item -ItemType Directory -Path $evidence | Out-Null
$log = Join-Path $evidence 'publish.log'
"$(Get-Date -Format o) $destination" | Tee-Object -FilePath $log
& dotnet build-server shutdown 2>&1 | Tee-Object -FilePath $log -Append
if ($LASTEXITCODE) { throw "关闭 .NET 构建服务器失败，详见 $log" }
& dotnet publish $project -c Release -r win-x64 --self-contained false -p:Platform=x64 -p:MediaToolsLite=true -p:WindowsAppSDKSelfContained=false -p:WindowsAppSdkBootstrapInitialize=true -p:DebugType=None -p:GenerateDocumentationFile=false -m:1 --disable-build-servers -nr:false -o $destination --nologo -v minimal 2>&1 | Tee-Object -FilePath $log -Append
if ($LASTEXITCODE) { throw "轻量发布失败，详见 $log" }
$compiler = Join-Path $env:WINDIR 'Microsoft.NET/Framework64/v4.0.30319/csc.exe'
$launcher = Join-Path $destination '素材工作台.exe'
$icon = Join-Path $destination 'Assets/MediaTools.ico'
& $compiler /nologo /target:winexe /platform:x64 /optimize+ /codepage:65001 "/win32icon:$icon" "/out:$launcher" (Join-Path $PSScriptRoot 'StudioLauncher.cs') 2>&1 | Tee-Object -FilePath $log -Append
if ($LASTEXITCODE) { throw "启动程序构建失败，详见 $log" }
$updateSource = Join-Path $root 'winui/src/MediaTools.Services/Updates/Install-Update.ps1'
$updateDestination = Join-Path $destination 'updates/Install-Update.ps1'
New-Item -ItemType Directory -Path (Split-Path -Parent $updateDestination) -Force | Out-Null
Copy-Item -LiteralPath $updateSource -Destination $updateDestination
foreach ($name in 'MediaTools.WinUI.exe','MediaTools.WinUI.pri','MediaTools.WinUI.dll','MediaTools.BossKeyAgent.exe','MediaTools.BossKeyAgent.dll','MediaTools.BossKeyAgent.deps.json','MediaTools.BossKeyAgent.runtimeconfig.json','Microsoft.WindowsAppRuntime.Bootstrap.dll','rust_lut_backend.dll','Assets/MediaTools.ico','Pages/SettingsPage.xbf') {
    if (!(Test-Path -LiteralPath (Join-Path $destination $name) -PathType Leaf)) { throw "轻量包缺少 $name" }
}
Assert-StudioNativeBackend -Path $destination
Assert-StudioPublishIntegrity -Path $destination
$files = @(Get-ChildItem -LiteralPath $destination -Recurse -File)
$unexpected = $files | Where-Object {
    $relative = [IO.Path]::GetRelativePath($destination, $_.FullName).Replace('\','/')
    $relative -match '^(bosskey-agent|ffmpeg-shared|Assets/Models)/' -or
        $_.Name -match '^(coreclr|hostfxr|hostpolicy|System\.Private\.CoreLib|DirectML|DirectML\.Debug|onnxruntime|onnxruntime_providers_shared|avcodec-\d+|avformat-\d+|avutil-\d+|swscale-\d+|swresample-\d+)\.dll$|^(ffmpeg|ffprobe)\.exe$|^FFmpeg\.AutoGen|\.(onnx|pdb|lib|py)$|^safe-mode\.ini$'
}
if ($unexpected) { throw "轻量包混入不应打包的工具、运行时或调试文件：$(($unexpected | ForEach-Object { [IO.Path]::GetRelativePath($destination, $_.FullName).Replace('\','/') }) -join '、')" }
if (Test-Path -LiteralPath (Join-Path $destination 'bosskey-agent') -PathType Container) { throw '轻量包不应包含独立 bosskey-agent 运行时目录。' }
if (Test-Path -LiteralPath (Join-Path $destination 'Assets/Models') -PathType Container) { throw '轻量包不应包含模型目录。' }
if (Test-Path -LiteralPath (Join-Path $destination 'ffmpeg-shared') -PathType Container) { throw '轻量包不应包含 FFmpeg 目录。' }
$exeVersion = (Get-Item -LiteralPath (Join-Path $destination 'MediaTools.WinUI.exe')).VersionInfo.FileVersion
if ($exeVersion -notlike "$expectedVersion*") { throw "主程序 exe 版本不符：期望 $expectedVersion，实际 $exeVersion" }
$files | Sort-Object FullName | ForEach-Object {
    $name = [IO.Path]::GetRelativePath($destination, $_.FullName).Replace('\','/')
    "$( (Get-FileHash -LiteralPath $_.FullName).Hash.ToLowerInvariant() )  $name"
} | Set-Content -LiteralPath (Join-Path $evidence 'SHA256SUMS.txt')
$size = ($files | Measure-Object Length -Sum).Sum
$dirSizeReport = if ($size -gt 100000000) {
    "轻量目录总字节：$size 字节（超过 100,000,000 B 参考值 $($size - 100000000) B；仅报告，不作为失败门禁）"
} else {
    "轻量目录总字节：$size 字节（未超过 100,000,000 B 参考值；仅报告，不作为失败门禁）"
}
$dirSizeReport | Tee-Object -FilePath $log -Append
[IO.Compression.ZipFile]::CreateFromDirectory($destination,"$destination.zip",[IO.Compression.CompressionLevel]::SmallestSize,$false)
$zip = Get-Item -LiteralPath "$destination.zip"
if ($zip.Length -gt 100000000) { throw "轻量 ZIP 超过 100 MB 硬标准：$($zip.Length) 字节" }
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
    "exe版本 $exeVersion"
    "文件数 $($files.Count)  总字节 $size  目录 $([math]::Round($size/1MB,2)) MiB"
    $dirSizeReport
    "ZIP $([math]::Round($zip.Length/1MB,2)) MiB  总字节 $($zip.Length)  SHA256 $((Get-FileHash -LiteralPath $zip.FullName).Hash)"
    "ZIP 内 $($files.Count) 项 SHA256 与发布目录逐一相符"
    'Windows x64 · .NET 10 · Windows App Runtime 2.7 · 媒体工具及模型按需配置'
) | Tee-Object -FilePath (Join-Path $evidence 'build-report.txt')
