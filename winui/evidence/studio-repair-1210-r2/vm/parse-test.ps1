$p = '[LOCAL_PATH]
try {
    $null = [scriptblock]::Create((Get-Content -Raw -LiteralPath $p))
    'parse ok'
}
catch {
    'parse error: ' + $_.Exception.Message
}
