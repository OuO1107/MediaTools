# Win11 Fluent 合规审计（2026-10-19）

> 范围：`src/MediaTools.App` 全部 UI 构造代码 + 22 个样式分片 + 令牌层 + 托盘/对话框出口。
> 基线：WinUI 3 / Windows 11 24H2 实际取值（非 CSS 版 Fluent 2 文档）。
> 结论：前几轮已把「令牌体系 / 焦点环 / 150-300ms 动效 / 减少动效门控」这套骨架做扎实，
> 但**材质层级、浮层与系统对话框、以及一批尺寸档位**仍停留在自绘 Fluent 的旧解。

---

## 一、P0 — 一眼就能看出不是 Win11

| # | 位置 | 现状 | 为什么不 Fluent | 修正方向 |
|---|---|---|---|---|
| A1 | `App.cs:446` | 托盘右键用 `System.Windows.Forms.ContextMenuStrip` | Win7 经典菜单：方角、灰底、无 Mica、行高 22 | 改 WPF `ContextMenu` + 新增 `MenuItem` 样式（圆角 8 / Flyout 面 / 行高 32） |
| A2 | `SorterView.cs:489`、`ResolveView.cs:249` | `System.Windows.Forms.FolderBrowserDialog` | Win7 旧式树形对话框（左侧树 + 底部按钮），与资源管理器完全不同 | 走 `IFileOpenDialog` + `FOS_PICKFOLDERS`（Vista/Win11 原生文件夹选择器） |
| A3 | `BossKeyView.cs:417-535` | 「选择要绑定的窗口」是裸 `new Window()` | 无 Mica、无深色标题栏同步、方角、无遮罩，Win7 观感 | 复用新建的 Fluent 对话框宿主（Mica + DWM 圆角/深色标题栏 + Smoke 遮罩） |
| A4 | `App.cs:73, 97` | `System.Windows.MessageBox.Show` | Win32 经典消息框，字体/圆角/按钮全不跟 Win11 | 改 Fluent 对话框（自绘 ContentDialog 形态） |
| A5 | `Themes/` 全目录 | **没有 `ToolTip` / `ContextMenu` / `MenuItem` / `Separator` 样式** | 这四类控件直接落回 WPF Aero2 默认：方角、5px 圆角为 0、灰底 | 新增 `Layout/Overlay.xaml` 统一定义（导航折叠后 ToolTip 立刻可见） |
| A6 | `MainWindow.cs:138-140` | 侧栏与内容区用**同一个** `Brush.Bg.ContentOverlay`（白 94%） | Mica 被 94% 白盖住 ≈ 看不见；窗口 → 侧栏 → 内容 → 卡片只剩卡片一层差 | 侧栏＝裸 Mica（透明），内容＝内容纸，恢复 WinUI NavigationView 的四级层次 |
| A7 | `Controls/ProgressBar.xaml:49-71` | 扫描段固定 `Width=96`、`X: -96 → 96` | 轨道实际宽 700-900px，高亮段只在**左侧 192px** 往返，右侧永远空白 | 改为基于轨道实际宽度的脉冲扫描（`ActualWidth` 绑定 / ScaleTransform 伸缩） |
| A8 | `Controls/Button.xaml:146-157` | accent 按钮 hover = `Shadow.Accent`（彩色光晕）+ 上移 1px | Win11 主按钮 hover 只**提亮一档填充**，无光晕、无位移 | 删 Effect 与抬升，hover 换 `Grad.Accent.Hover`（提亮档） |
| A9 | `Controls/ToggleSwitch.xaml:68-70,138-140` | 已开启（`IsChecked`）的开关悬停时 `BorderBrush` 被改成 `Stroke.Control.Bottom` 深灰 | on 态应无描边；悬停出现灰环 = 状态回退 | 加 `MultiTrigger(IsChecked + IsMouseOver)` 保持强调色 |

---

## 二、P1 — 尺寸/层级细节偏离 WinUI 取值

| # | 位置 | 现状 | Win11 基线 |
|---|---|---|---|
| B1 | `Layout/InfoBar.xaml:21-28` | 圆角 8、**四边** 1px 强调色描边、字号 13 | 圆角 4、左侧 4px 语义色竖条、正文 14 |
| B2 | `Layout/NavItem.xaml:36,50-56` + `Controls/ListBox.xaml:44` | 导航项高 32、圆角 6、选中为 18%→5% 渐变 | 高 36、圆角 4、选中 12% 实底 |
| B3 | `Controls/ListView.xaml:107` | 行高吃 `Size.RowHeight`(44) | 列表行 40；设置行另算 |
| B4 | `Layout/Toast.xaml:31-37,41` | `MinWidth 260/MaxWidth 420`、`Brush.Bg.Card` 实底、Padding 16,12 | 宽 364、Acrylic 面、Padding 16 |
| B5 | `Controls/ComboBox.xaml:229,264-266` | 弹层 `Padding=2`；item `Padding=12,8`（实际 ~35 高） | 弹层内边距 8；item 精确 32（`12,0`） |
| B6 | `Controls/Segmented.xaml:25-26` | `MinHeight=24` + `Padding=14,5` → 实际 28 | 命中区 ≥32 |
| B7 | `Controls/ScrollBar.xaml:48-59` | thumb 恒 4px，hover 只换色 | 常态 3px → hover 展开 6px（RenderTransform 缩放） |
| B8 | `Tokens.xaml:43,53` | `FontSize.H1=26 / LineHeight 32.5` | Win11 Title 28 / 36 |
| B9 | `Tokens.xaml:55-56` | Body 行高 21、Caption 行高 18 | 20 / 16 |
| B10 | `Tokens.xaml:134,139` | `Size.RowHeight=44`、`Size.KeyCap=34` | 行 40、键帽 32 |
| B11 | `Tokens.xaml:96,100` | `Padding.Toast=16,12`、`Padding.NavItem=12,6` | 16 / `12,0` |
| B12 | `Tokens.xaml:142-143` | 开关滑块 10→12 | 12→14 |
| B13 | `Controls/Icon.xaml:36` | `StrokeThickness=1.6` | 1.5（16px 图标） |
| B14 | `SettingsView.cs:312` | `status.FontSize = 11` 硬编码 | 走 `FontSize.Pill` 令牌 |
| B15 | `Core/Theme/FluentCard.cs:24,30`、`FluentRow.cs:38,44,80` | Margin/Padding 全字面值（16/4/12） | 与视图侧令牌化统一（`Space.CardGap` / `Space.4` / `Padding.Row`） |
| B16 | `Layout/HotkeyKey.xaml:25-31` | 渐变底 + 1,1,1,2 描边 + 常驻阴影 | 实底 + 1px 均匀描边 + 无阴影 |

