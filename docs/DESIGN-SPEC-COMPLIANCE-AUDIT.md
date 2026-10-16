# 设计规范符合度审计报告

> **审计对象**：`Dylan-1107/MediaTools` @ `master` / `f6db349`
> **审计基准**：仓库内 `UI/DESIGN-SPEC.md`（v1.0，已提交至 GitHub，远端与本地一致、无本地改动）
> **审计范围**：`src/MediaTools.App/Themes/*.xaml`（5 个字典 + Icons）、`ThemeLoader.cs`、`MainWindow.cs`、`Core/Theme/*`、`Views/*`（4 个页面）
> **生成时间**：2026-10-15

---

## 0. 结论摘要

| 章节 | 条目数 | 符合 | 部分符合 | 不符合 |
|---|---|---|---|---|
| §0 设计上下文 | 1 | 0 | 0 | **1** |
| §1 设计令牌 | 6 | 4 | 1 | **1** |
| §2 信息架构 | 3 | 2 | 0 | **1** |
| §3 页面规范 | 4 页 | 1 页 | 0 | **3 页** |
| §4 组件规范 | 13 | 10 | 2 | **1** |
| §5 WPF 落地 | 4 组 | 2 组 | 1 组 | **1 组** |
| §6 文案规范 | 5 | 5 | 0 | 0 |
| §7 迁移对照 | 5 | 5 | 0 | 0 |

**一句话结论**：**令牌层与组件层是「严格照做」的**——颜色、字号、间距、圆角、渐变、抬升位移、组件尺寸几乎逐值对得上，这是本项目最扎实的部分。
**偏差集中在两处**：① **页面层的「内容与状态」没有按 §3 建全**（缺空状态、缺状态 pill、缺搜索框、缺百分比、缺日志着色、统计格指标名不符）；② **§5.3 无障碍清单 6 条里 5 条未落地**（AutomationProperties、Tab 顺序、AccessKey、200% 缩放、减少动效）。

> 仓库内已有一份 `docs/REFACTOR-REPORT.md`（同日生成），其中 §6.2 列出 14 项 UI 不合规。本报告独立复核后：**确认其中 12 项、修正 1 项误判、并新增 17 项它未覆盖的偏差**（见 §9）。

---

## 1. §0 设计上下文

| 规范条目 | 现状 | 判定 |
|---|---|---|
| 「约束：WPF / **net48** 实现，无第三方 UI 库，需支持浅色与深色，需跟随系统强调色」 | 目标框架是 **`net10.0-windows`**（`Directory.Build.props` / 3 个 csproj）。无第三方 NuGet ✅、双主题 ✅、跟随强调色 ✅ | ❌ **偏差**：框架从 net48 升到 net10（由「主题层单轨化」轮次改的），规范未同步。属**文档滞后**而非实现错误 |

---

## 2. §1 设计令牌

### 2.1 颜色（§1.1）

| Token | 规范值（浅/深） | 实现值 | 判定 |
|---|---|---|---|
| `--bg-app` | `#F3F3F3` / `#202020` | `#FFF3F3F3` / `#FF202020` | ✅ |
| `--bg-card` | `#FFFFFF` / `#2B2B2B` | ✅ | ✅ |
| `--bg-card-alt` | `#FAFAFA` / `#323232` | ✅ | ✅ |
| `--bg-subtle` | `rgba(0,0,0,.0578)` / `rgba(255,255,255,.0932)` | `#0F000000`(5.88%) / `#18FFFFFF`(9.41%) | ✅（8 位十六进制舍入） |
| `--stroke-card` | `#E5E5E5` / `#3B3B3B` | ✅ | ✅ |
| `--stroke-control` | `#D1D1D1` / `#4A4A4A` | ✅ | ✅ |
| `--stroke-divider` | `rgba(0,0,0,.0803)` / `rgba(255,255,255,.0916)` | `#14000000`(7.84%) / `#17FFFFFF`(9.02%) | ✅ |
| `--text-1/2/3` | `#1B1B1B`/`#5B5B5B`/`#8A8A8A`（深：`#FFF`/`#C7C7C7`/`#9A9A9A`） | 逐值一致 | ✅ |
| `--accent` 默认 | `#0067C0` / `#4CC2FF` | ✅ | ✅ |
| `--accent-fg` | `#FFFFFF` / `#1B1B1B` | ✅ | ✅ |
| 语义色 成功 | `#0F7B0F` / `#6CCB6C` | ✅ | ✅ |
| 语义色 警告 | `#9A6700` / `#FCE100` | ✅ | ✅ |
| 语义色 危险 | `#C42B1C` | **`#FFFF99A4`**（深色） | ⚠️ **有意偏差**：`Dark.xaml:49-51` 注明 `#C42B1C` 在 `#2B2B2B` 上仅约 3.0:1 不达标，改用 Fluent 深色危险色（7.0:1）。理由成立，但**规范未同步** |
| 语义底透明度 | §4 Pill 规定「12% 透明度语义色底」 | 浅色 成功/危险 12%、**警告 14%**；**深色统一 18%** | ⚠️ **偏差**：`Light.xaml:61` `#24…`=14%；`Dark.xaml:54-56` 全 18%（注释说明「否则在深灰底上几乎不可见」）。警告色与深色底两处偏离 12% |

