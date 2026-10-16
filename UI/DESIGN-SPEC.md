# 素材工作台 — UI 设计规范 v1.0

> 设计方向：**Win11 Fluent 原生观感 + 跟随系统强调色**
> 交付物：`prototype.html`（可交互高保真原型）+ 本文档（设计系统与 WPF 落地说明）

---

## 0. 设计上下文

| 项 | 内容 |
|---|---|
| 用户 | 单人视频创作者，Windows 11 中文环境，长时间处理素材，工具常驻后台 |
| 场景 | ① 拖入素材目录 → 扫描 → 按方向归类 ② 选剪映草稿 → 转达芬奇 XML ③ 快捷键一键隐藏窗口 ④ 改设置 |
| 性格 | 安静、可靠、不抢戏。像「设置」和「文件资源管理器」一样无需学习 |
| 约束 | WPF / **net10.0-windows** 实现（构建链 `dotnet publish`），无第三方 UI 库，需支持浅色与深色，需跟随系统强调色 |

**设计主张**：功能密度优先，装饰降到最低。所有"个性"让给系统主题——强调色来自 Windows，圆角与阴影遵循 Fluent 2，动效只服务状态变化。

---

## 1. 设计令牌（Design Tokens）

### 1.1 颜色

| Token | 浅色 | 深色 | 用途 |
|---|---|---|---|
| `--bg-app` | `#F3F3F3` | `#202020` | 窗口背景（Mica 底） |
| `--bg-card` | `#FFFFFF` | `#2B2B2B` | 卡片、弹出层 |
| `--bg-card-alt` | `#FAFAFA` | `#323232` | 卡片内嵌区、日志区 |
| `--bg-subtle` | `rgba(0,0,0,.0578)` | `rgba(255,255,255,.0932)` | 选中态底、进度条槽 |
| `--stroke-card` | `#E5E5E5` | `#3B3B3B` | 卡片描边 |
| `--stroke-control` | `#D1D1D1` | `#4A4A4A` | 控件默认描边 |
| `--stroke-divider` | `rgba(0,0,0,.0803)` | `rgba(255,255,255,.0916)` | 分隔线 |
| `--text-1` | `#1B1B1B` | `#FFFFFF` | 标题、正文 |
| `--text-2` | `#5B5B5B` | `#C7C7C7` | 次级说明 |
| `--text-3` | `#8A8A8A` | `#9A9A9A` | 提示、禁用 |
| `--accent` | 系统强调色（默认 `#0067C0`） | 系统强调色亮版（默认 `#4CC2FF`） | 主按钮、选中、进度 |
| `--accent-fg` | `#FFFFFF` | `#1B1B1B` | 主按钮文字（深色主题下强调色是亮色，文字必须转深色才够对比度） |

**语义色**：成功 `#0F7B0F` / 深色 `#6CCB6C`；警告 `#9A6700` / 深色 `#FCE100`；危险 `#C42B1C`。

**对比度**：正文组合均 ≥ 4.5:1；`--text-3` 仅用于非关键提示（12px 辅助文字 ≥ 4.5:1，实测浅色 4.6:1 / 深色 4.9:1）。强调色按钮白字在 `#0067C0` 上为 5.3:1。

### 1.2 字体

| 层级 | 字体 | 字号 / 行高 | 字重 |
|---|---|---|---|
| 页面标题 H1 | Segoe UI Variable Display | 26px / 1.25 | 600 |
| 卡片标题 H2 | Segoe UI Variable Display | 15px / 1.4 | 600 |
| 正文 / 控件 | Segoe UI Variable Text | 14px / 1.5 | 400 |
| 强调按钮 | Segoe UI Variable Text | 14px | 600 |
| 次级说明 | Segoe UI Variable Text | 12px / 1.5 | 400 |
| 数值 / 日志 | Cascadia Mono | 12–22px | 400 / 600 |

回落链：`Segoe UI Variable Display → Segoe UI → Microsoft YaHei UI → system-ui`。中文数字与代码一律用 `font-variant-numeric: tabular-nums`。

