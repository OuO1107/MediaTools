<#
.SYNOPSIS
    校验 Themes/Light.xaml 与 Themes/Dark.xaml 的资源 Key 集合是否一致。

.DESCRIPTION
    主题切换的实现方式是整体替换 MergedDictionaries[1]（Light ↔ Dark）。
    这个机制成立的前提是两份文件的 x:Key 集合严格一一对应 ——
    少一个 Key，深浅色切换后该资源就解析不到，控件会退回默认外观（不报错，只是变丑）。

    本脚本做 Light / Dark 的 Key 集合 diff，有差异就打印明细并以非零码退出。
    由 build.ps1 在 dotnet build 之后自动调用。

    局限（重要，不要误以为它能守住更多）：
      [能查] Light / Dark 的 Key 集合是否存在漂移。
      [不能查]
        · 值是否合理（两套都写错色值，diff 也是零差异）
        · Key 是否真的被 Controls.xaml / Layout.xaml 引用到
        · 运行时能否解析（拼错引用的 Key 只有渲染时才知道）
        · Tokens.xaml 是否含颜色 —— 那条靠 code review 与本脚本第 3 项检查兜底

.PARAMETER ThemesRoot
    Themes 目录路径。默认取本脚本上两级目录下的 src\MediaTools.App\Themes。

.EXAMPLE
    powershell -ExecutionPolicy Bypass -File .\tools\verify-theme-keys.ps1
#>
[CmdletBinding()]
param(
    [string]$ThemesRoot
)

$ErrorActionPreference = 'Stop'

if ([string]::IsNullOrWhiteSpace($ThemesRoot)) {
    $repoRoot = Split-Path -Parent (Split-Path -Parent $MyInvocation.MyCommand.Path)
    $ThemesRoot = Join-Path $repoRoot 'src\MediaTools.App\Themes'
}
$ThemesRoot = (Resolve-Path -LiteralPath $ThemesRoot).ProviderPath

Write-Host "校验主题资源 Key：$ThemesRoot" -ForegroundColor Cyan

# ---------------------------------------------------------------- 读取 x:Key

# 用正则而非 XML DOM：这两个文件里有 x:Shared / BasedOn 等 WPF 专有前缀，
# System.Xml 直接加载会因为未声明的 x 命名空间前缀报错。
# 只取带 x:Key 的属性行，忽略注释块里的示例 Key。
function Get-ResourceKeys {
    param([Parameter(Mandatory = $true)][string]$Path)

    $text = Get-Content -LiteralPath $Path -Raw -Encoding UTF8

    # 去掉 XML 注释，避免文档里的示例 key 混进结果集
    $text = [regex]::Replace($text, '(?s)<!--.*?-->', '')

    $matches = [regex]::Matches($text, 'x:Key\s*=\s*"([^"]+)"')
    $keys = New-Object 'System.Collections.Generic.List[string]'
    foreach ($m in $matches) {
        $keys.Add($m.Groups[1].Value)
    }
    return $keys
}

$files = @{
    'Tokens' = (Join-Path $ThemesRoot 'Tokens.xaml')
    'Light'  = (Join-Path $ThemesRoot 'Light.xaml')
    'Dark'   = (Join-Path $ThemesRoot 'Dark.xaml')
}

$allKeys = @{}
foreach ($name in @('Tokens', 'Light', 'Dark')) {
    $path = $files[$name]
    if (-not (Test-Path -LiteralPath $path)) {
        throw "找不到主题文件：$path`n五个字典（Tokens / Light / Dark / Controls / Layout）必须齐全。"
    }
    $allKeys[$name] = @(Get-ResourceKeys -Path $path)
}

# ---------------------------------------------------------------- 检查项

$failures = New-Object 'System.Collections.Generic.List[string]'

# 1) Light / Dark 的 Key 集合必须一一对应
$light = [System.Collections.Generic.HashSet[string]]::new([string[]]$allKeys['Light'])
$dark  = [System.Collections.Generic.HashSet[string]]::new([string[]]$allKeys['Dark'])

$onlyLight = @($light | Where-Object { -not $dark.Contains($_) } | Sort-Object)
$onlyDark  = @($dark  | Where-Object { -not $light.Contains($_) } | Sort-Object)

