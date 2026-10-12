# 素材工作台 · 主题层单轨化实现报告

> 阶段：工程实施
> 施工图纸：`ARCH-theme-single-track.md`（17 个任务 T1–T17 + 14 条共享约定）
> 基线提交：`da04474`　实施提交：`119cb9e` + `c511504`

---

## 一、结论

# IS_PASS: YES

理由：三个核心决策全部按定案执行，17 个任务全部完成，
`dotnet build -c Release` 全量重建 **0 错误 0 警告**，
且通过了两个**独立于编译**的验证手段（Key 集合静态比对 + 真实构造 View 的冒烟测试）。

冒烟测试在过程中抓到并修掉了 1 个我自己引入的真实缺陷（见 §4.1），
说明这两道验证不是形式主义。

**放行下一阶段前请注意 §6 的 4 条遗留限制**，其中 2 条需要 QA 在真机上确认。

---

## 二、逐任务完成情况

| 编号 | 任务 | 状态 | 实际改动文件 | 备注 |
|---|---|---|---|---|
| T1 | 基线 git 化 | 完成 | `.gitignore`、整个仓库 | `git init` + 首次提交 `da04474`（49 个文件）。另有既有整目录备份 `MediaTools.baseline-backup` |
| T2 | 轨 A 补 Border 版外壳 | 完成 | `Themes/Layout.xaml` | 新增 `CardShell` / `StatShell` / `HotkeyKeyShell` / `HotkeyKeyGhostShell`（均 `TargetType={x:Type Border}`），全部引用同一批令牌 |
| T3 | 轨 A 补 ListView / 表格样式 | 完成 | `Themes/Controls.xaml` | 新增 `TableList` / `TableRowItem` / `TableListItem` / `TableHeaderCell` / `TableHeaderCellNum` / `ListOptions` / `ListOptionItem`；另在 Layout.xaml 补 3 个单元格 DataTemplate 与 `LogBox` |
| T4 | Key 校验脚本 | 完成 | `tools/verify-theme-keys.ps1`（新增） | 4 项检查。**已做反向验证**：向 Dark.xaml 注入一个 Key 后脚本报错并返回退出码 1，点名 `Color.ZzTestDrift` |
| T5 | Fluent.cs 改薄适配层 | 完成 | `MediaTools.Core/Theme/Fluent.cs` | 595 → 475 行。13 个 public 方法签名全部保留，方法体改为套用轨 A 样式。**`FrameworkElementFactory` 全部删除** |
| T6 | ThemeManager / ThemeLoader 职责切分 | 完成 | `ThemeManager.cs`、`ThemeLoader.cs`、`App.cs` | ThemeManager 只「读」，删除写 `ThemeKeys.*` 那一半；**`ThemeKeys` 常量类已删除**，全局 0 引用 |
| T7 | 迁移 SorterView | 完成 | `Views/SorterView.cs` | 三处反射取值原样保留且实测成立（见 §5.3） |
| T8 | 迁移 SettingsView | 完成 | `Views/SettingsView.cs` | 色块改用轨 A `ButtonSwatch`，并加 `AutomationProperties.Name`；三个死字段补上内容 |
| T9 | 迁移 BossKeyView | 完成 | `Views/BossKeyView.cs` | 键帽改用 `HotkeyKeyShell`；选窗弹层补主题底色（原先是深色主题下的亮白框） |
| T10 | 迁移 ResolveView | 完成 | `Views/ResolveView.cs` | `Border` 标注（114/120 行）仍成立；路径文本改用等宽 `Text.Mono` |
| T11 | 迁移 MainWindow | 完成 | `MainWindow.cs` | `ThemeKeys.*` 清零；导航项套 `ListOptionItem`；顺带补 `WM_DPICHANGED`（T15 要求） |
| T12 | Bug1 自定义强调色 | 完成 | `ThemeManager.cs`、`ThemeLoader.cs`、`SettingsView.cs`、`App.cs` | 见 §4.2。**已实测生效** |
| T13 | Bug2 三个退出保护开关 | 完成 | `Views/BossKeyView.cs`、`Core/Settings/AppSettings.cs` | 新增 `BossKeyGuardOptions`；三者各有初值绑定 + Click 写盘；`hideTray` 默认关 |
| T14 | Bug3 拖放区硬编码色 | 完成 | `Views/SorterView.cs` | 删除 `Color.FromRgb(0xD1,0xD1,0xD1)`，改用 `DropZone` / `DropZoneDragOver` |
| T15 | WFO0003 + DPI | 完成 | `app.manifest`、`MediaTools.App.csproj`、`MainWindow.cs` | WFO0003 已消除，**0 警告** |
| T16 | 构建链改造 | 完成 | `build.ps1`、`tools/archive/legacy-csharp-compiler.ps1.txt`（新增归档） | 见 §5.4 的 BAML 实测对比 |
| T17 | README 修正 | 完成 | `README.md` | 三处失实表述全部删除并替换为实测结论 |