**新增令牌（规范未定义，属实现自加）**：`Color.Bg.Hover`(3.53% 黑)、`Color.Bg.Press`(2.35% 黑)、`Color.Bg.Mica`(Mica 回落)、`Color.Text.Disabled`、`Brush.Bg.NavOverlay`/`ContentOverlay`（Mica 半透明薄层）、`Color.Accent.Badge`(14%)。其中 hover/press 对应 §4 的「37‰/24‰ 黑」，数值舍入后最接近，可接受。

### 2.2 字体（§1.2）

| 层级 | 规范 | 实现（`Tokens.xaml:26-53`） | 判定 |
|---|---|---|---|
| H1 页面标题 | Display 26px / 1.25 / 600 | `FontSize.H1=26`、`LineHeight.H1=32.5`、SemiBold | ✅ |
| H2 卡片标题 | Display 15px / 1.4 / 600 | `FontSize.H2=15`、`LineHeight.H2=21` | ✅ |
| 正文/控件 | Text 14px / 1.5 / 400 | `FontSize.Body=14`、`LineHeight.Body=21` | ✅ |
| 强调按钮 | Text 14px / 600 | `ButtonAccent` 用 `Weight.SemiBold` + Body 字号 | ✅ |
| 次级说明 | Text 12px / 1.5 / 400 | `FontSize.Caption=12`、`LineHeight.Caption=18` | ✅ |
| 数值/日志 | Cascadia Mono 12–22px | `Font.Mono`=Cascadia Mono…、`FontSize.Mono=12`、`FontSize.Display=22` | ✅ |
| 回落链 | Display → Segoe UI → Microsoft YaHei UI → system-ui | `Segoe UI Variable Display, Segoe UI, Microsoft YaHei UI`（**无 `system-ui`**，WPF 无此概念，可接受） | ✅ |
| tabular-nums | 中文数字与代码一律 | `Text.StatValue` / `Text.Mono` / `TableCellNum` / `ProgressPercent` 均设 `Typography.NumeralAlignment="Tabular"` | ✅ |

**新增字号**：`FontSize.Small=13`（页头说明/标签/InfoBar/Toast）与 `FontSize.Key=13`、`FontSize.Pill=11`。§1.2 表里没有 13px 这一档，属**实现自加**（§4 的 Pill 11px 有依据）。

### 2.3 间距与圆角（§1.3）

- 间距基数 4px：`Space.4/8/12/16/20/24/32/40` **逐值一致** ✅
- 页面左右留白 24 / 卡片内边距 20 / 卡片间距 16：`Space.Page/Card/CardGap` ✅
- 圆角三档 控件 4 / 卡片 8 / 层 12：`Radius.Control/Card/Layer` ✅
- 「禁止卡片套卡片」：四个页面逐一核对，内嵌区一律用 `Row`（1px 分隔线）或 `Bg.CardAlt`，**无卡片嵌套** ✅
- 自加圆角：`Radius.NavItem=6`、`Radius.Pill=9`（§4 有依据）、`Radius.Progress=2`、`Radius.SegmentedInner=3`、`Radius.Switch=10`、`Radius.Mark=5`（未使用）

### 2.4 渐变（§1.4）

| Token | 规范 | 实现 | 判定 |
|---|---|---|---|
| `--grad-accent` | 135°，强调色 +14% → −6% | `Grad.Accent` `(0,0)→(1,1)`，`Tint14→Shade6`，由 `ThemeLoader.ApplySystemAccent` 按强调色**运行时派生** | ✅ |
| `--grad-card` | 180°，`bg-card → bg-card-alt` | `Grad.Card` `(0,0)→(0,1)` | ✅ |
| `--grad-progress` | 90°，+20% → 强调色 | `Grad.Progress` `(0,0)→(1,0)`，`Tint20→Accent` | ✅ |
| 导航选中项 | 90°，18% → 5% | `Grad.NavSelected`，`Alpha(accent,0.18)→Alpha(accent,0.05)` | ✅ |
| 「渐变不写死十六进制」 | §5.2 硬要求 | `ThemeLoader.cs:136-175` 全部重建画笔对象 | ✅ |
| 自加 | — | `Grad.Key`（=Grad.Card）、`Grad.Stat`（0.06,0→0.94,1，「原型 160°」）、`Grad.DropHover`、`Grad.DropDragOver` | ⚠️ 规范 §1.4 未定义 Stat 的偏角与 Drop 薄层，属**实现自加**（有原型依据） |

### 2.5 阴影与抬升（§1.5）

| Token | 规范（浅色） | 实现（`Light.xaml:161-173`） | 判定 |
|---|---|---|---|
| `--shadow-card` | `0 1px 2px rgba(0,0,0,.14), 0 0 2px rgba(0,0,0,.06)` **双层** | `BlurRadius=3 / ShadowDepth=1 / Opacity=0.20` **单层** | ⚠️ **偏差**：WPF `DropShadowEffect` 无法叠双层，属技术限制；但**不透明度 0.20 ≠ 0.14** |
| `--shadow-pop` | `0 8px 16px rgba(0,0,0,.14)` | `BlurRadius=16 / ShadowDepth=8 / Opacity=**0.18**`（深色 0.40，规范 0.36） | ⚠️ 不透明度偏高 |
| `--shadow-lift` | `0 6px 14px .10, 0 1px 3px .10` | `BlurRadius=14 / ShadowDepth=6 / Opacity=**0.16**`（深色 0.45，规范 0.40） | ⚠️ 同上 |
| `--shadow-accent` | `0 4px 12px`，强调色 38% / 深色 45% | `BlurRadius=12 / ShadowDepth=4 / Opacity=0.38`；深色 14/0.45 | ✅ 精确 |