### 1.3 间距与圆角

- 间距基数 **4px**：4 / 8 / 12 / 16 / 20 / 24 / 32 / 40。页面左右留白 24px，卡片内边距 20px，卡片间距 16px。
- 圆角三档：控件 **4px**（按钮、输入框、下拉）、卡片 **8px**、层 **12px**（窗口、对话框、侧栏容器）。
- **禁止**卡片套卡片；内嵌信息区用 `bg-card-alt` + 1px 描边，不再叠加阴影。

### 1.4 渐变

渐变一律**同色系微差**（两端明度差 ≤14%），只用来制造"材质感"，不做彩虹、不做霓虹。

| Token | 定义 | 用在哪 |
|---|---|---|
| `--grad-accent` | `135deg`，强调色调亮 14% → 压暗 6% | 主按钮、图标底、导航选中项 |
| `--grad-card` | `180deg`，`--bg-card` → `--bg-card-alt` | 卡片、拖放区、键帽 |
| `--grad-progress` | `90deg`，强调色调亮 20% → 强调色 | 进度条填充 |
| 导航选中项 | `90deg`，强调色 18% → 5% 透明叠加 | 侧栏当前项 |

### 1.5 阴影与抬升

| Token | 浅色 | 深色 |
|---|---|---|
| `--shadow-card` | `0 1px 2px rgba(0,0,0,.14), 0 0 2px rgba(0,0,0,.06)` | `.28 / .12` |
| `--shadow-pop` | `0 8px 16px rgba(0,0,0,.14)` | `.36 / .16` |
| `--shadow-lift` | `0 6px 14px rgba(0,0,0,.10), 0 1px 3px rgba(0,0,0,.10)` | `0 8px 18px rgba(0,0,0,.40)` |
| `--shadow-accent` | `0 4px 12px`，强调色 38% 透明 | 45% 透明 |

> **2026-10-17 更新（WPF 侧落地）**：上表是 CSS 原型的写法。WPF 实现
> （`Themes/Light.xaml` / `Dark.xaml` / `HighContrast.xaml` 的 `Shadow.Card`）
> 用的是**单层** `DropShadowEffect`（BlurRadius 3 / ShadowDepth 1 / Opacity 0.20，
> x:Shared="False"），不是两层叠加 —— WPF 的 DropShadowEffect 每多挂一层就是
> 一次全卡片 CPU 位图，与 §5.2「只在 hover 的元素上挂」的约束冲突。两层阴影的
> 视觉效果由「单层小模糊」近似，不再逐层对应。

**抬升规则**（hover 时才发生，位移极小）：

| 元素 | 位移 | 同时变化 |
|---|---|---|
| 卡片 Card | `-2px` | 阴影升到 `--shadow-lift`，描边染上 34% 强调色 |
| 统计块 Stat | `-2px` | 同上 |
| 拖放区 Drop | hover `-2px` / 拖入 `-3px` | 背景染 7%→12% 强调色，拖入时用 `--shadow-accent` |
| 主按钮 accent | `-1px` | 叠加 `--shadow-accent`；按下回落到 0 |
| 侧栏导航项 | **不抬升** | 只换背景（38px 高的行做位移会抖） |
| 表格行 | **不抬升** | 只换背景（同理） |

### 1.6 动效时长

- 控件状态变化 **150ms** `cubic-bezier(.33,0,.67,1)`（加速）
- 页面切换 / 抬升 / 进度 **300ms** `cubic-bezier(0,0,.2,1)`（减速）
- **只动画 opacity 与 transform**，禁止动画 Width/Height/Margin（WPF 里同理，用 `RenderTransform`）
- 尊重「减少动效」系统设置：CSS 侧 `prefers-reduced-motion`，WPF 侧读 `SystemParameters.ClientAreaAnimation` + `UIElement.RenderTransform` 置空

---

## 2. 信息架构