**无跳过、无部分完成项。**

---

## 三、改动的文件清单

| 文件 | 一句话说明 |
|---|---|
| `.gitignore` | 新增。忽略 bin/obj/dist/build.log |
| `README.md` | 删「本机无 SDK」「C# 5 语法」「dotnet build 跑不了」三处失实表述；补 `Themes/` 与职责切分说明、补 DPI 与实测校验项 |
| `build.ps1` | 重写为 `dotnet build` → 校验 → `dotnet publish`（单文件）→ 产物清单 |
| `tools/verify-theme-keys.ps1` | **新增**。Light/Dark Key 集合 diff + 3 项附加检查 |
| `tools/archive/legacy-csharp-compiler.ps1.txt` | **新增归档**。旧构建脚本原文，改 `.txt` 防误执行 |
| `src/MediaTools.Core/Theme/Fluent.cs` | 595 → 475 行。删除全部 `FrameworkElementFactory`；改为按 Key 套轨 A 样式；样式缺失显式抛异常 |
| `src/MediaTools.Core/Theme/ThemeManager.cs` | 删除写资源那一半与 `ThemeKeys` 类；新增三参 `Apply`；`TryParseHex` 容错解析；`SystemUsesLightTheme` 补日志 |
| `src/MediaTools.Core/Settings/AppSettings.cs` | 新增 `BossKeyGuardOptions`（Bug 2） |
| `src/MediaTools.App/ThemeLoader.cs` | 文档改为职责切分说明；`ApplySystemAccent` 改用 `ThemeManager.AccentColor`（Bug 1 核心） |
| `src/MediaTools.App/App.cs` | 启动顺序改为「Attach → 先订阅 ThemeChanged → 再 Apply」 |
| `src/MediaTools.App/MainWindow.cs` | `ThemeKeys` 清零；导航套轨 A 样式；新增 `WM_DPICHANGED` + `SetWindowPos` |
| `src/MediaTools.App/MediaTools.App.csproj` | 新增 `ApplicationHighDpiMode=PerMonitorV2`、`WarningLevel=4` |
| `src/MediaTools.App/app.manifest` | 删除 `dpiAware` / `dpiAwareness`（WFO0003 根因），保留 `longPathAware` 与提权声明 |
| `src/MediaTools.App/Themes/Layout.xaml` | 新增 4 个 Border 外壳样式、`LogBox`、3 个单元格 DataTemplate |
| `src/MediaTools.App/Themes/Controls.xaml` | 新增表格与列表样式（ListView / ListBox / GridView 表头） |
| `src/MediaTools.App/Views/SorterView.cs` | 迁移 + Bug 3 拖放区；表格改轨 A 列模板 |
| `src/MediaTools.App/Views/SettingsView.cs` | 迁移 + Bug 1；死字段补内容；色块加无障碍名 |
| `src/MediaTools.App/Views/BossKeyView.cs` | 迁移 + Bug 2 三开关接线；键帽与弹层套轨 A |
| `src/MediaTools.App/Views/ResolveView.cs` | 迁移；日志与路径文本套轨 A |

