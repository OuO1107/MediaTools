param([Parameter(Mandatory = $true)][string]$Plan)
$ErrorActionPreference = 'Stop'
$planPath = [IO.Path]::GetFullPath($Plan)
$work = [IO.Path]::GetDirectoryName($planPath)
$log = Join-Path $work 'install.log'
function Write-UpdateLog([string]$Message) {
    $stamp = [DateTimeOffset]::Now.ToOffset([TimeSpan]::FromHours(8)).ToString('o')
    Add-Content -LiteralPath $log -Value "$stamp $Message" -Encoding UTF8
}
function Assert-Within([string]$Child, [string]$Parent) {
    $childFull = [IO.Path]::GetFullPath($Child)
    $parentFull = [IO.Path]::GetFullPath($Parent).TrimEnd('\') + '\'
    if (-not $childFull.StartsWith($parentFull, [StringComparison]::OrdinalIgnoreCase)) { throw 'Path outside permitted directory' }
    return $childFull
}
$exitCode = 1
$copied = New-Object 'System.Collections.Generic.List[object]'
$attempted = New-Object 'System.Collections.Generic.List[object]'
$install = $null
$parentExited = $false
$started = $null
try {
    $config = Get-Content -LiteralPath $planPath -Raw | ConvertFrom-Json
    if ([IO.Path]::GetFullPath($config.WorkingDirectory).TrimEnd('\') -ne $work.TrimEnd('\')) { throw 'Working directory mismatch' }
    $install = [IO.Path]::GetFullPath($config.InstallDirectory).TrimEnd('\')
    $stage = Assert-Within $config.StageDirectory $work
    $backup = Assert-Within (Join-Path $work 'backup.bak') $work
    if ($work.StartsWith($install + '\', [StringComparison]::OrdinalIgnoreCase) -or $work -eq $install) { throw 'Install/cache overlap' }
    if ($config.Executable -ne 'MediaTools.WinUI.exe' -or -not (Test-Path -LiteralPath (Join-Path $stage $config.Executable))) { throw 'Invalid executable' }
    # 精确核对进程身份，只等待原主进程，不终止任何进程。
    $parent = Get-Process -Id ([int]$config.ProcessId) -ErrorAction SilentlyContinue
    if ($parent -and $parent.StartTime.ToUniversalTime().Ticks -eq [long]$config.ProcessStartUtcTicks) {
        if (-not $parent.WaitForExit(120000)) { throw 'Parent did not exit in time' }
    }
    $parentExited = $true
    Write-UpdateLog 'Parent exited; starting backup'
    New-Item -ItemType Directory -Path $backup -Force | Out-Null
    $files = @(Get-ChildItem -LiteralPath $stage -File -Recurse)
    foreach ($file in $files) {
        if (($file.Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0) { throw 'Reparse file rejected' }
        $relative = $file.FullName.Substring($stage.TrimEnd('\').Length + 1)
        $target = Assert-Within (Join-Path $install $relative) $install
        $saved = Assert-Within (Join-Path $backup $relative) $backup
        $cursor = [IO.Path]::GetDirectoryName($target)
        while ($cursor.Length -ge $install.Length) {
            if ((Test-Path -LiteralPath $cursor) -and ((Get-Item -LiteralPath $cursor -Force).Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0) { throw 'Reparse destination rejected' }
            $cursor = [IO.Path]::GetDirectoryName($cursor)
        }
        $existed = Test-Path -LiteralPath $target
        if ($existed) {
            if (((Get-Item -LiteralPath $target -Force).Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0) { throw 'Reparse destination rejected' }
            New-Item -ItemType Directory -Path ([IO.Path]::GetDirectoryName($saved)) -Force | Out-Null
            Copy-Item -LiteralPath $target -Destination $saved -Force
        }
        $copied.Add([PSCustomObject]@{ Target = $target; Saved = $saved; Existed = $existed; Source = $file.FullName })
    }
    $copied | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $work 'backup-manifest.json') -Encoding UTF8
    Write-UpdateLog 'Backup complete; replacing files'
    foreach ($entry in $copied) {
        New-Item -ItemType Directory -Path ([IO.Path]::GetDirectoryName($entry.Target)) -Force | Out-Null
        # 写前记账：即使 CopyFile 只写了一部分，回滚仍涵盖这项。
        $attempted.Add($entry)
        Copy-Item -LiteralPath $entry.Source -Destination $entry.Target -Force
    }
    $started = Start-Process -FilePath (Join-Path $install $config.Executable) -WorkingDirectory $install -WindowStyle Hidden -PassThru
    if ($started.WaitForExit(4000)) { throw 'New application exited before startup confirmation' }
    Write-UpdateLog 'Update complete; new application started'
    # 仅清本轮已验证的 staging/包；保留回滚备份与日志用于诊断。
    try {
        Remove-Item -LiteralPath (Assert-Within $stage $work) -Recurse -Force
        $package = Assert-Within (Join-Path $work 'package.zip') $work
        if (Test-Path -LiteralPath $package) { Remove-Item -LiteralPath $package -Force }
    }
    catch { Write-UpdateLog 'Installed successfully; cache cleanup pending' }
    $exitCode = 0
}
catch {
    Write-UpdateLog ('Update failed; rollback requested; HRESULT=0x{0:X8}' -f $_.Exception.HResult)
    # 只结束本次脚本拉起的新进程；绝不按进程名寻找或终止其他实例。
    if ($started -and -not $started.HasExited) { $started.Kill(); $started.WaitForExit(5000) | Out-Null }
    $rollbackOk = $true
    foreach ($entry in $attempted) {
        try {
            $target = Assert-Within $entry.Target $install
            if ($entry.Existed) { Copy-Item -LiteralPath $entry.Saved -Destination $target -Force }
            elseif (Test-Path -LiteralPath $target) { Remove-Item -LiteralPath $target -Force }
        }
        catch {
            # 被独占锁挡住、但文件原字节未改时，也允许重启完好的旧版。
            $same = $false
            if ($entry.Existed) {
                try { $same = (Get-FileHash -LiteralPath $entry.Target -Algorithm SHA256).Hash -eq (Get-FileHash -LiteralPath $entry.Saved -Algorithm SHA256).Hash } catch { }
            }
            if (-not $same) { $rollbackOk = $false; Write-UpdateLog 'Rollback file failed; backup retained' }
        }
    }
    if ($parentExited -and $rollbackOk) {
        try {
            Start-Process -FilePath (Join-Path $install 'MediaTools.WinUI.exe') -WorkingDirectory $install -WindowStyle Hidden | Out-Null
            Write-UpdateLog 'Rollback complete; old application restarted'
        }
        catch { Write-UpdateLog 'Rollback restored files; restart failed' }
    }
}
exit $exitCode