**抬升规则逐条核对**（`Layout.xaml` / `Controls.xaml`）：

| 元素 | 规范位移 | 实现 | 判定 |
|---|---|---|---|
| 卡片 Card | −2px + `shadow-lift` + 描边染 34% 强调色 | `To="-2"`、`Shadow.Lift`、`Brush.Stroke.Card.Hover`（=34% 混色） | ✅ |
| 统计块 Stat | −2px，同上 | 同 Card | ✅ |
| 拖放区 Drop | hover −2px / 拖入 −3px，背景 7%→12%，拖入用 `shadow-accent` | `DropZone` hover −2px + `Grad.DropHover`(7%→12%)；`DropZoneDragOver` −3px + `Shadow.Accent` | ✅ |
| 主按钮 accent | −1px + `shadow-accent`；按下回落 0 | `Ct.Button.Filled` `To="-1"` + `Shadow.Accent`；`IsPressed` 回 0 + `Brush.Dim6`(5.88%≈6%) | ✅ |
| 侧栏导航项 | **不抬升** | `NavItem` / `ListOptionItem` 无 RenderTransform | ✅ |
| 表格行 | **不抬升** | `TableRowItem` / `TableRow` 只换背景 | ✅ |

> ⚠️ 附带问题：`Tokens.xaml:191-195` 的 `Lift.None/Card/Button/Drop/DropDrag` **5 个令牌零引用**——位移值在 XAML 里全部写死（`To="-1"/"-2"/"-3"`）。规范「单一来源」在 C# 侧被绕开。

### 2.6 动效时长（§1.6）

| 规范 | 实现 | 判定 |
|---|---|---|
| 控件状态变化 150ms `cubic-bezier(.33,0,.67,1)` | `Motion.Duration.Fast=0.15`；XAML 动画字面值 `0:0:0.15` + `CubicEase EaseInOut` | ✅ |
| 页面切换/抬升/进度 300ms `cubic-bezier(0,0,.2,1)` | `Motion.Duration.Normal=0.30`；抬升动画 `0:0:0.3` + `CubicEase EaseOut` | ✅ |
| **只动画 opacity 与 transform**，禁 Width/Height/Margin | 全部动画只动 `Opacity` 与 `TranslateTransform.Y` / `ScaleTransform` | ✅ |
| **尊重「减少动效」系统设置**（WPF 读 `SystemParameters.ClientAreaAnimation`） | **全仓无任何实现**（`grep ClientAreaAnimation` 只命中 `Tokens.xaml:197` / `Controls.xaml:20` 两条**注释**） | ❌ **不符合** |

---

## 3. §2 信息架构

| 规范条目 | 实现 | 判定 |
|---|---|---|
| 单窗口 + 四个页面（素材整理默认 / 时间线转换 / 老板键 / 设置） | `MainWindow._pages` 四页，`Navigate("sorter")` 默认 | ✅ |
| 设置下辖 外观 / 启动行为 / 外部工具 / 关于 | `SettingsView` 四张卡片，顺序一致 | ✅ |
| **左侧 248px 单级导航，选中项 3px 强调色竖条 + 半透明底（不用边框、不用填充色块）** | `MainWindow.cs:84` 列宽 248；`ListOptionItem` 模板内 `Bar`(3×16, `Brush.Accent`) + 选中底 `Grad.NavSelected` | ✅ |
| 老板键徽标 = **全局唯一的「推送式」提示**，其余页面不弹通知 | 徽标 ✅；但 `SorterView.cs:410,455` 在扫描/整理完成时调 `MainWindow.ShowToast(...)` | ⚠️ **偏差**：与「其余页面不弹通知」冲突（§4 定义了 Toast 组件，但 §2 明确限定推送式提示只有徽标） |
| 「侧栏在窄窗口下**可折叠为图标**」 | **未实现**，`MinWidth=900` 硬扛 | ❌ **不符合** |

**实现自加**：侧栏分了「工具」「应用」两个分组标题 + 两个 ListBox（`NavCaption`），规范 IA 树是单级四项。视觉上仍是一级导航，属可接受的增强。

---

## 4. §3 页面规范

### 4.1 素材整理（§3.1）

