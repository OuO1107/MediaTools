# Fluent 重构契约（2026-10 批次）

> 本文件是「素材工作台 UI 全面 Win11 Fluent 化」重构中**所有并行子代理的唯一事实来源**。
> 任何模块不得违反本文的「架构不变量」；资源键以本文为准，不得自行改名或自造键名。

---

## 0. 本批次目标

1. Mica / 半透明叠加层构建真实层级感（窗口 → 侧栏 → 卡片 → 浮层）。
2. 圆角卡片、4px 基数据距体系、Segoe UI Variable 字体（已有令牌基础上对齐 Win11 取值）。
3. 全部控件 / 弹出层 / 菜单 / 四个页面达到 Win11 原生视觉风格。
4. Fluent 微交互动画：150ms 控件态、300ms 页面/抬升、Toast 入场、分段指示器滑动。
5. 响应式（窄窗口折叠导航）与高 DPI（PerMonitorV2 已声明，只校验不新增）。

---

## 1. 架构不变量（红线，违反即返工）

| # | 不变量 |
|---|---|
| A1 | 资源字典合并顺序不可变：`Tokens.xaml(0) → Light/Dark/HighContrast(1) → Controls.xaml(2) → Layout.xaml(3) → Icons.xaml(4)`。文件名、ThemeLoader 索引不得改。 |
| A2 | `Light.xaml` / `Dark.xaml` / `HighContrast.xaml` 三份的 `x:Key` 集合必须严格一致；新增键必须三份同加同删（`build.ps1` 内置 `verify-theme-keys.ps1` 门禁会卡）。 |
| A3 | `Tokens.xaml` 不得出现任何颜色 / 画笔 / 阴影节点；颜色只允许出现在三份主题字典。 |
| A4 | 主题相关资源一律 `{DynamicResource}`；仅同文件内「前方已定义」的引用可用 `StaticResource`（沿用现有约定）。 |
| A5 | 资源字典中的 `Storyboard` / `DoubleAnimation` **不能**引用 `DynamicResource`（WPF 冻结时间线树会抛异常）。Duration / EasingFunction / To 用字面值，并在注释中标注对应令牌（如 `<!-- 对应 Motion.Duration.Fast 150ms -->`）。 |
| A6 | `DropShadowEffect` 必须 `x:Shared="False"`，且只在 hover / 展开的那一个元素上出现，禁止常驻全页（CPU 位图性能）。 |
| A7 | **不得重命名或删除任何现有 `x:Key`**（Core/Theme/StyleKeys.cs、Fluent.cs、各 View 按名引用，字符串键编译期不检查）。只允许新增。 |
| A8 | 动画只作用于 `Opacity` 与 `RenderTransform`（Translate/Scale），禁止动画 `Width/Height/Margin`（触发重新布局抖动）。 |
| A9 | 焦点环统一：2px 强调色 + 1px 偏移（`Margin="-3"` 实现）。所有图标按钮必须有 `AutomationProperties.Name`。 |
| A10 | 高 DPI：尺寸全部走令牌 / 相对布局，禁止引入位图资源；图标一律 Path 几何。 |
| A11 | 尊重系统「减少动效」：XAML 侧 `{DynamicResource Motion.Enabled}` + DataTrigger 关闭抬升 / 滑入；C# 侧 `App.AnimationsEnabled`（= `SystemParameters.ClientAreaAnimation`）。 |

---

## 2. 本批次新增主题键（仅 M1 负责写入三份主题字典）

新增键必须同时出现在 `Light.xaml`、`Dark.xaml`、`HighContrast.xaml`，语义如下。
其他模块可通过 `DynamicResource` 直接消费，**引用本文未列出的键 = 运行时崩**，违者返工。

