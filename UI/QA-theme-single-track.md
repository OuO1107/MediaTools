# MediaTools 主题层单轨化 · QA 测试报告

- **被测提交**：`da04474`（基线）→ `119cb9e`（实施）→ `c511504`（清理）
- **变更规模**：18 文件 +1833 / −707
- **测试工程**：`%TEMP%\MtQa\`（net10.0-windows + UseWPF + ProjectReference 引用 MediaTools.App，**本轮自建，未复用工程师那份**）
- **测试轮次**：2 轮（期间发现 4 处我自己测试代码的缺陷并修正，详见 §6）
- **测试日期**：2026-10-06

---

## 1. 总结论

> # ❌ FAIL
>
> **工程师报告的 `IS_PASS: YES` 不成立。存在 1 个 Blocker —— 应用在本轮交付物上无法启动。**

轨 A 单轨化本身的质量是高的：字典挂载顺序正确、55 个样式常量里 54 个运行时解析成功、
深浅色来回切换 5 轮资源零丢失、三个 Bug 都真的修好了、准确模式与提权一行未动、
`verify-theme-keys.ps1` 经反向注入证明不是橡皮图章、产物 5/5 BAML 属实。

**但「四个 View 构造成功」不等于「应用能启动」。** `MainWindow` 构造即抛
`InvalidOperationException`，而它是 `App.OnStartup` 第 107 行的必经之路。
编译期 0 错误、全量重建 0 警告，**这道坎只在运行时才暴露** —— 正是本轮单轨化
引入的最大风险（样式查找从编译期退化为运行时字符串/类型查找），
而它没有被发现，说明工程师的自测没有真正构造出 `MainWindow`。

| 维度 | 结论 |
|---|---|
| 字典挂载 / 合并顺序 | ✅ PASS |
| 样式常量运行时解析 | ⚠️ 54/55（1 个抛异常） |
| TargetType 匹配 | ✅ PASS（除已损坏的 1 个） |
| **应用可启动性** | ❌ **FAIL（Blocker）** |
| 四 View 构造 | ✅ PASS |
| 深浅色切换 | ✅ PASS |
| Bug 1 自定义强调色 | ✅ PASS（含非法值安全回退） |
| Bug 2 老板键三开关 | ✅ PASS（真实触发 Click） |
| Bug 3 拖放区硬编码色 | ✅ PASS |
| 准确模式 / 提权 / net10 / 零 NuGet | ✅ PASS |
| 构建链与脚本 | ✅ PASS（反向验证通过） |
| 遗留项 2 导航竖条 | ❌ 视觉回归（Major）→ **已由 dc39dfa 修复并复核（见 m1 与 §5 遗留 2 的关闭说明）** |

**统计**：81 项断言，**75 通过 / 6 失败**。6 项失败全部指向源码实现，
无一项属于测试代码（我自己的 4 处测试缺陷已在第 2 轮修正完毕，见 §6）。

---

## 2. 测试用例表

| 编号 | 测试项 | 方法 | 实际结果 | 判定 |
|---|---|---|---|---|
| T1.1 | 四个字典挂载成功、个数 = 4 | 反射读 `MergedDictionaries` | Count = 4 | PASS |
| T1.2 | 索引 0 = Tokens | `merged[0].Contains("Font.Text")` | 命中 | PASS |
| T1.3 | 索引 1 = Light | `merged[1].Contains("Brush.Accent")` | 命中 | PASS |
| T1.4 | 索引 2 = Controls | `merged[2].Contains("ButtonAccent")` | 命中 | PASS |
| T1.5 | 索引 3 = Layout | `merged[3].Contains("LogView")` | 命中 | PASS |
| T1.6 | 四个索引常量 = 0/1/2/3 | 读 `ThemeLoader.IndexOf*` | 一致 | PASS |
| T1.7 | 重复 Attach 幂等 | 连调两次 Attach | 仍 4 个 | PASS |
| T2 | **55 个样式常量逐个解析** | 反射枚举全部 `public const string` → `Resources[key]` | **54 成功，1 抛 `XamlParseException`** | **FAIL** |
| T3.1 | TargetType 匹配 + 真赋值（51 个样式） | `element.Style = style` 逐个赋值 | 51/51 通过 | PASS |
| T3.2 | 3 个 DataTemplate 常量 | `is DataTemplate` | 3/3 | PASS |
| T3.3 | 反证：ContentControl 型 Card 套 Border 必抛 | 故意错配 | 按预期抛 | PASS |
| T4.1 | SorterView 构造 | `new` + Show + 布局 | 成功 | PASS |
| T4.2 | ResolveView 构造 | 同上 | 成功 | PASS |
| T4.3 | BossKeyView 构造 | 同上 | 成功 | PASS |
| T4.4 | SettingsView 构造 | 同上 | 成功 | PASS |
| T4.5 | **MainWindow 构造** | `new MainWindow(ctx)` | **抛 InvalidOperationException** | **FAIL** |
| T5.1 | Dark 下 55 个常量仍可解析 | 重新逐个断言 | 1 缺失 | FAIL |
| T5.2 | Light 下 55 个常量仍可解析 | 同上 | 1 缺失 | FAIL |
| T5.3 | 深浅色切换 5 轮资源完整 | 循环 5 次 | 累计缺 5（同 1 个 Key） | FAIL |
| T5.4 | 切回 Light 后 Brush.Bg.App 是浅色 | 读画笔 | `#FFF3F3F3` | PASS |
| T5.5 | Dark 下 Brush.Accent.Fg 反转 | 读画笔 | `#FF1B1B1B` | PASS |
| T5.6 | 反复切换后字典仍 4 个 | 读 Count | 4 | PASS |
| T6.1 | 预设 `#0F7B6C` 精确生效 | `ThemeManager.Apply` | `#FF0F7B6C` **逐位相等** | PASS |
| T6.2 | 非法色 `"zzz"` 安全回退 | `Apply(..., "zzz")` | 不崩溃，回退 `#FF4C4A48` | PASS |
| T6.3 | `null` 色值安全 | `Apply(..., null)` | 不崩溃 | PASS |
| T6.4 | **真点色块** → 令牌更新 | `IInvokeProvider.Invoke()` 真实点击 | `#FF4C4A48` → `#FF0F7B6C` | PASS |
| T6.5 | 点色块写入 CustomAccentColor | 读 Settings | `"#0F7B6C"` | PASS |
| T6.6 | 点色块置 FollowAccentColor=false | 读 Settings | false | PASS |
| T6.7 | 派生令牌一起重算 | Grad.Accent / Badge / Stroke.Hover | 3/3 | PASS |
| T7.1 | 三开关默认值 | 读 `AppSettings` | restore=true, self=false, **tray=false** | PASS |
| T7.2 | 三开关初值读自 Settings | 反射私有字段比对 | 3/3 | PASS |
| T7.3 | **真实触发 Click** → 写 Settings | 翻转 + `RaiseEvent(Click)` | 3/3 写入正确 | PASS |
| T7.4 | Click 触发 Save 落盘入口 | 记录 `ctx.Save` 调用 | 3/3 | PASS |
| T8.1 | SorterView 无 `FromRgb` 硬编码 | grep 源码 | 仅注释中提及 | PASS |
| T8.2 | 深色下实例化 DropZone，描边用深色令牌 | 实例化 + 读模板内 `Dash.Stroke` | `#FF4A4A4A`（R=74，**暗色**） | PASS |
| T8.3 | 描边 = `Brush.Stroke.Control` 令牌 | 比对 | 完全相等 | PASS |
| T8.4 | 描边 ≠ 硬编码 `#D1D1D1` | 比对 | 深色下不同 | PASS |
| T8.5 | 深浅切换后描边确实换色 | 前后对比 | `#FF4A4A4A` → `#FFD1D1D1` | PASS |
| T8.6 | DropZoneDragOver 模板实例化 | 实例化 | 成功 | PASS |
| P2.1 | 准确模式业务逻辑未改 | `git diff -- SorterService.cs` | **空 diff** | PASS |
| P2.2 | `requireAdministrator` 在 manifest | grep | 在位 | PASS |
| P2.3 | `UACExecutionLevel` 在 csproj | grep | 在位 | PASS |
| P2.4 | 三 csproj 仍 net10.0-windows | grep | 3/3 | PASS |
| P2.5 | 无新增 PackageReference | `git diff -- '*.csproj'` | **无任何 PackageReference** | PASS |
| P3.1 | `verify-theme-keys.ps1` 正向 | 执行 | EXIT=0，Light/Dark 各 70 Key | PASS |
| P3.2 | **反向1**：删 Dark 一个 Key | 注入 `Brush.Info.Bg` 缺失 | EXIT=1，点名该 Key | PASS |
| P3.3 | **反向2**：加一个 Key | 注入 `Brush.QAProbeOnly` | EXIT=1，点名该 Key | PASS |
| P3.4 | **反向3**：Tokens 塞颜色 | 注入 `Brush.QaInjected` | EXIT=1，点名违规节点 | PASS |
| P3.5 | 注入后仓库已恢复 | `git status --porcelain` | **空** | PASS |
| P3.6 | `build.ps1` 跑通 | 执行 | EXIT=0，产出 `dist\素材工作台.exe` | PASS |
| P3.7 | **产物 5/5 BAML** | 反射读 `.g.resources` | **5/5**：controls/dark/layout/light/tokens（2026-10-17 复核为 **7/7**，新增 highcontrast / icons） | PASS |
| P3.8 | 旧脚本「0/5」结论复核 | grep 旧脚本 | 只调 `csc.exe`，无 XAML 处理 | PASS |
| P3.9 | 旧脚本已从构建链移除 | grep `build.ps1` | 仅注释提及，无调用 | PASS |
| P3.10 | README 三处失实表述 | grep | 均已清除 | PASS |
| T9.1 | 轨 A `NavItem` 竖条存在 | 实例化 RadioButton + 选中 | 存在，宽 2.67px（DPI 取整，≈3px） | PASS |
| T9.2 | **实际使用的 `ListOptionItem` 有竖条** | 实例化导航项 | 当时**模板内无 Bar** | 当时 **FAIL** → **dc39dfa 已修复**（见 §4 m1 关闭说明） |
| T10 | `EnsureStyles` 自检有效性 | 4 项断言 | 4/4 | PASS |