未改动：`SorterService.cs`（准确模式业务逻辑一行未动）、三个 Python 脚本、
`requireAdministrator` 提权声明、`net10.0-windows` 目标框架、
任何 csproj 的 NuGet 引用。

---

## 四、全局一致性审查明细

### 4.1 审查过程中发现并修掉的缺陷（1 个）

**`x:Shared="False"` 不能写在 `Style.Setter` 内部。**

我最初按 ARCH 约定 3 给 `CardShell` / `StatShell` 的 `TranslateTransform` 加了
`x:Shared="False"`（约定 3 要求 Freezable 这样做）。编译**通过**，
但冒烟测试直接报：

```
命名空间"http://schemas.microsoft.com/winfx/2006/xaml"中的共享特性
只能在已编译的资源字典中使用。
轨 A 样式缺失：CardShell
```

即 `x:Shared` 只在资源字典**顶层**有效，写在 `Style.Setter` 里会让**整个字典加载失败**。
后果是四个 View 全部构造失败——如果只做编译验证，这个缺陷会一路带到运行时。

**修法**：去掉 `x:Shared`，改用两个「静止的」`TranslateTransform`（Y=0 / Y=-2）
由 Trigger 的Setter 切换。静止对象不共享可变状态，因此不存在约定 3 担心的串扰。
已在 XAML 注释里写清这条约束，避免后人再踩。

> 这条同时修正了 ARCH 约定 3 对本场景的表述：约定 3 的补偿条款在
> `Style.Setter` 场景下不可直接套用，必须换成「静止对象切换」的做法。
> 已在 Layout.xaml 注释与本报告中记录。

### 4.2 三个 Bug 的修复验证

| Bug | 修复位置 | 验证方式 | 结果 |
|---|---|---|---|
| **Bug1** 自定义强调色不生效 | `ThemeManager.Apply(mode, followAccent, customHex)` 新增三参重载；`ThemeLoader.ApplySystemAccent` 改读 `ThemeManager.AccentColor` | 冒烟测试实调 | `#0F7B6C` **精确生效**；非法值 `"这不是颜色"` 安全回退到系统色且不抛异常 |
| **Bug2** 三个退出保护开关是装饰 | 新增 `BossKeyGuardOptions` + 三组初值绑定/Click 写盘 | 静态审查 + 编译 | 三者均读写 `AppSettings`，随 `settings.json` 落盘 |
| **Bug3** 拖放区硬编码浅灰描边 | 删除 `Color.FromRgb(0xD1,0xD1,0xD1)`，改用 `DropZone`/`DropZoneDragOver` | 全局搜索确认色值已消失 | 描边完全由 `Brush.Stroke.Control` / `Brush.Accent` 驱动，随主题切换 |

Bug 1 另有一处**容易漏掉的配套修正**：`App.cs` 原先的顺序是
`Apply()` → 再订阅 `ThemeChanged`，那样启动时第一次 `ThemeChanged` 无人接收，
强调色令牌会停在 Light/Dark 的写死默认值。已改为**先订阅再 Apply**。
这一条不修的话 Bug 1 只会从「永远不生效」变成「第一次启动不生效」。

### 4.3 资源 Key 对齐

用独立脚本静态比对了「轨 A 定义的 273 个 Key」与「C# 侧引用的 11 个常量 + 9 个字面量」：

```
OK 所有被引用的样式 Key 都能在轨 A 里找到。
```

`Fluent.cs` 里每个 `public const string Style*` 常量的值都逐一验证过存在于 XAML。

### 4.4 样式命名一致性

新增样式沿用轨 A 既有的三段式命名，不引入新前缀：

