# 2026-12-13（本机时区）静态修订：只生成离线夹具，图片/视频分别留清单；不启动产品、不访问真实卡。
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$ProjectRoot,
    [Parameter(Mandatory)][string]$EvidenceRoot,
    [string]$FfmpegPath
)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$project = [IO.Path]::GetFullPath((Resolve-Path -LiteralPath $ProjectRoot).Path)
$evidence = [IO.Path]::GetFullPath($EvidenceRoot).TrimEnd('\','/')
$relative = [IO.Path]::GetRelativePath((Join-Path $project 'evidence'), $evidence)
if ($relative -notmatch '^ui-[^\\/]+$') { throw '夹具只能放在本项目全新 evidence/ui-* 目录，不能使用父目录、其他项目或嵌套路径。' }
# 拒绝链接/目录联接，避免字面路径合规而实际写到隔离区之外。
for ($cursor = $evidence; $cursor; $cursor = [IO.Path]::GetDirectoryName($cursor)) {
    if (Test-Path -LiteralPath $cursor) {
        if ((Get-Item -LiteralPath $cursor -Force).Attributes -band [IO.FileAttributes]::ReparsePoint) { throw "夹具路径含链接/目录联接：$cursor" }
    }
}
if (Test-Path -LiteralPath $evidence) { throw "拒绝覆盖已有夹具目录：$evidence" }
if ([string]::IsNullOrWhiteSpace($FfmpegPath)) {
    $candidate = Get-Command ffmpeg -CommandType Application -ErrorAction SilentlyContinue
    if ($candidate) { $FfmpegPath = $candidate.Source }
}
if (-not $FfmpegPath -or -not (Test-Path -LiteralPath $FfmpegPath -PathType Leaf)) {
    throw '没有本地 FFmpeg，未生成完整夹具。不会下载工具，也不会把缺少视频写成准备成功。'
}
$FfmpegPath = [IO.Path]::GetFullPath($FfmpegPath)
New-Item -ItemType Directory -Path $evidence | Out-Null
$logPath = Join-Path $evidence 'prepare.log'
function Write-PrepareLog([string]$Message) {
    [IO.File]::AppendAllText($logPath, ([DateTimeOffset]::Now.ToString('o') + ' ' + $Message + [Environment]::NewLine), [Text.UTF8Encoding]::new($false))
}
Write-PrepareLog '开始生成离线夹具；未运行产品、未访问真实卡、无下载/更新/令牌操作。'
try {
    $draftRoot = Join-Path $evidence 'Drafts'
    $draft = Join-Path $draftRoot '夹具工程'
    $subdraft = Join-Path $draft 'subdraft/mock-timeline'
    $sorterInput = Join-Path $evidence 'sorter-input'
    New-Item -ItemType Directory -Path $subdraft,$sorterInput -Force | Out-Null
    $mediaPath = Join-Path $sorterInput '横屏样片.mp4'
    $imagePath = Join-Path $sorterInput 'ReferenceImage.png'
    $cubePath = Join-Path $evidence 'identity.cube'
    $start = [Diagnostics.ProcessStartInfo]::new($FfmpegPath)
    $start.WorkingDirectory = $project
    $start.UseShellExecute = $false
    $start.CreateNoWindow = $true
    $start.RedirectStandardOutput = $true
    $start.RedirectStandardError = $true
    foreach ($argument in @('-hide_banner','-loglevel','error','-nostdin','-n','-f','lavfi','-i','testsrc2=size=640x360:rate=25:duration=4','-c:v','mpeg4','-q:v','4','-pix_fmt','yuv420p',$mediaPath)) { $start.ArgumentList.Add($argument) }
    $proc = [Diagnostics.Process]::Start($start)
    try {
        $stdout = $proc.StandardOutput.ReadToEndAsync()
        $stderr = $proc.StandardError.ReadToEndAsync()
        if (-not $proc.WaitForExit(60000)) { $proc.Kill(); $proc.WaitForExit(); throw '本地 FFmpeg 生成夹具超时。' }
        [IO.File]::WriteAllText((Join-Path $evidence 'ffmpeg.stdout.log'), $stdout.GetAwaiter().GetResult())
        [IO.File]::WriteAllText((Join-Path $evidence 'ffmpeg.stderr.log'), $stderr.GetAwaiter().GetResult())
        if ($proc.ExitCode -ne 0 -or -not (Test-Path -LiteralPath $mediaPath) -or (Get-Item -LiteralPath $mediaPath).Length -eq 0) { throw "FFmpeg 夹具生成失败，退出码=$($proc.ExitCode)，见 ffmpeg.stderr.log。" }
    } finally { $proc.Dispose() }
    Write-PrepareLog "视频已生成：$mediaPath"
    Add-Type -AssemblyName System.Drawing.Common
    $bitmap = [System.Drawing.Bitmap]::new(640,360)
    $graphics = [System.Drawing.Graphics]::FromImage($bitmap)
    $font = [System.Drawing.Font]::new('Segoe UI',24,[System.Drawing.FontStyle]::Bold)
    try {
        $graphics.Clear([System.Drawing.Color]::FromArgb(24,34,44))
        $graphics.FillRectangle([System.Drawing.Brushes]::CornflowerBlue,0,0,320,360)
        $graphics.FillRectangle([System.Drawing.Brushes]::OrangeRed,320,0,320,180)
        $graphics.FillRectangle([System.Drawing.Brushes]::SeaGreen,320,180,320,180)
        $graphics.DrawString('隔离参考图',$font,[System.Drawing.Brushes]::White,24,22)
        $bitmap.Save($imagePath,[System.Drawing.Imaging.ImageFormat]::Png)
    } finally { $font.Dispose(); $graphics.Dispose(); $bitmap.Dispose() }
    $draftJson = @'
{"name":"夹具主草稿","duration":4000000,"fps":25,"canvas_config":{"width":1920,"height":1080},"materials":{"videos":[{"id":"video-1","name":"隔离画面.mp4","path":"","width":1920,"height":1080}],"audios":[{"id":"audio-1","name":"隔离音频","waveform":[0.12,0.45,0.87,0.21,0.66]}],"transitions":[{"id":"transition-1"}]},"tracks":[{"type":"video","segments":[{"material_id":"video-1","target_timerange":{"start":0,"duration":4000000},"speed":1.5,"extra_material_refs":["transition-1"]}]},{"type":"audio","segments":[{"material_id":"audio-1","target_timerange":{"start":0,"duration":4000000}}]},{"type":"text","segments":[{"target_timerange":{"start":1000000,"duration":1000000},"text":"验收字幕"}]}]}
'@
    $main = $draftJson | ConvertFrom-Json
    $main.materials.videos[0].path = $mediaPath
    $mainPath = Join-Path $draft 'draft_content.json'
    $childPath = Join-Path $subdraft 'draft_content.json'
    $main | ConvertTo-Json -Depth 20 | Set-Content -LiteralPath $mainPath -Encoding utf8
    $child = $draftJson | ConvertFrom-Json
    $child.name = '验收子时间线'
    $child.canvas_config.width = 0
    $child.canvas_config.height = 0
    $child.materials.videos[0].path = $mediaPath
    $child | ConvertTo-Json -Depth 20 | Set-Content -LiteralPath $childPath -Encoding utf8
    @{name='验收子时间线';id='mock-timeline'} | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $subdraft 'sub_draft_config.json') -Encoding utf8
    $cube = [Text.StringBuilder]::new("TITLE `"UI验收恒等LUT`"`nLUT_3D_SIZE 2`nDOMAIN_MIN 0 0 0`nDOMAIN_MAX 1 1 1`n")
    foreach ($blue in 0,1) { foreach ($green in 0,1) { foreach ($red in 0,1) { [void]$cube.AppendLine("$red $green $blue") } } }
    [IO.File]::WriteAllText($cubePath,$cube.ToString(),[Text.UTF8Encoding]::new($false))
    $files = @(Get-ChildItem -LiteralPath $sorterInput,$draftRoot -File -Recurse) + @(Get-Item -LiteralPath $cubePath)
    $inventory = @($files | ForEach-Object { [ordered]@{relativePath=[IO.Path]::GetRelativePath($evidence,$_.FullName);bytes=$_.Length;sha256=(Get-FileHash -LiteralPath $_.FullName -Algorithm SHA256).Hash} })
    [ordered]@{
        schema=2; createdAtLocal=[DateTimeOffset]::Now.ToString('o'); timezone=[TimeZoneInfo]::Local.Id
        evidenceRoot=$evidence; draftRoot=$draftRoot; draftFixture=$mainPath; subdraftFixture=$childPath
        expectedDrafts=@(@{name='夹具主草稿';path=$mainPath},@{name='验收子时间线';path=$childPath})
        mediaFixture=$mediaPath; videoFixture=$mediaPath; referenceImage=$imagePath
        mediaGeneratedByFfmpeg=$true; mediaBytes=(Get-Item -LiteralPath $mediaPath).Length
        imageBytes=(Get-Item -LiteralPath $imagePath).Length; imageGeneratedBy='System.Drawing PNG chart'
        lutFixture=$cubePath; sorterInput=$sorterInput; expectedSorterFiles=2; files=$inventory
        sourceMutationPolicy='离线合成夹具；真实卡必须在 Run 内按固定两路径只读复制并核对原件 SHA256。'
        status='夹具已生成；未运行任何 UI 验收'
    } | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath (Join-Path $evidence 'fixtures.json') -Encoding utf8
    Write-PrepareLog "夹具生成并列出 SHA256：$($inventory.Count) 个文件；图片/视频分别记录；UI 尚未实测。"
} catch {
    Write-PrepareLog "准备失败：$($_.Exception.Message)；保留已有文件作为失败证据，不标记成功。"
    throw
}