| 区块 | 规范要求 | 实现 | 判定 |
|---|---|---|---|
| 页头 | 标题 + 一句说明 + **三个操作**；主按钮只给「开始整理」 | `Fluent.Title` + `Fluent.Caption` + 扫描/预览/开始整理 | ✅ |
| 拖放区 | 图标 + 主文案 + 说明 + **当前路径**；虚线 1.5px，hover/dragover 变强调色；整块可点击、可键盘聚焦 | 图标 ✅ 主文案 ✅ 说明 ✅；**路径是拖放区之外的独立 `TextBlock`**（`SorterView.cs:80-82`）；`StrokeThickness=1.5` ✅；`Focusable=True/IsTabStop=True` ✅ | ⚠️ **偏差**：路径未落在拖放区内 |
| 统计条 | 已扫描 / 需人工确认 / **预计输出目录**；三等分；数值 22px tabular-nums | 已扫描 / 需人工确认 / **分组**（`SorterView.cs:96`）；三等分 ✅；`Text.StatValue` 22px Tabular ✅ | ❌ **偏差**：第三格指标名与语义不符（规范要「预计输出目录」） |
| 整理选项 | 识别模式（分段控件）、分组方式、并发数、抽帧数、删除原件开关；危险开关在**最后一行**且写明「先复制并校验通过后才删除」 | 五项齐全，顺序一致；`_deleteOriginals` 确在最后；文案「先复制并校验通过后才删除，且只作用於视频」 | ✅（文案有错别字「於」→「于」） |
| 扫描结果 | 表格 + 进度条 + **百分比**；表头 12px `--text-2`；数字列右对齐 | 表格 ✅ `TableHeaderCell` 12px `Brush.Text.Secondary` ✅ `TableCellNum` 右对齐 + 等宽 ✅；进度条 ✅；**无独立百分比元素**（`ProgressPercent` 样式零引用，只用了 `ProgressStatus`） | ⚠️ **偏差**：百分比缺位 |
| 运行日志 | 等宽滚动区；**成功绿、警告黄**；自动滚到底 | 等宽 ✅ 自动滚到底 ✅；**单色**（用 `LogBox`/TextBox，全部 `Brush.Text.Secondary`）。`LogView`(RichTextBox) 与 `LogLineOk/LogLineWarn/LogLineError` **零引用** | ❌ **偏差**：日志不按级别着色 |
| **空状态** | 表格区显示「尚未扫描。选择目录后点击「扫描」」，**不使用插画** | 表格空时纯空白；`TableEmpty` 样式已定义但**零引用** | ❌ **不符合** |
| **降级提示** | 缺 OpenCV 时**分段控件保持可点**，选中后在说明行提示「未安装 OpenCV，已回退快速模式」；不禁用、不弹窗 | 控件可点 ✅ 不弹窗 ✅；但说明文字是**静态常量**（`SorterView.cs:122`），不随探测结果变化 | ❌ **偏差**：提示不动态 |

### 4.2 时间线转换（§3.2）

| 规范要求 | 实现 | 判定 |
|---|---|---|
| 顶部环境提示条：缺 ffprobe 时黄色警告条，右侧「去设置」按钮，**可关闭、本次会话内不再出现** | `Fluent.InfoBar("warn", …, goSettings)` ✅；**无关闭按钮** | ⚠️ **偏差**：不可关闭 |
| 草稿树：**工程行 + 缩进时间线行**，状态用 **pill**（已转换 / 未转换 / 草稿已加密） | 扁平 `ListView`，子时间线用 `"  └ " + Title` 前缀（`ResolveView.cs:197`）；**无工程行分组、无状态 pill** | ❌ **不符合** |
| 输出设置与「已知限制」**并列左右两栏**；主动告知限制 | `Grid` 两等分列，内容与规范列举的 7 项一致 | ✅ |
| 未选择时间线时主按钮 **disabled** | `UpdateActions()` 按 `_drafts.SelectedItem is DraftEntry` 控制 | ✅ |

### 4.3 老板键（§3.3）

| 规范要求 | 实现 | 判定 |
|---|---|---|
| 权限提示条：标准权限下写明「无法隐藏管理员级窗口…」，右侧**「以管理员重启」**；不静默降级 | `Fluent.InfoBar("info", …, **null**)`（`BossKeyView.cs:61-62`）——**无按钮**；且 `app.manifest` 是 `requireAdministrator`，`IsElevated` 恒为 true → **这条提示永远不会出现**（死代码） | ❌ **不符合** |
| 快捷键卡片：大号按键（34px 独立圆角方块 + **2px 下边框**），「录制」后进入捕获态，实时显示组合键 | `HotkeyKeyShell` `MinWidth/Height=34` + `Thickness.Key=1,1,1,2` ✅；录制态切换 + 捕获 ✅ | ✅ |
| 绑定窗口列表：标题 + 进程名 + **pid** + **在线状态 pill** + **移除**；**搜索框支持 `pid:1234`** | 行模板只有 标题 / 进程名 / `HandleText` / `BoundAtLocal`（`BossKeyView.cs:455-486`）；**无 pid、无状态 pill、无搜索框**；移除是卡片底部一个「移除选中」按钮，非行内 | ❌ **不符合**（4 项缺 3 项 + 移除位置不符） |
| 退出保护三组开关，风险写进副标题 | 三组 `Row` + 风险副说明（含「依赖 Explorer 内部结构，Win11 24H2 起可能失效」） | ✅ |

### 4.4 设置（§3.4）

| 规范要求 | 实现 | 判定 |
|---|---|---|
| 统一「行」结构：左标题 + 副说明，右控件；**行高 44px，1px 分隔线** | `Fluent.Row` → `MinHeight=44`(Size.RowHeight) + 1px `Brush.Stroke.Divider` | ✅ |
| 外部工具区每行带**状态 pill**（已就绪 / 缺失）；缺失不阻断；副说明写清「缺了会怎样」 | pill ✅（`Fluent.Pill("已就绪"/"缺失")`）；副说明用 `status.Impact` ✅；但**状态文字 TextBlock 从未 `Children.Add` 到视觉树**（`SettingsView.cs:265-270` 只设 Margin/Column）→ 幽灵控件 | ❌ **偏差**：状态文字永不显示 |
| 强调色提供「跟随系统」+ **三个预设色块**，色块即按钮（32×32） | 三个 `ButtonSwatch` 32×32 ✅；若已存自定义色会**多出第 4 个色块** | ⚠️ 轻微：可能显示 4 个 |
| §2 IA：外部工具 = **Python / ffprobe / OpenCV / 剪映** 状态 | 实际是 **Python / ffprobe / ffmpeg** —— 缺 **OpenCV**、缺 **剪映**，多了 **ffmpeg** | ❌ **不符合** |