---

## 3. P0 完整断言结果：55 个样式常量逐个解析

**总数 55 个**（主理人任务书写「58 个」，实测 `grep -c 'public const string'` = **55**，
请以 55 为准；此差异不影响结论）。

```
解析成功类型分布: Style x51    DataTemplate x3    异常 x1
```

| # | 常量名 | Key | 结果 |
|---|---|---|---|
| 1 | StyleAccentButton | `ButtonAccent` | ✅ Style |
| 2 | StyleCard | `CardShell` | ✅ Style |
| 3 | StyleDangerButton | `ButtonDanger` | ✅ Style |
| 4 | StyleDropZone | `DropZone` | ✅ Style |
| 5 | StyleDropZoneDragOver | `DropZoneDragOver` | ✅ Style |
| 6 | StyleGhostButton | `ButtonGhost` | ✅ Style |
| 7 | StyleInfoBar | `InfoBar` | ✅ Style |
| 8 | StyleInfoBarError | `InfoBarError` | ✅ Style |
| 9 | StyleInfoBarWarn | `InfoBarWarn` | ✅ Style |
| 10 | StyleKeyCap | `HotkeyKeyShell` | ✅ Style |
| 11 | StyleKeyCapGhost | `HotkeyKeyGhostShell` | ✅ Style |
| 12 | StyleListBox | `ListOptions` | ✅ Style |
| 13 | StyleLogBox | `LogBox` | ✅ Style |
| 14 | StyleLogLine | `LogLine` | ✅ Style |
| 15 | StyleLogLineError | `LogLineError` | ✅ Style |
| 16 | StyleLogLineOk | `LogLineOk` | ✅ Style |
| 17 | StyleLogLineStrong | `LogLineStrong` | ✅ Style |
| 18 | StyleLogLineWarn | `LogLineWarn` | ✅ Style |
| 19 | StyleLogView | `LogView` | ✅ Style |
| 20 | StyleNavBadge | `NavBadge` | ✅ Style |
| 21 | StyleNavCaption | `NavCaption` | ✅ Style |
| 22 | StyleNavItem | `ListOptionItem` | ✅ Style |
| 23 | StylePill | `Pill` | ✅ Style |
| 24 | StylePillError | `PillError` | ✅ Style |
| 25 | StylePillIdle | `PillIdle` | ✅ Style |
| 26 | StylePillOk | `PillOk` | ✅ Style |
| 27 | StylePillWarn | `PillWarn` | ✅ Style |
| 28 | StyleProgressPercent | `ProgressPercent` | ✅ Style |
| 29 | StyleProgressStatus | `ProgressStatus` | ✅ Style |
| 30 | StyleStat | `StatShell` | ✅ Style |
| 31 | StyleTableCell | `TableCell` | ✅ Style |
| 32 | StyleTableCellMuted | `TableCellMuted` | ✅ Style |
| 33 | StyleTableCellMutedTemplate | `TableCellMutedTemplate` | ✅ DataTemplate |
| 34 | StyleTableCellNum | `TableCellNum` | ✅ Style |
| 35 | StyleTableCellNumTemplate | `TableCellNumTemplate` | ✅ DataTemplate |
| 36 | StyleTableCellStrong | `TableCellStrong` | ✅ Style |
| 37 | StyleTableCellTemplate | `TableCellTemplate` | ✅ DataTemplate |
| **38** | **StyleTableGridView** | **`TableGridView`** | **❌ 抛 XamlParseException** |
| 39 | StyleTableHeaderCell | `TableHeaderCell` | ✅ Style |
| 40 | StyleTableHeaderCellNum | `TableHeaderCellNum` | ✅ Style |
| 41 | StyleTableList | `TableList` | ✅ Style |
| 42 | StyleTableRowItem | `TableRowItem` | ✅ Style |
| 43 | StyleTextCardHint | `Text.CardHint` | ✅ Style |
| 44 | StyleTextCardSub | `Text.CardSub` | ✅ Style |
| 45 | StyleTextCardTitle | `Text.CardTitle` | ✅ Style |
| 46 | StyleTextFieldDesc | `Text.FieldDesc` | ✅ Style |
| 47 | StyleTextFieldLabel | `Text.FieldLabel` | ✅ Style |
| 48 | StyleTextMono | `Text.Mono` | ✅ Style |
| 49 | StyleTextPageDesc | `Text.PageDesc` | ✅ Style |
| 50 | StyleTextPageTitle | `Text.PageTitle` | ✅ Style |
| 51 | StyleTextRowDesc | `Text.RowDesc` | ✅ Style |
| 52 | StyleTextRowTitle | `Text.RowTitle` | ✅ Style |
| 53 | StyleTextStatKey | `Text.StatKey` | ✅ Style |
| 54 | StyleTextStatValue | `Text.StatValue` | ✅ Style |
| 55 | StyleToast | `Toast` | ✅ Style |