| 新增 | 归属层 | 命名依据 |
|---|---|---|
| `CardShell` / `StatShell` / `HotkeyKeyShell` / `HotkeyKeyGhostShell` | Layout | 与 `Card` / `StatCard` / `HotkeyKey` / `HotkeyKeyGhost` 同名 + `Shell` 后缀表示 Border 宿主 |
| `LogBox` | Layout | 与 `LogView`（RichTextBox 版）成对 |
| `TableList` / `TableRowItem` / `TableListItem` / `TableHeaderCell` / `TableHeaderCellNum` | Controls | 沿用既有的 `Table*` 家族（已有 `TableRow` / `TableCell` / `TableCellNum`） |
| `ListOptions` / `ListOptionItem` | Controls | 与既有 `Segmented` / `SegmentItem` 同风格 |

`Shell` 后缀是本轮**唯一新增的命名约定**，含义已写在 Layout.xaml 注释里：
「同一视觉规格的 Border 宿主版本」。

### 4.5 硬编码颜色残留

全局搜索 `FromRgb(` / `FromArgb(` / `#[0-9A-Fa-f]{6}`（App 层 C#），剩余项全部合法：

| 位置 | 内容 | 判定 |
|---|---|---|
| `SettingsView.BuildSwatch` ×3 | `#0067C0` / `#0F7B6C` / `#8E562E` | **约定 10 的唯一例外**，产品有意选定的预设色 |
| `ThemeLoader` 的 `Mix` / `Shade` / `Alpha` | `Color.FromRgb(mix(...))` | 算法，不是色值——由输入色计算派生 |
| `ThemeLoader.ApplySystemAccent` | `Color.FromRgb(0x1B,0x1B,0x1B)` | `Color.Accent.Fg` 的深色反转值，与 Light/Dark.xaml 中同名令牌一致 |

视图层**零硬编码颜色**。

### 4.6 DynamicResource 误用在动画里

按约定 4 精确检查（排除注释）：

```
Controls.xaml: 动画节点中 DynamicResource 出现 0 次
Layout.xaml:   动画节点中 DynamicResource 出现 0 次
```

本轮新增的样式**未添加任何动画**，因此不存在该风险。

### 4.7 其余约定

| 约定 | 检查结果 |
|---|---|
| 3（Freezable `x:Shared="False"`） | 共享资源层面全部合规：`Shadow.*` ×8、`Motion.Ease.*` ×2 均带 `x:Shared="False"`。动画内联的 `CubicEase` 是各自独立的元素，不需要该属性 |
| 5（RenderTransform 不进 Setter） | 轨 A 既有样式全部合规。新增的 4 个 Border 外壳**例外**——Border 没有 `ControlTemplate`，无处安放，已在注释中说明并用「静止对象切换」规避串扰 |
| 6（列表项不抬升） | 合规。`TableRowItem` / `ListOptionItem` / `NavItem` 均无位移 |
| 8（禁止卡片套卡片） | 合规，未新增嵌套卡片 |
| 9（禁动画 Width/Height/Margin） | 合规，`Controls.xaml` / `Layout.xaml` 各 0 处 |
| 10（禁硬编码颜色） | 合规，见 §4.5 |
| 11（图标按钮须有 `AutomationProperties.Name`） | 色块按钮已补；本轮无新增图标按钮 |
| 12（字典加载顺序） | 未改动，仍为 Tokens → Light\|Dark → Controls → Layout |
| 13（本地字典优先于 Merged） | 已按定案处理：`Fluent.EnsureStyles` 不再写任何资源，从根上消除这个坑 |
| 14（pack URI 绝对形式） | 未改动 |
| 2（Tokens 不含颜色） | 由 T4 脚本第 3 项检查守护 |

### 4.8 四个 View 能否正常构造

**这是编译期查不出来的部分**——样式查找全部是运行时的
`Application.Resources[key]`，Key 拼错编译也是 0 错误。

所以我写了一个冒烟测试：生成独立控制台工程引用 App 工程，
按 `App.OnStartup` 的真实顺序执行，然后逐个 `new` 出四个 View。实测：

