# MediaTools：独立 WinUI 3 新工程迁移方案

- 记录时间：2026-11-27 04:15 +08:00（本机时区）。
- 状态：**待主人和王姐拍板；只交方案，没有创建 WinUI 工程或编写迁移代码。**
- 现状基线：`feat/ui-polish-1127`，起点 `8c00e3a`；本轮收尾仅包含整理撤销服务、自测与文档。原 WPF 的 A/B 动效、D 草图及撤销按钮接线均冻结；已有界面改动保留未提交，不视为交付。
- 核查方式：当前源码静态盘点＋微软文档/官方 GitHub；未安装 SDK、未试建 WinUI 工程、未测发布体积。本机是 Windows 10 19045，不把它当作 Win11 Mica 视觉验收环境。

## 1. 先说结论

**另建一个独立 WinUI 3 / Windows App SDK 应用；四页界面用原生 WinUI 控件重写。不是把旧 WPF 改成 WinUI，也不是在旧窗口里混搭两套 UI。**

保留现有素材识别、整理、撤销、草稿发现、时间线转换及可脱离 WPF 的基础能力。不复制旧 `Themes`、`Fluent.*` 控件工厂、窗口 Chrome、仿 ContentDialog、共享分段指示块或手写动效。只用微软原生控件与官方主题资源；业务容器用原生布局组合，不再造一套视觉控件库。

两个前置风险必须先验证：**提权窗口拖放、发布模型**。框架更换不等于这两件事自动解决。若验证失败，先向主人和王姐报告影响与替代方案，不靠到处加临时补丁把页面硬迁完。

## 2. 将来怎么用（用法先行，不是实现）

### 用户侧

1. 启动新的独立 WinUI 可执行程序；旧 WPF 可执行程序保留作回退，不同时操作同一素材目录。
2. 原生 `NavigationView` 提供「素材整理 / 时间线转换 / 老板键 / 设置」。任务切页不丢状态，后台执行不占 UI 线程。
3. 整理页仍是选目录、扫描/预览、设置模式、执行、查看结果。撤销入口只在新 WinUI 整理页验收时接入服务，不回到旧 WPF 加按钮。
4. 结果区按窗口剩余高度伸缩；日志按需展开，不挤没结果列表；取消、失败、重名冲突都明确显示，不能用成功 Toast 掩盖部分完成。
5. 新版首次仅从旧设置的备份导入兼容字段。验证期使用隔离设置、独立单实例标识和测试热键；不调用旧 `App.Main` 去启动新界面，不碰真实老板键绑定作测试。

### 页面调用服务的预期形态

以下调用沿用现有业务 API，只示意边界，不代表迁移代码已写：

```csharp
// 页面只传业务参数和回调；线程切换由新宿主适配。
SortResult result = sorter.Run(root, options, python, ffprobe,
    progress, log, isCancelled);
SortUndoResult undo = new SortUndoService().Undo(
    result.ManifestPath, log, isCancelled);
```

页面不自己搬文件、不解析 CSV 拼撤销清单，不复制另一份识别策略。新的宿主适配器负责 `DispatcherQueue`、窗口句柄、对话框、通知和取消状态；服务不反向引用 `Microsoft.UI.Xaml`。

## 3. 两版结构对比与推荐

| 方案 | 做法 | 优点 | 代价 / 取舍 |
| --- | --- | --- | --- |
| **A：新应用＋明确白名单的源码复用项目（推荐）** | 新解决方案下建干净业务库；用显式链接方式编译原目录内的纯业务源码，平台耦合类在新工程写适配器；不改旧 WPF 工程与目录 | 同一份业务源码，不复制分叉；不把 WPF 框架带进新 UI；符合旧版冻结 | 首轮需要列出完整传递依赖，并把 WPF 耦合点隔开；链接只允许白名单，不能 `src/**/*.cs` 全包 |
| B：复制业务源码到新目录，暂时独立维护 | 新应用包含业务代码副本，再逐步整理 | 启动快，旧工程完全不动 | 双份服务会漂移，撤销/识别修复容易漏同步；不推荐作长期结构 |

不选「直接引用整个旧 Core/Modules 二进制＋把 WPF 控件包起来」：目前全局构建属性启用 WPF/WinForms，Core 含视觉工厂和宿主适配。看起来只加了一个项目引用，实际没有形成干净边界。

