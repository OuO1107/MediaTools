# Win11 Fluent 全面重构报告（2026-10-19）

> 前置：`docs/FLUENT-AUDIT-2026-10-19.md`（先审计、后改造；P0/P1/P2 编号在下文沿用）
> 契约：`docs/FLUENT-REFACTOR-CONTRACT.md`（架构红线 A1–A11 全部保持）

---

## 一、执行方式

按「先审计 → 再按文件边界拆模块 → 并行处理 → 主线集成」执行。

| 模块 | 文件边界 | 实际执行 |
|---|---|---|
| M1 令牌/材质 | `Tokens.xaml` + 三份主题字典 | 主线 |
| M2 控件层 | `Themes/Controls/*.xaml` ×10 | 子代理派发被限流（429）后由主线执行 |
| M3 浮层与布局 | `Themes/Layout/*.xaml` + 新建 `Layout/Overlay.xaml` | `Overlay.xaml` 由子代理产出，其余主线 |
| M4 壳与对话框 | `MainWindow.cs` + 新建 `Dialogs/FluentDialog.cs` | 主线 |
| M5 页面与选择器 | `Views/*.cs` + 新建 `Dialogs/FolderPicker.cs` | 主线 |
| M6 托盘与应用层 | `App.cs` | 主线 |

> 说明：并行子代理在本次会话中被上游限流（连续 429），成功调度的 2 个（布局层审计、
> Overlay 样式）产出已并入；其余模块由主线按同一契约实现，文件边界与验收标准不变。

---

## 二、P0 修复（一眼不像 Win11 的部分）

| # | 位置 | 改法 |
|---|---|---|
| A1 | `App.cs` 托盘右键 | `WinForms.ContextMenuStrip` → **WPF `ContextMenu`**（`Placement=MousePoint`），样式来自 Overlay.xaml |
| A2 | `SorterView` / `ResolveView` 选目录 | `WinForms.FolderBrowserDialog` → **`IFileOpenDialog` + `FOS_PICKFOLDERS`**（`Dialogs/FolderPicker.cs`，Vista/Win11 通用文件对话框：面包屑、搜索、深色模式全部跟随系统） |
| A3 | `BossKeyView` 选窗弹窗 | 裸 `new Window()` → **`FluentDialog.ShowCustom`**（遮罩 + 圆角卡片 + 右下角按钮 + 回车/Esc + 双击确认） |
| A4 | `App.cs` 未处理异常提示 | `MessageBox` → **`FluentDialog.Notify(Error)`**，失败再兜底 MessageBox；单实例提示刻意保留 MessageBox（此时主题字典尚未挂载） |
| A5 | 浮层四件套 | 新建 **`Themes/Layout/Overlay.xaml`**：`ToolTip` / `ContextMenu` / `MenuItem` / `Separator` 隐式样式（亚克力面 + 圆角 + 32 行高 + 150ms hover），合并进 `Layout.xaml` |
| A6 | 材质层级 | 侧栏回到**裸 Mica**（`NavOverlay` 全透明），内容区保留 94%/90% 内容纸 → 恢复「Mica → 纸 → 卡片 → 浮层」四级 |
| A7 | `ProgressBar` 不确定态 | 固定 96px 短条只覆盖左 192px（真实 bug）→ **宽度无关**的 `ScaleTransform` 展开-淡出循环 |
| A8 | accent 按钮 hover | 删彩色光晕 + 上移 1px → 叠 `Dim6` 层 150ms 淡入（Win11 只压暗填充） |
| A9 | `ToggleSwitch` 已开启悬停 | 补 `MultiTrigger(IsChecked+IsMouseOver)` 保住强调色，不再出现深灰环 |

---

## 三、P1 尺寸/层级校正

