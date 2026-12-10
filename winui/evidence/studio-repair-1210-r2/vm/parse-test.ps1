$p = 'D:\muse\MediaTools-studio-ui\winui\evidence\studio-repair-1210-r2\vm\run-studio-test.ps1'
try {
    $null = [scriptblock]::Create((Get-Content -Raw -LiteralPath $p))
    'parse ok'
}
catch {
    'parse error: ' + $_.Exception.Message
}
