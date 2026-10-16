# 素材工作台 · 主题层单轨化架构定案与任务清单

> 阶段：标准 SOP 之架构阶段（主理人基于实测数据定案）
> 上游：`PRD-theme-single-track.md`
> 视觉权威：`DESIGN-SPEC.md`
> 所有结论均带实测依据，非推断

---

## 一、三个核心设计决策（已定案，工程师直接执行）

### 决策 A · `Fluent.Card/Stat/KeyCap` 的类型冲突 —— 采用方案 (a)

**问题**：轨 A 的 `Card`/`StatCard` 样式是 `TargetType={x:Type ContentControl}`，
而轨 B 的 `Fluent.Card()`/`Fluent.Stat()`/`Fluent.KeyCap()` 返回 `Border`。
`ContentControl` 样式不能直接套到 `Border` 上（样式 TargetType 不兼容会抛异常）。

**调用点实测**（共 19 处）：

| 形态 | 数量 | 位置 |
|---|---|---|
| `root.Children.Add(Fluent.Card(...))` 不关心类型 | 16 | 四个 View 均有 |
| 显式标注 `Border` 局部变量 | 5 | `SorterView.cs:83-85`（Stat×3）、`ResolveView.cs:114/120`（Card×2） |

**反射取值依赖**（仅 Stat，涉及 SorterView 3 行）：
```csharp
// SorterView.cs:86-88
_statTotal  = (TextBlock)((StackPanel)totalCard.Child).Children[1];
_statReview = (TextBlock)((StackPanel)reviewCard.Child).Children[1];
_statGroups = (TextBlock)((StackPanel)groupCard.Child).Children[1];
```
→ 硬约束：`Fluent.Stat()` 返回对象的 `.Child` 必须是 `StackPanel`，
且 `Children[0]` 是标题、`Children[1]` 是数值 `TextBlock`。

**定案：方案 (a)**
在轨 A 新增两个 `TargetType={x:Type Border}` 的样式（`CardShell` / `StatShell`），
视觉规格与现有 `Card` / `StatCard` **完全一致** —— 所有值都引用同一批
`{DynamicResource Brush.*}` / `{DynamicResource Grad.*}` 令牌，
因此**不构成第二套真相**，只是同一规格的两种宿主类型。

理由：改动面最小。19 处调用零改动、5 处显式 `Border` 标注零改动、
3 处反射取值零改动，且满足轨 A 单轨。

**配套硬约束**：
- `Fluent.Stat()` 内部必须构造 `StackPanel`，`Children[0]` 挂 `Text.StatKey`、
  `Children[1]` 挂 `Text.StatValue`
- `Fluent.KeyCap()` 同理新增 `HotkeyKeyShell`（`TargetType={x:Type Border}`），
  视觉对齐 `HotkeyKey`（34px 方块 / 圆角 4 / 2px 下边框）

### 决策 B · Key 一致性校验 —— 走构建期脚本，不做运行时机制

**实测**：Light.xaml 70 个 Key、Dark.xaml 70 个 Key，`comm` 逐行 diff **零差异**；
Tokens.xaml 110 个 Key。当前无缺陷，要防的是将来漂移。

**定案**：新增 `tools/verify-theme-keys.ps1`，读 Light/Dark 两个 XAML 的 `x:Key`
做集合 diff，有差异则报错并以非零码退出。由 build.ps1 在 `dotnet build` 之后自动调用。

**理由**：`ResourceDictionary` 没有可靠的公开 Keys 枚举方式；且本项目是纯 C# 构造 UI，
运行时拿不到「XAML 里定义了哪些 Key」。硬做运行时校验只会得到假安全感。

**必须写进文档的局限**：
- ✅ 能查：Light/Dark 的 Key 集合是否存在漂移
- ❌ 不能查：值是否合理、Key 是否被 Controls/Layout 真正引用、运行时是否可解析

### 决策 C · 构建链

`build.ps1` 改造为 `dotnet publish` 封装（PRD 决策 4 选 B）。
旧 csc.exe 实现归档并标注废弃 —— 它不是「过时」而是「有害」：
产物无任何 BAML，而 `ThemeLoader` 用 pack URI 加载 `Themes/*.xaml`，启动即崩。

---

## 二、任务清单

> 每个任务都必须能独立 `dotnet build MediaTools.sln -c Release` 通过。
> 路径相对 MediaTools 根目录。