### 推荐目录草图（仅目录设计，尚未创建）

```text
D:/muse/MediaTools/
  MediaTools.sln                   # 冻结的旧 WPF 解决方案，不改
  src/                            # 现有源文件保持原地
  winui/
    MediaTools.WinUI.sln
    Directory.Build.props         # 明确隔离旧全局 WPF/WinForms 默认项
    src/
      MediaTools.WinUI/            # App、主窗口、原生 NavigationView、4 个 Page
      MediaTools.Shared/           # 设置模型、路径、日志、进程/工具等纯源码白名单
      MediaTools.Services/         # Sorter/Resolve 业务源码与 Python 分发
      MediaTools.Windows/          # HWND、全局热键、托盘、自启/提权、拖放的宿主适配
    tests/
      MediaTools.ServiceTests/
      MediaTools.WinUI.Acceptance/
```

具体项目名可在拍板时定；关键是依赖方向：`WinUI → Services / Windows → Shared`，`Services` 不依赖 UI。新子目录的 MSBuild 属性必须显式核对导入顺序与实际求值，不能不加区别继承根目录的 `UseWPF=true`、`UseWindowsForms=true`。旧源码路径不挪动，旧工程不改造。

### 最小宿主接口草图（待批准后再定签名）

- `IUiDispatcher.Enqueue(Action action)`：只负责向新 UI 线程派发，不把 Dispatcher 类型传入服务。
- `IWindowHost.Handle` / `Show()` / `Hide()`：拥有主窗口 HWND 和可见性生命周期。
- `IDialogService.ConfirmAsync(...)`：内部使用有正确 `XamlRoot` 的原生 `ContentDialog`。
- `IStartupRegistration`：查询/设置用户同意的自启方式，返回实际注册结果，不能只保存开关。
- 业务层优先沿用现有回调与结果模型，不为“统一架构”重写识别/搬运管线。接口仅在确有 UI 耦合处引入，不预造通用插件框架。

## 4. 复用清单：不是“整个 Core 原样搬”

这里的“原样复用”指业务源码及行为，不是承诺现有项目可以直接去掉框架引用后编译。新工程首轮要做一次真实依赖闭包构建；下表是源码盘点结论，不是已经完成的解耦验收。