**顺带全量扫描四个字典**（每个 Key 都强制物化并求值，确认没有被这一个 Key 连带拖垮）：

| 字典 | 可解析 Key | 异常 |
|---|---|---|
| Tokens.xaml | 110 | 0 |
| Light.xaml | 70 | 0 |
| Dark.xaml | 70 | 0 |
| Controls.xaml | 33（26 字符串键 + 7 类型键隐式样式） | **1（TableGridView）** |
| Layout.xaml | 60 | 0 |

隐式样式（类型键）齐全：Button / TextBox / CheckBox / ComboBox / ComboBoxItem /
ProgressBar / ScrollBar —— 7 个，与 ARCH 约定一致。

---

## 4. 发现的问题清单

### 🔴 B1 · Blocker · `MainWindow` 构造抛异常 —— **应用无法启动**

- **文件**：`src/MediaTools.App/MainWindow.cs:74`
- **代码**：
  ```csharp
  _nav.SetResourceReference(FrameworkElement.StyleProperty, Fluent.StyleNavItem);
  ```
  其中 `Fluent.StyleNavItem = "ListOptionItem"`，而 `ListOptionItem` 的
  `TargetType` 是 `ListBoxItem`（`Controls.xaml:1004`），这里却被套到 `ListBox` 上。
- **实测异常**：
  ```
  System.Windows.InvalidOperationException:
  “ListBoxItem”TargetType 与元素“ListBox”的类型不匹配。

    at System.Windows.Style.CheckTargetType(Object element)
    at System.Windows.StyleHelper.UpdateStyleCache(...)
    at System.Windows.FrameworkElement.SetResourceReference(DependencyProperty dp, Object name)
    at MediaTools.App.MainWindow..ctor(AppContext context) in MainWindow.cs:line 74
  ```