| 项 | 旧 → 新 |
|---|---|
| `FontSize.H1` / `LineHeight.H1` | 26 / 32.5 → **28 / 36**（WinUI Title） |
| `LineHeight.Body` / `.Caption` | 21 / 18 → **20 / 16** |
| `Size.NavItemHeight` / `Padding.NavItem` | 32 / 12,6 → **36 / 12,0**（NavigationViewItem） |
| `Size.TableRowHeight`（新增） | 列表行 44 → **40**（设置行仍 44，两个键分开） |
| `Size.KeyCap` | 34 → **32** |
| `Size.SwitchKnobOff/On` | 10/12 → **12/14**（基准 14、off 缩放 0.857） |
| `Size.ToastWidth`（新增） | Toast 260–420 自适应 → **定宽 364** |
| `Size.SegmentedHeight`（新增） | 24+5×2=28 → **32** 命中区 |
| `Padding.ComboItem` / `Padding.ToolTip` / `Radius.InfoBar`（新增） | 下拉项 12,0；ToolTip 8,5；InfoBar 圆角 4 |
| InfoBar | 8 圆角 + 整圈描边 + 13px → **4 圆角 + 左侧 4px 语义色竖条 + 14px**，关闭按钮 28→32 |
| Toast | 实底白卡 + `Shadow.Pop` → **`Brush.Flyout.Bg` 亚克力面 + `Shadow.Flyout` + X/Y 双向入场** |
| ListView | 行直角 + 表头 hover → **行圆角 4 + 表头无悬停反馈** |
| ComboBox | 弹层内边距 2、item 实际 35 → **8 / 精确 32**，`PopupAnimation` Slide→Fade |
| TextBox 聚焦 | 改 `Height` 1→2（触发重排）→ **2px 层 Opacity 150ms 淡入** |
| ScrollBar | thumb 4px → **3px**（悬停展开受限于共用模板，见「未做」） |
| Segmented | 选中改字重（宽度抖动）→ **只改前景色** |
| 光标 | Button/ComboBox/ToggleSwitch 的 `Hand` → **`Arrow`** |
| `Icon.StrokeThickness` | 1.6 → **1.5** |
| Typography | 三个 `LineHeight` 补 `LineStackingStrategy=BlockLineHeight`（否则行高不生效）；`Text.CardTitle` Display/15 → **Text/14 SemiBold** |
| HotkeyKey | 渐变底 + 常驻阴影 → **实底 + 无阴影** |
| LogView | 圆角 8 + 卡片描边 → **圆角 4 + 控件描边** |
| C# 侧「两套真相」 | `FluentCard` / `FluentRow` 的 16/4/12 字面值 → `Space.CardGap` / `Space.4` / `Space.12` / `Space.16` / `Padding.Row`；`SettingsView` 的 `FontSize=11` → `FontSize.Pill` |

---

## 四、新增文件

| 文件 | 职责 |
|---|---|
| `Themes/Layout/Overlay.xaml` | ToolTip / ContextMenu / MenuItem / Separator 隐式样式 |
| `Dialogs/FluentDialog.cs` | ContentDialog 形态模态框：`Notify` / `Confirm` / `ShowCustom`（遮罩宿主 + 居中卡片 + 回车/Esc） |
| `Dialogs/FolderPicker.cs` | `IFileOpenDialog` + `FOS_PICKFOLDERS` 文件夹选择器（STA 校验 + COM 释放 + 异常兜底） |

---

## 五、验证

| 门禁 | 结果 |
|---|---|
| `dotnet build --no-incremental`（Release） | **0 错误 0 警告** |
| `tools/verify-theme-keys.ps1` | 通过：Light/Dark 各 **83** Key 逐项一致；Tokens 117 Key 无颜色 |
| `tools/verify-resource-refs.ps1` | 通过：29 个字典 285 键；108 动态 + 56 静态引用全部有定义 |
| `tools/ui-smoke-test` | **PASS**：Light/Dark/HC 各 93 个元素（共 279），新增 ToolTip/ContextMenu/MenuItem/Separator 覆盖 |
| `build.ps1`（编译→Key 校验→单文件发布） | 完成，`dist\素材工作台.exe` 735 KB（2026-10-19 11:36） |

### 冒烟台抓到并修掉的真问题

`Overlay.xaml` 的 MenuItem 最初用 `MultiTrigger` 的 `Condition` 写 `Binding` ——
WPF 的 `Condition` 只接受依赖属性，**不接受 Binding**，且错误发生在 `Style.Seal()`，
编译期无感。改为 `MultiDataTrigger`（`IsHighlighted` 用 `RelativeSource=Self` 绑回自身）
后通过。这条已写进冒烟台覆盖范围：浮层控件平时不出现，不主动实例化就永远测不到。

---

## 六、刻意不改（避免过度设计）