```
[1] 字典挂载数 = 4 (应为 4)
[2] 主题=System 深色=True 强调色=#FF8B8988
[3] EnsureStyles 自检通过
[4] 四个 View 构造
    OK   SorterView 构造成功
    OK   ResolveView 构造成功
    OK   BossKeyView 构造成功
    OK   SettingsView 构造成功
[5] Fluent.Stat 反射契约 (决策 A 硬约束)
    OK  Children[0]=标题'已扫描'  Children[1]=数值'0'
[6] Bug1: 自定义强调色是否被消费
    OK  精确生效
[7] 非法自定义色应回退而非崩溃
    OK  非法值已回退到 #FF4C4A48
[8] 深浅切换后令牌仍可解析
    OK  Light / Dark / System 三种模式均 OK
SMOKE-PASS
```

首次运行时这一节是 **5 项失败**（就是 §4.1 那个缺陷）。修复后全绿。

### 4.9 决策 A 的反射契约

`SorterView.cs:86-88` 的三行反射取值原样保留，实测成立：

```csharp
_statTotal = (TextBlock)((StackPanel)totalCard.Child).Children[1];
```

`Fluent.Stat()` 内部：`Border.Child = StackPanel`，`Children[0]` = `Text.StatKey` 样式
的标题 TextBlock，`Children[1]` = `Text.StatValue` 样式的数值 TextBlock。
冒烟测试第 [5] 项直接断言了这三层类型。

`ResolveView.cs:114/120` 的 `Border outputCard = Fluent.Card(...)` 标注同样仍成立
（`Fluent.Card` 返回类型未变）。

### 4.10 复核阶段补修：导航选中项的 3px 竖条

主理人复核时发现的**真实视觉回归**，已修。

**问题**：`ListOptionItem`（MainWindow 实际使用的导航项样式）的选中态触发器
只换了背景 + 加粗字重，没有任何竖条元素。规范出处是 DESIGN-SPEC §2：

> 左侧 248px 单级导航，**选中项用 3px 强调色竖条 + 半透明底**（不用边框、不用填充色块）

且 `Size.NavBarWidth` / `Size.NavBarHeight` 两个令牌原本**只被 `Layout.xaml`
的 `NavItem` 引用**，说明 `ListOptionItem` 确实没用上——不是令牌冗余，是漏实现。

**修法**（未改成 RadioButton，避免动 `MainWindow.Navigate` 的选中态同步）：

| 项 | 值 | 来源 |
|---|---|---|
| 竖条尺寸 | `Size.NavBarWidth` × `Size.NavBarHeight` = 3 × 16 | 令牌，非写死 |
| 圆角 | `RadiusX/Y = 1.5` | 与 `NavItem` 一致 |
| 填充 | `Brush.Accent` | 令牌，随强调色切换 |
| 位置 | `HorizontalAlignment=Left` + `VerticalAlignment=Center` | 与 `NavItem` 一致 |
| 静止态 | `Opacity=0`，选中时触发器置 1 | 与 `NavItem` 一致 |
| 命中测试 | `IsHitTestVisible=False` | 竖条不吃点击，不影响 hover |
| 选中底 | 由 `Brush.Bg.Subtle` 改为 `Grad.NavSelected` | 对应规范「半透明底」那半句；原先的中性灰 5.78% 黑属规范明确不接受的「填充色块」 |

**为什么用 `Opacity=0` 而不是 `Visibility=Collapsed`**：与 `NavItem` 保持一致
（它也用 Opacity）。两者视觉等价，但 Opacity 不让元素离开布局树，
切换时不会多出一帧重新排版。

**运行时实测**（编译和「View 能构造」都查不出模板里少元素，必须真跑）：