| 编号 | 任务标题 | 涉及文件 | 前置 | 验收标准 |
|---|---|---|---|---|
| T1 | 基线备份与 git 初始化 | 整目录 | — | 已有 `MediaTools.baseline-backup`；`git init` + 首次提交作为基线 |
| T2 | 轨 A 补 Border 版外壳样式 | `src/MediaTools.App/Themes/Layout.xaml` | T1 | 新增 `CardShell`/`StatShell`/`HotkeyKeyShell`（`TargetType={x:Type Border}`），视觉与 `Card`/`StatCard`/`HotkeyKey` 一致；`dotnet build` 0 错误 |
| T3 | 轨 A 补 ListView / 表格样式 | `src/MediaTools.App/Themes/Controls.xaml` | T1 | 新增 ListView 样式，满足 DESIGN-SPEC §4 Table 规格（表头 12px 次级色、行 hover、数字右对齐）；`dotnet build` 0 错误 |
| T4 | Key 校验脚本 | `tools/verify-theme-keys.ps1` | T1 | 读 Light/Dark 的 `x:Key` 做 diff；有差异报错退出码非零；当前仓库跑通（70=70） |
| T5 | Fluent.cs 改薄适配层 | `src/MediaTools.Core/Theme/Fluent.cs` | T2,T3 | 13 个 public 方法签名不变、方法体改为套用轨 A 样式；**删除全部 `FrameworkElementFactory` 样式重建代码**；`Fluent.Stat()` 的 `.Child` 保持 `StackPanel` 且 `Children[1]` 为数值 TextBlock；`dotnet build` 0 错误 |
| T6 | ThemeManager / ThemeLoader 职责切分 | `src/MediaTools.Core/Theme/ThemeManager.cs`、`src/MediaTools.App/ThemeLoader.cs` | T5 | `ThemeManager` 保留「读系统主题 / 读系统强调色 / DWM 窗口属性」，删除「往 `Application.Resources` 写 `ThemeKeys.*` 字典」半边；`ThemeKeys` 常量类删除或收敛；所有调用链同步更新；`dotnet build` 0 错误 |
| T7 | 迁移 SorterView | `src/MediaTools.App/Views/SorterView.cs` | T5,T6 | `Fluent.*`/`ThemeKeys.*` 引用数降为 0；`SorterView.cs:86-88` 三处反射取值仍正确；识别模式 ComboBox 保持可用；`dotnet build` 0 错误 |
| T8 | 迁移 SettingsView | `src/MediaTools.App/Views/SettingsView.cs` | T5,T6 | 同上；色块改用轨 A `ButtonSwatch`；`dotnet build` 0 错误 |
| T9 | 迁移 BossKeyView | `src/MediaTools.App/Views/BossKeyView.cs` | T5,T6 | 同上；键帽改用 `HotkeyKeyShell`；`dotnet build` 0 错误 |
| T10 | 迁移 ResolveView | `src/MediaTools.App/Views/ResolveView.cs` | T5,T6 | 同上；`ResolveView.cs:114/120` 的 `Border` 标注仍成立；`dotnet build` 0 错误 |
| T11 | 迁移 MainWindow 导航 | `src/MediaTools.App/MainWindow.cs` | T5,T6,T9 | `Fluent.*`/`ThemeKeys.*` 引用数为 0；导航可用；`dotnet build` 0 错误 |
| T12 | Bug1 修复：自定义强调色 | `src/MediaTools.Core/Theme/ThemeManager.cs`、`src/MediaTools.App/ThemeLoader.cs`、`src/MediaTools.App/Views/SettingsView.cs` | T6 | `ReadAccentColor` 消费 `CustomAccentColor`；`FollowAccentColor` 开关生效；点色块界面立即变色；重启后保持 |
| T13 | Bug2 修复：老板键三个退出保护开关 | `src/MediaTools.App/Views/BossKeyView.cs`、`src/MediaTools.Core/Settings/AppSettings.cs` | T9 | 三个开关各有 Click 事件、读写 Settings 字段、重启保持；`hideTray` 默认关闭 |
| T14 | Bug3 修复：拖放区硬编码色 | `src/MediaTools.App/Views/SorterView.cs` | T7 | 删除 `Color.FromRgb(0xD1,0xD1,0xD1)`；改用轨 A `DropZone`/`DropZoneDragOver`；深色主题下描边正确变色 |
| T15 | 消除 WFO0003 + DPI | `src/MediaTools.App/app.manifest`、`src/MediaTools.App/MediaTools.App.csproj`、`src/MediaTools.App/MainWindow.cs` | T11 | 删除 manifest 的 `dpiAware`/`dpiAwareness`，改用 `<ApplicationHighDpiMode>PerMonitorV2</ApplicationHighDpiMode>`；补 `WM_DPICHANGED` 处理；`dotnet build` **0 警告 0 错误** |
| T16 | 构建链改造 | `build.ps1`、`src/MediaTools.App/MediaTools.App.csproj`、归档旧脚本 | T1 | build.ps1 调 `dotnet publish`（PublishSingleFile + SelfContained=false）；发布产物到 `dist/`；内联调用 T4 校验脚本 |
| T17 | README 修正 | `README.md` | T16 | 删除「本机无 SDK」「源码保持 C# 5 语法」「dotnet build 跑不了」三处失实表述；补 `Themes/` 与 `ThemeLoader`；修正 `MERGE-PLAN.md` 引用 |

### 依赖关系

```
T1 (基线/备份)
├── T2 (Border 外壳样式) ──┐
├── T3 (ListView 样式) ────┼── T5 (Fluent 薄适配层) ── T6 (职责切分) ──┬── T7  SorterView ──┬── T12 (Bug1)
│                        │                                          ├── T8  SettingsView┤
├── T4 (Key 校验脚本) ────┴──────────────────────────────────────────┤── T9  BossKeyView ┼── T13 (Bug2)
                                                                └── T10 ResolveView ┴── T14 (Bug3)
                                                                           │
                                                                        T11 (MainWindow) ── T15 (DPI)
                                                                                        │
                                                                                    T16 (构建链) ── T17 (README)
```

