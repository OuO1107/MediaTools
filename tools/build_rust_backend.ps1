[CmdletBinding()]
param(
    [string]$ManifestPath = (Join-Path $PSScriptRoot '../rust/lut-backend/Cargo.toml'),
    [switch]$Test
)

$ErrorActionPreference = 'Stop'
$manifestPath = [System.IO.Path]::GetFullPath($ManifestPath)
if (-not (Test-Path -LiteralPath $manifestPath -PathType Leaf)) {
    throw "Rust manifest was not found: $manifestPath"
}

$vswherePath = 'C:\Program Files (x86)\Microsoft Visual Studio\Installer\vswhere.exe'
if (-not (Test-Path -LiteralPath $vswherePath -PathType Leaf)) {
    throw 'Visual Studio Build Tools with the x64 C++ toolchain are required for the Rust MSVC target.'
}
$installationPath = & $vswherePath -latest -products '*' -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath
if ([string]::IsNullOrWhiteSpace($installationPath)) {
    throw 'Visual Studio Build Tools with the x64 C++ toolchain are required for the Rust MSVC target.'
}

$developerCommand = Join-Path $installationPath 'Common7/Tools/VsDevCmd.bat'
if (-not (Test-Path -LiteralPath $developerCommand -PathType Leaf)) {
    throw "Visual Studio developer environment script was not found: $developerCommand"
}
$environmentCommand = 'call "' + $developerCommand + '" -no_logo -arch=x64 -host_arch=x64 && set'
$environmentLines = & $env:ComSpec /d /c $environmentCommand
if ($LASTEXITCODE -ne 0) {
    throw "Visual Studio developer environment setup failed with exit code $LASTEXITCODE."
}
foreach ($line in $environmentLines) {
    if ($line -match '^([^=]+)=(.*)$') {
        [Environment]::SetEnvironmentVariable($Matches[1], $Matches[2], 'Process')
    }
}

$cargoPath = Join-Path $env:USERPROFILE '.cargo/bin/cargo.exe'
if (-not (Test-Path -LiteralPath $cargoPath -PathType Leaf)) {
    throw "Cargo was not found: $cargoPath"
}
$cargoArguments = @('build', '--manifest-path', $manifestPath, '--release', '--target', 'x86_64-pc-windows-msvc')
if ($Test) {
    $cargoArguments = @('test', '--manifest-path', $manifestPath, '--release', '--target', 'x86_64-pc-windows-msvc')
}
& $cargoPath @cargoArguments
if ($LASTEXITCODE -ne 0) {
    throw "Cargo command failed with exit code $LASTEXITCODE."
}