```
[2] 视觉树（Window.Show() 走完整布局管线后）
  ListBoxItem
    Grid Name=Root
      Border Name=Bd
      Rectangle Name=Bar        ← 竖条在此
      ContentPresenter
        TextBlock
[3] 几何：Width=3 ✓   Height=16 ✓
[4] 填充：Fill = #FF0067C0 ✓（是强调色，非中性灰）
[5] 可见性：未选中 Opacity=0 ✓ → 选中后 Opacity=1 ✓
[6] 选中底：LinearGradientBrush，Color=#2E0067C0 ✓（半透明强调色渐变）
[7] MainWindow 导航 ItemContainerStyle 已挂上 ✓
[8] IsHitTestVisible=False ✓
NAVBAR-PASS
```

> 顺带记一个测试陷阱：只用 `Measure/Arrange/UpdateLayout` 而不真正 `Show()`
> 窗口，`ListBoxItem` 的模板不会实例化，会误报「找不到 Bar」。
> 第一版检查脚本就踩了这个坑（报FAIL），改成 `Window.Show()` 后才拿到真实视觉树。
> 写 WPF 运行时断言时要注意这条。

---

## 五、构建与验证的实际输出

### 5.1 `dotnet build`（全量重建，含复核阶段补修后）

```
$ dotnet build MediaTools.sln -c Release --no-incremental
已成功生成。
    0 个警告
    0 个错误

已用时间 00:00:07.45
```

WFO0003 已消除。注意它是**增量构建时不出现、全量重建才出现**的，
所以中途几次增量构建显示「0 警告 1 警告」来回跳，最终以全量重建结果为准。
**所有「0 警告」结论都必须用 `--no-incremental`（或先删 obj/bin）确认。**

### 5.2 主题 Key 校验

```
$ powershell -ExecutionPolicy Bypass -File .\tools\verify-theme-keys.ps1
校验主题资源 Key：...\src\MediaTools.App\Themes

  Tokens.xaml : 110 个 Key
  Light.xaml  :  70 个 Key
  Dark.xaml   :  70 个 Key

主题 Key 校验通过：Light 与 Dark 各 70 个 Key，逐项一致。
退出码=0
```

**反向验证**（证明它不是橡皮图章）：向 `Dark.xaml` 注入 `Color.ZzTestDrift` 后

```
  Dark.xaml   :  71 个 Key

主题 Key 校验失败：
  ✗ Dark 有 1 个 Key 不在 Light 中：Color.ZzTestDrift
退出码=1
```

随后已还原 `Dark.xaml`。

### 5.3 完整构建脚本

```
$ powershell -ExecutionPolicy Bypass -File .\build.ps1
使用 .NET SDK 10.0.401
[1/4] 编译（Release）…            0 个警告 0 个错误
[2/4] 主题 Key 校验…             通过
[3/4] 发布单文件到 dist\…        已复制 3 个 Python 脚本
[4/4] 生成产物清单…
构建完成。
  主程序：...\dist\素材工作台.exe
EXITCODE=0
```

`dist\build-report.txt`：

```
Built:          2026-10-06 17:12:21 +08:00
SDK:            .NET 10.0.401
Configuration:  Release
Target:         net10.0-windows (win-x64)
SelfContained:  false（需要目标机器装 .NET 10 Desktop Runtime）
PublishSingleFile: true
UAC:            requireAdministrator（整体提权，未改动）
ThemeKeyCheck:  PASSED
Artifact:       素材工作台.exe  (0.62 MB)
SHA256:         580C5B88762BEC70EA058F2168F965055CF4A7E1AFEB5031906B698C9EB13726
```

### 5.4 决策 C 的实测证据（旧构建脚本「有害」）

ARCH 判定旧 `build.ps1` 有害的理由是「产物无任何 BAML，而 `ThemeLoader` 用 pack URI
加载 → 启动即崩」。我把这条从推断做成了实测 —— 直接在二进制里找 BAML 条目名
（UTF-16LE 编码，存在于 `.g.resources` 容器内）：

