param(
    [string]$RunId = (Get-Date -Format 'yyyyMMdd-HHmmss')
)

$ErrorActionPreference = 'Stop'
[Console]::InputEncoding = [Text.UTF8Encoding]::new($false)
[Console]::OutputEncoding = [Text.UTF8Encoding]::new($false)
$OutputEncoding = [Console]::OutputEncoding
$projectRoot = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..\..'))
$runsRoot = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '.runs'))
$runRoot = [IO.Path]::GetFullPath((Join-Path $runsRoot $RunId))
$fixtureBaseRoot = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '.fixtures'))
$fixtureRunId = [Guid]::NewGuid().ToString('N').Substring(0, 8)
$fixtureRunRoot = [IO.Path]::GetFullPath((Join-Path $fixtureBaseRoot $fixtureRunId))
$runsPrefix = $runsRoot + [IO.Path]::DirectorySeparatorChar
$fixturePrefix = $fixtureBaseRoot + [IO.Path]::DirectorySeparatorChar
if (-not $runRoot.StartsWith($runsPrefix, [StringComparison]::OrdinalIgnoreCase)) {
    throw 'RunId 必须保持在 证据目录 .runs 内。'
}
if (-not $fixtureRunRoot.StartsWith($fixturePrefix, [StringComparison]::OrdinalIgnoreCase)) {
    throw 'Fixture RunId 必须保持在项目 .t 目录内。'
}
if (Test-Path -LiteralPath $runRoot) {
    throw '该 RunId 已存在。请使用新的 RunId，避免覆盖验证记录。'
}
if (Test-Path -LiteralPath $fixtureRunRoot) {
    throw '本次 fixture RunId 已存在。请重新启动脚本生成新的短编号。'
}

New-Item -ItemType Directory -Path $runRoot | Out-Null
$environmentKeys = @('MEDIATOOLS_TEST_ROOT', 'MEDIATOOLS_SORTER_STATE', 'TEMP', 'TMP')
$previousEnvironment = @{}
foreach ($key in $environmentKeys) {
    $previousEnvironment[$key] = [Environment]::GetEnvironmentVariable($key, 'Process')
}

function Write-Utf8([string]$Path, [string[]]$Lines) {
    [IO.File]::WriteAllLines($Path, $Lines, [Text.UTF8Encoding]::new($false))
}

function Get-CountedRecords([string]$Path) {
    $lines = [IO.File]::ReadAllLines($Path)
    $passes = @($lines | Where-Object {
        ($_ -match '^\s*(?:PASS(?:[_\s:]|$)|通过[：\s])') -or
        ($_ -match '^\s*\{\s*"result"\s*:\s*"PASS"')
    }).Count
    $failures = @($lines | Where-Object {
        ($_ -match '^\s*(?:FAIL(?:[_\s:]|$)|失败[：\s]|Unhandled exception[.:]|error [A-Z]+\d{4}:)') -or
        ($_ -match '提供的文件路径不存在')
    }).Count
    [pscustomobject]@{ PassLines = $passes; FailLines = $failures }
}

function Get-TestRunnerRoot([string]$Name) {
    $path = [IO.Path]::GetFullPath((Join-Path $fixtureRunRoot $Name))
    if (-not $path.StartsWith($fixturePrefix, [StringComparison]::OrdinalIgnoreCase)) {
        throw ('Runner root escaped the project .t directory: {0}' -f $path)
    }
    return $path
}

function Get-TestFixturePath([string]$Name, [string]$ChildName = 'fixture') {
    $runnerRoot = Get-TestRunnerRoot $Name
    $path = [IO.Path]::GetFullPath((Join-Path $runnerRoot $ChildName))
    $runnerPrefix = $runnerRoot + [IO.Path]::DirectorySeparatorChar
    if (-not $path.StartsWith($runnerPrefix, [StringComparison]::OrdinalIgnoreCase)) {
        throw ('Runner fixture escaped its root: {0}' -f $path)
    }
    return $path
}

