param([ValidateSet('build','tests','download','all')][string]$Step = 'all')
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot
Push-Location $root
try {
    $output = Join-Path $root ('evidence/' + (Get-Date -Format 'yyyyMMdd-HHmmss'))
    New-Item -ItemType Directory -Path $output | Out-Null
    Write-Host $output
    function Invoke-StudioCheck([string]$Name, [string[]]$Arguments) {
        $log = Join-Path $output "$Name.log"
        Get-Date -Format o | Set-Content $log
        & dotnet @Arguments 2>&1 | Tee-Object -FilePath $log -Append | Select-Object -Last 12
        $code = $LASTEXITCODE
        "$(Get-Date -Format o) exit=$code" | Add-Content $log
        if ($code -ne 0) { throw "$Name 失败，详见 $log" }
    }
    if ($Step -eq 'download') {
        Invoke-StudioCheck 'download' @('run','--project','winui/tests/StudioOverhaulSelfTest.csproj','-c','Release','--',"$output/tools",'--download')
        return
    }
    if ($Step -ne 'tests') {
        Invoke-StudioCheck 'build' @('build','winui/MediaTools.WinUI.sln','-c','Release','-p:Platform=x64','-m:1','--nologo','-v','minimal')
    }
    if ($Step -ne 'build') {
        $scriptLog = Join-Path $output 'bosskey-v2.log'
        Get-Date -Format o | Set-Content $scriptLog
        python winui/tools/verify_bosskey_ui_v2.py | Tee-Object $scriptLog -Append
        if ($LASTEXITCODE -ne 0) { throw '老板键 Studio 接线自检失败' }
        foreach ($project in @('StudioOverhaulSelfTest','TimelineReworkSelfTest','Stage5BossKeySelfTestRunner/Logic','Stage5BossKeySelfTestRunner/Controller','StudioShellSelfTestRunner/StudioShellSelfTest')) {
            $name = Split-Path $project -Leaf
            Invoke-StudioCheck $name @('run','--project',"winui/tests/$project.csproj",'-c','Release','--',(Join-Path $output $name))
        }
    }
} finally { Pop-Location }