if ($onlyLight.Count -gt 0) {
    $failures.Add("Light 有 $($onlyLight.Count) 个 Key 不在 Dark 中：$($onlyLight -join ', ')")
}
if ($onlyDark.Count -gt 0) {
    $failures.Add("Dark 有 $($onlyDark.Count) 个 Key 不在 Light 中：$($onlyDark -join ', ')")
}

# 2) 同一文件内不得有重复 x:Key（后者会静默覆盖前者）
foreach ($name in @('Tokens', 'Light', 'Dark')) {
    $dupes = @($allKeys[$name] | Group-Object | Where-Object { $_.Count -gt 1 } | Select-Object -ExpandProperty Name)
    if ($dupes.Count -gt 0) {
        $failures.Add("$name 内有重复 Key（后者静默覆盖前者）：$($dupes -join ', ')")
    }
}

# 3) Tokens.xaml 不含任何颜色（约定 2）——颜色只允许出现在 Light / Dark。
#    Tokens 里的 Theme-independent 令牌绝不能带颜色，否则切主题时它不跟着变。
$tokensText = Get-Content -LiteralPath $files['Tokens'] -Raw -Encoding UTF8
$tokensText = [regex]::Replace($tokensText, '(?s)<!--.*?-->', '')
$colorNodes = [regex]::Matches($tokensText, '<(SolidColorBrush|LinearGradientBrush|RadialGradientBrush|DropShadowEffect|Color)\b')
if ($colorNodes.Count -gt 0) {
    $kinds = @($colorNodes | ForEach-Object { $_.Groups[1].Value } | Sort-Object -Unique)
    $failures.Add("Tokens.xaml 含 $($colorNodes.Count) 个颜色/画笔/阴影节点（$($kinds -join ', ')）。约定 2：Tokens 不含任何颜色，它们只属于 Light / Dark。")
}

# 4) Light / Dark 也不该定义非颜色令牌（笔误防护：把 Radius.Card 写进 Light 就会切主题失效）
foreach ($name in @('Light', 'Dark')) {
    $text = Get-Content -LiteralPath $files[$name] -Raw -Encoding UTF8
    $text = [regex]::Replace($text, '(?s)<!--.*?-->', '')
    # 抓非颜色类别的资源节点：FontFamily / Double / Thickness / CornerRadius / Duration / FontWeight
    $offTopic = [regex]::Matches($text, '<(FontFamily|sys:Double|Thickness|CornerRadius|Duration|FontWeight|GridLength)\b[^>]*x:Key=')
    if ($offTopic.Count -gt 0) {
        $failures.Add("$name 含 $($offTopic.Count) 个非颜色令牌（FontFamily / Double / Thickness / CornerRadius / Duration / FontWeight）。这些属于 Tokens.xaml，写进主题文件会在切主题时被丢弃。")
    }
}

# ---------------------------------------------------------------- 输出

Write-Host ""
Write-Host ("  Tokens.xaml : {0,3} 个 Key" -f $allKeys['Tokens'].Count) -ForegroundColor DarkGray
Write-Host ("  Light.xaml  : {0,3} 个 Key" -f $allKeys['Light'].Count) -ForegroundColor DarkGray
Write-Host ("  Dark.xaml   : {0,3} 个 Key" -f $allKeys['Dark'].Count) -ForegroundColor DarkGray
Write-Host ("  Controls.xaml / Layout.xaml : 样式由 4 项检查以外的手段保证（见脚本头说明）") -ForegroundColor DarkGray

if ($failures.Count -gt 0) {
    Write-Host ""
    Write-Host "主题 Key 校验失败：" -ForegroundColor Red
    foreach ($f in $failures) {
        Write-Host "  ✗ $f" -ForegroundColor Red
    }
    Write-Host ""
    Write-Host "Light 与 Dark 的 Key 集合必须严格一一对应 —— 少一个，切主题后该资源就解析不到。" -ForegroundColor Red
    exit 1
}

if ($allKeys['Light'].Count -ne $allKeys['Dark'].Count) {
    # 理论上走不到这里：数量不等必然触发第 1 项。留着作为双保险。
    throw "Light / Dark 的 Key 数量不等（$($allKeys['Light'].Count) vs $($allKeys['Dark'].Count)）。"
}

Write-Host ""
Write-Host "主题 Key 校验通过：Light 与 Dark 各 $($allKeys['Light'].Count) 个 Key，逐项一致。" -ForegroundColor Green
exit 0