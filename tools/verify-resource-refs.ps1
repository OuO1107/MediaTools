<#
.SYNOPSIS
    校验资源引用完整性：XAML / C# 里引用的每个资源键，必须在字典里有定义。

.DESCRIPTION
    与 verify-theme-keys.ps1（Light / Dark 的 Key 集合一致性）互补：
    那个脚本守「定义侧漂移」，本脚本守「引用侧拼错」。
    字符串 Key 编译期不检查，拼错一个字母的表现是运行时静默丢失资源 ——
    控件退回默认外观（不崩、不报错、只是变丑），人工极难发现。
    由 build.ps1 在 dotnet build 之后、随 verify-theme-keys.ps1 一起调用，
    作为集成门禁：有「被引用但未定义」的动态引用键时以非零退出码结束。

    引用来源（各自递归扫描）：
      · Themes 目录下全部 .xaml（含 Controls/ 与 Layout/ 子目录）：
        {DynamicResource Key} / {StaticResource Key}
      · App 工程下全部 .cs（含 Views/，自动跳过 bin/obj）：
        {DynamicResource Key} / {StaticResource Key} —— Views 各页把 XAML 片段
        拼在字符串里（如 BossKeyView 的 XamlReader 片段），只有本脚本能覆盖；
        SetResourceReference(XxxProperty, "Key") —— DynamicResource 的代码等价物，
        同样只在运行时才发现键缺失，因此一并纳入动态引用检查。

    定义来源（递归扫描 Themes）：
      Tokens / Light / Dark / HighContrast / Controls / Layout / Icons 七个 .xaml，
      含 Controls/ 与 Layout/ 子目录全部文件（Controls.xaml / Layout.xaml 只是聚合入口，
      真正的键在子文件里）。Icons.xaml 的 Geo.Icon.* 当前由 C# 经 FindResource 消费，
      纳入定义集只为防止误报，不影响动态引用的判定。

    判定规则：
      · {DynamicResource ...} / SetResourceReference 引用了未定义的键 → 失败（exit 1）
      · {StaticResource ...} 引用了未定义的键 → 只提示不失败：
        合法用法是「同文件内前方已定义」，本脚本不做文件内前向分析，
        宁漏不错杀；它只是 code review 线索。
      · Motion.Enabled 是豁免键：App 在启动时直接写 Application.Resources，
        不在任何 xaml 里定义（见 App.MotionEnabledKey）。

    局限（与 verify-theme-keys.ps1 相同的坦白）：
      [能查] 引用键是否在某个字典里定义（拼写 / 漏加键）。
      [不能查]
        · 键的值是否合理
        · FindResource("Key") / Resources["Key"] 这类字符串直取（不经标记扩展）
        · 文件内 StaticResource 的前向引用合法性（本条Rule仅提示）

.PARAMETER ThemesRoot
    Themes 目录路径。默认取本脚本上两级目录下的 src\MediaTools.App\Themes。

.PARAMETER AppRoot
    App 工程目录路径（扫其中的 .cs）。默认取本脚本上两级目录下的 src\MediaTools.App。

.EXAMPLE
    powershell -ExecutionPolicy Bypass -File .\tools\verify-resource-refs.ps1
#>
[CmdletBinding()]
param(
    [string]$ThemesRoot,
    [string]$AppRoot
)

$ErrorActionPreference = 'Stop'

if ([string]::IsNullOrWhiteSpace($ThemesRoot)) {
    $repoRoot = Split-Path -Parent (Split-Path -Parent $MyInvocation.MyCommand.Path)
    $ThemesRoot = Join-Path $repoRoot 'src\MediaTools.App\Themes'
}
if ([string]::IsNullOrWhiteSpace($AppRoot)) {
    if (-not $repoRoot) {
        $repoRoot = Split-Path -Parent (Split-Path -Parent $MyInvocation.MyCommand.Path)
    }
    $AppRoot = Join-Path $repoRoot 'src\MediaTools.App'
}
$ThemesRoot = (Resolve-Path -LiteralPath $ThemesRoot).ProviderPath
$AppRoot = (Resolve-Path -LiteralPath $AppRoot).ProviderPath

# 运行时由 App 直接注入 Application.Resources 的键，不在任何 xaml 里定义
# （App.MotionEnabledKey / ApplyMotionPreference），引用它们合法。
$RuntimeInjectedKeys = @('Motion.Enabled')

Write-Host "校验资源引用：Themes=$ThemesRoot；C#=$AppRoot" -ForegroundColor Cyan

# ---------------------------------------------------------------- 读取定义侧 x:Key

