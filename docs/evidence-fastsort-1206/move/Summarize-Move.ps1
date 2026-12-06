$ErrorActionPreference = 'Stop'
$evidence = Split-Path $PSScriptRoot
function Read-Json([string]$Path) { Get-Content -LiteralPath $Path -Raw -Encoding utf8 | ConvertFrom-Json }
$baseline = Read-Json (Join-Path $evidence 'office-results\measurements\baseline-all618-w32\timing.json')
$wpf = Read-Json (Join-Path $evidence 'office-results\measurements\wpf-all618-w32\timing.json')
$copy = Read-Json (Join-Path $evidence 'office-results\measurements\current-all618-w32\timing.json')
$finalDirectory = Join-Path $PSScriptRoot 'office-results\measurements\move-final-all618-w32'
$final = Read-Json (Join-Path $finalDirectory 'timing.json')
$baseFixture = Read-Json (Join-Path $evidence 'office-results\measurements\baseline-all618-w32\fixture.json')
$finalFixture = Read-Json (Join-Path $finalDirectory 'fixture.json')
$sameInputs = $baseFixture.TestFiles -eq $finalFixture.TestFiles -and $baseFixture.TotalBytes -eq $finalFixture.TotalBytes
for ($index = 0; $index -lt $baseFixture.Files.Count; $index++) {
    if ($baseFixture.Files[$index].Original -cne $finalFixture.Files[$index].Original -or
        $baseFixture.Files[$index].Length -ne $finalFixture.Files[$index].Length) { $sameInputs = $false }
}
$sourceComparison = @(Read-Json (Join-Path $PSScriptRoot 'office-results\move-final-source-comparison.json'))
$allSourcesEqual = $sourceComparison.Count -eq 5 -and @($sourceComparison | Where-Object { !$_.Equal }).Count -eq 0
$prefix = 'D:\muse\MediaTools-fastsort-1206\'
if (!$final.Result.LocationRecordPath.StartsWith($prefix, [StringComparison]::OrdinalIgnoreCase)) { throw '结果记录不在办公室任务目录内。' }
$recordPath = Join-Path (Join-Path $PSScriptRoot 'office-results') $final.Result.LocationRecordPath.Substring($prefix.Length)
$record = Read-Json $recordPath
$recordValid = !$record.UndoSupported -and $record.Entries.Count -eq 480 -and $record.Files.Count -eq 480 -and
    @($record.Entries | Where-Object { $_.Kind -ne 'Archive' -or $_.State -ne 'Applied' }).Count -eq 0 -and
    @($record.Files | Where-Object { !$_.Copied -or $_.MoveMethod -ne 'Rename' -or $_.RetainedCopy -or $_.Error -or $_.Archive -ne $_.Target }).Count -eq 0 -and
    @($record.Files.Target | Sort-Object -Unique).Count -eq 480
$eligible = $sameInputs -and $allSourcesEqual -and $recordValid -and $baseline.Success -and $wpf.Success -and $copy.Success -and $final.Success -and
    $baseline.Host -eq $final.Host -and $wpf.Host -eq $final.Host -and $final.Workers -eq 32 -and $final.TestFiles -eq 618 -and
    $final.TotalBytes -eq 21969559816 -and $final.RenameFiles -eq 480 -and $final.ClassifiedFiles -eq 480 -and
    $final.SourceMediaRemaining -eq 0 -and $final.FinalMediaCount -eq 480 -and $final.AttachmentsRemaining -eq 138 -and
    $final.CopyDeleteFiles -eq 0 -and $final.ArchivedFiles -eq 0 -and $final.RetainedCopies -eq 0 -and $final.TemporaryFiles -eq 0 -and
    @($final.Errors).Count -eq 0 -and $final.ReadBytes -eq 0
if (!$eligible) { throw '计时、来源、唯一归属或源码证据不完整，不生成通过结论。' }
$summary = [pscustomobject]@{
    At = (Get-Date -Format o); Task = 'tid-xc-fastsort-1206'; Host = $final.Host
    Branch = 'Dylan-1107/fastsort-1206'; BaselineCommit = 'd34516633a7b1ec62e66edf70601b0f55c7c4a10'
    BaselineMilliseconds = $baseline.ElapsedMilliseconds; FinalMilliseconds = $final.ElapsedMilliseconds
    Speedup = $baseline.ElapsedMilliseconds / $final.ElapsedMilliseconds
    WpfMilliseconds = $wpf.ElapsedMilliseconds; SpeedupVsWpf = $wpf.ElapsedMilliseconds / $final.ElapsedMilliseconds
    CopyVersionMilliseconds = $copy.ElapsedMilliseconds; SpeedupVsCopyVersion = $copy.ElapsedMilliseconds / $final.ElapsedMilliseconds
    TargetMilliseconds = $baseline.ElapsedMilliseconds / 200
    PerformanceTargetMet = $final.ElapsedMilliseconds -le $baseline.ElapsedMilliseconds / 200
    SameInputSourcesAndDeclaredLengths = $sameInputs; AllFiveSourcesEqual = $allSourcesEqual; LocationRecordValid = $recordValid
    TestFiles = $final.TestFiles; TotalBytes = $final.TotalBytes; Renamed = $final.RenameFiles
    FinalMedia = $final.FinalMediaCount; RemainingSourceMedia = $final.SourceMediaRemaining; Attachments = $final.AttachmentsRemaining
    ReadBytes = $final.ReadBytes; WriteBytes = $final.WriteBytes
    Record = $recordPath; Timing = (Join-Path $finalDirectory 'timing.json')
    Note = '最终为重新完整复制准备的独立618夹具；准备不计时，未清系统缓存；直接计时真实服务完整Run，不含UI启动。旧版分类加原件归置两份，新版按授权只保留唯一分类落点。单次实测，不承诺所有机器均此倍数。'
}
$summary | ConvertTo-Json -Depth 6 | Tee-Object -FilePath (Join-Path $PSScriptRoot 'measurement-summary.json')
$rows = [Collections.Generic.List[object]]::new()
foreach ($item in @(@('原WinUI d345166', $baseline), @('原WPF', $wpf), @('上轮复制版 b7d31ed', $copy))) {
    $rows.Add([pscustomobject]@{ Version = $item[0]; Preparation = '独立完整复制'; Workers = $item[1].Workers; Milliseconds = $item[1].ElapsedMilliseconds; Success = $item[1].Success })
}
foreach ($label in @('move-initial-w32', 'move-restored-w1', 'move-restored-w4', 'move-final-all618-w32')) {
    $timing = Read-Json (Join-Path $PSScriptRoot "office-results\measurements\$label\timing.json")
    $rows.Add([pscustomobject]@{ Version = $label; Preparation = $(if ($label -like '*restored*') { '逆向rename恢复，仅调优' } else { '独立完整复制' }); Workers = $timing.Workers; Milliseconds = $timing.ElapsedMilliseconds; Success = $timing.Success })
}
$rows | Export-Csv -LiteralPath (Join-Path $PSScriptRoot 'measurement-summary.csv') -NoTypeInformation -Encoding utf8BOM