**可并行组**：
- T2 / T3 / T4 三者可并行（都只依赖 T1）
- T7 / T8 / T9 / T10 四个 View 迁移可并行（都只依赖 T5、T6）
- T12 / T13 / T14 三个 Bug 修复依赖各自 View 迁移完成
- T15 / T16 / T17 串行在后

---

## 三、跨文件共享约定（所有成员必须遵守）

1. **资源 Key 命名**：`Brush.*`（纯色画笔）、`Grad.*`（渐变）、`Color.*`（颜色原值）、
   `Shadow.*`（投影）、`Font*`（字体）、`FontSize.*`、`LineHeight.*`、
   `Space.*`、`Padding.*`、`Radius.*`、`Size.*`、`Thickness.*`、`Stroke.*`、
   `Motion.*`、`Lift.*`。前缀含义不可变更。

2. **`Tokens.xaml` 不含任何颜色**。所有颜色只在 `Light.xaml` / `Dark.xaml`，
   且两者 Key 集合必须严格一一对应（由 T4 脚本守护）。

3. **`Freezable` 必须 `x:Shared="False"`**：`DropShadowEffect`/`CubicEase` 等被动画或
   多元素共用时会被冻结，共享实例会导致动画互相干扰。

4. **动画的 Duration / EasingFunction / To 一律写字面值，禁止 `DynamicResource`**。
   原因：WPF 会冻结资源字典里的 Storyboard 时间线树（跨线程共享），
   而 `DynamicResource` 是不可冻结的未解析引用 —— 写进去会导致整个字典加载失败，
   抛「无法冻结此 Storyboard 时间线树供跨线程使用」。
   改时长时必须与 `Tokens.xaml` 的 `Motion.Duration.*` / `Lift.*` 同步。

5. **`RenderTransform` 一律写在 `ControlTemplate` 内部，绝不写进 `Style.Setter`**。
   Setter 里的 Freezable 是所有实例共享的同一份，动画会同时作用到页面上每一个同类元素。

6. **列表项不抬升**：导航项（38px）、表格行、列表项一律不做位移，只换背景。
   位移会在鼠标扫过项间时连续触发进出，视觉抖动。仅 `Card` / `StatCard` / `DropZone`
   / 主按钮可抬升。

7. **`DropShadowEffect` 只在 hover 的那一个元素上启用**，不要常驻全页。
   它是 CPU 位图效果，几十张卡片同时挂会掉帧。大量卡片的场景用 `CardFlat`。

8. **禁止卡片套卡片**。内嵌信息区用 `InfoBar` 或 `Bg.CardAlt` + 1px 描边，不再叠加阴影。

9. **禁止动画 Width / Height / Margin**（会触发重新布局并抖动）。只动画 `Opacity`
   与 `RenderTransform`。

10. **禁止硬编码颜色**。所有颜色必须来自 `{DynamicResource}` 令牌。
    唯一例外：`SettingsView` 的三个强调色预设值（`#0067C0` / `#0F7B6C` / `#8E562E`）
    是产品有意选择的常量，不是主题违规。

11. **所有图标按钮必须写 `AutomationProperties.Name`**（DESIGN-SPEC §5.3）。

12. **资源字典加载顺序不可颠倒**：`Tokens` → `Light|Dark` → `Controls` → `Layout`
    → `Icons`（2026-10-17 补：索引 4 为 `Icons.xaml`，几何资源与深浅色无关；
    高对比度时索引 1 整体替换为 `HighContrast.xaml`）。切主题只整体替换索引 1 的那一个。

13. **`Application.Resources` 的本地字典优先于 `MergedDictionaries`**。
    往本地字典写隐式样式会把 XAML 那套完全盖住 —— 这是 `Fluent.EnsureStyles(true)`
    必须「让位」的根本原因。

14. **pack URI 用绝对形式**：`pack://application:,,,/{AssemblyName};component/Themes/{file}`。
    相对 URI 依赖 `Application.ResourceAssembly`，而它在 Application 构造时就被固定成
    入口程序集、之后不可改。

---

## 四、本轮明确不做（范围外）

- 不改三个模块的业务逻辑（素材整理 / 草稿扫描 / XML 转换 / 老板键行为）
- **不改准确模式**：Python + OpenCV 抽帧方向检测、缺 cv2 回退策略，一行不动
- 不改 3 个 Python 脚本
- 不改已拍板决策：`requireAdministrator` 整体提权、`net10.0-windows`
- 不引入第三方 UI 库（保持零外部依赖）
- 不改 Core 层基础设施（`AppPaths`/`SettingsStore`/`ToolLocator`/`ExternalProcessRunner`/
  `AppLog`/`StartupService`/`WindowStateService`）
- 不做托盘与自启重构，不重做老板键 Win32 整搬代码
- **不做 ViewModel / MVVM**（留待后续轮次）
- 不追求除「消除编译警告」外的性能优化