function Get-DefinedKeys {
    param([Parameter(Mandatory = $true)][string]$Path)

    $text = Get-Content -LiteralPath $Path -Raw -Encoding UTF8
    # 去 XML 注释，避免文档里的示例 key 混进结果集
    $text = [regex]::Replace($text, '(?s)<!--.*?-->', '')

    $keys = New-Object 'System.Collections.Generic.List[string]'
    foreach ($m in [regex]::Matches($text, 'x:Key\s*=\s*"([^"]+)"')) {
        $keys.Add($m.Groups[1].Value)
    }
    return $keys
}

$xamlFiles = @(Get-ChildItem -LiteralPath $ThemesRoot -Recurse -Filter *.xaml -File |
    Sort-Object FullName)
if ($xamlFiles.Count -eq 0) {
    throw "Themes 目录下没有任何 .xaml：$ThemesRoot"
}

$defined = New-Object 'System.Collections.Generic.HashSet[string]'
foreach ($f in $xamlFiles) {
    foreach ($k in (Get-DefinedKeys -Path $f.FullName)) {
        [void]$defined.Add($k)
    }
}

# ---------------------------------------------------------------- 读取引用侧

function Remove-CSharpComments {
    # 逐字符扫描，字符串字面量内的 // 不当注释（ThemeLoader.NewDictionary 的
    # pack://application:,,,... 就踩过这个坑）。跨行块注释 /* */ 带状态处理。
    # 注释内容被剔除但其中的换行原样保留 —— 行号与原文一致，引用位置可对回原文件。
    param([Parameter(Mandatory = $true)][string]$Text)

    $sb = New-Object System.Text.StringBuilder
    $inString = $false
    $inBlock = $false
    $i = 0
    while ($i -lt $Text.Length) {
        $ch = $Text[$i]
        $next = if ($i + 1 -lt $Text.Length) { $Text[$i + 1] } else { [char]0 }
        if ($inBlock) {
            if ($ch -eq '*' -and $next -eq '/') { $inBlock = $false; $i += 2 }
            else { [void]$sb.Append($ch); $i++ }   # 块注释内的换行保留以维持行号
            continue
        }
        if ($inString) {
            [void]$sb.Append($ch)
            if ($ch -eq '\' -and $i + 1 -lt $Text.Length) {
                [void]$sb.Append($Text[$i + 1]); $i += 2; continue
            }
            if ($ch -eq '"') { $inString = $false }
            $i++
            continue
        }
        if ($ch -eq '"') { $inString = $true; [void]$sb.Append($ch); $i++; continue }
        if ($ch -eq '/' -and $next -eq '/') {
            # 行注释：跳到行尾，换行符留给下一次循环原样输出
            while ($i -lt $Text.Length -and $Text[$i] -ne "`n") { $i++ }
            continue
        }
        if ($ch -eq '/' -and $next -eq '*') { $inBlock = $true; $i += 2; continue }
        [void]$sb.Append($ch)
        $i++
    }
    return $sb.ToString()
}

# 收集引用：键 -> 出处列表（相对路径:行号），按动态 / 静态分组
$dynamicRefs = @{}
$staticRefs = @{}

function Add-Reference {
    param([string]$Key, [string]$Where, [hashtable]$Bucket)
    if (-not $Bucket.ContainsKey($Key)) {
        $Bucket[$Key] = New-Object 'System.Collections.Generic.List[string]'
    }
    $Bucket[$Key].Add($Where)
}

function Scan-References {
    param([Parameter(Mandatory = $true)][string]$Path, [string]$Text, [string]$Label)

    # 出处行号：在（已去注释的）文本里按匹配偏移算行，1 基
    $lineStarts = New-Object 'System.Collections.Generic.List[int]'
    $lineStarts.Add(0)
    for ($i = 0; $i -lt $Text.Length; $i++) {
        if ($Text[$i] -eq "`n") { $lineStarts.Add($i + 1) }
    }
    $lineOf = {
        param([int]$Index)
        $lo = 0; $hi = $lineStarts.Count - 1
        while ($lo -lt $hi) {
            $mid = [int](($lo + $hi + 1) / 2)
            if ($lineStarts[$mid] -le $Index) { $lo = $mid } else { $hi = $mid - 1 }
        }
        return $lo + 1
    }

    foreach ($m in [regex]::Matches($Text, '\{DynamicResource\s+([^}\s]+)\}')) {
        Add-Reference -Key $m.Groups[1].Value -Where ("{0}:{1}" -f $Label, (& $lineOf $m.Index)) -Bucket $dynamicRefs
    }
    foreach ($m in [regex]::Matches($Text, '\{StaticResource\s+([^}\s]+)\}')) {
        Add-Reference -Key $m.Groups[1].Value -Where ("{0}:{1}" -f $Label, (& $lineOf $m.Index)) -Bucket $staticRefs
    }
    # C# 侧 SetResourceReference 是 DynamicResource 的代码等价物，纳入动态引用。
    # 只认第二参为字面量的调用；键放在变量里的（如 MainWindow 的 navBrush 分支）
    # 匹配不到，属已知局限。
    if ($Path -like '*.cs') {
        foreach ($m in [regex]::Matches($Text, 'SetResourceReference\s*\(\s*[A-Za-z0-9_.]+\s*,\s*"([^"]+)"\s*\)')) {
            Add-Reference -Key $m.Groups[1].Value -Where ("{0}:{1}" -f $Label, (& $lineOf $m.Index)) -Bucket $dynamicRefs
        }
    }
}

