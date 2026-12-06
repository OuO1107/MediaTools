param([Parameter(Mandatory)][string]$Script, [string]$OutputPath)
$ErrorActionPreference = 'Stop'
$payload = '$ErrorActionPreference = ''Stop''; $ProgressPreference = ''SilentlyContinue''; [Console]::OutputEncoding = [Text.UTF8Encoding]::new($false); ' + $Script
$encoded = [Convert]::ToBase64String([Text.Encoding]::Unicode.GetBytes($payload))
$result = & ssh -o BatchMode=yes -o ConnectTimeout=15 office "powershell -NoProfile -EncodedCommand $encoded"
$remoteExit = $LASTEXITCODE
if ($OutputPath) { $result | Set-Content -LiteralPath $OutputPath -Encoding utf8 }
$result
if ($remoteExit -ne 0) { throw "办公室命令退出码：$remoteExit" }
