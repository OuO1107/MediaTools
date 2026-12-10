[CmdletBinding()]
param(
    [ValidateSet('search', 'install')][string]$Mode = 'install'
)

$ErrorActionPreference = 'Continue'
$outDir = 'C:\MediaToolsQA\evidence'
New-Item -ItemType Directory -Force -Path $outDir | Out-Null
$searchOnly = $Mode -eq 'search'
$result = [ordered]@{ started = (Get-Date -Format 'yyyy-MM-dd HH:mm:ss zzz'); mode = $Mode; searchOnly = $searchOnly }

try {
    $session = New-Object -ComObject Microsoft.Update.Session
    $searcher = $session.CreateUpdateSearcher()
    $search = $searcher.Search("IsInstalled=0 and Type='Software' and IsHidden=0")
    $result.count = $search.Updates.Count
    $titles = @()
    for ($i = 0; $i -lt $search.Updates.Count; $i++) {
        $titles += [string]$search.Updates.Item($i).Title
    }
    $result.titles = $titles

    if (-not $searchOnly -and $search.Updates.Count -gt 0) {
        $downloader = $session.CreateUpdateDownloader()
        $downloader.Updates = $search.Updates
        $result.downloadResult = $downloader.Download().ResultCode
        $installer = $session.CreateUpdateInstaller()
        $installer.Updates = $search.Updates
        $install = $installer.Install()
        $result.installResult = $install.ResultCode
        $result.rebootRequired = $install.RebootRequired
        $perUpdate = @()
        $installResults = $install.GetUpdateResults()
        for ($i = 0; $i -lt $installResults.Count; $i++) {
            $r = $installResults.Item($i)
            $perUpdate += [ordered]@{ title = [string]$r.Title; result = $r.ResultCode; hresult = $r.HResult }
        }
        $result.perUpdate = $perUpdate
    }
}
catch {
    $result.error = $_.Exception.ToString()
}

$result.finished = (Get-Date -Format 'yyyy-MM-dd HH:mm:ss zzz')
$path = Join-Path $outDir 'update-result.json'
$result | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath $path -Encoding UTF8
Get-Item -LiteralPath $path | Select-Object FullName, Length
