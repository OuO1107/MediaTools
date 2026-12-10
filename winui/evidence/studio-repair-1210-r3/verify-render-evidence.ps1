param([string]$Package = (Get-Content (Join-Path $PSScriptRoot 'package-path.txt') -Raw).Trim())
$ErrorActionPreference = 'Stop'
$files = @(Get-ChildItem -LiteralPath $Package -Recurse -File)
if ($files | Where-Object Name -eq safe-mode.ini) { throw '发现禁止文件 safe-mode.ini' }
$checked = 0
foreach ($line in Get-Content -LiteralPath (Join-Path $Package 'SHA256SUMS.txt')) {
    if ($line -notmatch '^([0-9a-f]{64})  (.+)$') { throw "校验行格式错误：$line" }
    $expected = $Matches[1]
    $path = Join-Path $Package $Matches[2]
    if ((Get-FileHash -LiteralPath $path).Hash.ToLowerInvariant() -ne $expected) { throw "成品哈希不符：$path" }
    $checked++
}
$runs = foreach ($mode in @('off', 'passive', 'probe')) {
    $directory = Join-Path $PSScriptRoot "dev-$mode"
    $manifest = Get-Content -LiteralPath (Join-Path $directory 'manifest.json') -Raw | ConvertFrom-Json
    if ($manifest.status -ne 'captured' -or -not $manifest.processAlive -or $manifest.errors.Count) { throw "$mode 取证失败" }
    if ($manifest.foregroundBefore -ne $manifest.foregroundAfter) { throw "$mode 前台发生变化" }
    foreach ($capture in $manifest.captures) {
        if (-not $capture.visible -or $capture.iconic -or $capture.cloaked -ne 0 -or -not $capture.printWindowOk) { throw "$mode 窗口状态不合取证要求" }
        foreach ($kind in @('printwindow', 'screen')) {
            if ((Get-FileHash -LiteralPath $capture.$kind.path).Hash -ne $capture.$kind.sha256) { throw "$mode 截图哈希不符" }
        }
    }
    $text = Get-Content -LiteralPath (Get-ChildItem -LiteralPath (Join-Path $directory 'diagnostics') -Filter '*.log').FullName -Raw
    if ($mode -eq 'off' -and $text.Contains('RenderDiag.')) { throw '默认关闭模式出现诊断标记' }
    if ($mode -ne 'off' -and ($text -notmatch 'RenderDiag.Islands .*connected=True' -or $text -match 'RenderDiag\..*failed')) { throw "$mode 内容岛诊断失败" }
    if ($mode -eq 'passive' -and $text -match 'RenderDiag\.(Commit|Bitmap)\.') { throw '被动模式出现主动探针' }
    if ($mode -eq 'probe' -and ($text -notmatch 'RenderDiag.Commit.completed' -or $text -notmatch 'RenderDiag.Bitmap.completed' -or $text -notmatch 'RenderDiag.Stop')) { throw '主动探针或30秒释放未验证' }
    [ordered]@{
        mode = $mode; pid = $manifest.pid; hwnd = $manifest.hwnd
        foregroundUnchanged = $true; captures = $manifest.captures.Count
        diagnosticErrors = 0; runtimeFailurePresent = ($text -match 'App.RuntimeFailure')
        screenshot = $manifest.captures[-1].screen
    }
}
$summary = [ordered]@{
    verifiedAt = [DateTimeOffset]::UtcNow.ToOffset([TimeSpan]::FromHours(8)).ToString('O')
    package = $Package; files = $files.Count; bytes = ($files | Measure-Object Length -Sum).Sum
    verifiedHashEntries = $checked; safeModeFiles = 0
    managedSha256 = (Get-FileHash -LiteralPath (Join-Path $Package 'MediaTools.WinUI.dll')).Hash
    runs = @($runs); etw = '未验：当前令牌未提权；只验证权限门禁，不把它算作轨迹采集通过'
    scope = '开发主机VDD、已有深色老板键页设置；不代表MTQA，不重验A/B，不宣称C已修复'
}
$summary | ConvertTo-Json -Depth 9 | Set-Content -LiteralPath (Join-Path $PSScriptRoot 'verification.json') -Encoding utf8
$summary | ConvertTo-Json -Depth 9