| 当前类 / 文件 | 分类 | 新工程处理 |
| --- | --- | --- |
| `AppSettings`、`SorterOptions` 及其他设置数据模型 | 可复用业务模型 | 保持序列化字段与默认值兼容；`LastManifestPath` 只是索引，manifest 才是事实来源；新宿主管理导入与保存位置 |
| `SorterModels`、`SorterService`、`SortManifestSession`、`SortUndoService` | 可复用服务 | 保留原生/Python 双管线和保守失败语义；搬运/撤销测试在新宿主外也要通过；不引用旧 SorterView |
| `Sorter/Probing` 下容器头探测与探测链 | 可复用识别逻辑 | 不借迁移改变元数据/内容核查规则，复用固定夹具与真实媒体回归 |
| `DraftDiscoveryService`、`ResolveConversionService` 及其纯模型 | 可复用业务服务 | 保留草稿发现、解析与转换编排；检查进程、日志、路径依赖后纳入白名单 |
| `Scripts/*.py` | 可复用工具链 | 保留可信脚本定位、Python/ffprobe/ffmpeg 探测、UTF-8 stdin/RESULT 协议；打包时完整分发 `sort_manifest.py` 等同目录依赖 |
| `SettingsStore`、`AppPaths`、`AppLog`、`ExternalProcessRunner`、`RunningProcess`、`ToolStatus`、`ToolLocator`、`PythonProgressParser` | 候选原样复用 | 当前类无 WPF 控件；保留 JSON/进程/工具发现/日志行为，按传递依赖核对。`AppPaths` 部分属性会创建目录；验证时必须隔离，不能当无副作用 DTO |
| `AppContext` | 结构可借鉴，重新装配 | 类本身为设置/服务/Action 委托，不是 WPF 控件；新宿主重新提供 UI 调度与窗口委托，不必为迁移机械重写其纯逻辑 |
| `Core/Theme/*`、`Fluent.*`、`ThemeManager`、`SegmentedIndicator` | 重写 / 不搬 | 含 `System.Windows`、WPF 资源及模板依赖；替换为 WinUI ThemeResource、默认控件和系统 backdrop |
| `WindowStateService` | 宿主重写 | 直接接收 WPF Window，并使用 WinForms Screen；仅复用 `WindowStateSettings` DTO 与可抽取计算 |
| `App/Dialogs/FolderPicker`、MainWindow 拖放/消息钩子 | 适配重写 | COM/Win32 主体可保留，WPF owner、`Window` / `HwndSource` / Dispatcher 接线不能原样用；新 UI 不引入 WinForms 可见控件 |
| `BossKeyService`、`Win32`/Interop、`AudioSessionManager` | Windows 平台层复用、重接宿主 | HWND 注册/WM_HOTKEY、窗口枚举隐藏恢复、Core Audio COM；不是跨平台纯 Core，也不等于 WinUI 自带。输入/调度与生命周期逐项复验 |
| `HotkeyFormatter`、`HotkeySettings` 的显示生成路径 | 拆分后复用 | Formatter 实际调用 WPF Key/ModifierKeys/KeyInterop；SettingsModels 会调用该 Formatter，不只是无用 using。把虚拟键数据与 WinUI 输入适配分开 |
| `TrayIconManager` | 高风险 Windows 兼容服务 | 操作 Explorer 工具栏、跨进程内存和位数相关结构；与 App 自身的 NotifyIcon 不同，不包装成原生 WinUI 控件能力 |
| `StartupService` | Windows 服务候选复用 | 当前根据实际提权选择 HKCU Run 或最高权限计划任务；新可执行路径、身份及启动参数必须重新验收 |
| 旧 `App`、`MainWindow`、四个 `UserControl`、`FluentDialog` | 重写 | 新 `App` 生命周期、独立依赖装配、`Window`/`Page`/原生对话框；不运行旧 App.OnStartup。App 自身 WinForms NotifyIcon＋WPF ContextMenu 也重接新宿主 |
| `Themes/Controls`、`Themes/Layout`、旧图标/动效模板 | 不迁移视觉实现 | 图标含义可沿用；实际用 `SymbolIcon` / `FontIcon` 等原生资源重建，不搬旧 `Geometry` 库来凑像素 |

### 冻结边界

- 迁移不能变成顺手修老板键、识别规则或新增功能的理由。盘点发现的既有行为缺口先记清，另行确认。
- 本轮撤销服务不包括 UI；旧 `SorterView.Undo.cs` 和已写接线仍未验收、未提交。
- 不复活 A/B/D；“两版”只比较本方案的工程结构，不制作 D 的 HTML 布局草图。

### 四页行为基线与必须说清的既有缺口

以下来自当前 `src` 非 bin/obj 源码静态盘点，不是运行保证；迁移按显式合同验收，不能把旧文案当功能已实现。

| 页面 / 宿主 | 必须保留的实际行为 | 不得误报为已有能力 |
| --- | --- | --- |
| 整理 | 扫描/预览/开始/取消；快速/准确、三种分组、3/5/8/10 抽帧、1–32 并发；删除开关；八列结果和日志。浏览目录不自动扫描，拖放可只读扫描 | 结果为 ListView+GridView，不是 DataGrid；数字 CellTemplate 是否实际显示须运行确认。当前默认归置原件，非简单“复制不动源” |
| 转换 | 草稿发现最大深度4；单层 ListView 的 DisplayTitle；59.94 DF/NDF 选项、输出路径、完成后打开目录；拖目录或 draft_content.json 只发现不自动转换 | 没有真实 TreeView；当前无可见取消转换、无输出路径编辑按钮。取消应作为新宿主生命周期设计待确认，不冒称旧页已有。初始时间码固定首项、缺 Python 按钮仍可点但服务会拒绝 |
| 老板键 | 录制热键、Esc 取消、切页停止录制；绑定前台/列表选窗、移除；隐藏/恢复和计数；非管理员提示 | `RestoreOnExit`、`HideSelf` 搜索仅见 DTO/界面读写，未见业务消费；退出路径直接 ReleaseAll。`HideTray` 则确有实际调用。强杀后可靠恢复没有运行证明；本轮不修 |
| 设置 | 系统/浅/深、系统强调色/预设色/自定义十六进制；三个启动开关；Python/ffprobe/ffmpeg 分别指定与探测；日志/设置文件入口 | 工具指定后目前只刷新额外状态文字，路径和 Pill 是构造快照，不能称全字段实时刷新；新页应把展示一致性写入验收 |
| 主宿主 | 单实例、隐藏启动、托盘显示/隐藏或恢复绑定窗口/退出，4页缓存；默认1180×800、最小900×620 | 托盘是 WinForms NotifyIcon＋WPF ContextMenu；不是 WinUI 内建。当前 manifest 为 asInvoker，固定“管理员权限”文案不能作为实际提权证据 |