| 项 | 理由 |
|---|---|
| 自绘标题栏 | 原生标题栏就是 Win11 原生观感；自绘会牺牲 Snap/Aero Snap，收益为负 |
| 卡片 1px 描边 + 轻阴影、`Grad.Card` 微渐变 | 与项目 `UI/DESIGN-SPEC.md` 定稿一致，WinUI Card 本身也带描边与轻阴影 |
| DropZone 的 hover/drag 抬升 | 拖放区需要「可接收」的强反馈；这是本应用的交互隐喻，已注释标明非 Win11 控件基线 |
| `Grad.NavSelected` 渐变选中底 | 与 `Brush.Accent.Selection` 同语义，保留渐变避免破坏已验收的导航观感 |

---

## 六·补 第二轮收口（P0/P1 全绿）

独立审查代理逐条比对「报告 vs 代码」后，补掉 5 处「声称改了、实际没改全」：

| 项 | 问题 | 处理 |
|---|---|---|
| A4 | `DispatcherUnhandledException` 的 catch 里还留着一处 `MessageBox` | 删除，只留 `AppLog.Error`。全仓用户可见提示只剩单实例分支的 catch 兜底 |
| B6 | `Padding.SegmentedItem` 仍是 `14,5`（MinHeight 已 32，留下上下不对称） | 改 `14,7` |
| B16 | `HotkeyKey` 的 ContentControl 版仍是渐变底 + `Shadow.Card`；`Thickness.Key`(1,1,1,2) 未换 | 实底 + 1px 均匀描边 + 无阴影，两版同规格 |
| A2 | `FolderPicker` 注释写「不写死中文」，下一行就 `SetOkButtonLabel("选择此文件夹")` | 删除该调用，按钮文案交给系统语言包 |
| B12 | `Size.SwitchKnobOn` 0 引用（滑块宽高写死 14） | 滑块宽高改绑令牌 |
| — | 6 处注释腐烂（Controls.xaml 说还有 `To="-1"` 抬升、Icon 说 1.6、ListView 说 Bd 直角、NavItem 说 32/12,6、HotkeyKey 说 34px） | 全部按现状改写 |

---

## 六·补二 新增功能：侧栏三态折叠

需求：按钮/图标切换侧栏显示与隐藏；隐藏时只留一个可点击图标作为入口；过渡流畅、状态可辨；适配屏幕尺寸；不影响主内容布局。

**三态模型**（优先级：手动隐藏 > 自动紧凑 > 展开）

| 状态 | 列宽 | 触发 | 视觉 |
|---|---|---|---|
| 展开 | 248 | 默认；窗口 ≥1080 | 产品名 + 折叠按钮 + 完整导航 |
| 紧凑 | 64 | 窗口 <1080 自动 | 仅图标 + ToolTip，标题收起、折叠按钮居中 |
| 隐藏 | 48 | 用户点折叠按钮 | 一条 48px 轨道，只有一个「展开侧栏」图标 |

实现要点：
- 列宽只在 `ApplyNavMode()` 一处写（消除「两套宽度真相」）；`ApplyNavChrome` 改为调用它。
- 过渡只用 Opacity（契约 A8）：折叠 = 先淡出内容 150ms → 再收列宽 → 淡入轨道入口；展开反之。
  顺序反了会在 48px 里看到被压扁的标题一闪而过。
- 隐藏态**不留 0 宽**：0 宽时入口只能浮在内容区左上角，会压住页头标题；48px 与 WinUI
  NavigationView 的 Minimal 模式同量级。
- 状态可辨：折叠/展开按钮的 `ToolTip` 与 `AutomationProperties.Name` 随状态改写
  （「收起侧栏」↔「展开侧栏」），不写死一个。
- 无障碍：两个图标按钮都是 32×32 命中区 + Name + ToolTip；侧栏 TabIndex 仍是 100，
  键盘顺序保持「主内容 → 侧栏」。
- 新增 `Geo.Icon.Menu`（三横线）到 `Icons.xaml`，冒烟自动覆盖（图标数 13→14）。

---

## 六·补三 实测缺陷修复（2026-10-19 12:00，用户截图反馈）

### 现象
1. 浅色主题下**左侧导航整条是黑的**，文字几乎不可读；右侧内容正常。
2. 深色主题隐藏侧栏后，轨道上的入口图标几乎看不见。
3. 浅色主题的**标题栏也是黑的**（内容已经变浅，标题栏没跟上）。

### 根因（三条独立缺陷叠加）

