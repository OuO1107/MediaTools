# 自测分级：fast 只跑与改动相关的，full 交卷前全跑
param([string]$Tier = "fast", [string]$Module = "")
$tests = @{
  lut = @("LutResamplerSelfTest","LutSplitReworkSelfTest")
  layout = @("PhotoLayoutEngineSelfTest","PhotoLayoutExportSelfTest","PhotoLayoutModuleSelfTest")
  misc = @("AssetParserSelfTest","CoverPersistenceSelfTest","ParseLayoutSelfTest","SceneSplitSelfTest","TimelineReworkSelfTest","UpdateServiceSelfTest","WatermarkLogicSelfTest","WatermarkWicSelfTest","BugBatchABackendSelfTest")
  shell = @("StudioOverhaulSelfTest","Stage5BossKeySelfTestRunner/Logic","Stage5BossKeySelfTestRunner/Controller","StudioShellSelfTestRunner/StudioShellSelfTest")
}
# 这几个要专用夹具目录参数，口径与 tools/check_studio.ps1 一致
$fixtureTests = @("StudioOverhaulSelfTest","TimelineReworkSelfTest","Stage5BossKeySelfTestRunner/Logic","Stage5BossKeySelfTestRunner/Controller","StudioShellSelfTestRunner/StudioShellSelfTest")
$run = if ($Tier -eq "full") { $tests.Values | ForEach-Object { $_ } }
       elseif ($Module -and $tests.ContainsKey($Module)) { $tests[$Module] }
       else { $tests.lut + $tests.misc }
foreach ($t in $run) {
  Write-Host "== $t"
  $dotnetArgs = @("run","--project","winui/tests/$t.csproj","-c","Release")
  if ($fixtureTests -contains $t) {
    $fixture = Join-Path $PWD ("evidence/selftest-" + (Split-Path $t -Leaf))
    New-Item -ItemType Directory -Force $fixture | Out-Null
    $dotnetArgs += @("--", $fixture)
  }
  & dotnet @dotnetArgs
  if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
}
Write-Host "selftest $Tier ok"