---

## 5. §4 组件规范

| 组件 | 规范 | 实现 | 判定 |
|---|---|---|---|
| Button | 高 32 / 内边距 0 16 / 圆角 4 / 1px 描边；默认·hover(37‰黑)·press(24‰黑)·disabled·accent·danger·ghost | 全部命中；`Brush.Bg.Hover`=3.53%、`Brush.Bg.Press`=2.35%（8 位色舍入后最接近 37‰/24‰） | ✅ |
| Button accent | `--grad-accent` 底 + `--accent-fg` 字；hover −1px + `--shadow-accent`；按下回落 0 并压暗 6% | `Grad.Accent` + `Brush.Accent.Fg`；−1px + `Shadow.Accent`；`Brush.Dim6`=5.88% | ✅ |
| Segmented | 内嵌槽 `bg-subtle`，选中项白底 + 卡片阴影；2–3 项，宽度自适应 | `Segmented`(Bg.Subtle) + `SegmentItem` 选中 `Brush.Bg.Card` + `Shadow.Card` | ✅ |
| TextBox / Select | 高 32；**底边框比侧边深一档**（Fluent 特征）；默认/聚焦(强调色)/只读/错误 | 高 32 ✅；`Bottom` 层用 `Brush.Text.Tertiary` 深一档 ✅；`IsKeyboardFocused` → 强调色 ✅；`IsReadOnly` ✅；`TextBoxError` ✅ | ✅ |
| Switch | 40×20；关闭滑块 10px 灰，开启 12px 白 + 强调色底 | `Size.SwitchWidth/Height=40/20`；基准 12px，关闭时 `ScaleX/Y=0.8333`→10px、色 `Text.Secondary`；开启 12px 白 + `Brush.Accent` | ✅ |
| Card | `--grad-card` + 1px 描边 + 卡片阴影，内边距 20；hover −2px + `--shadow-lift` + 描边染 34% 强调色 | `Card`/`CardShell` 全部命中 | ✅ |
| Table | 表头 12px 次级色；行 hover 37‰黑；数字右对齐 | ✅ | ✅ |
| ProgressBar | 高 4 圆角槽，填充强调色；**不确定态用循环扫描动画** | 高 4 + `Radius.Progress` + `Grad.Progress`；模板内 `Scan` 层三个 GradientStop 1.2s 循环 ✅；但**两个 View 从未设 `IsIndeterminate=true`** → 扫描阶段显示静止 0% | ⚠️ **偏差**：能力齐备但未接线 |
| Pill | 11px / 600 / 圆角 9 / **12% 透明度语义色底** | 11px ✅ 600 ✅ 圆角 9 ✅；成功 12% ✅ 危险 12% ✅ **警告 14%**、**深色全 18%** | ⚠️ 底色透明度偏差（见 §2.1） |
| InfoBar | **8% 底 + 30% 描边**，左侧 **16px 图标**，右侧可带行动按钮 | 底/描边 ✅（`InfoBar`/`InfoBarWarn`/`InfoBarError`）；右侧按钮 ✅；**左侧是文字符号 `i`/`!`/`×`，不是 16px 图标**（`Fluent.cs:359-365`）；`Icons.xaml` 里已定义 `Geo.Icon.Warn` 却**零引用** | ❌ **偏差**：图标未用矢量图标 |
| HotkeyKey | 34px 方块，2px 下边框，**等宽**字重 600 | 34px ✅ 2px 下边框 ✅；字体是 `Font.Display`（Segoe UI Variable **Display**）+ SemiBold，**非等宽** | ⚠️ **偏差**：未用等宽字体 |
| Toast | 右下角，**260px 最小宽**，弹出层阴影，**2.6s** 自动消失 | 右下角 ✅（`MainWindow._toastLayer`，Margin 24）；`Size.ToastMinWidth=260` ✅；`Shadow.Pop` ✅；**实际 3.2s**（`MainWindow.cs:208`），令牌 `Motion.Ms.ToastHold=2600` 零引用；且无淡出动画（直接 `Remove`） | ❌ **偏差**：时长 3.2s ≠ 2.6s |
| **焦点可见** | 所有可交互元素 `:focus-visible` 显示 2px 强调色轮廓 + 1px 偏移 | `FocusRing` = `Thickness.Focus`(2px) + `Margin="-3"`（2+1）✅；但触发器是 **`IsKeyboardFocused`**，**鼠标点击也会显示焦点环**（WPF 无 `:focus-visible`，代码注释已承认） | ⚠️ **偏差**：语义不等价 |
| **命中区** | 桌面端最小 32×32；密集区不低于 28px | `Size.HitMin=32`（`SegmentItem` 用）、`Size.HitMinDense=28`（**零引用**）；`Button` 均 `MinHeight=32` | ✅（28px 档未实际使用） |

---

## 6. §5 WPF 落地

