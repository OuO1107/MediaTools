# 素材工作台 · 主题层单轨化与构建链现代化（增量 PRD）

> 轮次：合并后第一轮收口　｜　范围：仅主题层与构建链，不含业务逻辑
> 前置：`DESIGN-SPEC.md` v1.0（Win11 Fluent + 跟随系统强调色）为视觉唯一权威

---

## 1. 产品目标

**一句话**：本轮结束时，主题只剩 `Themes/*.xaml` 一个来源、构建只剩 `dotnet` 一条入口、README 说的和实际一致——主题改一处即全局生效，再不存在「C# 里重建一遍样式导致切主题不同步」的第二套真相。

---

## 2. 用户故事

1. **作为视频创作者**，我想要切换浅色/深色/强调色时整个窗口立刻同步、没有任何一处颜色滞留，以便长时间处理素材不刺眼、也不需要重启应用。
2. **作为视频创作者**，我想要界面看起来就是 Windows 11 的一部分（跟随系统强调色、Mica 底、深色标题栏），以便和系统其他应用的观感一致。
3. **作为维护者**，我想要主题只有一个来源，以便改动一个设计令牌就全局生效，不必在 XAML 和 C# 各改一遍、然后担心漏改。
4. **作为维护者**，我想要构建只有一条命令且能跑通，以便不再出现「脚本编译通过但程序启动即崩」的情况。
5. **作为维护者**，我想要 README 与代码现状一致，以便半年后照着文档能一次构建成功。

---

## 3. 需求池

### P0 — 必须做（本轮不做则技术债继续累积）

| 编号 | 需求 | 优先级 | 验收标准 |
|---|---|---|---|
| P0-1 | **主题资源单轨化**：`Themes/*.xaml`（Tokens/Light/Dark/Controls/Layout）成为唯一样式来源。停止用 C# 重新实现控件样式 | P0 | 代码库中不再有任何用 `FrameworkElementFactory` 重建 Button/Card/Pill/输入框/开关/列表样式的代码；全量构建 0 错误 |
| P0-2 | **补齐 XAML 层唯一缺失件**：`Controls.xaml` 缺 ListView / 表格样式，需按 DESIGN-SPEC §3、§4 补全（实测：Layout.xaml 已有 Card / StatCard / NavItem，Controls.xaml 已有全部按钮与输入框样式，仅 ListView 真缺） | P0 | 四个页面与主窗口用到的全部视觉组件都能在 XAML 层找到对应资源，不需回落到 C# 实现 |
| P0-3 | **调用点迁移**：四个 View（`Fluent.*`/`ThemeKeys.*` 共 93 处）与 MainWindow（8 处）改造为直接消费 XAML 资源 | P0 | 全部源码对 `Fluent.` 与 `ThemeKeys.` 的引用数为 0；`dotnet build -c Release` 通过且 4 个页面正常渲染 |
| P0-4 | **构建链单一化**：确立 `dotnet build` / `dotnet publish` 为唯一构建入口，`build.ps1` 处置 | P0 | 仓库中不存在一条会产出「无法加载主题资源」的程序集；README 的构建步骤可被新克隆的机器一次复现 |
| P0-5 | **README 修正**：删除已失实的表述 | P0 | README 不再声称「本机无 .NET SDK」「源码保持 C# 5 语法」「当前没有 SDK 跑不了 dotnet build」；补上 `Themes/` 与 `ThemeLoader`；`MERGE-PLAN.md` 的引用改为实际存在的文件或删除 |

### P1 — 应该做