function Invoke-RecordedCase([string]$Name, [string]$CommandText, [scriptblock]$Action) {
    $caseRoot = Join-Path $runRoot $Name
    $logPath = Join-Path $runRoot ($Name + '.log')
    $tempRoot = Join-Path $runRoot ('.temp-' + $Name)
    New-Item -ItemType Directory -Force -Path $caseRoot, $tempRoot | Out-Null
    $testRoot = Get-TestRunnerRoot $Name
    New-Item -ItemType Directory -Force -Path $testRoot | Out-Null
    $env:MEDIATOOLS_TEST_ROOT = $testRoot
    $env:MEDIATOOLS_SORTER_STATE = Join-Path $testRoot 'sorter-state'
    $env:TEMP = $tempRoot
    $env:TMP = $tempRoot

    $log = [Collections.Generic.List[string]]::new()
    $log.Add('COMMAND')
    $log.Add($CommandText)
    $log.Add('OUTPUT')
    $exitCode = 1
    Push-Location $caseRoot
    try {
        $LASTEXITCODE = 0
        $output = @(& $Action 2>&1)
        $exitMarker = @($output | Where-Object { $_ -is [string] -and $_ -match '^RUNNER_EXIT_CODE=(-?\d+)$' } | Select-Object -Last 1)
        if ($exitMarker.Count -eq 0) { throw '测试 runner 没有返回明确的进程退出码。' }
        $exitCode = [int]($exitMarker[0] -replace '^RUNNER_EXIT_CODE=', '')
        foreach ($line in $output) {
            if ($line -is [string] -and $line -match '^RUNNER_EXIT_CODE=(-?\d+)$') { continue }
            $log.Add([string]$line)
        }
    } catch {
        $log.Add($_.ToString())
        if ($_.ScriptStackTrace) { $log.Add($_.ScriptStackTrace) }
        $nativeExit = $LASTEXITCODE
        $exitCode = if ($null -ne $nativeExit -and $nativeExit -ne 0) { $nativeExit } else { 1 }
    } finally {
        Pop-Location
    }
    $log.Add(('EXIT_CODE {0}' -f $exitCode))
    Write-Utf8 $logPath $log.ToArray()
    $counts = Get-CountedRecords $logPath
    if ($exitCode -ne 0 -and $counts.FailLines -eq 0) { $counts.FailLines = 1 }
    $status = if ($exitCode -eq 0 -and $counts.FailLines -eq 0) { 'PASS' } else { 'FAIL' }
    [pscustomobject]@{ Name = $Name; Status = $status; ExitCode = $exitCode; PassLines = $counts.PassLines; FailLines = $counts.FailLines; Log = $logPath; Command = $CommandText }
}

function Add-SkippedCase([string]$Name, [string]$CommandText, [string]$Reason) {
    $logPath = Join-Path $runRoot ($Name + '.log')
    Write-Utf8 $logPath @(
        ('COMMAND {0}' -f $CommandText),
        'STATUS SKIPPED',
        ('REASON {0}' -f $Reason),
        'EXIT_CODE N/A',
        'PASS_LINES 0',
        'FAIL_LINES 0'
    )
    [pscustomobject]@{ Name = $Name; Status = 'SKIPPED'; ExitCode = 'N/A'; PassLines = 0; FailLines = 0; Log = $logPath; Command = $CommandText }
}

function Link-OrCopyFile([string]$Source, [string]$Destination) {
    New-Item -ItemType Directory -Force -Path (Split-Path -Parent $Destination) | Out-Null
    Copy-Item -LiteralPath $Source -Destination $Destination -ErrorAction Stop
}