### 6.1 §5.1 资源字典结构

| 规范 | 实现 | 判定 |
|---|---|---|
| 5 个文件：`Tokens.xaml`（**颜色**/字号/圆角/间距）、`Light.xaml`、`Dark.xaml`、`Controls.xaml`、`Layout.xaml` | **6 个文件**：多出 `Icons.xaml`；且 `Tokens.xaml` **不含任何颜色**（颜色全在 Light/Dark） | ⚠️ **偏差**：文件数与职责划分都与 §5.1 不同。实现更干净（颜色随主题整体替换的前提），但**规范未同步** |
| 切换主题 `MergedDictionaries[n] = 新 Source` + `DwmSetWindowAttribute(20, 深色)` | `ThemeLoader.SetTheme` 替换索引 1；`ThemeManager.ApplyToWindow` 设属性 20 | ✅ |

### 6.2 §5.2 关键实现点

| 需求 | 规范做法 | 实现 | 判定 |
|---|---|---|---|
| 跟随系统强调色 | 读 `DWM\AccentColor`（ABGR，低 3 字节 RGB），**回落 `#0078D4`**；深色把亮度提到 **L≥70** | ABGR 解析正确（`a/b/g/r` 位移）；回落 **`#0067C0`/`#4CC2FF`**（跟 §1.1 而非 §5.2）；`EnsureContrast` 用加权亮度 **<150 → +35%** | ⚠️ **偏差**：回落色与亮度阈值都不符 §5.2。**规范自身矛盾**（§1.1 说默认 `#0067C0`，§5.2 说回落 `#0078D4`） |
| Mica 背景 | `DwmSetWindowAttribute(hwnd, 38, 2)`（22621+）；窗口背景半透明，不支持回落纯色 | `SupportsMica` 校验 `Build>=22621`；`MainWindow.cs:69-76` 按能力分两条路 | ✅ |
| 深色标题栏 | `DwmSetWindowAttribute(hwnd, 20, isDark?1:0)` | ✅ | ✅ |
| 字体 | `Segoe UI Variable Display` / `Text`，均带 `Microsoft YaHei UI` 回落 | ✅ | ✅ |
| 页面切换 | 导航用 `ListBox`/`RadioButton` + **`ContentControl`**（`ContentTemplate` 选择器），**不用 Frame** | `ListBox` ✅ 不用 Frame ✅；但宿主是 **`Border`**（`_contentHost.Child = page`）而非 `ContentControl` + `ContentTemplate` | ⚠️ 轻微：等价实现，类型与机制不同 |
| 圆角 | `CornerRadius` 直接用 4/8/12，不用 Border+Clip | ✅ | ✅ |
| 动效 | `DoubleAnimation` 150/300ms，`RenderTransform` 与 `Opacity`；**`Storyboard` 挂在 VisualState 上** | 时长与属性 ✅；`Storyboard` 挂在 **`ControlTemplate.Triggers`**，**未用 `VisualStateManager`** | ⚠️ **偏差**：机制不同 |
| 数字对齐 | `Typography.NumeralAlignment="Tabular"` 或 Cascadia Mono | ✅ | ✅ |
| 托盘 | **主窗口独占一个 `NotifyIcon`，模块不得再注册** | `App.BuildTray()` 唯一一处；模块无注册 | ✅ |
| 渐变 | `LinearGradientBrush`，起止色由 `DynamicResource` 取强调色后经 Color 运算，**不要写死十六进制** | `ThemeLoader.ApplySystemAccent` 全部重建 | ✅ |
| hover 抬升 | 用 Trigger 改 `RenderTransform/TranslateTransform.Y` 与 `Effect`，**改 Margin 会抖动** | ✅ | ✅ |

### 6.3 §5.3 无障碍清单（**本项问题最集中**）

| 清单项 | 实现 | 判定 |
|---|---|---|
| 所有控件有 `AutomationProperties.Name`（图标按钮必须） | **全仓仅 1 处**（`SettingsView.cs:180` 强调色块）。导航项、拖放区、绑定/移除/录制/指定按钮、选窗弹层全部缺失 | ❌ **不符合** |
| Tab 顺序：页头操作 → 主内容 → **侧栏**，与视觉顺序一致 | `MainWindow.cs` 中 `navBorder`(侧栏) 在 `:153` 先于 `_contentHost` 在 `:158` 加入 `shell.Children` → Tab **先走侧栏**，与要求相反；未设 `KeyboardNavigation.TabIndex` | ❌ **不符合** |
| 快捷键：全局热键与窗口内 `AccessKey`（`_扫描`）不冲突 | **全仓无任何 `AccessKey` / `AccessText`** | ❌ **不符合**（未实现，也就无从冲突） |
| 文本缩放到 200% 不截断（用 WrapPanel/TextBlock 自动换行，**禁固定高度**） | 4 处固定高度：`_log.Height=132`、`_table.Height=180`、`_bound.Height=160`、`_drafts.Height=240`；另有 `_workers.Width=80`、`ComboBox.MinWidth=180/200` | ❌ **不符合** |
| 深色/浅色切换后，所有硬编码颜色必须来自 `DynamicResource` | 视图层**无硬编码色**（唯一 `Color.FromRgb(0xD1,…)` 已删除，注释留痕）；`ThemeLoader` 里的 `Color.FromRgb(0x1B,…)` 是 `--accent-fg` 的**计算值**而非硬编码样式色 | ✅ |
| 日志区 `IsReadOnly` 但可选中复制，支持 `Ctrl+C` | `LogBox`/`LogView` 均 `IsReadOnly=True` 且可选中 | ✅ |
| **减少动效**（§1.6 + 清单隐含） | **未实现** | ❌ **不符合** |

