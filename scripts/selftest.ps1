# 自测分级：fast 只跑与改动相关的，full 交卷前全跑
param([string]$Tier = "fast", [string]$Module = "")

$ErrorActionPreference = "Stop"
$root = Split-Path $PSScriptRoot
$runRoot = Join-Path $root ("evidence/st-" + (Get-Date -Format "MMddHHmmss") + "-" + [Guid]::NewGuid().ToString("N").Substring(0, 4))
New-Item -ItemType Directory -Path $runRoot | Out-Null

$tests = [ordered]@{
  lut = @("LutResamplerSelfTest", "LutSplitReworkSelfTest", "LutRustBackendSelfTest")
  layout = @("PhotoLayoutEngineSelfTest", "PhotoLayoutExportSelfTest", "PhotoLayoutModuleSelfTest")
  misc = @("AssetParserSelfTest", "ParseLayoutSelfTest", "CoverPersistenceSelfTest", "FormatConvertSelfTest", "McpSelfTest", "TimelineReworkSelfTest", "UpdateServiceSelfTest", "WatermarkLogicSelfTest", "WatermarkWicSelfTest", "BugBatchABackendSelfTest")
  shell = @("StudioOverhaulSelfTest", "Stage5BossKeySelfTestRunner/Logic", "Stage5BossKeySelfTestRunner/Controller", "StudioShellSelfTestRunner/StudioShellSelfTest")
}

$run = if ($Tier -eq "full") { $tests.Values | ForEach-Object { $_ } }
       elseif ($Module -and $tests.Contains($Module)) { $tests[$Module] }
       else { $tests.lut + $tests.misc }

function Get-FfmpegPath {
  if ($env:MEDIATOOLS_TEST_FFMPEG -and (Test-Path -LiteralPath $env:MEDIATOOLS_TEST_FFMPEG)) {
    return [IO.Path]::GetFullPath($env:MEDIATOOLS_TEST_FFMPEG)
  }
  $command = Get-Command ffmpeg.exe -ErrorAction SilentlyContinue
  if ($command) { return $command.Source }
  return $null
}

function New-CasePath([string]$name) {
  return Join-Path $runRoot $name
}

function Invoke-Dotnet([string]$label, [string]$project, [string[]]$arguments) {
  Write-Host "== $label"
  $projectPath = Join-Path $root ("winui/tests/" + $project + ".csproj")
  & dotnet run --project $projectPath -c Release -- @arguments
  if ($LASTEXITCODE -ne 0) { throw "$label 失败，exit=$LASTEXITCODE" }
}

function Invoke-CoverPersistence {
  $fixture = Join-Path $root "tools/fixtures/cover-persistence-cases.json"
  if (!(Test-Path -LiteralPath $fixture)) { throw "缺少封面持久化夹具：$fixture" }
  $coverRoot = New-CasePath "cov"
  New-Item -ItemType Directory -Path $coverRoot | Out-Null
  $saveReport = Join-Path $runRoot "cover-persistence-save.json"
  $loadReport = Join-Path $runRoot "cover-persistence-load.json"
  $previous = $env:MEDIATOOLS_TEST_ROOT
  try {
    $env:MEDIATOOLS_TEST_ROOT = $coverRoot
    Invoke-Dotnet "CoverPersistenceSelfTest/save" "CoverPersistenceSelfTest" @("save", $fixture, $saveReport)
    Invoke-Dotnet "CoverPersistenceSelfTest/load" "CoverPersistenceSelfTest" @("load", $saveReport, $loadReport)
  }
  finally {
    $env:MEDIATOOLS_TEST_ROOT = $previous
  }
}