脚本部署也有实际外部边界：Resolve 管线会查本机剪映安装并调用 `videoeditor.dll`，不因新 UI 就变成独立转换引擎。新版验收要明确工具缺失/版本不匹配的错误，不隐式下载或安装依赖。

## 5. 原生控件映射与现界面差在哪

### 5.1 控件映射

| 场景 | 当前 WPF 实际结构 | 新 WinUI 原生方案 |
| --- | --- | --- |
| 主导航 / 页宿主 | 两个 ListBox；Grid 中懒创建并缓存 UserControl，非 Frame | `NavigationView` ＋ `Frame`/`Page`，页面状态由 ViewModel/任务服务保存 |
| 标题栏与窗口按钮 | 自绘 CaptionButton / Window Chrome | 优先系统标题栏按钮与官方标题栏扩展方式，不仿画关闭按钮 |
| 模式 / 主题互斥设置 | ListBox 自绘分段模板 | **优先 `RadioButtons` 或 `ComboBox`**，保留选项语义；只有确实切换数据视图时才用 `SelectorBar`，不为复制分段外观重写模板 [S7][S8] |
| 常用操作 | 手工 Button 模板和叠层 | 原生 `Button`，强调操作用官方资源样式；成组命令用 `CommandBar` |
| 布尔开关 / 数值 | CheckBox、文本式输入等 | `ToggleSwitch`/`CheckBox`、`NumberBox`；按语义选择，不全改成花哨开关 |
| 结果、草稿和窗口清单 | ListView/GridView、ListBox | 原生 `ListView` / `ItemsView` 加数据模板，保持虚拟化与列对齐；不把大量数据塞进无限高 StackPanel |
| 反馈 / 进度 / 日志 | 手工 InfoBar Border、ProgressBar、TextBox | 原生 `InfoBar`、`ProgressBar`/`ProgressRing`、只读日志文本；长日志限制增长或虚拟化 |
| 确认 / 错误弹框 | 透明 owner 覆盖窗口模拟 ContentDialog | 原生 `ContentDialog`，正确设置 `XamlRoot`，处理同一窗口对话框串行化 |
| 颜色 / 弹层 / 菜单 | 自绘色块、Popup、WPF菜单 | `ColorPicker`、`Flyout` / `MenuFlyout`；托盘必须另做 Windows 宿主，不假称 WinUI 自带完整托盘控件 |

WinUI 原生控件并不包含一个可以直接替换 WPF GridView 的同名通用表格控件。第一版优先原生列表＋对齐模板；如必须有列拖动、复杂排序等能力，先证明实际缺口，再另行评估依赖，不能未经批准引入第三方整套 UI 库。

### 5.2 短诊断：差的是系统行为与层次，不只是颜色

