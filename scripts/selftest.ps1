# 自测分级：fast 只跑与改动相关的，full 交卷前全跑
param([string]$Tier = "fast", [string]$Module = "")
$tests = @{
  lut = @("LutResamplerSelfTest","LutSplitReworkSelfTest")
  layout = @("PhotoLayoutEngineSelfTest","PhotoLayoutExportSelfTest","PhotoLayoutModuleSelfTest")
  misc = @("AssetParserSelfTest","CoverPersistenceSelfTest","TimelineReworkSelfTest","UpdateServiceSelfTest","WatermarkLogicSelfTest","WatermarkWicSelfTest","BugBatchABackendSelfTest")
  full = @("StudioOverhaulSelfTest")
}
$run = if ($Tier -eq "full") { $tests.Values | ForEach-Object { $_ } }
       elseif ($Module -and $tests.ContainsKey($Module)) { $tests[$Module] }
       else { $tests.lut + $tests.misc }
foreach ($t in $run) {
  Write-Host "== $t"
  dotnet run --project "winui/tests/$t.csproj" -c Release
  if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
}
Write-Host "selftest $Tier ok"