| 编号 | 需求 | 优先级 | 验收标准 |
|---|---|---|---|
| P1-1 | **消除 WFO0003 警告**：`app.manifest` 里的 `dpiAware` 声明改用项目属性配置 | P1 | `dotnet build -c Release` 输出 **0 警告 0 错误** |
| P1-2 | **Key 一致性校验**：开发期断言 Light.xaml 与 Dark.xaml 的 Key 集合完全一致，且都被 Controls/Layout 引用 | P1 | 人为在 Dark.xaml 删一个 Key，启动即报错并指出缺失的 Key 名，而不是静默回落成默认色 |
| P1-3 | **职责边界成文**：`ThemeManager`（系统查询 + DWM 窗口属性）与 `ThemeLoader`（资源字典加载与令牌重算）的分工、调用顺序、谁负责什么，写进代码注释与 README | P1 | 新人读 README 能回答「切主题时哪几行代码按什么顺序跑」，无需读源码 |
| P1-4 | **修复自定义强调色不生效**：`ThemeManager.ReadAccentColor` 只读注册表，从不消费 `Settings.Appearance.CustomAccentColor`；`FollowAccentColor` 开关同样被 `Apply` 无视。点色块与开关，界面颜色不变 | P1 | 点三个预设色块，主按钮/进度条/选中态立刻变色；「跟随系统强调色」开关能切实切回系统色；重启后设置保持 |
| P1-5 | **修复老板键三个「退出保护」开关无行为**：`BossKeyView.cs` 的 `restoreOnExit`/`hideSelf`/`hideTray` 三个 CheckBox 无 Click 事件、无初值绑定、不读写 Settings，点了不起作用 | P1 | 三个开关各自读写 `Settings` 中对应字段，重启后保持；行为影响到实际的隐藏/退出流程（`hideTray` 默认关闭，理由见 DESIGN-SPEC §3.3） |
| P1-6 | **清除拖放区硬编码描边色**：`SorterView.cs` 写死 `#D1D1D1`，深色主题下是一条浅灰亮线；改用轨 A 的 `DropZone`/`DropZoneDragOver` 样式 | P1 | 深色主题下拖放区描边随主题正确变色；hover 虚线变强调色并抬升 -2px、拖入抬升 -3px 并叠加强调色投影 |

### P2 — 可以不做（本轮明确不做，留给后续轮次）

| 编号 | 需求 | 优先级 | 验收标准 |
|---|---|---|---|
| P2-1 | **彻底 XAML 化**：四个 View 从 C# 构造视觉树改为 XAML UserControl | P2 | 本轮不做；单轨化后此项价值上升（改样式不再需要读 C#） |
| P2-2 | **引入 ViewModel / MVVM** | P2 | 本轮不做 |

---

## 4. 明确不做的事（本轮范围外）

- **不改三个模块的业务逻辑**：素材整理、剪映草稿扫描、XML 转换、老板键的任何行为与产出。
- **不改准确模式**：Python + OpenCV 抽帧方向检测逻辑、缺 `cv2` 时回退快速元数据模式的策略，一行不动。
- **不改 3 个 Python 脚本**。
- **不改已拍板的决策**：整体提权 `requireAdministrator`、目标框架 `net10.0-windows`。
- **不引入第三方 UI 库**（如 MaterialDesignInXamlToolkit），保持零外部依赖。
- **不改 `Core` 层基础设施**：`AppPaths` / `SettingsStore` / `ToolLocator` / `ExternalProcessRunner` / `AppLog` / `StartupService` / `WindowStateService`。
- **不做托盘图标与自启的重构**。
- **不重做老板键的 Win32 整搬代码**（约 1023 行 Win32 与相关服务）。
- **不追求除「消除编译警告」之外的任何性能优化**。
- **不引入 ViewModel 层**（降到 P2）。

---

## 5. 风险与验收要点

