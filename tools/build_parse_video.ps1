<#
.SYNOPSIS
从上游 wujunwei928/parse-video（MIT）源码编译 Windows x64 版 parse-video.exe，
并落盘到 winui/src/MediaTools.WinUI/Assets/Tools/parse-video.exe 及可分发 ZIP。
#>
[CmdletBinding()]
param(
    [string]$UpstreamRepo = 'https://github.com/wujunwei928/parse-video.git',
    [string]$Commit = '00e8e11',
    [string]$Version = '0.0.2-00e8e11',
    [string]$GoExe = 'go',
    [string]$ZipOutputDirectory = ''
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

$repoRoot = Split-Path -Parent $PSScriptRoot
$toolsDir = Join-Path $repoRoot 'winui/src/MediaTools.WinUI/Assets/Tools'
New-Item -ItemType Directory -Path $toolsDir -Force | Out-Null

$tempDir = Join-Path ([IO.Path]::GetTempPath()) ('mediatools-parse-video-' + [Guid]::NewGuid().ToString('N').Substring(0, 8))
try {
    & git clone --depth 1 $UpstreamRepo $tempDir
    if ($LASTEXITCODE -ne 0) { throw '克隆 wujunwei928/parse-video 失败。' }
    if (-not [string]::IsNullOrWhiteSpace($Commit)) {
        $actual = (& git -C $tempDir rev-parse --short HEAD).Trim()
        if ($actual -ne $Commit) {
            & git -C $tempDir fetch --depth 1 origin $Commit
            & git -C $tempDir checkout $Commit
            if ($LASTEXITCODE -ne 0) { throw "切换到上游提交 $Commit 失败。" }
        }
    }

    $outExe = Join-Path $toolsDir 'parse-video.exe'
    Push-Location $tempDir
    try {
        $env:CGO_ENABLED = '0'
        $env:GOOS = 'windows'
        $env:GOARCH = 'amd64'
        & $GoExe build -trimpath -ldflags "-s -w -X github.com/wujunwei928/parse-video/cmd.Version=$Version" -o $outExe .
        if ($LASTEXITCODE -ne 0) { throw 'go build 编译 parse-video.exe 失败。' }
    }
    finally { Pop-Location }

    $verOut = (& $outExe --version).Trim()
    $exeHash = (Get-FileHash -LiteralPath $outExe -Algorithm SHA256).Hash.ToLowerInvariant()
    Set-Content -LiteralPath (Join-Path $toolsDir 'SHA256SUMS.txt') -Value "$exeHash  parse-video.exe" -Encoding UTF8
    Write-Host "已生成 $outExe ($verOut) SHA256=$exeHash"

    if (-not [string]::IsNullOrWhiteSpace($ZipOutputDirectory)) {
        New-Item -ItemType Directory -Path $ZipOutputDirectory -Force | Out-Null
        $zipPath = Join-Path $ZipOutputDirectory "parse-video-$Version-win-x64.zip"
        if (Test-Path -LiteralPath $zipPath) { Remove-Item -LiteralPath $zipPath -Force }
        Compress-Archive -LiteralPath $outExe -DestinationPath $zipPath -CompressionLevel Optimal
        $zipHash = (Get-FileHash -LiteralPath $zipPath -Algorithm SHA256).Hash.ToLowerInvariant()
        Write-Host "已生成分发包 $zipPath SHA256=$zipHash"
    }
}
finally {
    if (Test-Path -LiteralPath $tempDir) { Remove-Item -LiteralPath $tempDir -Recurse -Force -ErrorAction SilentlyContinue }
}