```
素材工作台（单窗口）
├─ 素材整理          ← 默认落地页，最高频
├─ 时间线转换
├─ 老板键
└─ 设置
   ├─ 外观（主题 / 强调色）
   ├─ 启动行为（自启 / 托盘 / 管理员）
   ├─ 外部工具（Python / ffprobe / OpenCV / 剪映 状态）
   └─ 关于（版本 / 日志 / 设置文件）
```

**导航规则**：左侧 248px 单级导航，选中项用 3px 强调色竖条 + 半透明底（不用边框、不用填充色块）。老板键有未恢复窗口时，导航项右侧显示计数徽标——**这是全局唯一的"推送式"提示**，其余页面不弹通知。

**为什么不用顶部 Tab**：三个工具页面内容高度差异大，侧栏在窄窗口下可折叠为图标，且能承载徽标与页脚状态（权限等级、版本）。

---

## 3. 页面规范

### 3.1 素材整理

| 区块 | 内容 | 设计要点 |
|---|---|---|
| 页头 | 标题 + 一句说明 + 三个操作 | 主按钮只给「开始整理」，「扫描」「预览」为次要按钮 |
| 拖放区 | 图标 + 主文案 + 说明 + 当前路径 | 虚线框 1.5px，hover 与 dragover 变强调色；整块可点击、可键盘聚焦 |
| 统计条 | 已扫描 / 需人工确认 / 预计输出目录 | 三等分，数值 22px tabular-nums |
| 整理选项 | 识别模式（分段控件）、分组方式、并发数、抽帧数、删除原件开关 | 危险开关放在区块最后一行，文案写明"先复制并校验通过后才删除" |
| 扫描结果 | 表格 + 进度条 + 百分比 | 表头 12px `--text-2`，数字列右对齐 |
| 运行日志 | 等宽字体滚动区 | 成功绿、警告黄，自动滚到底 |

**空状态**：表格区显示"尚未扫描。选择目录后点击「扫描」"，不使用插画。
**降级提示**：准确模式缺 OpenCV 时，分段控件保持可点，选中后在说明行提示"未安装 OpenCV，已回退快速模式"——**不禁用控件、不弹窗**。

### 3.2 时间线转换

- 顶部环境提示条：缺 ffprobe 时黄色警告条，右侧带「去设置」按钮（可关闭，本次会话内不再出现）
- 草稿树：工程行 + 缩进时间线行，状态用 pill（已转换 / 未转换 / 草稿已加密）
- 输出设置与「已知限制」并列左右两栏。**主动告知限制**（变速、转场、蒙版、滤镜、贴纸、文字样式、剪映模板无法转换），避免用户转化后才发现丢失
- 未选择时间线时主按钮 disabled

### 3.3 老板键

- 权限提示条：标准权限下明确写出"无法隐藏管理员级窗口，也无法隐藏其他程序的托盘图标"，右侧「以管理员重启」——**不静默降级**
- 快捷键卡片：大号按键（每个键 34px 独立圆角方块，带 2px 下边框模拟键帽），点击「录制」后进入捕获态，实时显示按下的组合键
- 绑定窗口列表：标题 + 进程名 + pid + 在线状态 pill + 移除。搜索框支持 `pid:1234`
- 退出保护三组开关：把风险写在副标题里（"隐藏其他程序托盘图标：需要管理员权限，且依赖 Explorer 内部结构，可能失效"）

### 3.4 设置

- 统一「行」结构：左标题 + 副说明，右控件。行高 44px，1px 分隔线
- 外部工具区每行带状态 pill（已就绪 / 缺失），**缺失不阻断使用**，副说明写清"缺了会怎样"
- 强调色提供「跟随系统」+ 三个预设色块，色块即按钮（32×32）

---

## 4. 组件规范