- **复现步骤**：
  1. `ThemeLoader.Attach("Light")` + `Fluent.EnsureStyles(true)`
  2. `new MainWindow(context)`
  3. → 抛 `InvalidOperationException`
- **影响**：`App.OnStartup:107` 是 `new MainWindow(_context)`，**必经**。
  应用启动即崩，`DispatcherUnhandledException` 兜不住（异常在 `Main()` 栈上抛出，
  早于 `Run()` 建立的消息循环）。**交付物完全不可用。**
- **对比证据**：同文件 **第 75 行** 的
  `_nav.ItemContainerStyle = Fluent.LookupStyle(Fluent.StyleNavItem);`
  **完全合法**（`ItemContainerStyle` 本就是给容器样式用的），实测通过。
  只有第 74 行这一句是错的。
- **为什么没被编译期发现**：`SetResourceReference` 接受任意 `object`，
  字符串 Key 不参与类型检查。这正是本轮单轨化的固有风险。
- **建议修法**：**删除第 74 行**。第 75 行已足够；
  `_nav.Background` / `_nav.BorderThickness`（76–77 行）已手动设为透明。
  若确需列表本体样式，应改用 `Fluent.StyleListBox`（`ListOptions`，TargetType=ListBox）。
- **额外建议**：把 `MainWindow` 构造纳入任何冒烟测试的必查项。
  只测四个 View 而不测 MainWindow，正是这个 Blocker 漏网的原因。

---

### 🟠 M1 · Major · `TableGridView` 样式定义非法，运行时抛异常

- **文件**：`src/MediaTools.App/Themes/Controls.xaml:957`
- **代码**：`<Style x:Key="TableGridView" TargetType="{x:Type GridView}">`
- **实测异常**：
  ```
  System.Windows.Markup.XamlParseException: 设置属性“System.Windows.Style.TargetType”时引发了异常。
  Inner: System.ArgumentException: “GridView”类型必须从 FrameworkElement 或 FrameworkContentElement 派生。
  ```