| 键 | 语义 | 建议值 |
|---|---|---|
| `Color.Bg.Flyout` / `Brush.Flyout.Bg` | 弹出层（ComboBox 下拉、菜单）亚克力表面，半透明叠在 Mica/卡片上 | 浅色 `#D8F3F3F3`（85% 不透明）、深色 `#D62C2C2C`、HC 用系统色（见下节） |
| `Color.Bg.Smoke` / `Brush.Smoke` | 模态对话框遮罩 | 浅 `#26000000`、深 `#4D000000`、HC 用系统色（见下节） |
| `Color.Stroke.Control.Bottom` / `Brush.Stroke.Control.Bottom` | Fluent 输入控件底边框（比四边描边深/亮一档） | 浅 `#FF9E9E9E`、深 `#FF6B6B6B`、HC 用系统色（见下节） |
| `Color.Bg.ScrollThumb` / `Brush.Bg.ScrollThumb` | 细滚动条滑块常态 | 浅 `#5E000000`（37% 黑）、深 `#70FFFFFF`（44% 白）、HC 用系统色（见下节） |
| `Color.Bg.ScrollThumb.Hover` / `Brush.Bg.ScrollThumb.Hover` | 滑块悬停 | 浅 `#8F000000`（56%）、深 `#9AFFFFFF`（60%）、HC 用系统色（见下节） |
| `Shadow.Flyout` | 弹出层投影（Win11 flyout：0,8,16, rgba(0,0,0,.16)） | 浅/深均 `BlurRadius=16, ShadowDepth=8, Direction=270, Opacity=0.16`（深色 .22），`x:Shared="False"` |

上述键均为**静态值**，不由 `ThemeLoader.ApplySystemAccent` 重算（避免 M1↔M6 耦合）；强调色派生键维持现状不变。

### 新增键的高对比度（HC）取值

`HighContrast.xaml` 与 Light/Dark 同构、不写十六进制，一律 `{x:Static SystemColors.*}`：

| 键 | HC 取值 |
|---|---|
| `Color.Bg.Flyout` | `{x:Static SystemColors.MenuColor}` |
| `Color.Bg.Smoke` | `{x:Static SystemColors.WindowColor}`（HC 不使用遮罩压暗，保持纯底可读） |
| `Color.Stroke.Control.Bottom` | `{x:Static SystemColors.WindowTextColor}` |
| `Color.Bg.ScrollThumb` / `.Hover` | `{x:Static SystemColors.WindowTextColor}`（HC 滚动条必须实色可见，无明暗过渡） |
| `Shadow.Flyout` | `BlurRadius/ShadowDepth` 同浅色、`Opacity=0`（HC 一律无阴影） |

### Win11 取值校正（M1 负责）
- `Color.Bg.Mica`：浅 `#FFF3F3F3`、深 `#FF202020`（对齐 WinUI `SolidBackgroundFillColorBase`；当前 `#EFEFEF` 偏灰）。
- 保持 `Brush.Bg.NavOverlay` / `Brush.Bg.ContentOverlay` 结构；Mica 展示时侧栏略压暗、内容区更透（浅色白 60% / 30%，深色黑 40% / 24% 量级，具体由 M1 定并注释）。
- `Color.Bg.Hover` / `Color.Bg.Press` / `Color.Bg.Subtle` 维持 Win11 叠层语义（浅色用黑透明，深色用白透明），值可微调，Key 不动。

---

## 3. 模块归属（文件边界，不得越界）

| 模块 | 独占文件 | 越界需求处理 |
|---|---|---|
| M1 | `src/MediaTools.App/Themes/Light.xaml`、`Dark.xaml`、`HighContrast.xaml` | — |
| M2 | `src/MediaTools.App/Themes/Controls/*.xaml`（10 个） | 需要新资源键→只在 §2 列表中选；消费 M3 具名样式→禁止（Controls 先于 Layout 加载） |
| M3 | `src/MediaTools.App/Themes/Layout/*.xaml`（12 个） | 可消费 M2 之前已存在的键 |
| M4 | `src/MediaTools.App/MainWindow.cs` | 可调用 `App.ReapplySystemTheme()`（M6 新增，签名固定）与 Fluent/StyleKeys 既有 API |
| M5 | `src/MediaTools.App/Views/SorterView.cs`、`ResolveView.cs`、`SettingsView.cs`、`BossKeyView.cs` | 只用已有 Fluent 助手与令牌；不得新增资源键 |
| M6 | `src/MediaTools.App/App.cs`、`src/MediaTools.App/ThemeLoader.cs` | `public static void ReapplySystemTheme()` 必须存在（无参、线程亲和 UI、内部走 ThemeManager.Apply + ThemeLoader） |

所有模块**不得执行 `dotnet build / dotnet test / build.ps1`**（并行构建会写坏 obj/bin；集成阶段统一构建）。