| 产物 | tokens | light | dark | controls | layout | 命中 |
|---|---|---|---|---|---|---|
| 旧脚本产物 | 缺失 | 缺失 | 缺失 | 缺失 | 缺失 | **0 / 5** |
| 新脚本产物 | 存在 | 存在 | 存在 | 存在 | 存在 | **5 / 5** |

体积也从 274 KB 变成 646 KB —— 差值正是五个 BAML 与托管程序集。

---

## 六、遗留问题与已知限制

### 6.1 需要 QA 在真机确认（本轮无法在无头环境验证）

1. **视觉保真度未经人眼确认**。本轮只验证了「样式能加载、Key 齐全、契约成立」，
   没有对比过改造前后的像素。`CardShell` 与 `Card` 的参数逐项对齐过令牌，
   但 hover 抬升的观感、表格行的 hover 底色深浅，建议过一遍设计规范 §4。
2. **DPI 切换只在代码层实现**。`WM_DPICHANGED` + `SetWindowPos` 是标准做法且已编译通过，
   但「从 100% 拖到 150% 显示器」这种真实场景必须有人在机器上看。
3. **卡顿与掉帧未测**。`DropShadowEffect` 是 CPU 位图效果，
   素材整理页有 4 张常驻带阴影的卡片，表格若行数很多需实测滚动流畅度。
4. **UAC 弹窗与托盘行为未测**。整体提权 + 托盘在无头环境下无法验证。

### 6.2 明确的技术债（本轮有意保留）

5. **`Border` 外壳的 hover 抬升没有 300ms 缓动**。`Card` / `StatCard`
   （`ContentControl`）有缓动，`CardShell` / `StatShell`（`Border`）只有位移切换。
   原因见 §4.1：Border 无 `ControlTemplate`，缓动只能靠动画，而动画会串到所有实例。
   **这是本轮唯一一处视觉规格上的不对齐**，换取的是 19 处调用点零改动。
   若要补齐，需要给 `Fluent.Card()` 换成返回 `ContentControl`，
   改动 5 处显式 `Border` 标注——建议留给后续轮次一并做。
6. **导航项仍用 `ListBox` + `ListOptionItem`，不是轨 A 的 `NavItem`**。
   轨 A 的 `NavItem` 是 `RadioButton`（DESIGN-SPEC §5.2 的导航组方案），
   MainWindow 用的是 `ListBox` 单选。**选中态的 3px 强调色竖条已按 DESIGN-SPEC §2
   补齐**（见 §4.10，几何与 `NavItem` 逐项对齐、令牌同源），
   选中底也一并从 `Brush.Bg.Subtle` 换成 `Grad.NavSelected` 半透明强调色渐变。
   **仅「非 RadioButton 组件形态」这一点保留为遗留** —— 改成 RadioButton
   需重写 `Navigate` 与选中态同步逻辑，超出本轮范围。
   视觉表现现在与 `NavItem` 一致，差别只在交互语义与可访问性（ListBox 无 RadioGroup 语义）。
7. **`Shell` 后缀是本轮新造的命名约定**。ARCH 只说了「新增三个 Border 样式」，
   没规定命名。我按 `Card` → `CardShell` 的规律推了一套（含 `HotkeyKeyGhostShell`），
   已写进 XAML 注释。若团队偏好其他命名，现在改代价最低。

### 6.3 范围外（按 ARCH 第四节，本轮明确不做）

- 准确模式业务逻辑（`SorterService.cs` 的 `#region 准确模式`）**一行未改**
- 三个 Python 脚本未改
- `requireAdministrator` 提权、`net10.0-windows` 目标框架未改
- 未引入任何第三方 NuGet 包
- 未做 ViewModel / MVVM

---

## 七、需要 QA 重点验证的点

按优先级排序。

### P0 · 主题层（本轮核心）

1. **深浅色切换**：浅色 → 深色 → 跟随系统 → 浅色，各走一遍。
   看卡片、表格、拖放区、提示条、状态 pill、弹层（选窗对话框）有没有残留浅色块。
   特别看**弹层**——`BossKeyView` 的选窗弹层原先是 WPF 默认亮白框，本轮才补上主题。