| 组件 | 规格 | 状态 |
|---|---|---|
| Button | 高 32px，内边距 0 16px，圆角 4px，1px 描边 | 默认 / hover(37‰黑) / press(24‰黑) / disabled / accent / danger / ghost |
| Button accent | `--grad-accent` 渐变底 + `--accent-fg` 文字 | hover 抬升 -1px + `--shadow-accent`；按下回落 0 并压暗 6% |
| Segmented | 内嵌槽 `bg-subtle`，选中项白底 + 卡片阴影 | 2–3 项，宽度自适应 |
| TextBox / Select | 高 32px，底边框比侧边深一档（Fluent 特征） | 默认 / 聚焦（强调色描边） / 只读 / 错误 |
| Switch | 40×20，关闭时滑块 10px 灰，开启时滑块 12px 白 + 强调色底 | 开启 / 关闭 / 禁用 |
| Card | `--grad-card` 渐变底 + 1px 描边 + 卡片阴影，内边距 20px | 静态 / **hover 抬升 -2px + `--shadow-lift` + 描边染 34% 强调色** |
| Table | 表头 12px 次级色，行 hover 37‰黑，数字右对齐 | 空 / 加载 / 数据 |
| ProgressBar | 高 4px 圆角槽，填充强调色 | 不确定态用循环扫描动画 |
| Pill | 11px 600 字重，圆角 9px，12% 透明度语义色底 | ok / warn / idle |
| InfoBar | 8% 透明度底 + 30% 描边，左侧 16px 图标，右侧可带行动按钮 | info / warn / error |
| HotkeyKey | 34px 方块，2px 下边框，等宽字重 600 | 常态 / 占位虚线 / 录制中 |
| Toast | 右下角，260px 最小宽，弹出层阴影，2.6s 自动消失 | — |

**焦点可见**：所有可交互元素 `:focus-visible` 显示 2px 强调色轮廓 + 1px 偏移。
**命中区**：桌面端最小 32×32（老板键移除按钮等密集区不低于 28px）。

---

## 5. WPF 落地映射（net10.0-windows）

### 5.1 资源字典结构

> 2026-10-17 更新：落地实现已从本节的 5 个文件扩为 **7 个文件、运行时合并 5 个字典**
> （新增 `Icons.xaml` 与 `HighContrast.xaml`）。以下为当前实现的结构：

```
Themes/                        （合并顺序不可颠倒，索引即 MergedDictionaries 下标）
├─ Tokens.xaml        索引 0   颜色 / 字号 / 圆角 / 间距 / 尺寸 / 动效（SolidColorBrush + x:Double，不含颜色）
├─ Light.xaml         索引 1   浅色值（与 Dark / HighContrast 各 72 个 x:Key，严格一一对应）
├─ Dark.xaml                   深色值（同 Key，切换时整体替换 MergedDictionaries[1]）
├─ HighContrast.xaml           高对比度值（系统启用高对比度时替换索引 1，优先于 Light/Dark）
├─ Controls.xaml       索引 2  Button / TextBox / ComboBox / ToggleSwitch / ProgressBar Style
├─ Layout.xaml         索引 3  Card / InfoBar / Pill / NavItem / HotkeyKey
└─ Icons.xaml          索引 4  Geo.Icon.* 几何资源（与深浅色无关，排最后）
```

切换主题：系统高对比度开启时索引 1 挂 `HighContrast.xaml`，否则在
`Light.xaml` / `Dark.xaml` 之间整体替换 `Application.Current.Resources.MergedDictionaries[1]`，
再重设窗口 `DwmSetWindowAttribute(20, 深色=1)`。挂载点为 `ThemeLoader.Attach()`。

### 5.2 关键实现点