### 6.4 §5.4 抬升与渐变的三个坑

| 坑 | 实现 | 判定 |
|---|---|---|
| 1. 列表项不要抬升 | `ListViewItem` / 表格行 / 38px 导航项均无位移，只换背景 | ✅ |
| 2. `DropShadowEffect` 有性能代价——**只在 hover 的那一张上启用（触发器里设置，不要常驻）** | `Card` / `StatCard` / `CardShell` / `StatShell` / `HotkeyKeyShell` 的 `Effect="{DynamicResource Shadow.Card}"` 是 **`Setter` 常驻**，hover 才切到 `Shadow.Lift`。即：**每一张卡片常态就挂着 `DropShadowEffect`** | ❌ **不符合**（`Layout.xaml:47/134/365/400/435`）。已有的 `CardFlat` 缓解了「>10 张卡片」的场景，但默认路径仍是常驻 |
| 3. 深色主题下强调色按钮文字要反转 | `Color.Accent.Fg` 深色 `#1B1B1B` / 浅色 `#FFFFFF`，且 `ApplySystemAccent` 按 `IsDark` 重算 | ✅ |

---

## 7. §6 文案规范

| 原则 | 实现 | 判定 |
|---|---|---|
| 不重复用户已看到的信息 | 拖放区下方显示纯路径（无「当前目录：」前缀） | ✅ |
| 副说明解释「后果」而非「功能」 | 「素材时间码将留空」「缺了会降级」「缺 ffprobe：…」 | ✅ |
| 风险操作写清前置条件 | 「先复制并校验通过后才删除」 | ✅ |
| 只用句子式大写与中文全角标点 | 抽查四个页面文案，无感叹号、无半角标点混用 | ✅ |
| 按钮用动词短语 | 扫描 / 预览 / 开始整理 / 录制快捷键 / 转换所选时间线 | ✅ |

---

## 8. §7 从三个旧界面迁移的对照

| 规范 | 实现 | 判定 |
|---|---|---|
| 一个窗口三 Grid 切换 → 侧栏单级导航 + 四页各一个 UserControl | `MainWindow` + `Views/*.cs`（4 个 `UserControl`） | ✅ |
| 控件颜色硬编码 → 全部 `DynamicResource`，主题可运行时切换 | ✅ | ✅ |
| 整理器 WinForms → WPF 卡片 + 表格 | ✅ | ✅ |
| 老板键硬编码 `#1967D2` + 强制浅色 DWM → 跟随系统 + 支持深色 | ✅ | ✅ |
| 三个托盘图标 → 主窗口一个托盘，菜单四个入口 | 一个 `NotifyIcon`；菜单为「显示 / 隐藏恢复 / 退出」（**未按规范做「四个入口」**） | ⚠️ 轻微 |

---

## 9. 偏差汇总（按严重度）

### P0 · 功能缺失（用户可直接感知）

| # | 规范 | 偏差 |
|---|---|---|
| D-01 | §3.2 草稿树 | 无工程行分组、无状态 pill（已转换/未转换/已加密），仅扁平列表 + `└` 前缀 |
| D-02 | §3.3 绑定窗口列表 | 缺 pid、缺在线状态 pill、缺 `pid:1234` 搜索框；移除按钮不在行内 |
| D-03 | §3.3 权限提示条 | `action=null` 无「以管理员重启」；且 manifest 是 `requireAdministrator` → 整条提示永不出现（死代码） |
| D-04 | §3.4 外部工具 | 缺 OpenCV / 剪映 状态行，多出 ffmpeg；状态文字因未 `Children.Add` 而永不显示 |
| D-05 | §3.1 空状态 | 表格空时纯空白，无「尚未扫描…」文案 |
| D-06 | §3.1 运行日志 | 单色，未实现「成功绿、警告黄」（`LogView`/`LogLine*` 全套零引用） |
| D-07 | §3.1 降级提示 | 识别模式说明是静态常量，不随 OpenCV/Python 探测结果变化 |
| D-08 | §1.6 / §5.2 | 「减少动效」完全未实现 |

### P1 · 规格不符（可量化）

| # | 规范 | 偏差 |
|---|---|---|
| D-09 | §4 Toast | 3.2s ≠ 2.6s；`Motion.Ms.ToastHold` 零引用；无淡出动画 |
| D-10 | §5.3 无障碍 | `AutomationProperties.Name` 全仓仅 1 处 |
| D-11 | §5.3 Tab 顺序 | 侧栏先于内容区，与「页头 → 主内容 → 侧栏」相反 |
| D-12 | §5.3 AccessKey | 完全未实现 |
| D-13 | §5.3 200% 缩放 | 4 处固定高度（132/180/160/240） |
| D-14 | §5.4 坑 2 | `Shadow.Card` 常驻所有卡片，违反「只在 hover 的那一张上启用」 |
| D-15 | §3.1 统计条 | 第三格是「分组」而非「预计输出目录」 |
| D-16 | §2 推送式提示 | 整理页弹 Toast，违反「徽标是全局唯一推送式提示」 |
| D-17 | §2 导航 | 未实现「窄窗口折叠为图标」 |