2. **卡片 hover**：鼠标扫过卡片，确认抬升约 2px、描边染上强调色。
   注意抬升**没有缓动**（见 §6.2 第 5 条），如果觉得太突兀请记录。
3. **表格**：素材整理页的分组统计表 —— 表头 12px 次级色、行 hover 底色、
   **数字列右对齐且等宽**（扫视时数字不应左右跳动）。
4. **拖放区**：素材整理页 —— 静置是灰虚线框；鼠标悬停变强调色虚线并微抬升；
   拖入文件变强调色 + 更深抬升 + 投影；拖出恢复。**深色主题下描边必须正确变色**
   （这是 Bug 3 的验收点）。
5. **导航选中项**：点击「素材整理 / 时间线转换 / 老板键 / 设置」逐个切换——
   选中项左侧必须出现 **3px 强调色竖条**，底色为半透明强调色渐变，
   未选中项**不得**残留竖条。**深色主题下竖条颜色要跟着强调色变**
   （这是复核阶段补修项的验收点，见 §4.10；运行时已断言通过，但请人眼确认位置与观感）。

### P0 · 三个 Bug

6. **Bug1 自定义强调色**：设置页 → 外观 → 依次点三个预设色块，
   每点一次**界面应立即变色**（主按钮、选中态、进度条、卡片 hover 描边）。
   再关掉「跟随系统强调色」→ 重启 → 应仍是自定义色。
   再打开「跟随系统强调色」→ 应变回系统色。
7. **Bug2 三个退出保护开关**：老板键 → 退出保护 → 勾选/取消三个开关 →
   **重启** → 状态应保持。特别确认 `hideTray` 默认是**关**的。
8. **Bug3 深色拖放区描边**：切深色主题后看拖放区边框，
   不应出现浅灰亮线（这是修复前的症状）。

### P1 · 构建产物

9. **直接运行 `dist\素材工作台.exe`**：确认能启动且主题正常
   （旧构建脚本的产物是启动即崩的，这是本轮修复的核心问题）。
   确认弹 UAC 后四个页面可切换。
10. **确认目标机器有 .NET 10 Desktop Runtime**。`SelfContained=false`，
   646 KB 的产物不含运行时，换一台没装运行时的机器会启动失败。

### P1 · 本轮新增/变更的交互

11. **DPI**：把窗口从 100% 缩放的显示器拖到 150%（或 vice versa），
    内容应按新 DPI 重排而不是被拉伸变糊。
12. **设置页外部工具区**：三个工具（Python / ffprobe / ffmpeg）的状态标签
    现在会显示「可用 / 版本号」或「缺失 · 缺了会降级」（原先是三个空白字段）。
13. **主题模式 ComboBox**：三种模式（跟随系统 / 浅色 / 深色）切换均正常。

### P2 · 回归（确认本轮没碰坏业务）

14. **素材整理全流程**：选目录 → 扫描 → 统计数字正确 → 表格八列数值正确
    → 统计块数字随扫描刷新（这条验证 `Fluent.Stat` 反射契约在真实数据流下仍成立）。
15. **识别模式 ComboBox 可用**；准确模式缺 cv2 时仍回退快速模式并在日志写明原因
    （**业务逻辑本轮未改**，但主题层动过，确认没被牵连）。
16. **时间线转换**：选时间线 → 输出 XML → 达芬奇导入无整体偏移。
17. **老板键**：录制快捷键 → 绑定窗口 → 隐藏/恢复 → 媒体暂停生效。

---

## 八、提交记录

```
c511504 移除误提交的临时提交信息文件
119cb9e 主题层单轨化 + 构建链现代化（T1-T17 全部完成）
da04474 基线提交：主题层单轨化之前的原始状态
```

19 个文件，+1877 / −707 行。工作区干净。