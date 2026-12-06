$ErrorActionPreference = 'Stop'
$measurements = Join-Path $PSScriptRoot 'office-results\measurements'
$rows = @(Get-ChildItem -LiteralPath $measurements -Filter '*-timing.json' -File | ForEach-Object {
    $value = Get-Content -LiteralPath $_.FullName -Raw -Encoding utf8 | ConvertFrom-Json
    $label = $_.Name.Replace('-timing.json', '')
    $expected = if ($label -like '*photos270*') { 270 } else { 480 }
    [pscustomobject]@{
        Label = $label; MeasuredAt = $value.MeasuredAt; Host = $value.Host; Workers = $value.Workers
        InputFiles = $value.TestFiles; InputBytes = $value.TotalBytes
        Seconds = $value.ElapsedMilliseconds / 1000; CpuSeconds = $value.CpuMilliseconds / 1000
        ReadBytes = $value.ReadBytes; WriteBytes = $value.WriteBytes
        Success = $value.Success; Classified = $value.ClassifiedFiles; Archived = $value.ArchivedFiles
        FileErrors = @($value.Errors).Count
        Eligible = $value.Success -and !$value.Failure -and @($value.Errors).Count -eq 0 -and
            $value.ClassifiedFiles -eq $expected -and $value.ArchivedFiles -eq $expected
        Evidence = 'office-results/measurements/' + $_.Name
    }
})
$comparisons = @(
    @('baseline-all618-w32', 'current-all618-w32'),
    @('wpf-all618-w32', 'current-all618-w32'),
    @('baseline-all618-w32', 'current-all618-w1'),
    @('wpf-all618-w32', 'current-all618-w1'),
    @('current-all618-w32', 'current-all618-w1'),
    @('wpf-photos270-w32', 'current-photos270-w32'),
    @('current-photos270-w32', 'current-photos270-w1'),
    @('current-photos270-w32', 'current-photos270-w4')
) | ForEach-Object {
    $before = $rows | Where-Object Label -eq $_[0]
    $after = $rows | Where-Object Label -eq $_[1]
    [pscustomobject]@{
        Before = $_[0]; After = $_[1]
        Eligible = [bool]($before.Eligible -and $after.Eligible -and $before.Seconds -gt 0 -and $after.Seconds -gt 0 -and
            $before.InputFiles -eq $after.InputFiles -and $before.InputBytes -eq $after.InputBytes -and
            $before.Classified -eq $after.Classified -and $before.Archived -eq $after.Archived)
        Speedup = if ($before.Eligible -and $after.Eligible -and $before.Seconds -gt 0 -and $after.Seconds -gt 0 -and
            $before.InputFiles -eq $after.InputFiles -and $before.InputBytes -eq $after.InputBytes -and
            $before.Classified -eq $after.Classified -and $before.Archived -eq $after.Archived) {
            $before.Seconds / $after.Seconds
        } else { $null }
    }
}
$baseline = $rows | Where-Object Label -eq 'baseline-all618-w32'
$summary = [pscustomobject]@{
    GeneratedAt = Get-Date -Format o; Task = 'tid-xc-fastsort-1206'
    Measurements = $rows; Comparisons = @($comparisons)
    RequiredSecondsFor200 = if ($baseline.Eligible) { $baseline.Seconds / 200 } else { $null }
    Note = '真实服务调用；夹具准备不计时；未清系统缓存，不能称冷盘；不含UI启动；只对成功且数量相同的完整运行算倍数。'
}
$summary | ConvertTo-Json -Depth 6 | Set-Content -LiteralPath (Join-Path $PSScriptRoot 'measurement-summary.json') -Encoding utf8
$rows | Export-Csv -LiteralPath (Join-Path $PSScriptRoot 'measurement-summary.csv') -NoTypeInformation -Encoding utf8BOM
$summary | ConvertTo-Json -Depth 6