function Prepare-StudioRunnerSnapshot([string]$CaseDirectory, [string]$ProjectRoot) {
    $snapshotRoot = Join-Path $CaseDirectory 'runner-snapshot'
    $archivePath = Join-Path $CaseDirectory 'runner-snapshot.zip'
    New-Item -ItemType Directory -Path $snapshotRoot | Out-Null
    & git archive --format=zip ("--output={0}" -f $archivePath) HEAD -- winui
    if ($LASTEXITCODE -ne 0) { throw ('git archive failed with exit code {0}.' -f $LASTEXITCODE) }
    [IO.Compression.ZipFile]::ExtractToDirectory($archivePath, $snapshotRoot)

    $worktreePaths = @(git diff HEAD --name-only -- winui)
    $worktreePaths += @(git ls-files --others --exclude-standard -- winui)
    foreach ($relativePath in ($worktreePaths | Sort-Object -Unique)) {
        if (-not $relativePath.StartsWith('winui/', [StringComparison]::OrdinalIgnoreCase)) { continue }
        $source = Join-Path $ProjectRoot $relativePath.Replace('/', [IO.Path]::DirectorySeparatorChar)
        $destination = Join-Path $snapshotRoot $relativePath.Replace('/', [IO.Path]::DirectorySeparatorChar)
        $destinationFullPath = [IO.Path]::GetFullPath($destination)
        $snapshotPrefix = [IO.Path]::GetFullPath($snapshotRoot) + [IO.Path]::DirectorySeparatorChar
        if (-not $destinationFullPath.StartsWith($snapshotPrefix, [StringComparison]::OrdinalIgnoreCase)) {
            throw ('Worktree overlay escaped the runner snapshot: {0}' -f $relativePath)
        }
        if (Test-Path -LiteralPath $source -PathType Leaf) {
            New-Item -ItemType Directory -Force -Path (Split-Path -Parent $destination) | Out-Null
            Copy-Item -LiteralPath $source -Destination $destination -Force
        } elseif (Test-Path -LiteralPath $destination -PathType Leaf) {
            Remove-Item -LiteralPath $destination
        }
    }

    $baselineAssets = Join-Path $projectRoot 'evidence/module-split/.tmp-baseline/winui/src/MediaTools.WinUI/Assets'
    $snapshotAssets = Join-Path $snapshotRoot 'winui/src/MediaTools.WinUI/Assets'
    $sourceSums = Join-Path $snapshotAssets 'ffmpeg-shared/SHA256SUMS.txt'
    $modelSums = Join-Path $snapshotAssets 'Models/SHA256SUMS.txt'
    $sharedFiles = @('avcodec-62.dll', 'avformat-62.dll', 'avutil-60.dll', 'swresample-6.dll', 'swscale-9.dll')
    foreach ($fileName in $sharedFiles) {
        $source = Join-Path $baselineAssets ('ffmpeg-shared/' + $fileName)
        $destination = Join-Path $snapshotAssets ('ffmpeg-shared/' + $fileName)
        if (-not (Test-Path -LiteralPath $source -PathType Leaf)) { throw ('Missing verified baseline file: {0}' -f $source) }
        $checksumLine = Get-Content -Encoding ascii -LiteralPath $sourceSums | Where-Object { $_ -match ('\s' + [regex]::Escape($fileName) + '$') } | Select-Object -First 1
        if (-not $checksumLine) { throw ('Missing checksum entry for {0}' -f $fileName) }
        $expected = ($checksumLine -split '\s+')[0]
        $actual = (Get-FileHash -Algorithm SHA256 -LiteralPath $source).Hash
        if ($actual -ne $expected) { throw ('Baseline checksum mismatch: {0}' -f $fileName) }
        Copy-Item -LiteralPath $source -Destination $destination -Force
    }
    $sourceModel = Join-Path $baselineAssets 'Models/orientation.onnx'
    $destinationModel = Join-Path $snapshotAssets 'Models/orientation.onnx'
    if (-not (Test-Path -LiteralPath $sourceModel -PathType Leaf)) { throw ('Missing verified baseline model: {0}' -f $sourceModel) }
    $modelLine = Get-Content -Encoding ascii -LiteralPath $modelSums | Where-Object { $_ -match '\sorientation\.onnx$' } | Select-Object -First 1
    if (-not $modelLine) { throw 'Missing orientation.onnx checksum entry.' }
    $expectedModel = ($modelLine -split '\s+')[0]
    $actualModel = (Get-FileHash -Algorithm SHA256 -LiteralPath $sourceModel).Hash
    if ($actualModel -ne $expectedModel) { throw 'Baseline orientation model checksum mismatch.' }
    Copy-Item -LiteralPath $sourceModel -Destination $destinationModel -Force

    [pscustomobject]@{
        Project = Join-Path $snapshotRoot 'winui/tests/StudioOverhaulSelfTest.csproj'
        Model = $destinationModel
        SnapshotRoot = $snapshotRoot
    }
}