自检方式：XAML 用 `python -c "import xml.dom.minidom,sys;xml.dom.minidom.parse(sys.argv[1])"` 做良构校验；C# 通读编译期可见性（不调用不存在的方法）。

---

## 4. Win11 视觉基线（各模块共同目标）

| 项 | 基线 |
|---|---|
| Mica | 已有（`DWMWA_SYSTEMBACKDROP_TYPE=2` + 窗口 `Transparent`）。不支持时回落 `Brush.Bg.Mica`。禁止 `AllowsTransparency=true` |
| 层级 | 窗口(Mica) → 侧栏(半透明叠加 + 右 1px `Brush.Stroke.Divider`) → 卡片(`Brush.Bg.Card` 实底 + 1px 描边) → 浮层(`Brush.Flyout.Bg` + `Shadow.Flyout` + `Radius.Layer=12` 或 `Radius.Card=8`) |
| 圆角 | 控件 4 / 卡片 8 / 层 12（`Radius.*` 令牌）；弹出层用 `Radius.Card` |
| 间距 | 4px 网格；页面左右 24（`Space.Page`）、卡片内 20（`Padding.Card`）、卡片间 16（`Space.CardGap`） |
| 字体 | `Font.Text`（Segoe UI Variable Text 链）正文、`Font.Display` 标题；数字 `Typography.NumeralAlignment="Tabular"`；日志/路径 `Font.Mono` |
| 输入框 | 高 32；四边 `Brush.Stroke.Control`、底边 `Brush.Stroke.Control.Bottom`；聚焦：底边 `Brush.Accent` 2px（`Stroke.Focus`），其余边不变 |
| ComboBox | 闭合态同输入框 + 右侧 12px chevron（`Geo.Icon.ChevronDown` 或复用现有图标键）；展开态 = flyout：`Brush.Flyout.Bg` + `Shadow.Flyout` + `Radius.Card`，Item 高 32、`Padding 12,8`、hover `Brush.Bg.Hover` 薄层 + 150ms |
| 按钮 | 高 32、圆角 4、内边距 `Padding.Button`；hover 叠 `Brush.Bg.Hover` + 150ms 淡入；press `Brush.Bg.Press`；accent 主按钮 hover 抬升 -1（`Lift.Button`）+ `Shadow.Accent`，press 回落 |
| 开关 | 40×20；off=`Brush.Bg.Subtle` 底 + `Brush.Stroke.Control`；on=`Brush.Accent` 底无描边；滑块 10→12 增长 + 150ms `Motion.Ease.Fast` |
| 滚动条 | 细条（track 透明，thumb `Brush.Bg.ScrollThumb`，hover `Brush.Bg.ScrollThumb.Hover`），带 150ms 明暗过渡；悬停滚动区时整体淡入 |
| 分段控件 | 槽 `Brush.Bg.Subtle`；选中项 `Brush.Bg.Card` + `Shadow.Card`；指示块移动动画 ≤200ms RenderTransform |
| 进度条 | 4px 圆角槽 `Brush.Bg.Subtle`；填充 `Grad.Progress`；不确定态循环扫描 |
| 列表/表格 | 行 hover `Brush.Bg.Hover`（不抬升）；选中 `Brush.Accent.Badge`；表头 12px `Brush.Text.Secondary`；无网格线 |
| 导航项 | hover 换底；选中 `Grad.NavSelected` + 左 3px 强调色竖条（`Size.NavBarWidth`）；**不抬升** |
| Toast | 右下角堆叠；入场 translateX 24→0 + 淡入 300ms `Motion.Ease.Normal` 等价；`Shadow.Pop`；2.6s 后淡出 |
| 微交互 | 控件态 150ms / 页面与浮层 300ms；缓动用 `Motion.Ease.Fast/Normal` 等价 CubicEase（XAML 内字面值） |
| 响应式 | 窗口宽 <1080px 时导航折叠为 64px 图标栏（只留 18px 图标，`ToolTip`/`AutomationProperties.Name` 保留）；≥1080px 恢复 248px；折叠动画 150ms 淡入淡出，禁止宽度动画 |

---

## 5. 文案与注释

- 代码注释一律中文，解释「为什么」而不是「做什么」；风格对齐仓库现有注释（令牌引用、Bug 编号、取舍理由）。
- 面向用户的文案：中文、全角标点、动词短语按钮、副说明写「后果」。