| 具体位置 | 源码中可核实的现状 | 为什么像“仿制品”，迁移怎么收口 |
| --- | --- | --- |
| `Themes/Controls/Segmented.xaml` / Tokens | 自绘选中块、36 高度、18,7 内距、14 字号（本轮冻结修改）；A 的运行效果未验 | 这些数值本身不等于官方错误；问题是另维护一套模板/动画/测量。新页不照搬尺寸，使用原生互斥控件的默认交互 |
| `Themes/Controls/ListBox.xaml` / MainWindow | 主导航实际用 `ListOptionItem`，每项有自己的 3×16 Bar；`Layout/NavItem.xaml` 的 RadioButton 版不是实际导航 | 不能只改未使用资源就说导航已升级。用 NavigationView 统一选中、键盘、收缩和系统状态 |
| `Themes/Controls/Button.xaml` | Surface/Filled 两套手工模板，自管 hover/press；窗口按钮 46×32 | 不应再靠补按下缩放来追系统细节。保留原生 hover/pressed/disabled/focus；验证高对比与键盘焦点 |
| `FluentRow.InfoBar` / `FluentDialog` | Border/Grid/Path/TextBlock 拼 InfoBar；透明 WPF 覆盖窗口拼 ContentDialog | 视觉接近不能证明辅助功能、焦点、Esc/Enter、遮罩与主题行为正确。直接换真正的 InfoBar/ContentDialog |
| `Themes/Layout/Card.xaml` | 自定义卡片、阴影及 Motion.Enabled 读取；部分动画守卫注释已承认运行中资源变化未必重算 | 不把每块区域都套卡片＋重阴影。官方内容层＋必要卡片；原生减少动效/高对比路径实测 |
| 字阶、图标与材质 | 旧自定义 FontSize/Brush/Geometry 体系与 WPF Mica 判断 | 新版用官方字阶与主题资源；Segoe UI Variable 面向其支持文字，中文遵循系统字体回退，不强制汉字套拉丁字体 [S2]；只在主窗口底层使用 Mica，fallback 也验收 [S1] |

这是源码诊断，**不是已经完成 Win11 同机截图对比**。不能宣称某个旧圆角差 1px、阴影差多少或换框架后一切会自动精致。验收必须补齐下面的真实对照图。

### 5.3 统一视觉验收合同

- 先固定批准的 Windows App SDK 稳定版本和 WinUI Gallery 的对应版本/commit；Gallery 主分支可能含实验内容，不直接照抄其所有 API [S3]。
- 同一 Win11 版本、DPI、主题、系统缩放和字体缩放下，对照 Gallery 控件页与微软「设置 / 计算器 / 记事本」等官方应用的合适场景。官方应用只作视觉参照，不推断其内部实现框架。
- 每页：浅色、深色各一张全页；补 hover/pressed/disabled/focus、空/加载/成功/失败、长中文路径、键盘操作截图；高对比与减少动效至少各一组。
- 尺寸至少覆盖旧窗口的 900×620、1180×800、较宽窗口和 125%/150%/200% 缩放。导航优先采用原生自适应行为，页面命令允许换行/收起；禁止遮挡、底部按钮出界、横向内容无故溢出。
- 结果列表占 `*` 剩余高度；筛选/命令为 Auto，日志可折叠且有上限。不能靠整页套 ScrollViewer 让列表无限长，从而失去虚拟化与结果可用高度。
- Mica 是窗口底层材质，不给每张卡再加一次；关闭透明、省电、高对比、窗口失焦、Win10 等情况下的纯色回退必须可读 [S1]。

## 6. 逐页重写顺序、验收和估算

估算口径：熟悉本项目的一位开发者，全职人日（1 人日约 8 小时）；包括页内自测与截图，不含审批等待、正式签名采购、新业务需求或大规模服务重构。下面是**规划估算，不是实测工时或承诺工期**。

| 顺序 | 范围与原生控件 | 功能验收 | 截图参照 / 页面专项 | 估算 |
| --- | --- | --- | --- | --- |
| 0 | 独立新工程、干净复用库、Window/NavigationView、标题栏、隔离设置 | 真构建真启动；不加载旧 App；四个平台关卡先做最小证明 | Gallery NavigationView、标题栏；微软设置的层次与窗口行为 | 2–3 人日 |
| 1 | 设置页：RadioButtons/ComboBox、ToggleSwitch、ColorPicker、工具路径输入与检测 | 系统/浅/深切换；强调色；自启/最小化/工具路径可保存并如实显示失败 | Gallery 对应控件＋微软设置；长路径、对齐、高对比、禁用与焦点 | 1–1.5 人日 |
| 2 | 素材整理：路径输入、模式与分组、NumberBox、CommandBar、统计、结果列表、日志、进度、原生确认框；此时才接撤销服务 | 快速/准确、扫描/预览/执行/取消、Review原位保留；manifest反向恢复、冲突/缺失停止；只测合成素材 | Gallery ListView/InfoBar/ProgressBar；微软设置的分区与命令层次；重点验结果区高度 | 2–3 人日 |
| 3 | 时间线转换：草稿路径、发现列表、输出目录、时码选项、转换进度与报告 | 空/损坏草稿、批量发现、选择、取消、真实合成草稿转换；结果与旧服务黄金样本对照 | Gallery ListView/ComboBox/ContentDialog；长草稿名、输出路径、窄窗命令不丢 | 1.5–2.5 人日 |
| 4 | 老板键：热键输入、窗口/规则列表、绑定命令、选项与危险操作确认 | 授权测试窗口的隐藏/恢复、重绑、最小化/托盘、普通与提权、冲突提示；不能触真实绑定窗口 | Gallery 输入/列表/ToggleSwitch；微软设置键盘操作与焦点；功能录像不可省 | 2–3 人日 |
| 5 | 跨页生命周期、真实平台矩阵、发布和视觉复核 | 单实例、切页任务不丢、隐藏启动、退出恢复、安装升级卸载、干净机运行、体积读数 | 全页 light/dark/DPI 对照组；截图差异表与平台录屏 | 2–3 人日 |
| 合计 | 不含缓冲 | | | **10.5–16 人日** |

