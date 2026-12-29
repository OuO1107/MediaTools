[CmdletBinding()]
param(
    [string]$OutputDirectory = '',
    [string]$Version = '',
    [string]$SourceRevisionId = ''
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

function Get-RelativePathCompat([string]$BaseDir, [string]$FullPath) {
    $base = [System.IO.Path]::GetFullPath($BaseDir).TrimEnd('\', '/') + '\'
    $full = [System.IO.Path]::GetFullPath($FullPath)
    if (-not $full.StartsWith($base, [System.StringComparison]::OrdinalIgnoreCase)) {
        throw "路径越界：$FullPath 不在 $BaseDir 下"
    }
    return $full.Substring($base.Length).Replace('\', '/')
}

$repoRoot = Split-Path -Parent $PSScriptRoot
if (-not (Test-Path -LiteralPath (Join-Path $repoRoot 'winui/MediaTools.WinUI.sln'))) {
    throw "找不到仓库根目录：$PSScriptRoot"
}

$props = Get-Content -LiteralPath (Join-Path $repoRoot 'winui/Directory.Build.props') -Raw
if ([string]::IsNullOrWhiteSpace($Version)) {
    $m = [regex]::Match($props, '<VersionPrefix>(?<v>[^<]+)</VersionPrefix>')
    if (-not $m.Success) { throw '无法读取 winui/Directory.Build.props 中的 VersionPrefix。' }
    $Version = $m.Groups['v'].Value.Trim()
}
if ($Version -notmatch '^\d+\.\d+\.\d+$') { throw "版本号格式无效：$Version" }
$asmVersion = "$Version.0"

if ([string]::IsNullOrWhiteSpace($SourceRevisionId)) {
    $SourceRevisionId = (git -C $repoRoot rev-parse HEAD).Trim()
}

$stamp = Get-Date -Format 'yyyyMMdd-HHmmss'
if ([string]::IsNullOrWhiteSpace($OutputDirectory)) {
    $OutputDirectory = Join-Path $repoRoot "dist/installer-$Version-$stamp"
}
$OutputDirectory = [System.IO.Path]::GetFullPath($OutputDirectory)
. (Join-Path $PSScriptRoot 'studio_publish_directory.ps1')
New-StudioPublishDirectory -Path $OutputDirectory

$stageDir = Join-Path $OutputDirectory 'stage-lite'
$buildTemp = Join-Path $OutputDirectory 'build-tmp'
New-StudioPublishDirectory -Path $stageDir
New-Item -ItemType Directory -Path $buildTemp -Force | Out-Null

$log = Join-Path $OutputDirectory 'package-installer.log'
"$(Get-Date -Format o) version=$Version rev=$SourceRevisionId out=$OutputDirectory" | Set-Content -LiteralPath $log -Encoding UTF8

# 1. 生成临时 app.manifest，写入与版本一致的 assemblyIdentity
$manifestTpl = Get-Content -LiteralPath (Join-Path $repoRoot 'winui/src/MediaTools.WinUI/app.manifest') -Raw
$manifestOut = Join-Path $buildTemp "application-$Version.manifest"
$manifestPatched = [regex]::Replace($manifestTpl, '(<assemblyIdentity\s+version=")[^"]+("\s+name="MediaTools\.WinUI"\s*/>)', "`${1}$asmVersion`${2}", 1)
if ($manifestPatched -eq $manifestTpl) { throw '无法更新 app.manifest 中的 assemblyIdentity 版本。' }
[IO.File]::WriteAllText($manifestOut, $manifestPatched, [Text.Encoding]::UTF8)

# 2. 按 tools/package_studio_lite.ps1 完全一致的参数发布 Lite 载荷
& dotnet build-server shutdown 2>&1 | Tee-Object -FilePath $log -Append
if ($LASTEXITCODE -ne 0) { throw "dotnet build-server shutdown 失败，详见 $log" }

$winUiProj = Join-Path $repoRoot 'winui/src/MediaTools.WinUI/MediaTools.WinUI.csproj'
& dotnet publish $winUiProj -c Release -r win-x64 --self-contained false `
    '-p:Platform=x64' '-p:MediaToolsLite=true' '-p:WindowsAppSDKSelfContained=false' `
    '-p:WindowsAppSdkBootstrapInitialize=true' '-p:DebugType=None' '-p:GenerateDocumentationFile=false' `
    "-p:Version=$Version" "-p:VersionPrefix=$Version" "-p:AssemblyVersion=$asmVersion" `
    "-p:FileVersion=$asmVersion" "-p:SourceRevisionId=$SourceRevisionId" `
    "-p:ApplicationManifest=$manifestOut" '-m:1' '--disable-build-servers' '-nr:false' `
    -o $stageDir --nologo -v minimal 2>&1 | Tee-Object -FilePath $log -Append
if ($LASTEXITCODE -ne 0) { throw "dotnet publish Lite 载荷失败，详见 $log" }

# 3. 构建启动器 素材工作台.exe 并复制 updates/Install-Update.ps1
$compiler = Join-Path $env:WINDIR 'Microsoft.NET/Framework64/v4.0.30319/csc.exe'
if (-not (Test-Path -LiteralPath $compiler)) { throw "找不到 .NET Framework 4 编译器：$compiler" }
$iconPath = Join-Path $stageDir 'Assets/MediaTools.ico'
$launcherPath = Join-Path $stageDir '素材工作台.exe'
& $compiler /nologo /target:winexe /platform:x64 /optimize+ /codepage:65001 "/win32icon:$iconPath" "/out:$launcherPath" `
    (Join-Path $PSScriptRoot 'StudioLauncher.cs') 2>&1 | Tee-Object -FilePath $log -Append
if ($LASTEXITCODE -ne 0) { throw "构建启动器失败，详见 $log" }

$updateDst = Join-Path $stageDir 'updates/Install-Update.ps1'
New-Item -ItemType Directory -Path (Split-Path -Parent $updateDst) -Force | Out-Null
Copy-Item -LiteralPath (Join-Path $repoRoot 'winui/src/MediaTools.Services/Updates/Install-Update.ps1') -Destination $updateDst -Force

# 4. Lite 完整性与纯净度门禁
foreach ($name in 'MediaTools.WinUI.exe','MediaTools.WinUI.pri','MediaTools.WinUI.dll','MediaTools.BossKeyAgent.exe','MediaTools.BossKeyAgent.dll','MediaTools.BossKeyAgent.deps.json','MediaTools.BossKeyAgent.runtimeconfig.json','MediaTools.DecryptWorker.exe','MediaTools.DecryptWorker.dll','MediaTools.DecryptWorker.deps.json','MediaTools.DecryptWorker.runtimeconfig.json','Microsoft.WindowsAppRuntime.Bootstrap.dll','rust_lut_backend.dll','Assets/MediaTools.ico','Pages/SettingsPage.xbf','Pages/LutSplitPage.xbf','素材工作台.exe','updates/Install-Update.ps1') {
    if (-not (Test-Path -LiteralPath (Join-Path $stageDir $name) -PathType Leaf)) { throw "Lite 载荷缺少 $name" }
}
Assert-StudioNativeBackend -Path $stageDir
Assert-StudioPublishIntegrity -Path $stageDir
$stageFiles = @(Get-ChildItem -LiteralPath $stageDir -Recurse -File)
$bad = $stageFiles | Where-Object {
    $rel = Get-RelativePathCompat $stageDir $_.FullName
    $rel -match '^(bosskey-agent|decrypt-worker|ffmpeg-shared|Assets/Models)/' -or
        $_.Name -match '^(coreclr|hostfxr|hostpolicy|System\.Private\.CoreLib|DirectML|DirectML\.Debug|onnxruntime|onnxruntime_providers_shared|avcodec-\d+|avformat-\d+|avutil-\d+|swscale-\d+|swresample-\d+)\.dll$|^(ffmpeg|ffprobe)\.exe$|^FFmpeg\.AutoGen|\.(onnx|pdb|lib|py)$|^safe-mode\.ini$'
}
if ($bad) { throw "Lite 载荷混入不应打包的文件：$(($bad | ForEach-Object { Get-RelativePathCompat $stageDir $_.FullName }) -join '、')" }

$exeVer = (Get-Item -LiteralPath (Join-Path $stageDir 'MediaTools.WinUI.exe')).VersionInfo
$dllVer = (Get-Item -LiteralPath (Join-Path $stageDir 'MediaTools.WinUI.dll')).VersionInfo
if ($dllVer.ProductVersion -ne "$Version+$SourceRevisionId" -or $dllVer.FileVersion -ne $asmVersion) {
    throw "DLL 版本元数据不符：$($dllVer.ProductVersion) / $($dllVer.FileVersion)"
}

# 5. 构建卸载程序 MediaTools.Uninstall.exe
$installerSrc = Join-Path $repoRoot 'installer'
$uninstManifestTpl = Get-Content -LiteralPath (Join-Path $installerSrc 'app.manifest') -Raw
$uninstManifestOut = Join-Path $buildTemp 'installer.manifest'
$uninstManifestPatched = [regex]::Replace($uninstManifestTpl, '(<assemblyIdentity\s+version=")[^"]+("\s+name="MediaTools\.Installer"\s*/>)', "`${1}$asmVersion`${2}", 1)
[IO.File]::WriteAllText($uninstManifestOut, $uninstManifestPatched, [Text.Encoding]::UTF8)

$asmInfoPath = Join-Path $buildTemp 'InstallerAssemblyInfo.cs'
$asmInfo = @"
using System.Reflection;
[assembly: AssemblyTitle("MediaTools")]
[assembly: AssemblyProduct("MediaTools")]
[assembly: AssemblyVersion("$asmVersion")]
[assembly: AssemblyFileVersion("$asmVersion")]
[assembly: AssemblyInformationalVersion("$Version+$SourceRevisionId")]
"@
[IO.File]::WriteAllText($asmInfoPath, $asmInfo, [Text.Encoding]::UTF8)

$uninstallExe = Join-Path $buildTemp 'MediaTools.Uninstall.exe'
& $compiler /nologo /target:winexe /platform:x64 /optimize+ /codepage:65001 `
    "/win32icon:$iconPath" "/win32manifest:$uninstManifestOut" `
    /r:System.dll /r:System.Core.dll /r:System.Drawing.dll /r:System.Windows.Forms.dll /r:System.Web.Extensions.dll /r:Microsoft.CSharp.dll `
    /main:MediaTools.Installer.UninstallProgram `
    "/out:$uninstallExe" `
    $asmInfoPath (Join-Path $installerSrc 'InstallManifest.cs') (Join-Path $installerSrc 'UninstallProgram.cs') 2>&1 | Tee-Object -FilePath $log -Append
if ($LASTEXITCODE -ne 0) { throw "构建卸载程序失败，详见 $log" }

# 6. 生成载荷 ZIP + 版本/哈希资源并编译安装器 exe
Add-Type -AssemblyName System.IO.Compression.FileSystem
$payloadZip = Join-Path $buildTemp "MediaTools-$Version-win-x64.zip"
[IO.Compression.ZipFile]::CreateFromDirectory($stageDir, $payloadZip, [IO.Compression.CompressionLevel]::Optimal, $false)
$payloadHash = (Get-FileHash -LiteralPath $payloadZip -Algorithm SHA256).Hash.ToLowerInvariant()
$payloadHashFile = Join-Path $buildTemp 'payload.sha256'
$versionFile = Join-Path $buildTemp 'version.txt'
[IO.File]::WriteAllText($payloadHashFile, $payloadHash, [Text.Encoding]::UTF8)
[IO.File]::WriteAllText($versionFile, $Version, [Text.Encoding]::UTF8)

$setupExe = Join-Path $OutputDirectory "MediaTools-Setup-$Version-win-x64.exe"
& $compiler /nologo /target:winexe /platform:x64 /optimize+ /codepage:65001 `
    "/win32icon:$iconPath" "/win32manifest:$uninstManifestOut" `
    /r:System.dll /r:System.Core.dll /r:System.Drawing.dll /r:System.Windows.Forms.dll /r:System.Web.Extensions.dll /r:System.IO.Compression.dll /r:System.IO.Compression.FileSystem.dll /r:Microsoft.CSharp.dll `
    "/resource:$payloadZip,MediaTools.Payload.zip" `
    "/resource:$uninstallExe,MediaTools.Uninstall.exe" `
    "/resource:$versionFile,MediaTools.Version.txt" `
    "/resource:$payloadHashFile,MediaTools.Payload.sha256" `
    /main:MediaTools.Installer.SetupProgram `
    "/out:$setupExe" `
    $asmInfoPath (Join-Path $installerSrc 'InstallManifest.cs') (Join-Path $installerSrc 'SetupProgram.cs') 2>&1 | Tee-Object -FilePath $log -Append
if ($LASTEXITCODE -ne 0) { throw "构建安装器失败，详见 $log" }

Assert-StudioPublishIntegrity -Path $OutputDirectory

# 7. 生成 SHA256SUMS.txt（与安装器同目录，并记录载荷哈希供更新链参考）
$stageFiles | Sort-Object FullName | ForEach-Object {
    $rel = Get-RelativePathCompat $stageDir $_.FullName
    "$((Get-FileHash -LiteralPath $_.FullName -Algorithm SHA256).Hash.ToLowerInvariant())  $rel"
} | Set-Content -LiteralPath (Join-Path $OutputDirectory 'stage-SHA256SUMS.txt') -Encoding UTF8

$setupItem = Get-Item -LiteralPath $setupExe
$setupHash = (Get-FileHash -LiteralPath $setupExe -Algorithm SHA256).Hash.ToLowerInvariant()
$zipSize = (Get-Item -LiteralPath $payloadZip).Length
$sums = @(
    "$setupHash  $(Split-Path -Leaf $setupExe)"
    "$payloadHash  $(Split-Path -Leaf $payloadZip)"
)
Set-Content -LiteralPath (Join-Path $OutputDirectory 'SHA256SUMS.txt') -Value $sums -Encoding UTF8

# 保留载荷 zip 到输出根目录（可供 GitHub Release 软件内更新直用），清理中间构建碎片
$releaseZip = Join-Path $OutputDirectory "MediaTools-$Version-win-x64.zip"
Move-Item -LiteralPath $payloadZip -Destination $releaseZip -Force
Remove-Item -LiteralPath $buildTemp -Recurse -Force

$report = @(
    "时间：$(Get-Date -Format o)"
    "版本：$Version"
    "提交：$SourceRevisionId"
    "Lite 载荷文件数：$($stageFiles.Count)"
    "更新 ZIP：$releaseZip（$zipSize B，SHA256=$payloadHash）"
    "安装程序：$setupExe（$($setupItem.Length) B，SHA256=$setupHash）"
    "exe 元数据：FileVersion=$($exeVer.FileVersion) ProductVersion=$($exeVer.ProductVersion)"
    "dll 元数据：FileVersion=$($dllVer.FileVersion) ProductVersion=$($dllVer.ProductVersion)"
)
$report | Tee-Object -FilePath (Join-Path $OutputDirectory 'build-report.txt')
'INSTALLER_PACKAGE_OK' | Tee-Object -FilePath $log -Append