foreach ($f in $xamlFiles) {
    $text = Get-Content -LiteralPath $f.FullName -Raw -Encoding UTF8
    # 去 XML 注释，但保留换行以维持行号（把注释体替换为等长空白只留换行）
    $stripped = [regex]::Replace($text, '(?s)<!--.*?-->', {
        param($m)
        $nl = [regex]::Matches($m.Value, "`n").Count
        return ("`n" * $nl)
    })
    Scan-References -Path $f.FullName -Text $stripped -Label $f.Name
}

$csFiles = @(Get-ChildItem -LiteralPath $AppRoot -Recurse -Filter *.cs -File |
    Where-Object { $_.FullName -notmatch '[\\/](bin|obj)[\\/]' } |
    Sort-Object FullName)
foreach ($f in $csFiles) {
    $text = Get-Content -LiteralPath $f.FullName -Raw -Encoding UTF8
    Scan-References -Path $f.FullName -Text (Remove-CSharpComments -Text $text) -Label $f.Name
}

# ---------------------------------------------------------------- 差集判定

$failures = New-Object 'System.Collections.Generic.List[string]'

$missingDynamic = @($dynamicRefs.Keys |
    Where-Object { $defined.Contains($_) -eq $false -and $RuntimeInjectedKeys -notcontains $_ } |
    Sort-Object)
foreach ($k in $missingDynamic) {
    $where = ($dynamicRefs[$k] | Sort-Object -Unique) -join '、'
    $failures.Add("被引用但未定义：$k  （引用处：$where）")
}

$missingStatic = @($staticRefs.Keys |
    Where-Object { $defined.Contains($_) -eq $false -and $RuntimeInjectedKeys -notcontains $_ } |
    Sort-Object)

# ---------------------------------------------------------------- 输出

Write-Host ""
Write-Host ("  字典文件      : {0,3} 个（含 Controls/ Layout/ 子目录）" -f $xamlFiles.Count) -ForegroundColor DarkGray
Write-Host ("  定义的 x:Key  : {0,3} 个（七个字典取并集）" -f $defined.Count) -ForegroundColor DarkGray
Write-Host ("  C# 文件       : {0,3} 个（跳过 bin/obj）" -f $csFiles.Count) -ForegroundColor DarkGray
Write-Host ("  动态引用键    : {0,3} 个（DynamicResource / SetResourceReference）" -f $dynamicRefs.Keys.Count) -ForegroundColor DarkGray
Write-Host ("  静态引用键    : {0,3} 个（StaticResource，仅提示）" -f $staticRefs.Keys.Count) -ForegroundColor DarkGray

if ($missingStatic.Count -gt 0) {
    Write-Host ""
    Write-Host "StaticResource 引用了未定义的键（提示，不阻断——合法用法是同文件前向引用）：" -ForegroundColor Yellow
    foreach ($k in $missingStatic) {
        $where = ($staticRefs[$k] | Sort-Object -Unique) -join '、'
        Write-Host "  ! $k  （引用处：$where）" -ForegroundColor Yellow
    }
}

if ($failures.Count -gt 0) {
    Write-Host ""
    Write-Host "资源引用校验失败：" -ForegroundColor Red
    foreach ($f in $failures) {
        Write-Host "  ✗ $f" -ForegroundColor Red
    }
    Write-Host ""
    Write-Host "这些键在 Themes 七个字典里都没有定义 —— 运行时会静默丢失资源（不报错、控件退回默认外观）。" -ForegroundColor Red
    Write-Host "修复方式：要么在 Light / Dark / HighContrast 三份同加同名键（A2），要么改回已存在的键（A7 禁止改名）。" -ForegroundColor Red
    exit 1
}

Write-Host ""
if ($missingStatic.Count -gt 0) {
    Write-Host "资源引用校验通过：动态引用全部有定义；StaticResource 提示项见上（不阻断）。" -ForegroundColor Green
} else {
    Write-Host "资源引用校验通过：全部引用键均有定义。" -ForegroundColor Green
}
exit 0
