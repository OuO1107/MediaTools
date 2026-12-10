param([string]$Phase = 'before')
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$result = [ordered]@{ time = [DateTimeOffset]::Now.ToString('O'); version = $PSVersionTable.PSVersion.ToString(); codePage = [Text.Encoding]::Default.CodePage; phase = $Phase; scripts = @() }
foreach ($name in @('trace-render.ps1', 'collect-render.ps1')) {
    $path = Join-Path $root $name
    $tokens = $null
    $errors = $null
    $null = [Management.Automation.Language.Parser]::ParseFile($path, [ref]$tokens, [ref]$errors)
    $bytes = [IO.File]::ReadAllBytes($path)
    $result.scripts += [ordered]@{
        name = $name; sha256 = (Get-FileHash -LiteralPath $path).Hash
        prefix = [BitConverter]::ToString($bytes[0..2]); errors = @($errors | ForEach-Object { [ordered]@{ id = $_.ErrorId; line = $_.Extent.StartLineNumber; message = $_.Message } })
    }
}
$result | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath (Join-Path $PSScriptRoot "parse-$Phase.json") -Encoding UTF8
$result | ConvertTo-Json -Depth 8