| # | 根因 | 证据 |
|---|---|---|
| 1 | `SupportsMica` 只看系统版本号，没看「透明效果」开关。用户关掉透明效果后 DWM 不出背板，而窗口 `Background=Transparent`，侧栏又刚被我改成全透明 → 客户区黑底直接透出来 | 浅色内容区是 94% 白，把黑底盖住了；只有全透明的侧栏露馅 |
| 2 | 即使版本对，DWM 也可能拒绝背板（远程桌面 / 节能 / 驱动降级），但代码没有检查 `DwmSetWindowAttribute` 的 HRESULT，一律当成功 | 代码里 `SetWindowAttribute` 返回 void |
| 3 | 设置页切主题只换资源字典，**从没重放 DWM**：标题栏深浅 / Mica / 圆角停在旧值 | `ThemeLoader.SetTheme` 全文无 `ApplyToWindow` 调用 |

### 修复

- `ThemeManager.TransparencyEnabled`：读 `HKCU\...\Themes\Personalize\EnableTransparency`；`SupportsMica` 改为「版本 ≥ 22621 **且** 透明效果开启」。
- `DwmSetWindowAttribute` 改 `PreserveSig=true` 返回 HRESULT；`ApplyToWindow` 写入 `MicaApplied`，被拒时记 Warn 并带错误码。
- `MainWindow.ApplyShellBackdrop()`：按 `MicaApplied` 的真实结果决定「透明底 + ContentOverlay」或「实色底 + Bg.Card」，**侧栏与内容区始终同一支画刷**。
- `MainWindow.ReapplyWindowBackdrop()`：`OnSourceInitialized` 与 App 的 `ThemeChanged` 回调都调它 —— 切主题后标题栏立刻跟上。
- 统一表面（用户定稿第二次）：侧栏不再单独铺色，与内容区同刷 `ContentOverlay`（Mica 可用）/ `Bg.Card`（不可用）。`Brush.Bg.NavOverlay` 转为预留键（A7 不删）。
- 隐藏态入口加强：图标 16→18px、描边由 `Text.Secondary` 改 `Text.Primary`，深色纸上也一眼可见。

### 教训
「设置成功」不等于「生效」。凡是 DWM / 系统开关类 API，都要拿返回值或系统状态做二次确认，
否则失败是静默的，而失败的表现（黑底）离原因（一个注册表开关）非常远。

---

## 六·补四 沉浸式标题栏 + 折叠态改图标栏（2026-10-19 12:05，用户截图反馈）

### 反馈
1. 「隐藏掉之后要显示小图标，我好切换」—— 上一版隐藏成 48px 单图标轨道，切页要先展开，反而更麻烦。
2. 「顶栏好丑，能不能做成沉浸式的，像 Win11 自带的软件」—— 当时是「系统标题栏 + 侧栏里再放一行产品名和汉堡」，两层顶栏叠着。

### 改动

| 项 | 旧 | 新 |
|---|---|---|
| 标题栏 | 系统标题栏 + 侧栏内标题行 | **`WindowChrome` 沉浸式**：客户区吃进 48px，自绘「汉堡 + 产品名」，右侧系统 caption 按钮（`UseAeroCaptionButtons`） |
| 折叠态 | 展开 248 / 紧凑 64 / 隐藏 48（单图标） | **两态**：248 / 64，64 态**保留全部页面图标**（只藏文字标签），随时一键切页 |
| 表面 | 侧栏与内容区各自铺色 | 底色只铺在 `_shellRoot`：标题栏 + 侧栏 + 内容区**同一块连续表面** |
| 手动态 | 无 | 顶栏汉堡标记 `_navManual`，窗口宽度不再覆盖它（跨过 1080 断点才交还自动） |

### 为什么用 WindowChrome 而不是自绘三颗按钮
`UseAeroCaptionButtons=true` 让 DWM 画最小化/最大化/关闭：尺寸、hover、按下态、
高 DPI 缩放、焦点矩形全部跟系统一致，且拖动 / 双击最大化 / Aero Snap 都是原生的。
自绘三颗按钮要自己处理这五件事，收益只是「按钮位置能自定义」。

### 实现要点
- `CaptionHeight=48`（`Size.TitleBarHeight`）、`ResizeBorderThickness=6`、`GlassFrameThickness=0`、
  `CornerRadius=0`（圆角仍由 `DWMWA_WINDOW_CORNER_PREFERENCE` 负责）。