建议另留约 25% 的平台/视觉返工缓冲，排期按 **约 14–20 人日（单人约 3–4 周）**讨论。管理员拖放或发布方式若触发权限架构重选，必须重新估算，不藏进页面补丁里。第 0 步的平台最小证明和第 5 步的完整矩阵不是重复计费：前者决定能不能继续，后者验四页整合后仍正常。

## 7. 四个必须重新验证的平台关卡

### 7.1 管理员模式拖放（最高风险，先做）

微软仓库 #4433 已关闭并转至 microsoft-ui-xaml #7690；后者页面仍开放，早期维护者明确讨论了提权拖放限制。它们主要涉及控件内部拖放，**不能据此推断 Explorer→应用拖文件已解决或必定同一原因** [S4]。

验证矩阵：普通 Explorer→普通新窗口；普通 Explorer→实际已提权新窗口；目录/文件、多选、Unicode/长路径；素材整理页和转换页都测；另测原生列表内部拖放（若页面需要）。记录进程完整性级别、OS/SDK版本、收到的路径、是否崩溃和视频。

旧 WPF 的 `HwndSource` 钩子、撤销 OLE 注册与 Shell HDROP 回退不能直接复制成 WinUI 接线。先确认新框架的 HWND/子窗口边界及官方支持，再决定宿主适配。**推荐默认 UI 普通权限**；若业务确实必须提权，再比较“提权整个 UI”与“普通 UI＋窄权限工作进程”两版，不未经批准新增高权限后台程序。不能用关闭 UAC、放宽全局策略、静默提权来验收。

若此关不通过：暂停后续页面，报告可行性与影响，不写“换 WinUI 后已修好”。

### 7.2 老板键全局热键与隐藏生命周期

`RegisterHotKey` 仍是 Win32 能力，但消息交给注册的 HWND 或调用线程；新 WinUI 不再有旧 WPF 的消息钩子生命周期。官方要求正确处理 WM_HOTKEY、注册冲突和释放 [S5]。

最少验证：正常显示、隐藏启动先建 HWND、最小化/托盘、切页、重复启动、改键释放旧注册、冲突/保留键、长按不重复触发、退出释放；授权的普通/提权测试窗口分别隐藏/恢复。用新建测试窗口，不读取或操作真实老板键绑定。

持久化恢复状态、进程重启后的规则重绑、音频/托盘辅助动作分别出证据；不把“热键触发”冒充全部恢复链成功。当前旧设置文案与真实宿主消费情况要逐项核对，既有缺口单独说明，不能迁移时顺手改变承诺。

### 7.3 开机自启、提权和设置迁移

不能把普通启动项、计划任务最高权限、WinUI/打包 StartupTask 当成同一能力。计划任务的用户上下文、注册权限和 RunLevel 都影响最终权限；低权限进程不能直接注册最高权限任务 [S6]。

验证：用户明确同意授权后注册/取消；注销重新登录或重启；普通启动/实际提权、隐藏启动、可执行路径带空格、升级后路径变化、二次实例唤醒、退出恢复与卸载清理。拒绝 UAC 时开关回退并显示真实失败；不可只写 settings.json 就说设置成功。

新旧版设置路径和版本隔离；旧设置先备份，只导入兼容字段，老板键恢复状态按显式规则迁移。不覆盖用户真实文件做验收。签名、证书或付费服务需要费用时，先另行报批。