- **复现步骤**：`app.Resources["TableGridView"]` → 抛异常。
- **影响**：
  - `Fluent.StyleTableGridView`（`Fluent.cs:60`）永久不可用，一 `LookupStyle` 就炸。
  - 字典里其他 Key 仍正常（WPF 惰性物化），故不会连累全字典 —— 已验证。
  - **当前无实际调用点**（`SorterView.cs:257` 用的是 `StyleGridView(view, StyleTableHeaderCell)`，
    没走这个常量），所以**不影响启动**，严重度定 Major 而非 Blocker。
  - 但它是个**地雷**：任何人按常量名去用就会炸，且编译期完全无感。
- **讽刺点**：`Controls.xaml:954` 的注释**已经写明**
  「GridView 继承 ListViewBase，不是 FrameworkElement，所以除 ColumnHeaderContainerStyle 外
  不能设任何 FrameworkElement 属性（MC4005）」—— 知道这个限制，却仍然把它写成了 `TargetType`。
- **建议修法**：`GridView` 上**根本无法定义 Style**（这是 WPF 硬限制）。
  两条路：
  1. **删除** `Controls.xaml:957-959` 的整个 `TableGridView` 样式 +
     `Fluent.cs:60` 的 `StyleTableGridView` 常量（一行 `Fluent.StyleGridView` 已覆盖需求）；
  2. 或保留常量但改为存 `Type` 而非 Style。
  倾向 **1** —— 死代码 + 地雷，不如删。

---

### 🟡 m1 · Minor · 导航选中态无 3px 强调色竖条（详见 §5 遗留项 2）—— **已修复（dc39dfa），2026-10-17 复核关闭**

> **2026-10-17 关闭说明**：本项描述的缺陷已由提交 `dc39dfa`
> （「补修：导航选中项缺失 3px 强调色竖条」）修复，按本报告建议的修法落地：
> `ListOptionItem` 模板内新增 `Rectangle x:Name="Bar"`
> （`Size.NavBarWidth × Size.NavBarHeight`、`Fill={DynamicResource Brush.Accent}`、
> 左对齐垂直居中、静止 `Opacity=0`、选中 `Opacity=1`），选中底色由
> `Brush.Bg.Subtle` 改为 `Grad.NavSelected`（强调色 18%→5% 渐变）。
> 2026-10-17 复核 `src/MediaTools.App/Themes/Controls.xaml`（`ListOptionItem`
> 样式，约 1042–1075 行）确认竖条与渐变底均存在。以下为本报告当时的原始发现，保留存档。

- **文件**：`src/MediaTools.App/Themes/Controls.xaml:1029-1031`（`ListOptionItem` 的选中触发器）
- **现状**：选中态只有 `<Setter TargetName="Bd" Property="Background" Value="{DynamicResource Brush.Bg.Subtle}"/>`
  + `FontWeight=SemiBold`。
- **实测**：
  - `ListOptionItem` 模板内**无 `Bar` 元素**（轨 A `NavItem` 里有，实测宽 2.67px ✅）
  - 选中底色 = `Brush.Bg.Subtle` = 浅色 `#0F000000`（**alpha 仅 0x0F ≈ 5.8%，几乎不可见**）
  - 轨 A 真正的导航选中底 `Grad.NavSelected`（强调色 18%→5% 渐变）**无人使用**
  - 轨 A `NavItem` 样式在 C# 侧**零引用**，是死样式
- **与规范差距**：`DESIGN-SPEC §2` 要求「3px 强调色竖条 + 半透明底」。
  竖条完全没有；半透明底从 18% 降到 5.8%，**视觉上几乎看不出选中**。
  同一页面里 `StylePillIdle` 也是 `Brush.Bg.Subtle`，选中项与普通项区分度很弱。
- **建议修法**：让 `ListOptionItem` 的选中触发器与轨 A `NavItem` 对齐 ——
  底色改 `Grad.NavSelected`，并复制 `NavItem` 里那个 `Bar`（`Rectangle`，
  `Width={DynamicResource Size.NavBarWidth}` / `Fill={DynamicResource Brush.Accent}` /
  左侧对齐 / 选中时 `Opacity=1`）。约 6 行，不需要改 `MainWindow`。

---

### 🟡 m2 · Minor · `MediaTools.App.csproj` 塞了两条与主题无关的构建属性

- **文件**：`src/MediaTools.App/MediaTools.App.csproj:20-27`
- **内容**：`<ApplicationHighDpiMode>PerMonitorV2</ApplicationHighDpiMode>`（合理，
  替代 manifest 里删掉的 dpiAware）与
  `<TreatWarningsAsErrors>false</TreatWarningsAsErrors>` + `<WarningLevel>4</WarningLevel>`。