---

## 三、P2 — 可选打磨

| # | 位置 | 问题 |
|---|---|---|
| C1 | `Controls/Button.xaml:217`、`ComboBox.xaml`、`ListBox.xaml` | `Cursor=Hand` —— Win11 按钮是箭头光标 |
| C2 | `Layout/Typography.xaml:28,44,94` | 设了 `LineHeight` 却没配 `LineStackingStrategy="BlockLineHeight"`，行高不生效 |
| C3 | `Layout/NavItem.xaml`、`InfoBarClose`、`ScrollViewerFadeBars` | 0 引用死样式（真正跑的是 `ListOptionItem` / 手拼按钮） |
| C4 | `Controls/ListView.xaml:53-54` | 表头也有 hover 高亮，Win11 表头不响应悬停 |
| C5 | `Controls/Segmented.xaml:108` | 选中改 `FontWeight` 会改变文字宽度，整段抖动 |
| C6 | `Layout/DropZone.xaml:48,90,156` | 卡片层用渐变 + 拖入位移发光，Win11 只换填充/描边 |
| C7 | `Controls/ComboBox.xaml:226` | `PopupAnimation="Slide"`，Win11 flyout 是淡入 + 8px 上滑 |
| C8 | `Tokens.xaml:206` | `Motion.Ease.Fast` 用 EaseInOut，Win11 fast 曲线是减速（EaseOut 更接近） |

---

## 四、判定：不改的部分（避免过度设计）

| 项 | 理由 |
|---|---|
| 自绘标题栏（`ExtendsContentIntoTitleBar`） | 原生标题栏本身就是「Win11 原生视觉」；自绘会牺牲拖动/Snap/Aero Snap，收益为负。`Size.TitleBarHeight` 保留待用。 |
| 卡片 1px 描边 + 轻阴影 | 与项目 `UI/DESIGN-SPEC.md` 已定稿的「统一表面 + 卡片靠描边分层」一致，且 WinUI Card 控件本身也带 1px 描边与轻阴影，不构成偏差。 |
| `Grad.Card` 等同色系微渐变 | DESIGN-SPEC §1.4 明确要求，明度差 ≤14%，不影响 Fluent 观感。 |
| `Grad.NavSelected` 渐变选中底 | 与 `Brush.Accent.Selection` 同语义，保留渐变版避免破坏已验收的导航观感。 |

---

## 四·补 闭环状态（2026-10-19 收口）

| 等级 | 条目 | 状态 |
|---|---|---|
| P0 | A1–A9 | **全部闭环**（A4 的 catch 兜底已在第二轮删除） |
| P1 | B1–B16 | **全部闭环**（B6 令牌值、B16 设计资产版、B12 令牌引用均在第二轮补齐；B7 滚动条展开已拆双模板） |
| P2 | C1 / C2 / C4 / C5 / C7 | 已顺手修掉 |
| P2 | C3 死样式 / C6 DropZone 抬升 / C8 缓动曲线 | **刻意保留**，理由见重构报告 §六 |

审查方式：独立审查代理逐条打开文件比对「报告声称 vs 实际代码」，抓出 5 处漏改 + 6 处注释腐烂，
已全部修复（明细见重构报告「第二轮收口」）。

---

## 五、模块划分（文件边界零重叠）

| 模块 | 独占文件 | 目标 |
|---|---|---|
| M1 令牌/材质 | `Themes/Tokens.xaml`、`Light/Dark/HighContrast.xaml` | 尺寸档位校正 + `Brush.Accent.Selection` 等新键三份齐一 |
| M2 控件层 | `Themes/Controls/*.xaml` | ProgressBar 扫描、accent 按钮提亮、ToggleSwitch 状态、ComboBox/Segmented/ScrollBar/ListView 尺寸 |
| M3 浮层与布局 | `Themes/Layout/*.xaml` + 新建 `Layout/Overlay.xaml` | ToolTip/ContextMenu/MenuItem 样式、InfoBar 竖条、Toast 364、导航 36/4 |
| M4 壳与对话框 | `MainWindow.cs`、新建 `Dialogs/FluentDialog.cs` | Mica 四级层次、Fluent 模态对话框宿主 |
| M5 页面与选择器 | `Views/*.cs`、新建 `Dialogs/FolderPicker.cs` | Vista 文件夹选择器、选窗弹窗改造、硬编码尺寸令牌化 |
| M6 托盘与应用层 | `App.cs` | WPF 托盘菜单、消息框换 Fluent 对话框 |