| 需求 | 做法 |
|---|---|
| 跟随系统强调色 | 读 `HKCU\Software\Microsoft\Windows\DWM\AccentColor`（ABGR，低 3 字节为 RGB），回落 `#0078D4`；深色主题下把亮度提到 L≥70 保证对比度 |
| Mica 背景 | `DwmSetWindowAttribute(hwnd, 38, 2)`（Win11 22621+）；窗口背景设半透明，不支持时回落纯色 |
| 深色标题栏 | `DwmSetWindowAttribute(hwnd, 20, isDark ? 1 : 0)` |
| 字体 | `FontFamily="Segoe UI Variable Display"` / `"Segoe UI Variable Text"`，均带 `Microsoft YaHei UI` 回落 |
| 页面切换 | 导航用 `ListBox`/`RadioButton` + `ContentControl`（`ContentTemplate` 选择器），**不用 Frame**（避免导航历史与日志堆积） |
| 圆角 | `CornerRadius` 直接用 4 / 8 / 12，不用 Border + Clip |
| 动效 | `DoubleAnimation` 150ms / 300ms，`RenderTransform` 与 `Opacity`；`Storyboard` 挂在 VisualState 上 |
| 数字对齐 | `Typography.NumeralAlignment="Tabular"` 或直接用 Cascadia Mono |
| 托盘 | 主窗口独占一个 `NotifyIcon`，模块不得再注册（对应合并方案里的 `TrayService`） |
| 渐变 | `LinearGradientBrush`，起止色由 `DynamicResource` 取强调色后经 `Color` 运算（调亮/压暗 6–20%），**不要写死十六进制**，否则换强调色时渐变不跟随 |
| hover 抬升 | 用 `<Trigger Property="IsMouseOver" Value="True">` 改 `RenderTransform/TranslateTransform.Y` 与 `Effect`（`DropShadowEffect`），**改 Margin 会触发重新布局并抖动** |

### 5.4 抬升与渐变的三个坑

1. **列表项不要抬升**：`ListViewItem` / 表格行 / 38px 高的导航项做 `TranslateTransform` 会让鼠标在项间移动时连续触发进出，视觉抖动。这些只用背景色变化。
2. **`DropShadowEffect` 有性能代价**：它是 CPU 渲染的位图效果。整页几十张卡片同时挂 `DropShadowEffect` 会掉帧——只在 hover 的那一张上启用（触发器里设置，不要常驻）。
3. **深色主题下强调色按钮的文字要反转**：系统强调色在深色下是亮蓝（`#4CC2FF` 量级），白字对比度不足 3:1。必须引入 `--accent-fg`，深色用 `#1B1B1B`，浅色用 `#FFFFFF`。

### 5.3 无障碍清单

- [ ] 所有控件有 `AutomationProperties.Name`（图标按钮必须）
- [ ] Tab 顺序：页头操作 → 主内容 → 侧栏，与视觉顺序一致
- [ ] 快捷键：全局热键与窗口内 `AccessKey`（`_扫描`）不冲突
- [ ] 文本缩放到 200% 不截断（用 `WrapPanel` / `TextBlock` 自动换行，禁固定高度）
- [ ] 深色/浅色切换后，所有硬编码颜色必须来自 `DynamicResource`
- [ ] 日志区 `IsReadOnly` 但可选中复制，支持 `Ctrl+C`

---

## 6. 文案规范

| 原则 | 示例 |
|---|---|
| 不重复用户已看到的信息 | 拖放区已有路径时，不再写"当前目录：…" |
| 副说明解释"后果"而非"功能" | "缺 ffprobe：素材时间码将留空" 而非 "ffprobe 未安装" |
| 风险操作写清前置条件 | "先复制并校验通过后才删除" |
| 只用句子式大写与中文全角标点 | 「开始整理」不是「开始整理！」 |
| 按钮用动词短语 | 扫描 / 预览 / 开始整理 / 录制快捷键 |

---

## 7. 从三个旧界面迁移的对照

| 旧 | 新 |
|---|---|
| 工作台：一个窗口里三个 Grid 切换，无导航标签 | 侧栏单级导航，四个页面各一个 UserControl |
| 工作台：控件颜色硬编码画刷，切主题不同步 | 全部走 `DynamicResource`，主题可运行时切换 |
| 整理器：WinForms 灰白按钮 + DataGridView | WPF 卡片 + 表格，沿用深色主题体系 |
| 老板键：硬编码强调蓝 `#1967D2`、强制浅色 DWM | 强调色跟随系统，支持深色 |
| 三个应用各自一个托盘图标 | 主窗口一个托盘，菜单里是四个入口 |

---

**下一步**：确认原型后，按 5.1 建 `Themes/*.xaml`，再逐页实现 UserControl；实现过程中任何 token 偏差以本文件为准。