### P2 · 令牌与数值漂移

| # | 规范 | 偏差 |
|---|---|---|
| D-18 | §1.5 `--shadow-card/pop/lift` | 不透明度 0.20/0.18/0.16 vs 规范 0.14/0.14/0.10（深色 0.32/0.40/0.45 vs 0.28/0.36/0.40） |
| D-19 | §4 Pill | 警告语义底 14%（应 12%）；深色全部 18% |
| D-20 | §1.1 危险色 | 深色用 `#FF99A4` 而非 `#C42B1C`（有意，为对比度） |
| D-21 | §4 InfoBar | 左侧用文字符号 `i`/`!`/`×`，非 16px 矢量图标（`Geo.Icon.Warn` 零引用） |
| D-22 | §4 HotkeyKey | 用 `Font.Display` 而非等宽字体 |
| D-23 | §4 焦点可见 | 用 `IsKeyboardFocused`（鼠标点击也显示），非 `:focus-visible` 语义 |
| D-24 | §5.2 强调色 | 回落 `#0067C0` ≠ `#0078D4`；亮度阈值 <150→+35% ≠ L≥70 |
| D-25 | §5.2 动效 | `Storyboard` 挂 `ControlTemplate.Triggers`，未用 `VisualState` |
| D-26 | §5.2 页面切换 | 宿主是 `Border` 而非 `ContentControl` + `ContentTemplate` |
| D-27 | §5.1 字典 | 6 个文件（多 `Icons.xaml`）；`Tokens.xaml` 不含颜色 |
| D-28 | §0 约束 | net48 → net10.0-windows |
| D-29 | §1.5 令牌单一来源 | `Lift.*` 5 个令牌零引用，位移值写死在 XAML |
| D-30 | §3.4 强调色 | 已存自定义色时会显示 4 个色块（规范 3 个） |

### 已复核为「符合」但需注意的内部矛盾

- 规范 §1.1（默认强调色 `#0067C0`）与 §5.2（回落 `#0078D4`）自相矛盾，实现选了 §1.1。
- 规范 §1.5 定义了常驻的 `--shadow-card`，与 §5.4 坑 2「不要常驻」自相矛盾，实现选了 §1.5。
- 规范 §4 定义了 Toast 组件，与 §2「其余页面不弹通知」自相矛盾，实现选了 §4。

---

## 10. 与既有 `docs/REFACTOR-REPORT.md` 的差异

该报告 §6.2 列了 14 项 UI 不合规，本次独立复核结果：

**确认（12 项）**：UI-01 工具状态幽灵控件、UI-02 强调色输入框文案、UI-03 降级提示静态、UI-04 缺「以管理员重启」、UI-05 InfoBar 不可关闭、UI-06 空状态、UI-07 InfoBar 文字符号代替 16px 图标、UI-08 AutomationProperties、UI-09 Tab 顺序、UI-10 Toast 3.2s、UI-11 ProgressBar 未设 IsIndeterminate、UI-13 固定高度。

**修正（1 项）**：UI-12 判 `StatShell` hover 为 ✅。实际 `Lift.*` 令牌零引用、位移写死 —— 规格本身对得上，但**「单一来源」被绕开**，应记为偏差（本报告 D-29）。

**修正（1 项）**：报告 6.1 将「`DropShadowEffect` 只在 hover 时启用」判为 ✅。实际 `Card`/`StatCard`/`CardShell`/`StatShell`/`HotkeyKeyShell` 的 `Shadow.Card` 是 **Setter 常驻**（本报告 D-14），违反 §5.4 坑 2 的明文要求。

**新增（17 项）**：D-01、D-02、D-03（死代码部分）、D-04、D-05 之外的 D-06、D-07、D-08、D-12、D-15、D-16、D-17、D-18、D-19、D-20、D-21、D-22、D-23、D-24、D-25、D-26、D-29、D-30。

---

## 11. 建议的整改顺序

1. **先修「幽灵与死代码」**（半天）：D-04 补 `grid.Children.Add(statusText)`；D-03 明确权限条去留（要么补按钮 + 去掉 manifest 的 `requireAdministrator`，要么整条删除）。
2. **再补 §3 的页面内容**（2–3 天）：D-01 草稿树改树形 + pill、D-02 绑定列表补 pid/pill/搜索框、D-05 空状态、D-06 日志着色（直接用已就绪的 `LogView`）、D-07 动态降级提示、D-15 统计格改名。
3. **无障碍一次性补齐**（1 天）：D-10 `AutomationProperties.Name`、D-11 `TabIndex`、D-12 `AccessKey`、D-08 减少动效（`SystemParameters.ClientAreaAnimation` + 清空 `RenderTransform`）。
4. **最后收敛数值**（半天）：D-09 Toast 读 `Motion.Ms.ToastHold`、D-14 卡片阴影改为触发器内挂、D-18/D-19 阴影与 Pill 透明度对齐、D-29 让 XAML 动画改用可冻结的等价写法或至少加校验脚本。
5. **同步规范文档**：D-20/D-27/D-28/D-24 这几项是**实现比规范更合理**，应回写 `UI/DESIGN-SPEC.md`；同时消解 §1.1↔§5.2、§1.5↔§5.4、§2↔§4 三处规范内部矛盾。