- **问题**：`TreatWarningsAsErrors=false` 是**默认值**，等于显式写下「不做」
  —— 注释却写「把警告当错误对待，防止新警告混进来」。**注释与代码矛盾**，
  读代码的人会被误导以为本项目开了警告即错误。
- **建议**：删掉这两行，或把值改成 `true` 让注释成真。
  属代码整洁问题，不影响功能。

---

## 5. 对两个遗留项的判断

### 遗留 1 · Border 外壳 hover 抬升没有 300ms 缓动 —— **可接受，但有第三条路**

**我的判断：接受现状，不要求本轮返工。** 但工程师给的理由不完整，补齐如下：

- **为什么 Borders 拿不到缓动**：`RenderTransform` 是 `Freezable`。
  写在 `Style.Setter` 里的是**全实例共享的同一份**，动画会同时驱动页面上所有同类元素
  （工程师的判断正确）。`x:Shared="False"` 又确实不能在 `Setter` 里用
  （x: 命名空间特性只在已编译字典顶层有效）——**我已复核**：
  `Layout.xaml` 的 `CardShell`/`StatShell` 现在用的是「两个静止 `TranslateTransform` 之间切换」，
  **`Setter` 内无任何 `x:Shared`**；`Controls.xaml`/`Tokens.xaml` 的
  `CubicEase`（`Tokens.xaml:185,187`）与 `DropShadowEffect`
  （`Light.xaml:157-167`、`Dark.xaml:142-151`）**全部位于字典顶层**，
  均合法。**这一处工程师交代得准确，QA 复核通过。**
- **实际表现是不是「瞬间跳变」**：**是，但可接受。** `Border` 的 `Effect`
  与 `BorderBrush` 走的还是资源切换（WPF 对 `Effect` 不做插值），
  所以抬升与描边都是瞬时。视觉上卡片本体只移动 2px、持续时间极短，
  在正常鼠标扫过速度下几乎不构成「跳变感」。
- **DESIGN-SPEC §1.6 要求**：控件状态变化 150ms / 抬升 300ms。
  `CardShell`/`StatShell`/`HotkeyKeyShell` **确实未达标**，属**已知偏离**。
- **第三条路（存在，但本轮不建议做）**：给 Border 外壳**内嵌一个 `ContentControl`**，
  把 `TranslateTransform` 与 Storyboard 放进它的 `ControlTemplate`，
  让 `Card()` 返回这个 `ContentControl` 而非 `Border`。
  这样既拿到 300ms 缓动，又不产生「Setter 里共享 Freezable」的问题，
  甚至可以**直接复用轨 A 现成的 `Card`/`StatCard`**（它们就是 ContentControl 型、
  已带 300ms 缓动），从而**删掉 `CardShell`/`StatShell` 两个重复样式**。
  **代价**：`Fluent.Stat()` 有反射契约 —— `SorterView` 依赖
  `(TextBlock)((StackPanel)card.Child).Children[1]`（`Fluent.cs:265-268` 明确标注「勿改」），
  改宿主类型会破坏它；`DropZone` 也依赖 `ContentControl`。
  **建议列为下一轮技术债，不要塞进本轮。**

### 遗留 2 · 导航用 ListBox + ListOptionItem 而非轨 A NavItem —— **已修复（dc39dfa），2026-10-17 复核关闭**

> **2026-10-17 关闭说明**：本遗留项由提交 `dc39dfa` 修复 —— `ListOptionItem`
> 模板补上了 3px 强调色竖条（`Bar`）并把选中底色换成 `Grad.NavSelected`，
> 与本报告「修法（约 6 行，零调用点改动）」的建议一致。当前实测：
> ```
> 实际使用的 ListOptionItem:
>   [PASS] 模板内 Bar（3px 竖条）存在
>   [PASS] 选中底色 = Grad.NavSelected（强调色 18%→5% 渐变）
> ```
> 「用 ListBox + ListOptionItem 而非轨 A NavItem（RadioButton）」这一宿主选型
> 仍在（`MainWindow.cs` 注释说明是刻意为之：单选列表语义），但**视觉回归
> （竖条缺失 + 选中底退化）已消除**，本遗留项关闭。
> 以下为本报告当时的原始证据，保留存档。

**我的判断：必须修。** 我**实际渲染了导航项**，证据如下：

```
轨 A NavItem（RadioButton）:
  [PASS] 模板内 Bar（3px 竖条）存在
  [PASS] 竖条宽度 ≈3px（实测 2.6666666666666665，DPI 取整所致）
  [PASS] 选中时竖条可见（Visibility=Visible）

实际使用的 ListOptionItem:
  [FAIL] 模板内没有 Bar 竖条
         选中底色 = Brush.Bg.Subtle = #0F000000（alpha 0x0F，仅 5.78% 黑）
```