### 7.4 发布方式与体积（不预填假的 MB）

| 候选 | 适用与取舍 | 必验内容 |
| --- | --- | --- |
| **Unpackaged / framework-dependent（建议先验证）** | 适合当前独立 EXE / CLI build-run 路径；包较轻不代表干净机零依赖 | Windows App Runtime 部署与 bootstrap、.NET/VC运行时、提权/自启/路径与脚本分发 [S9] |
| Unpackaged / self-contained | 更多运行时随应用发布，部署自足性更强但通常增大分发量 | Windows App SDK 与 .NET 的 self-contained 是两项配置；完整输出目录，不承诺单 EXE [S10] |
| Packaged / MSIX | 可评估安装、升级、卸载与身份能力；不预设适合现有提权/自启行为 | 注册/签名/证书信任、包身份、任务路径与权限、Python/媒体工具访问；需要真实安装验收 |

先用同一 x64 Release、同一功能与同一媒体工具分发口径做矩阵，不能把一个包含 ffmpeg 的包与另一个不包含的包直接比。记录：下载压缩体积、解压/安装占用、首次运行额外下载、共享运行时占用、冷启动时间与空闲内存；标明 Python/OpenCV/ffmpeg 是随包还是用户提供。

截至本方案没有 WinUI 产物，**体积、启动与内存全部待实测**。不写“比 WPF 小多少”。Windows App SDK self-contained 不等于 .NET self-contained；官方部署页说明 WinUI 3 的 native 依赖仍需单独文件，不能承诺 `dotnet publish` 得到真正单文件 EXE [S10]。最终发布模型在干净 Win11 机器通过后再定。

## 8. 交付门槛与停手点

每页交付必须包含：对应提交号、服务/功能测试命令、真实运行截图、DPI/主题/状态表、已知未验证项。截图必须能回溯 OS/SDK、数据样本和时间；构建成功不代替真运行，UIA节点存在不代替可见窗口。

开始迁移前需主人和王姐批准：推荐工程结构 A、默认权限策略、首轮发布模型、保留 Windows 10 的程度、上述估算。此处只列待决定项，**不因提交本方案而视为已经批准**。

本轮结束后旧 WPF 不再增加功能。迁移实施另开任务/分支；本分支不合并，由主人决定何时合回主线。没有出 D 草图，没有新增 WinUI 工程，没有安装依赖，没有推送或发布。

## 9. 已核查的一手资料（查阅：2026-11-27，+08:00）

以下是方案依据，不是本机已运行证明；不引用社区评论作为平台修复承诺。本方案没有把某个“最新版本号”写死，实施前从官方稳定渠道确认并锁定依赖。

- [S1] Microsoft Learn，Mica 的层次、用途和回退：https://learn.microsoft.com/en-us/windows/apps/design/style/mica
- [S2] Microsoft Learn，Typography / XAML 字阶及语言字体：https://learn.microsoft.com/en-us/windows/apps/design/signature-experiences/typography
- [S3] 微软 WinUI Gallery（先查现成原生示例，不另造控件）：https://github.com/microsoft/WinUI-Gallery
- [S4] 微软官方仓库的提权拖放跟踪：https://github.com/microsoft/WindowsAppSDK/issues/4433 ，https://github.com/microsoft/microsoft-ui-xaml/issues/7690
- [S5] Microsoft Learn，RegisterHotKey：https://learn.microsoft.com/en-us/windows/win32/api/winuser/nf-winuser-registerhotkey
- [S6] Microsoft Learn，任务计划程序安全上下文：https://learn.microsoft.com/en-us/windows/win32/taskschd/security-contexts-for-running-tasks
- [S7] Microsoft Learn，RadioButtons：https://learn.microsoft.com/en-us/windows/apps/develop/ui/controls/radio-button
- [S8] Microsoft Learn，SelectorBar：https://learn.microsoft.com/en-us/windows/apps/develop/ui/controls/selector-bar
- [S9] Microsoft Learn，Unpackaged / framework-dependent 部署：https://learn.microsoft.com/en-us/windows/apps/windows-app-sdk/deploy-unpackaged-apps
- [S10] Microsoft Learn，Windows App SDK self-contained 部署：https://learn.microsoft.com/en-us/windows/apps/package-and-deploy/self-contained-deploy/deploy-self-contained-apps

