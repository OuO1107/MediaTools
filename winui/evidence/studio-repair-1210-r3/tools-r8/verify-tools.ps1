param([Parameter(Mandatory)][string]$OutDir)
$ErrorActionPreference = 'Stop'
if ($PSVersionTable.PSVersion.Major -ne 5) { throw 'Run with Windows PowerShell 5.1.' }
$root = Split-Path -Parent $PSScriptRoot
$repo = [IO.Path]::GetFullPath((Join-Path $root '../../..'))
$app = Join-Path $repo 'dist/studio-clean-20261210-145153'
if (Test-Path -LiteralPath $OutDir) { throw 'Output exists.' }
New-Item -ItemType Directory -Path $OutDir | Out-Null
$report = [ordered]@{ time = [DateTimeOffset]::Now.ToString('O'); version = $PSVersionTable.PSVersion.ToString(); checks = @() }
foreach ($script in @('trace-render.ps1', 'collect-render.ps1')) {
    $tokens = $null
    $errors = $null
    $scriptPath = Join-Path $root $script
    $null = [Management.Automation.Language.Parser]::ParseFile($scriptPath, [ref]$tokens, [ref]$errors)
    $report.checks += [ordered]@{ kind = 'parse'; script = $script; errors = @($errors | ForEach-Object { $_.Message }) }
    if ($errors.Count) { throw "Parse errors: $script" }
}
foreach ($case in @('missing-exe', 'existing-output')) {
    $target = Join-Path $OutDir $case
    $testApp = $app
    if ($case -eq 'missing-exe') { $testApp = Join-Path $OutDir 'absent-app' }
    else { New-Item -ItemType Directory -Path $target | Out-Null }
    $arguments = '-NoProfile -NonInteractive -ExecutionPolicy Bypass -File "{0}" -AppDir "{1}" -OutDir "{2}" -Mode passive' -f (Join-Path $root 'collect-render.ps1'), $testApp, $target
    $child = Start-Process -FilePath "$PSHOME\powershell.exe" -ArgumentList $arguments -Wait -PassThru -WindowStyle Hidden -RedirectStandardOutput (Join-Path $OutDir "$case.stdout.log") -RedirectStandardError (Join-Path $OutDir "$case.stderr.log")
    $result = $child.ExitCode
    $entry = @(Get-ChildItem -LiteralPath $OutDir -Filter "$(Split-Path -Leaf $target).collect-entry.*.log")
    $report.checks += [ordered]@{ kind = $case; exitCode = $result; entryLogs = $entry.Count }
    if ($result -eq 0 -or $entry.Count -ne 1 -or -not (Select-String -LiteralPath $entry[0].FullName -SimpleMatch 'COLLECT-ERROR')) { throw "Missing failure evidence: $case" }
}
foreach ($mode in @('passive', 'probe')) {
    $target = Join-Path $OutDir $mode
    $arguments = '-NoProfile -NonInteractive -ExecutionPolicy Bypass -File "{0}" -AppDir "{1}" -OutDir "{2}" -Mode {3} -InitialRect "2620,60,1024,720"' -f (Join-Path $root 'collect-render.ps1'), $app, $target, $mode
    $child = Start-Process -FilePath "$PSHOME\powershell.exe" -ArgumentList $arguments -Wait -PassThru -WindowStyle Hidden -RedirectStandardOutput (Join-Path $OutDir "$mode.stdout.log") -RedirectStandardError (Join-Path $OutDir "$mode.stderr.log")
    $result = $child.ExitCode
    if ($result -ne 0) { throw "Collect failed: $mode rc=$result" }
    $manifest = Get-Content -LiteralPath (Join-Path $target 'manifest.json') -Raw | ConvertFrom-Json
    $images = @(Get-ChildItem -LiteralPath $target -Filter '*.png')
    foreach ($capture in $manifest.captures) {
        foreach ($kind in @('printwindow', 'screen')) {
            if ((Get-FileHash -LiteralPath $capture.$kind.path).Hash -ne $capture.$kind.sha256) { throw 'Image hash mismatch.' }
        }
    }
    $report.checks += [ordered]@{ kind = $mode; exitCode = $result; status = $manifest.status; images = $images.Count; pid = $manifest.pid; foregroundBefore = $manifest.foregroundBefore; foregroundAfter = $manifest.foregroundAfter }
    if ($images.Count -ne 6 -or $manifest.status -ne 'captured') { throw "Incomplete captures: $mode" }
}
$report | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath (Join-Path $OutDir 'verification.json') -Encoding UTF8
$report | ConvertTo-Json -Depth 8