**问题比工程师描述的更严重**：不只是「不是同一套组件」，
而是 **① 竖条完全没有；② 选中底色从规范要求的强调色 18% 渐变退化成 5.8% 纯黑，
几乎看不出选中**。`MainWindow.cs:70-73` 的注释说「视觉与 NavItem 一致」，
**与实测不符**。

- **为什么没被本轮的「零改动」掩盖掉**：19 处调用点确实零改动，
  但零改动保住了**调用点**，没保住**视觉** —— 竖条是 `ListOptionItem`
  样式内部的东西，属于本轮新建的 `Controls.xaml`，本轮就该做对。
- **修法（约 6 行，零调用点改动）**：在 `Controls.xaml` 的 `ListOptionItem`
  选中触发器里，把底色换成 `{DynamicResource Grad.NavSelected}`，
  并照抄 `NavItem` 模板里的 `Bar`（`Layout.xaml:286-291`）+
  选中时 `Opacity=1` 的触发器。**不需要改 `MainWindow.cs` 一行**
  （`ItemContainerStyle` 那行本来就是对的）。
- **顺带**：`Layout.xaml:259-327` 的 `NavItem`（RadioButton）是死样式，
  修完 `ListOptionItem` 后它仍然无人使用。是否删除可另议 —— 它是轨 A 的
  完整实现，留着做文档/参考也有价值。

### 命名约定 · `Shell` 后缀 —— **认可**

`CardShell` / `StatShell` / `HotkeyKeyShell` / `HotkeyKeyGhostShell`。

- **清晰**：`Shell` 直译「外壳」，与 `Card`（ContentControl 型）形成明确对照，
  一眼看出是同一规格的**另一种宿主**。4 个命名严格同构，无一例外。
- **一致**：`X` 与 `XGhost`（`HotkeyKey` → `HotkeyKeyGhost`）保持了原有幽灵变体命名，
  只是加了同后缀，没有出现 `Shell` 与无后缀混用的情形。
- **唯一小意见**：`HotkeyKeyGhostShell` 读起来略长，
  可考虑 `HotkeyGhostShell`，但这属于吹毛求疵，**不建议改**。
- 真正的问题不在命名，而在**为什么不直接复用 ContentControl**（见遗留 1 第三条路）。
  命名已经把这个折中表达得很诚实了。

---

## 6. 智能路由判定

> ## 路由结果：`Engineer`
>
> **6 项失败全部是源码实现缺陷，无一项属于测试代码。**

### 需工程师修复（按优先级）

| 优先级 | 文件:行 | 问题 | 修法 |
|---|---|---|---|
| **P0 Blocker** | `src/MediaTools.App/MainWindow.cs:74` | `ListOptionItem`（TargetType=ListBoxItem）被 `SetResourceReference` 套到 `ListBox` 上，抛 `InvalidOperationException`，**应用无法启动** | **删除该行**。第 75 行 `ItemContainerStyle` 已正确；列表本体样式改用 `Fluent.StyleListBox` |
| **P1 Major** | `src/MediaTools.App/Themes/Controls.xaml:957-959`<br>`src/MediaTools.Core/Theme/Fluent.cs:60` | `TableGridView` 把 `TargetType` 写成 `GridView`（非 FrameworkElement，WPF 硬禁止），一查就抛 `XamlParseException` | 删除该样式与 `StyleTableGridView` 常量（死代码 + 地雷）；需求已由 `Fluent.StyleGridView` 覆盖 |
| **P1 Major** | `src/MediaTools.App/Themes/Controls.xaml:1029-1031` | 导航选中态无 3px 强调色竖条，选中底色退化为 5.8% 纯黑，违反 DESIGN-SPEC §2 | 选中触发器改用 `Grad.NavSelected` + 复制 `NavItem` 的 `Bar`（约 6 行，`MainWindow` 零改动） |
| **P2 Minor** | `src/MediaTools.App/MediaTools.App.csproj:25-26` | `TreatWarningsAsErrors=false` 与注释「把警告当错误对待」矛盾 | 删掉这两行，或改值为 `true` |

### 我自己修的测试代码问题（4 处，已在第 2 轮修正，不计入源码缺陷）

1. **`AppContext` 命名歧义**（CS0104）→ 加 `using MtCtx = MediaTools.App.AppContext;` 别名。
2. **`ShutdownMode` 未设** → 关闭测试窗口触发 WPF 自动关停，
   导致后续 `ThemeLoader.SetTheme` 在 `Application.Current == null` 上抛
   `NullReferenceException`（`ThemeLoader.cs:73`）。改 `OnExplicitShutdown` 后正常。
3. **T7 用 `ToggleButtonAutomationPeer.Toggle()` 触发开关** → 实测该方式**只翻 `IsChecked`、
   不冒泡 `Click` 事件**，而 `BossKeyView` 的逻辑挂在 `Click` 上，导致误报 6 项失败。
   改为「翻转 `IsChecked` + `RaiseEvent(ClickEvent)`」后 3/3 通过。