官方样例复用策略：先读 Gallery 对应控件页源码，再读 WindowsAppSDK-Samples 的对应平台场景；采用获准稳定版本可用的 API 和许可要求。不下载执行未知仓库脚本，不引入第三方视觉库来“像 WinUI”。

## 10. 当前源码证据索引与盘点边界

2026-11-27 +08:00 完成只读盘点。行号对应本分支当前工作树；冻结 UI 未提交，后续若移动行号，以类/方法定位为准。该盘点没有实际运行截图，没有新产物体积测量。

| 结论 | 当前文件位置 |
| --- | --- |
| 4页、Grid缓存而非Frame；窗口大小/导航 | `src/MediaTools.App/MainWindow.cs:99–199,284–329,855–895` |
| 整理8列、模式/选项、结果和日志 | `src/MediaTools.App/Views/SorterView.cs:153–246,360–399` |
| 转换扁平列表、无可见取消、服务缺Python拒绝 | `src/MediaTools.App/Views/ResolveView.cs:145–227,324–446`；`src/MediaTools.Modules/Resolve/ResolveConversionService.cs:29–38` |
| 老板键选项/录制/选窗 | `src/MediaTools.App/Views/BossKeyView.cs:195–243,301–526` |
| RestoreOnExit/HideSelf仅DTO和UI读写；HideTray确有消费；退出ReleaseAll | `src/MediaTools.Core/Settings/AppSettings.cs:70–89`；上述 BossKeyView；`src/MediaTools.Modules/BossKey/BossKeyService.cs:443–555`；`src/MediaTools.App/App.cs:245–256,571–589`；`MainWindow.cs:1372–1384`。搜索范围为全部src非bin/obj源文件 |
| 设置工具路径与状态刷新边界 | `src/MediaTools.App/Views/SettingsView.cs:319–434` |
| 自绘导航/按钮/InfoBar/Dialog | `Themes/Controls/ListBox.xaml:37–166`、`Button.xaml:25–318`（均位于App）；`src/MediaTools.Core/Theme/FluentRow.cs:11–99`；`src/MediaTools.App/Dialogs/FluentDialog.cs:77–221` |
| AppContext无WPF控件；窗口状态服务有WPF/WinForms | `src/MediaTools.App/AppContext.cs:13–37`；`src/MediaTools.Core/Shell/WindowStateService.cs:13–56` |
| HotkeyFormatter实际使用WPF输入类型；模型调用它 | `src/MediaTools.Modules/BossKey/Infrastructure/Diagnostics.cs:25–94`；`Models/SettingsModels.cs:117`（后者同BossKey目录） |
| 老板键平台风险与自身托盘区别 | `src/MediaTools.Modules/BossKey/Services/AudioSessionManager.cs`、`TrayIconManager.cs:12–67,136–232`；`src/MediaTools.App/App.cs:492–568` |
| 自启真实权限分支；默认asInvoker | `src/MediaTools.Core/Shell/StartupService.cs:17–69,91–141`；`src/MediaTools.App/app.manifest:7–9` |
| Resolve外部剪映/原生DLL边界 | `src/MediaTools.Modules/Scripts/jianying_resolve_pipeline.py:73–80,141–159,235–257` |
| 旧全局WPF/WinForms属性与真实发布参数 | `Directory.Build.props:18–34`；三项目csproj；`build.ps1:58–100,146–182` |

旧发布脚本默认 self-contained，且启用单文件压缩/原生自解压、不裁剪；项目默认 `SelfContained=false` 不代表发布脚本最终值。README 的历史体积不是本轮读数，更不能拿旧框架依赖小包与新自包含完整包直接比较。当前旧 WPF 最终发布包与新 WinUI 包均无本轮同口径实测数值。

本方案修改只涉及文档。撤销服务首版为 `1511057`，后续审阅发现的双写者和删源竞态不能忽略；迁移复用须以包含后续安全修正的最终服务提交为基线，具体提交与验收见 `docs/UI-POLISH-IMPLEMENTATION-2026-11-27.md` 和 `docs/evidence-sorter-undo-2026-11-27/`，不能只取首版。服务真跑结果不证明本方案的 WinUI 页面、Mica 或平台关卡已经通过。