try {
  foreach ($test in $run) {
    switch ($test) {
      "LutResamplerSelfTest" { Invoke-Dotnet $test $test @($root, (New-CasePath "lu")) }
      "LutSplitReworkSelfTest" {
        $ffmpeg = Get-FfmpegPath
        if (!$ffmpeg) { throw "LutSplitReworkSelfTest 需要 FFmpeg；请设置 MEDIATOOLS_TEST_FFMPEG 或把 ffmpeg.exe 放入 PATH。" }
        Invoke-Dotnet $test $test @($root, (New-CasePath "ls"), $ffmpeg)
      }
      "LutRustBackendSelfTest" { Invoke-Dotnet $test $test @($root, (New-CasePath "lrb")) }
      "PhotoLayoutEngineSelfTest" { Invoke-Dotnet $test $test @() }
      "PhotoLayoutExportSelfTest" { Invoke-Dotnet $test $test @((New-CasePath "le")) }
      "PhotoLayoutModuleSelfTest" { Invoke-Dotnet $test $test @((New-CasePath "lm")) }
      "AssetParserSelfTest" { Invoke-Dotnet $test $test @((New-CasePath "ap")) }
      "ParseLayoutSelfTest" { Invoke-Dotnet $test $test @($root) }
      "FormatConvertSelfTest" {
        $ffmpeg = Get-FfmpegPath
        $ffprobe = (Get-Command ffprobe.exe -ErrorAction SilentlyContinue | Select-Object -ExpandProperty Source -ErrorAction SilentlyContinue)
        $fcArgs = @($root, (New-CasePath "fc"))
        if ($ffmpeg) { $fcArgs += $ffmpeg }
        if ($ffprobe) { $fcArgs += $ffprobe }
        Invoke-Dotnet $test $test $fcArgs
      }
      "McpSelfTest" {
        $ffmpeg = Get-FfmpegPath
        $ffprobe = (Get-Command ffprobe.exe -ErrorAction SilentlyContinue | Select-Object -ExpandProperty Source -ErrorAction SilentlyContinue)
        $mcpArgs = @($root, (New-CasePath "mcp"))
        if ($ffmpeg) { $mcpArgs += $ffmpeg }
        if ($ffprobe) { $mcpArgs += $ffprobe }
        Invoke-Dotnet $test $test $mcpArgs
      }
      "CoverPersistenceSelfTest" { Invoke-CoverPersistence }
      "TimelineReworkSelfTest" {
        $previous = $env:MEDIATOOLS_TEST_ROOT
        try {
          if ($env:MEDIATOOLS_TEST_PLAINTEXT_ONLY -eq '1') { $env:MEDIATOOLS_TEST_ROOT = $runRoot }
          Invoke-Dotnet $test $test @((New-CasePath "tr"))
        }
        finally { $env:MEDIATOOLS_TEST_ROOT = $previous }
      }
      "UpdateServiceSelfTest" { Invoke-Dotnet $test $test @((New-CasePath "us")) }
      "WatermarkLogicSelfTest" { Invoke-Dotnet $test $test @() }
      "WatermarkWicSelfTest" { Invoke-Dotnet $test $test @() }
      "BugBatchABackendSelfTest" {
        $arguments = @("selftest")
        $model = if ($env:MEDIATOOLS_TEST_MODEL) { $env:MEDIATOOLS_TEST_MODEL } else { Join-Path $root "winui/src/MediaTools.WinUI/Assets/Models/orientation.onnx" }
        if ($model -and (Test-Path -LiteralPath $model)) { $arguments += @("--model", [IO.Path]::GetFullPath($model)) }
        Invoke-Dotnet $test $test $arguments
      }
      "StudioOverhaulSelfTest" { Invoke-Dotnet $test $test @((New-CasePath "so")) }
      default {
        $short = if ($test -like "*Logic*") { "s5l" } elseif ($test -like "*Controller*") { "s5c" } else { "shell" }
        Invoke-Dotnet $test $test @((New-CasePath $short))
      }
    }
  }
}
finally {
  Write-Host "selftest evidence: $runRoot"
}
Write-Host "selftest $Tier ok"