| 风险 | 说明 | 应对 |
|---|---|---|
| R1 **卡片返回类型冲突** | `Fluent.Card` / `Fluent.Stat` 当前返回 `Border`，且至少一处被显式标注为 `Border` 局部变量。若 P0-2 改用 XAML 层的 `ContentControl`，将编译失败 | 二选一：XAML 层外壳保持 `Border`；或同步修改调用点的类型标注 |
| R2 **样式回落导致的可见回归** | 删掉 C# 实现后，若 XAML 层某个隐式样式缺失，控件会**静默退回系统默认样式**（白底灰边），属肉眼可见的回归 | 每改完一个页面必须实际启动比对，不接受「编译通过即完成」 |
| R3 **表格规格丢失** | XAML 层没有 ListView 样式，三个页面的扫描结果/草稿树表格会失去「12px 次级色表头、行 hover、数字右对齐」规格 | 必须与 P0-2 一起完成 |
| R4 **构建脚本断供** | 习惯旧脚本的人会突然中断 | README 明确标注变更，并给出一条可复现的新命令 |
| R5 **双轨期残留引用** | `ThemeKeys.*` 在 MainWindow 与多个 View 里被 `SetResourceReference` 使用，漏改会导致运行时静默取不到资源 | 迁移后以「引用数为 0」为硬性验收条件，而非人工抽查 |
| R6 **项目无版本控制** | `git rev-parse` 返回 `fatal: not a git repository`，本轮改动没有任何回滚能力 | **最高优先级**：动手前必须整目录备份（已备份至 `C:\Users\Administrator\WorkBuddy\软件开发\MediaTools.baseline-backup`，8.9M）。建议后续 `git init` + 首次提交作为基线 |
| R7 **分发形态冲突** | `dist\素材工作台.exe`（274KB 单文件零依赖，10-05 由旧 csc 路径产出）与 `dotnet build` 产出的一堆 DLL + runtimeconfig 是两种形态，后者要求目标机装 .NET 10 Desktop Runtime | 用户已要求 `net10.0-windows` 故框架不回退。分发按决策 4 走 `dotnet publish`，需在 README 明确目标机运行时要求 |

---

## 6. 需要用户拍板的决策点

### 决策 1：`Fluent.cs`（轨 B 控件工厂，595 行）如何处置？
- **A. 删除，调用点全部改写为 XAML**（彻底，但 101 处调用要大改）
- **B. 降级为薄适配层（推荐）**：保留方法签名以免改调用点，但方法体不再重建样式，只转调 XAML 层资源
- **C. 原样保留作兼容层**

> **推荐 B，理由**：101 处调用点（其中含显式类型标注）零改动，回归面最小；样式定义仍然只有 XAML 一处，「单轨」的产品目标照样达成。代价是留一层薄壳，可作为 P2 随 UserControl 化一起消化。

### 决策 2：`ThemeManager.cs`（213 行）保留到什么范围？
- **A. 整体删除**
- **B. 保留但收窄职责（推荐）**：保留「读系统主题 / 读系统强调色 / 深色标题栏与 Mica 的 DWM 调用」，删除「往 `Application.Resources` 写 `ThemeKeys.*` 字典」这半边
- **C. 原样保留**

> **推荐 B，理由**：`ThemeLoader.ApplySystemAccent` 依赖 `ThemeManager.ReadAccentColor`，深色标题栏与 Mica 背景也归它，整删会连带破坏 Win11 观感。真正需要消掉的是它写字典的那半边——那才是第二套主题真相的源头。

### 决策 3：XAML 层缺失的组件怎么补？
> 实测结论：轨 A 真正缺失的只有 **ListView / 表格样式**一项（Card、StatCard、NavItem 均已存在于 Layout.xaml）。
- **A. 在 XAML 层按 DESIGN-SPEC 补齐 ListView / 表格样式（推荐）**
- **B. 这部分保留 C# 实现，接受「大部分单轨」**
- **C. 简化设计——例如取消 Stat 组件直接用 Row 表达**

> **推荐 A，理由**：不补齐就无法删除轨 B 的 ListView 样式重建代码，单轨化就不彻底；且三个页面的结果表格都依赖它，DESIGN-SPEC §4 对表格规格（表头 12px 次级色、行 hover、数字右对齐）有明确要求。

### 决策 4：`build.ps1` 怎么处理？
- **A. 直接删除**
- **B. 改造为调用 `dotnet publish` 的薄封装（推荐）**，旧实现归档并标注为已废弃
- **C. 保留原样，仅在 README 标注不再推荐使用**

> **推荐 B，理由**：它当前走 .NET Framework 4.x 的 `csc.exe`、不处理 XAML，产出的是**能编译通过但启动时主题资源加载失败**的程序集——这不是「过时」而是「有害」。改造后既保住一条熟悉的入口，又不再误导人。