4. **T8 断言写错** → 浅色令牌 `Brush.Stroke.Control` 的值**本身就是 `#FFD1D1D1`**，
   我原先断言「浅色下描边 ≠ #D1D1D1」是错的。改为「等于当前主题令牌值 +
   深浅切换后确实换色」，才是有效证据。

### 已澄清（非缺陷）

- 工程师 `%TEMP%\MtSmoke` 里那份冒烟测试测的是**已删除的旧 API**
  （断言 `app.Resources["FluentAccentButtonStyle"]`、`FluentPillStyle` 等
  `ThemeKeys` 时代的资源名），在本轮代码上**必然失败**。
  我**未复用**它，另建 `%TEMP%\MtQa`。
- `build.ps1` 输出里的中文乱码（如 `姝ｅ湪纭畾...`）是
  **Windows PowerShell 5.1 控制台代码页（936 vs 65001）** 的显示问题，
  **不是编码 bug** —— 源文件是 UTF-8，`git diff` 无编码变更，构建产物正常。
- 「58 个样式常量」实为 **55 个**，以实测为准。

---

## 7. 无法在本环境验证的项（需人工验证）

本环境为**无头自动化环境**：无法真机目视、无法跨屏拖窗、无法验证 UAC 弹窗与托盘行为。
以下项**我未验证，也不假装验证过**。

| 项 | 为什么本环境测不了 | 需要人工做什么 |
|---|---|---|
| **启动是否真的崩** | 我用 `new MainWindow(ctx)` 复现了异常，但**没有真正双击 exe** | 修完 B1 后，双击 `dist\素材工作台.exe`，确认窗口出现、四页可切 |
| **hover 抬升 300ms 缓动**（遗留 1） | 动画观感必须目视 | 鼠标悬停卡片，录屏确认 `Card`（ContentControl）有 300ms 缓动、`CardShell`（Border）为瞬时 —— 确认差异是否可察觉 |
| **导航选中态观感**（遗留 2） | 我只能证明「竖条不存在、底色 alpha=0x0F」，**说不出看起来够不够明显** | 切深浅两色主题各看一眼侧栏，确认选中项能否一眼认出 |
| **UAC 提权弹窗** | 需真实管理员会话 + 交互确认 | 以管理员双击 exe，确认弹 UAC；确认清单里 `requireAdministrator` 生效 |
| **托盘图标 / 老板键真行为** | 依赖 Explorer 内部结构与全局热键 | 绑热键后按，确认目标窗口隐藏、托盘图标按 `hideTray` 设置显隐、`restoreOnExit` 退出时恢复 |
| **`hideTray` 在 Win11 24H2+ 是否失效** | 依赖具体 Windows 版本 | 在目标 Win 版本上实测（README 已注明该风险） |
| **DPI 切换（PerMonitorV2）** | 无法跨屏拖动窗口 | 双屏、不同缩放比例间拖动窗口，确认控件重排而非位图拉伸 |
| **字体渲染 / 中文排版** | 无显示设备 | 目视检查中文有无豆腐块、LineHeight 是否符合规范 |
| **DropShadowEffect 性能** | 无 GPU、无真实渲染负载 | 打开表格页（几十行）滚动，确认规范 5.4 第 2 条的掉帧担忧是否成立 |
| **单文件发布产物真机运行** | 我只验证了 BAML 资源存在（5/5），没跑过 exe | 目标机器上装 .NET 10 Desktop Runtime 后运行 exe |

---

## 8. 附：测试工程位置与复现方式

```
%TEMP%\MtQa\MtQa.csproj    # net10.0-windows + UseWPF + ProjectReference
%TEMP%\MtQa\Program.cs     # 81 项断言，T1–T10
%TEMP%\MtQa\run4.log       # 最终结果：pass=75 fail=6
%TEMP%\MtQaProbe\          # 隔离复现工程（验证 B1）
%TEMP%\mtqa-p3*.txt        # 构建链验证原始输出
```

复现：

```bash
cd "%TEMP%\MtQa"
dotnet build MtQa.csproj -c Release --no-incremental
./bin/Release/net10.0-windows/win-x64/MtQa.exe
```

**注意**：务必带 `--no-incremental`（WFO0003 只在全量重建时出现）。
退出码 0 = 全通过，1 = 有失败。

**测试工程未写入仓库**，避免污染源码树；反向验证期间临时修改的
`Dark.xaml` / `Tokens.xaml` 已用 `git checkout` 恢复，
`git status --porcelain` 为空（已验证）。

---

**QA 工程师：Edward** · 第 2 轮完成 · 路由判定 `Engineer`