- 标题栏右侧留 140px 给系统按钮（3×46），否则后续往右放内容会钻到按钮下面。
- 汉堡按钮必须 `WindowChrome.IsHitTestVisibleInChrome=true`，否则点击会被当成拖动窗口。
- 侧栏顶部内边距 24 → 8：标题栏已经占了 48，再留 24 会空一大截。

### 验证
真实启动一次（`dotnet 素材工作台.dll`，绕过 UAC 清单），日志出现「启动完成」，
除沙箱拦截 `schtasks`（环境限制）外无 ERROR/WARN —— 说明 WindowChrome 构造、
标题栏视觉树、主题挂载全部正常。

---

## 六·补五 标题栏按钮 / 横向滚动条 / footer 贴底（2026-10-19 12:08，用户截图反馈）

用户截图暴露三处，全部是上一轮改造的直接副作用：

| # | 现象 | 根因 | 修复 |
|---|---|---|---|
| 1 | 右上角**没有**最小化/最大化/关闭按钮 | `WindowChrome` 只把系统按钮画在「玻璃框」区域；沉浸式标题栏必须把 `GlassFrameThickness` 设 0（否则顶部留一条系统边框），玻璃框没了按钮也不画 | `UseAeroCaptionButtons=false`，自绘三颗：`CaptionButton` / `CaptionCloseButton`（46×32、hover 叠 SubtleFill、关闭 hover 铺危险色 + 白色叉号）。最大化后字形自动切「还原」 |
| 2 | 收起侧栏后，导航下方多出一条**横线** | 收起只把标签 `Opacity` 降到 0，**它们仍占布局宽度** → `ListBox` 的 Auto 横向滚动条冒出来；两个导航列表各一条，正是截图里的两道横 | 两个 `ListBox` 都 `ScrollViewer.HorizontalScrollBarVisibility=Disabled`（导航永远不该横向滚动） |
| 3 | 「版本 1.0.0 · 管理员权限」悬在半空，没贴底 | `DockPanel.LastChildFill` 默认 true：**最后一个子元素忽略 Dock、填满剩余空间**，footer 正好是最后一个 | `_navHost.LastChildFill = false`，`Dock.Bottom` 才生效 |

### 自绘 caption 按钮的取舍
Win11 的三颗按钮是 46×32、直角、hover 叠 3.4% 黑（深色 5.9% 白）、关闭 hover 铺 `#C42B1C` 白叉。
自绘后这些都能精确对上；代价是窗口最大化/还原的字形要自己切（`StateChanged` → `UpdateMaximizeGlyph`）。
字形用 10×10 的 1px 描边几何 + `Stretch=None`，避免缩放把 1px 线压成发虚的 0.8px。

### 验证
- 编译 0 错误 0 警告
- 冒烟新增 `CaptionButton` / `CaptionCloseButton` 覆盖：**3×97 = 291 PASS**
- 真实启动一次，日志「启动完成」，无 ERROR/WARN

---

## 六·补六 焦点环被裁切（2026-10-19 12:10，用户截图反馈）

**现象**：侧栏选中项外面那个蓝框左右两条竖边不见了，只剩上下两段。

**根因**：焦点环用 `Margin="-3"` 画在导航项**外侧** 3px。但 ListBox 的内容宿主是
`ScrollViewer` 里的 `ScrollContentPresenter`，它会把超出内容边界的绘制整段裁掉 ——
上下能看见（项之间没有边界），左右正好压在列表边缘，于是被切。
`TableRowItem` 的焦点环是同一写法，同一问题。

**修复**：两处都改为**内缩**绘制（导航 `Margin=3`、表格行 `Margin=2`），
`CornerRadius` 统一取 `Radius.Control`。
导航项的 3px 正好让开左侧 3px 宽的强调竖条（0..3），两者不压边。

**顺带纠正的注释**：原文写「IsKeyboardFocused 只在键盘导航时成立，鼠标点击不会触发」——
这在 WPF 里不成立：点击 `ListBoxItem` 同样会拿到键盘焦点。目前行为是「点击后也会显示焦点环」，
与 Win11 有细微差异；若要严格只在键盘导航时显示，需要引入「最后一次输入设备」判定，
本轮未做（宁可有环，不可无环 —— 键盘用户的可达性优先）。

---

## 六·补七 四个导航图标重绘（2026-10-19 12:14，用户反馈「不够贴切、不够 Win11」）

