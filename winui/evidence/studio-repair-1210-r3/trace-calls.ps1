param([string]$Revision = 'before-diagnostics')
$ErrorActionPreference = 'Stop'
$repo = (Resolve-Path (Join-Path $PSScriptRoot '../../..')).Path
$output = Join-Path $PSScriptRoot "calls-$Revision.txt"
$queries = @(
    @{ Pattern = 'OnLaunched|new MainWindow|ShowAtStartup|BeforeShow|AfterShow|CompositionTarget.Rendering|OnRendering'; Paths = @('winui/src/MediaTools.WinUI') },
    @{ Pattern = 'ShellRoot.Loaded|OnShellLoaded|ShellRoot.ActualWidth|ContentFrame.Navigate|OnContentNavigated|ContentFrame.Content|OnContentNavigationFailed|OnClosed|Dispose'; Paths = @('winui/src/MediaTools.WinUI/MainWindow.xaml.cs') },
    @{ Pattern = 'StartupTrace\.|internal static void Mark|internal static void Failure|private static void Write|MEDIATOOLS_DIAGNOSTICS_DIRECTORY|Append\(|DwmGetWindowAttribute|DwmSetWindowAttribute|GetCloakState|LogWindowState|IsWindowVisible|IsIconic'; Paths = @('winui/src/MediaTools.WinUI/App.xaml.cs', 'winui/src/MediaTools.WinUI/FirstFramePresenter.cs') },
    @{ Pattern = 'safe-mode|OutputDirectory|Remove-Item|publish|SHA256'; Paths = @('tools/package_studio_clean.ps1', 'winui/src/MediaTools.WinUI/MediaTools.WinUI.csproj') }
)
if (Test-Path -LiteralPath (Join-Path $repo 'winui/src/MediaTools.WinUI/RenderPipelineDiagnostics.cs')) {
    $queries += @{ Pattern = 'RenderPipelineDiagnostics|_renderDiagnostics|RequestCommitAsync|RenderAsync|FindAllForCurrentThread|ContentIslandEnvironment|TryStart|OnTick|Dispose|Read\(|Failure\('; Paths = @('winui/src/MediaTools.WinUI/MainWindow.xaml.cs', 'winui/src/MediaTools.WinUI/RenderPipelineDiagnostics.cs') }
}
"替代口径，主人 2026-12-10 批准。时间：$([DateTimeOffset]::UtcNow.ToOffset([TimeSpan]::FromHours(8)).ToString('O'))`n基线：$(git -C $repo rev-parse HEAD)" | Set-Content -LiteralPath $output -Encoding utf8
Push-Location $repo
try {
    foreach ($query in $queries) {
        "`n查询原文：rg -n --with-filename --no-heading `"$($query.Pattern)`" $($query.Paths -join ' ')" | Add-Content -LiteralPath $output
        $hits = @(& rg -n --with-filename --no-heading $query.Pattern @($query.Paths))
        if ($LASTEXITCODE -gt 1) { throw 'rg 检索失败' }
        foreach ($hit in $hits) {
            if ($hit -notmatch '^(.*?):(\d+):(.*)$') { throw "命中格式错误：$hit" }
            $source = $Matches[1]
            $lineNumber = [int]$Matches[2]
            $lines = @(Get-Content -LiteralPath $source)
            "`n命中：$hit`n逐条源码核实：" | Add-Content -LiteralPath $output
            for ($index = [Math]::Max(0, $lineNumber - 2); $index -lt [Math]::Min($lines.Count, $lineNumber + 1); $index++) {
                ('{0}:{1}: {2}' -f $source, ($index + 1), $lines[$index]).TrimEnd() | Add-Content -LiteralPath $output
            }
        }
    }
} finally { Pop-Location }
Write-Output $output