$results = [Collections.Generic.List[object]]::new()
try {
    Push-Location $projectRoot
    try {
        $trackedProjects = @(git ls-files -- 'winui/tests/*.csproj' 'winui/tests/**/*.csproj' | Sort-Object -Unique)
        $moduleProject = 'winui/tests/PhotoLayoutModuleSelfTest.csproj'
        $moduleIsTracked = $trackedProjects -contains $moduleProject
        $moduleExists = Test-Path -LiteralPath (Join-Path $projectRoot $moduleProject)
        $existingProjects = @($trackedProjects | Where-Object { $_ -ne $moduleProject })
        if ($existingProjects.Count -ne 13) {
            throw ('预期 13 个既有已跟踪测试项目。实际为 {0}。' -f $existingProjects.Count)
        }

        $branch = (& git branch --show-current).Trim()
        $commit = (& git rev-parse HEAD).Trim()
        $dotnetVersion = (& dotnet --version 2>&1 | Out-String).Trim()
        $python = Get-Command python.exe -ErrorAction SilentlyContinue
        $ffmpeg = Get-Command ffmpeg.exe -ErrorAction SilentlyContinue
        $ffprobe = Get-Command ffprobe.exe -ErrorAction SilentlyContinue
        $sharedDirectory = Join-Path $projectRoot 'winui/src/MediaTools.WinUI/Assets/ffmpeg-shared'
        $modelPath = Join-Path $projectRoot 'winui/src/MediaTools.WinUI/Assets/Models/orientation.onnx'
        $requiredFfmpegFiles = @('avcodec-62.dll', 'avformat-62.dll', 'avutil-60.dll', 'swresample-6.dll', 'swscale-9.dll')
        $missingFfmpegFiles = @($requiredFfmpegFiles | Where-Object { -not (Test-Path -LiteralPath (Join-Path $sharedDirectory $_)) })
        $desktopSession = [Diagnostics.Process]::GetCurrentProcess().SessionId
        $preflight = @(
            'SELFTEST PREFLIGHT',
            ('date_local {0}' -f (Get-Date -Format o)),
            ('branch {0}' -f $branch),
            ('head {0}' -f $commit),
            ('tracked_csproj_count_existing {0}' -f $existingProjects.Count),
            ('tracked_csproj_count_total {0}' -f $trackedProjects.Count),
            ('module_test_csproj_tracked {0}' -f $moduleIsTracked),
            ('short_fixture_run_id {0}' -f $fixtureRunId),
            ('fixture_root {0}' -f $fixtureRunRoot),
            ('dotnet_sdk {0}' -f $dotnetVersion),
            ('python {0}' -f $(if ($python) { $python.Source } else { 'MISSING' })),
            ('ffmpeg {0}' -f $(if ($ffmpeg) { $ffmpeg.Source } else { 'MISSING' })),
            ('ffprobe {0}' -f $(if ($ffprobe) { $ffprobe.Source } else { 'MISSING' })),
            ('release_shared_dll_missing {0}' -f ($missingFfmpegFiles -join ',')),
            ('orientation_model {0}' -f $(if (Test-Path -LiteralPath $modelPath) { 'present' } else { 'MISSING' })),
            ('interactive_session_id {0}' -f $desktopSession),
            'canonical_entrypoint tools/check_studio.ps1 tests remains unchanged; it was not run because it writes evidence/YYYYMMDD outside this run folder.',
            'Its five child projects and Python check are invoked independently below, each with a .runs log.',
            'PASS_LINES and FAIL_LINES count explicit runner output records, not inferred test cases.'
        )
        $sourceOnlyProjects = @($trackedProjects | Where-Object { [IO.Path]::GetFileNameWithoutExtension($_) -in @('IngestVerifySelfTest', 'CardIngestSelfTest', 'Stage3IngestSelfTest', 'Stage4TimelineLutSelfTest', 'SettingsRestoreSelfTest', 'BossKeySelfTest', 'BossKeyLaunchSelfTest', 'TimelinePageSupportSelfTest', 'Win2DProjectionSelfTest') })
        if ($sourceOnlyProjects.Count -gt 0) { throw ('Standalone tests unexpectedly gained tracked projects. Review each runner before use: {0}' -f ($sourceOnlyProjects -join ', ')) }
        Write-Utf8 (Join-Path $runRoot 'preflight.txt') $preflight
        Write-Output (Join-Path $runRoot 'preflight.txt')

        $results.Add((Invoke-RecordedCase 'BossKeyUiWiring' 'python winui/tools/verify_bosskey_ui_v2.py' {
            & python (Join-Path $projectRoot 'winui/tools/verify_bosskey_ui_v2.py')
            'RUNNER_EXIT_CODE=' + $LASTEXITCODE
        }))

        foreach ($project in $existingProjects) {
            $relativeProject = $project.Replace('/', [IO.Path]::DirectorySeparatorChar)
            $name = [IO.Path]::GetFileNameWithoutExtension($relativeProject)
            if ($name -eq 'BugBatchABackendSelfTest') {
                continue
            }
            if ($name -eq 'WatermarkWicSelfTest' -and $desktopSession -eq 0) {
                $results.Add((Add-SkippedCase $name 'dotnet run --project winui/tests/WatermarkWicSelfTest.csproj -c Release' '当前进程处于 Session 0。按 runner 约定从 Session 1 重跑，不以服务会话结果判 WinUI/HEIF。'))
                continue
            }
            if ($name -eq 'StudioOverhaulSelfTest' -and -not (Test-Path -LiteralPath (Join-Path $projectRoot 'evidence/module-split/.tmp-baseline/winui/src/MediaTools.WinUI/Assets/ffmpeg-shared/avcodec-62.dll'))) {
                $results.Add((Add-SkippedCase $name 'dotnet run --project winui/tests/StudioOverhaulSelfTest.csproj -c Release -- <fixture>' '缺少经校验、仅用于隔离快照的基线 FFmpeg 资产。'))
                continue
            }
            if ($name -eq 'StudioOverhaulSelfTest' -and -not (Test-Path -LiteralPath (Join-Path $projectRoot 'evidence/module-split/.tmp-baseline/winui/src/MediaTools.WinUI/Assets/Models/orientation.onnx'))) {
                $results.Add((Add-SkippedCase $name 'dotnet run --project winui/tests/StudioOverhaulSelfTest.csproj -c Release -- <fixture>' '完整 runner 缺少本地 orientation.onnx 测试资产。'))
                continue
            }

            $caseDirectory = Join-Path $runRoot $name
            $fixture = Get-TestFixturePath $name
            $runnerProject = Join-Path $projectRoot $project
            $studioAssets = $null
            if ($name -eq 'StudioOverhaulSelfTest') {
                $studioAssets = Prepare-StudioRunnerSnapshot $caseDirectory $projectRoot
                $runnerProject = $studioAssets.Project
            }
            $arguments = @('run', '--artifacts-path', (Join-Path $runRoot '.artifacts'), '--project', $runnerProject, '-c', 'Release', '--')
            switch ($name) {
                'AssetParserSelfTest' {
                    $assetFixture = Get-TestFixturePath $name 'AssetParserFixture'
                    $arguments += $assetFixture
                }
                'LutSplitReworkSelfTest' {
                    if (-not $ffmpeg) {
                        $results.Add((Add-SkippedCase $name ('dotnet run --project {0} -c Release -- <root> <evidence> <ffmpeg>' -f $project) 'LutSplitReworkSelfTest 需要可执行的 ffmpeg.exe，当前预检未找到。'))
                        continue
                    }
                    $layoutEvidence = Join-Path (Get-TestRunnerRoot $name) 'LutSplitReworkSelfTest-evidence'
                    $arguments += @($projectRoot, $layoutEvidence, $ffmpeg.Source)
                }
                'PhotoLayoutExportSelfTest' { $arguments += $fixture }
                'Controller' { $arguments += $fixture }
                'Logic' { $arguments += $fixture }
                'StudioOverhaulSelfTest' {
                    $toolDirectory = Join-Path (Get-TestRunnerRoot $name) 'Tools'
                    New-Item -ItemType Directory -Force -Path $toolDirectory | Out-Null
                    Link-OrCopyFile $ffmpeg.Source (Join-Path $toolDirectory 'ffmpeg.exe')
                    Link-OrCopyFile $ffprobe.Source (Join-Path $toolDirectory 'ffprobe.exe')
                    Link-OrCopyFile $studioAssets.Model (Join-Path $toolDirectory 'orientation.onnx')
                    $arguments += $fixture
                }
                'StudioShellSelfTest' { $arguments += $fixture }
                'TimelineReworkSelfTest' { $arguments += $fixture }
                'UpdateServiceSelfTest' { $arguments += (Get-TestFixturePath $name 'UpdateServiceFixture') }
            }
            $command = 'dotnet ' + ($arguments -join ' ')
            $actionArguments = @($arguments)
            $results.Add((Invoke-RecordedCase $name $command {
                & dotnet @actionArguments
                'RUNNER_EXIT_CODE=' + $LASTEXITCODE
            }))
        }

        if ($moduleExists) {
            $case = 'PhotoLayoutModuleSelfTest'
            $caseDirectory = Join-Path $runRoot $case
            $moduleRunner = Join-Path $projectRoot $moduleProject
            $arguments = @('run', '--artifacts-path', (Join-Path $runRoot '.artifacts'), '--project', $moduleRunner, '-c', 'Release', '--', (Get-TestFixturePath $case 'module-fixtures'))
            $actionArguments = @($arguments)
            $results.Add((Invoke-RecordedCase $case ('dotnet ' + ($arguments -join ' ')) {
                & dotnet @actionArguments
                'RUNNER_EXIT_CODE=' + $LASTEXITCODE
            }))
        }

        $standalone = @(
            'winui/tests/IngestVerifySelfTest.cs: no tracked .csproj or established runner command.',
            'winui/tests/CardIngestSelfTest.cs: no tracked .csproj or established runner command.',
            'winui/tests/Stage3IngestSelfTest.cs: no tracked .csproj or established runner command.',
            'winui/tests/Stage4TimelineLutSelfTest.cs: no tracked .csproj or established runner command.',
            'winui/tests/SettingsRestoreSelfTest.cs: no tracked .csproj or established runner command.',
            'winui/tests/BossKeySelfTest.cs: no tracked .csproj or established runner command.',
            'winui/tests/BossKeyLaunchSelfTest.cs: no tracked .csproj or established runner command.',
            'winui/tests/TimelinePageSupportSelfTest.cs: no tracked .csproj or established runner command.',
            'winui/tests/Win2DProjectionSelfTest.cs: no tracked .csproj or established runner command.'
        )
        Write-Utf8 (Join-Path $runRoot 'excluded-standalone.txt') $standalone
        $results.Add((Add-SkippedCase 'Standalone-cs' 'no official runner command' ('No tracked test project exists for these files; the script does not create runner projects: {0}' -f ($standalone -join ' '))))
        $results.Add((Add-SkippedCase 'BugBatchABackendSelfTest' 'dotnet run --project winui/tests/BugBatchABackendSelfTest.csproj -c Release -- selftest' '其 fixture 通过 Environment.SpecialFolder.UserProfile 写入临时目录。授权只允许本 worktree 与 evidence 写入，因此不启动该 runner。'))
    } finally {
        Pop-Location
    }

    $summaryLines = [Collections.Generic.List[string]]::new()
    $summaryLines.Add(('run_id {0}' -f $RunId))
    $summaryLines.Add(('tracked_csproj_count_existing 13'))
    foreach ($result in $results) {
        $summaryLines.Add(('[{0}] status={1} exit={2} PASS_lines={3} FAIL_lines={4} log={5}' -f $result.Name, $result.Status, $result.ExitCode, $result.PassLines, $result.FailLines, $result.Log))
        $summaryLines.Add(('  command={0}' -f $result.Command))
    }
    Write-Utf8 (Join-Path $runRoot 'summary.txt') $summaryLines.ToArray()
    $summaryLines | ForEach-Object { Write-Output $_ }
    if (@($results | Where-Object Status -eq 'FAIL').Count -gt 0) { exit 1 }
    if (@($results | Where-Object Status -eq 'SKIPPED').Count -gt 0) { exit 2 }
} finally {
    foreach ($key in $environmentKeys) {
        [Environment]::SetEnvironmentVariable($key, $previousEnvironment[$key], 'Process')
    }
}