### 旧图标的三个硬伤
| 图标 | 问题 |
|---|---|
| 时间线转换 | 空圆角矩形 + 一条竖线 —— 读不出「视频」，像个空框 |
| 设置 | 小圆（r3）+ 八根从 r9 开始的辐条，中间空一大截 —— 像太阳/船舵，不是齿轮 |
| 老板键 | 杏仁眼眶 + 斜杠，**没有瞳孔** —— 像一片叶子 |
| 素材整理 | 普通文件夹，没有「整理/导入」的动作暗示 |

### 重绘规则（对齐 Fluent System Icons）
1. 24×24 网格，主形状落在 2.5..21.5 的视觉边界内（≈19px），四枚图标重量一致；
2. 1.5px 描边 + 圆头线帽 + 圆角连接（由 `Icon` 样式统一给）；
3. 圆角一律 2，不出现尖角；每个图标只讲一件事。

### 新图形
| 页面 | 主体 | 动作（叠加层） |
|---|---|---|
| 素材整理 | 文件夹 | 向下箭头（导入/归档） |
| 时间线转换 | 视频画框 | 播放三角 |
| 老板键 | 眼睛 + 瞳孔 | 斜杠（隐藏） |
| 设置 | **8 齿梯形齿轮轮廓**（齿顶 r8.6 / 齿根 r6.5，32 顶点闭合折线） | 中心孔 r2.8 |

齿轮轮廓用脚本按极坐标生成后写死成 `Figures` —— 手写 32 个顶点不现实，
而「细线辐条」正是上一版像太阳的原因。

### 怎么验的
图标是几何路径，看代码看不出像不像。新增 `tools/icon-preview/`：
读真实 `Icons.xaml`，把每个「主体 + 动作」按 96px / 36px 两档渲染成 PNG
（`preview.png` 即产物）。第一版渲染出来齿轮确实是太阳，据此迭代到第二版。

### 第三版（12:20）：统一形状语言
第二版仍有问题 —— **一半方一半圆**：文件夹/画框是矩形，眼睛/齿轮是圆形，
放在一列里像两套图标（用户原话：「不能一个圆的一个方的」）。

第三版把所有图标收敛到同一套语言：

| 统一项 | 取值 |
|---|---|
| 外框 | 圆角矩形 2.5..21.5 × 5.5..18.5，圆角 2 |
| 描边 | 1.5px + 圆头线帽 + 圆角连接（Icon 样式统一给） |
| 视觉边界 | 四枚完全一致 |

**区分靠内部结构，不靠外形**：页签+箭头（整理）/ 齿孔+分隔线（胶片）/ 标题栏+斜杠（隐藏窗口）/ 滑杆+圆钮（设置）。

两处语义也顺带修正：
- 老板键从「眼睛+斜杠」改成「窗口+斜杠」—— 这个功能就是**把窗口藏起来**，
  窗口图标比眼睛更准，而且同属矩形家族；
- 设置从齿轮改成滑杆 —— 齿轮是圆周形会破坏家族；且 18px 下八颗齿会糊成一团
  （第二版渲染已证实），滑杆在 18px 仍然清楚。

取舍说明：这是「同族外框 + 不同内部」的经典做法（Fluent 的文件类型图标就是这么做的）。
如果反而觉得四个太像，可以退回到「物体轮廓」路线（文件夹/胶片/眼睛/齿轮），
但那条路线的圆方混排就是本轮要解决的问题 —— 两者不可兼得。

---

## 七、遗留（需真机目视）

1. 侧栏裸 Mica 在**深色壁纸**下的可读性（`NavOverlay` 全透明，靠 Mica 自身对比度）。
2. Toast 定宽 364 在 900px 最小窗口下是否偏宽（右下角 24px 边距 + 364 = 388）。
3. `FluentDialog` 遮罩宿主在**多显示器 / 150% DPI** 下的居中与尺寸（用 Owner 的 DIP 尺寸 + CenterOwner，理论上无换算问题）。
4. 托盘右键菜单在任务栏溢出区（Win11 的隐藏图标浮出层）中的定位。
5. ~~ScrollBar 悬停展开未做~~ → **已做**：纵横两套 thumb 模板（`ScrollBarThumb` / `ScrollBarThumbHorizontal`），
   常态 3px、悬停按对应轴 `ScaleX/ScaleY 1→2` 展开到 6px；悬停判据用祖先 `ScrollBar.IsMouseOver`
   （Thumb 只有 3px 宽，指针在 12px 轨道内也该展开）。需真机确认缩放中心与命中区手感。
