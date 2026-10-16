# Rust 全量重写评估与性能改造方案

> 前置：`docs/REFACTOR-REPORT.md`（五维度评估）· `docs/ACTION-PLAN.md`（分批整改计划）
> 性能基线：`tools/perf-baseline/BASELINE-2026-10-15.md`（**本机实测，非估算**）
> 基线提交：HEAD `f6db349` · 采集环境：32 逻辑核 / .NET 10.0.13 / ffprobe 8.0.1
> 生成时间：2026-10-15

---

## 0. 结论摘要

**先给结论，再给方案 —— 因为这个结论会决定后面所有工作量是否值得投入。**

### 我实测出来的最重要一件事

```
probe.ffprobe.perfile.ms = 145.748 ms      ← 单文件探测总耗时
proc.ffprobe.version.ms  = 139.977 ms      ← 仅启动 ffprobe.exe，不做任何解析
                          ─────────────
解析本身                  =   5.77 ms      ← 只占 3.9%
```

**每个视频 96% 的时间花在「创建一个进程 + 加载 ffprobe.exe 的依赖 DLL」上，只有 3.9% 是真正的视频头解析。**

这条数据直接回答了「用 Rust 重写能不能提速」：**能，但收益不来自「Rust 比 C# 快」，而来自「消除进程边界」。** 换语言重写解析器最多只能优化那 3.9%；把「每文件一进程」换成「进程内调用」能优化那 96%——而这件事**在 C# 里也能做，且成本低一个数量级**。

### 三档方案对比

| | 方案 A（**推荐**） | 方案 B | 方案 C |
|---|---|---|---|
| 内容 | C# 定向优化 + Rust 进程内探测库（cdylib） | 纯 C# 定向优化 | **全部用 Rust 重写** |
| 预期 10k 视频扫描（32 核） | 5–10 s | 8–15 s | 8–15 s（**瓶颈不在语言，重写拿不到额外收益**） |
| 单文件探测 | 1–3 ms | 3–8 ms | 1–3 ms |
| 工期 | 阶段1：3 天 · 阶段2：1–2 周 | **3 天** | **4.5–7 个月**（单人） |
| UI 后果 | 保持现有 Win11 Fluent 观感 | 保持 | **必然回退**（Rust 无成熟的 Win11 Fluent 原生工具箱，见 §5.3） |
| 风险 | 低 | 极低 | 极高 |
| 是否动现有代码 | 局部 | 局部 | 全部推翻 |

**推荐方案 A。** 如果只想用最低成本拿到 80% 的收益，用方案 B。方案 C 我不推荐，理由见 §4。

---

## 1. 当前项目的技术栈

| 维度 | 具体内容 |
|---|---|
| **运行时** | .NET 10（SDK 10.0.402）· 目标框架 `net10.0-windows` · 仅 x64 · `SelfContained=false`（需目标机装 .NET 10 Desktop Runtime） |
| **语言** | C#（`LangVersion=latest`，但代码风格基本停留在 C# 5：约 60 处显式 `delegate {}`、无字符串插值、无 `?.`） |
| **UI 框架** | WPF（`Microsoft.WindowsDesktop.App.WPF`）—— **四个页面全部用 C# 手搓视觉树**（1,601 行），不是 XAML |
| **UI 设计系统** | 自建轨 A：6 个资源字典 / 3,025 行 XAML —— `Tokens.xaml`(208) · `Light.xaml`(175) · `Dark.xaml`(159) · `Icons.xaml`(63) · `Controls.xaml`(1,226) · `Layout.xaml`(1,194)。Light/Dark 各 **72 个主题 Key** 严格一一对应，由 `tools/verify-theme-keys.ps1` 在构建时校验 |
| **Win32 互操作** | 直接 P/Invoke（`user32` / `kernel32` / `dwmapi`），共约 40 个 API；**零 NuGet 包**（README 明确写了这是有意为之） |
| **系统集成** | DWM Mica 背板（`DWMWA_SYSTEMBACKDROP_TYPE=38`，需 Win11 22621+）· 深色标题栏（`=20`）· Win11 圆角（`=33`）· PerMonitorV2 DPI（csproj 单点声明 + `WM_DPICHANGED` 响应）· 系统强调色跟随（读 `HKCU\...\DWM\AccentColor`，ABGR 解析 + 对比度校正 + 派生 7 支画笔/3 个渐变/1 个阴影）· 全局热键（`RegisterHotKey` + `WM_HOTKEY`）· 托盘（WinForms `NotifyIcon`）· WASAPI 音频会话静音（COM 互操作，`ISimpleAudioVolume`）· 跨进程托盘图标隐藏（读 Explorer 内存 + `TB_HIDEBUTTON`）· 单实例（命名 Mutex）· 开机自启（提权走计划任务）· 整体提权（`requireAdministrator`） |
| **架构** | 3 工程分层：`MediaTools.App`（表现层，14 文件/6,053 行）→ `MediaTools.Modules`（业务层，14 文件/4,670 行）→ `MediaTools.Core`（基础层，10 文件/1,590 行）。**共 12,313 行**（C# 9,288 + XAML 3,025） |
| **业务域** | ① 素材整理（按画面方向归类视频 / 按后缀归类 20 种图片与 RAW）② 剪映草稿 → 达芬奇 XML 时间线转换 ③ 老板键（一键隐藏绑定窗口 + 暂停媒体 + 静音） |
| **外部依赖** | Python 3.10+（准确模式抽帧、剪映草稿解密与 XML 生成）· OpenCV（画面方向检测）· ffprobe（宽高/旋转/时间码）· ffmpeg（抽帧）· 剪映（解密加密草稿） |
| **辅助脚本** | 3 个 Python 脚本共 **2,344 行**：`jianying_to_resolve.py`(1,080) · `sort_selected_folder_by_orientation.py`(774) · `jianying_resolve_pipeline.py`(490)。C# 侧通过 stdout 的 `PROGRESS:` / `JSON:` 前缀协议通信（**手工字符串解析，无版本号**） |
| **构建链** | `build.ps1` = `dotnet build`（全量）→ `verify-theme-keys.ps1` → `dotnet publish` 单文件 → 生成 `VERSION.txt` + `build-report.txt`。产物 `素材工作台.exe` **665,720 字节** |
| **测试** | **0 个** |
| **性能基线** | 本报告新增：`tools/perf-baseline`（14 项指标，可重复采集，见 §7） |

---

## 2. 主要性能瓶颈（全部为实测）

### 2.1 基线全景

| # | 指标 | 实测（中位数） | 性质 |
|---|---|---|---|
| 1 | `proc.ffprobe.version` 纯进程启动 | **139.98 ms** | 固定成本 |
| 2 | `probe.ffprobe.perfile` 单文件探测 | **145.75 ms** | **热点 1** |
| 3 | `proc.python.version` | 127.49 ms | 固定成本 |
| 4 | `startup.ToolLocator.LocateAll` 启动同步探测 | **274.58 ms** | **热点 3** |
| 5 | `log.AppLog.write.perline` | 0.273 ms | — |
| 6 | `log.AppLog.write.5000lines` | **1,507.31 ms** | **热点 4** |
| 7 | `lookup.ArrayIndexOf.1M` | 43.27 ms | 算法选择 |
| 8 | `lookup.HashSet.1M` | 6.47 ms | 优化后 |
| 9 | `enum.twoPass.10k` 目录枚举两遍 | 16.91 ms | 算法选择 |
| 10 | `enum.onePass.10k` 目录枚举一遍 | 9.34 ms | 优化后 |
| 11 | `settings.Save` | **29.62 ms** | **热点 5** |
| 12 | `settings.Load` | 0.072 ms | — |
| 13 | `window.EnumTopLevel.once` 全量窗口枚举一次 | 35.82 ms | 优化后 |
| 14 | `window.EnumTopLevel.x10records` 枚举 10 次 | **292.66 ms** | **热点 2** |

### 2.2 热点 1 · 媒体探测：每文件一个进程（最大热点）

| 项 | 内容 |
|---|---|
| **现象** | 素材整理（快速模式）在 32 核机器上扫 10,000 个视频要 **45.5 秒**；典型 4 核机器要 **6.07 分钟**；单线程要 **24.3 分钟** |
| **实测证据** | 单文件 145.75 ms，其中 139.98 ms 是 `CreateProcess` + ffprobe.exe 的 DLL 加载（Gyan full build 带一大堆依赖 DLL），**解析本身只有 5.77 ms** |
| **根因** | `SorterService.Probe`（`Modules/Sorter/SorterService.cs:461-482`）对每个视频调一次 `ExternalProcessRunner.Run(ffprobe, ...)`；`Scan` 用 `Parallel.For` 并行，但**并行的是「同时启动 32 个进程」，不是「消除进程」** |
| **本质** | **进程边界开销，与语言无关** |
| **优化方向** | 进程内探测（`IMediaProbe` 抽象 + 多实现）：① Windows Media Foundation（C# 可直接 P/Invoke，零新依赖）② **Rust cdylib**（`mp4parse` + `symphonia` + `matroska`，见 §5.3）③ ffprobe 仅作兜底（覆盖 MF/Rust 不支持的疑难格式） |
| **预期收益** | 单文件 145.75 ms → **1–3 ms（进程内）**，即 **48–145×**；10k 视频 32 核 45.5 s → **5–10 s**；4 核 6.07 min → **25–50 s** |

### 2.3 热点 2 · 老板键重绑：O(记录数 × 窗口数) 次全量枚举

| 项 | 内容 |
|---|---|
| **现象** | 绑定记录多（10 条以上）时，启动重绑与 30 秒定时器那一轮明显卡顿 |
| **实测证据** | 一次全量顶层窗口枚举 = **35.82 ms**；枚举 10 次 = **292.66 ms**（这还只是枚举，不含匹配打分与 `OpenProcess` 读进程路径） |
| **根因** | `BossKeyService.RebindByRule`（`BossKeyService.cs:218-306`）对**每条记录**调一次 `Win32.FindWindowByRule`，而它内部每次都 `GetTopLevelWindowSnapshots` → `EnumWindows` 遍历全部顶层窗口 + 逐窗口 `ReadWindowText`（`SendMessageTimeout`，60 ms 超时）+ `GetClassName` + `GetProcessId` + 可选 `ReadProcessPath`（`OpenProcess`） |
| **优化方向** | 一次枚举 + 内存匹配：`RebindByRule` 先 `EnumWindows` 收集一份 `List<WindowSnapshot>`，再对全部记录做匹配；`ScoreWindowMatch` 先按 `ProcessId` 建索引 |
| **预期收益** | 10 条记录：292.66 ms → **35.82 ms（8.2×）**；记录数越多收益越大（线性 vs 常数） |

### 2.4 热点 3 · 启动路径上的同步外部进程

| 项 | 内容 |
|---|---|
| **现象** | 点图标后长时间不出窗口；最坏情况（`python --version` 或 `ffprobe -version` 挂起）会白屏 **16 秒** |
| **实测证据** | `ToolLocator.LocateAll` = **274.58 ms**（Python 127.49 + ffprobe 139.98 + 文件探测），而 `QueryVersion` 的超时上限是 **8000 ms** —— 所以正常情况 275 ms，异常情况最长 16,000 ms |
| **根因** | `App.OnStartup:71` 在 **UI 线程**同步调 `RefreshTools()` → `ToolLocator.LocatePython/LocateFfprobe` → `QueryVersion` → `ExternalProcessRunner.Run(..., 8000)` |
| **优化方向** | ① 启动只做 `File.Exists`（微秒级）② 版本探测推后台 + 完成后事件刷新设置页 ③ 超时 8000 → 300–500 ms ④ 结果进程内缓存 |
| **预期收益** | 冷启动阻塞 274.58 ms → **< 5 ms**（最坏从 16 s → < 1 s） |

### 2.5 热点 4 · 日志写入（全局锁 + 每行开/关文件）

| 项 | 内容 |
|---|---|
| **现象** | 素材整理时若每个文件记一行日志，UI 明显卡顿 |
| **实测证据** | 单行 **0.273 ms**；5,000 行 **1,507.31 ms**。10,000 个文件各 1 行 = **2.73 秒**，且 `AppLog` 用**全局锁**串行化 → 32 个并行 worker 同时写日志时，日志成为**串行段**，并行度越高越明显 |
| **根因** | `AppLog.Write`（`Core/Logging/AppLog.cs:79-94`）每行执行 `Directory.CreateDirectory`（`AppPaths.LogFolder`）+ `File.AppendAllText`（打开/写入/关闭句柄）+ `DateTime.Now.ToString("yyyy-MM-dd")` |
| **优化方向** | 单例 `StreamWriter`（`AutoFlush=false` + 定时 flush）· `CreateDirectory` 只在首次执行 · 按天滚动改为「文件名缓存 + 跨天重建」· 日志走内存队列 + 后台批量落盘（或 `System.Threading.Channels`） |
| **预期收益** | 5,000 行 1,507 ms → **< 60 ms（25×+）**；并行场景下消除串行瓶颈 |

### 2.6 热点 5 · 设置保存（每击键一次磁盘写）

| 项 | 内容 |
|---|---|
| **现象** | 在「并发数」输入框里打字时界面发涩 |
| **实测证据** | `settings.Save` = **29.62 ms**。输入 "32" = 2 次击键 = **59.2 ms UI 线程阻塞**；若改成 "128" = 3 次 = 88.8 ms |
| **根因** | `SorterView.OnWorkersChanged`（`Views/SorterView.cs:337-345`）挂在 `TextChanged` 上，每次击键都调 `_context.Save()` → `SettingsStore.Save`（tmp → bak → copy → delete 共 4 次文件操作）+ `BossKeyService.Save`（序列化 BossKeyState） |
| **优化方向** | 去抖（300 ms 合并）+ `File.Replace` 原子替换（1 次操作替代 copy+delete）+ 只在失焦/关闭时落盘 |
| **预期收益** | 29.62 ms → **< 8 ms**；击键期间从 59.2 ms 阻塞降到 **0**（去抖后合并为 1 次） |

### 2.7 其余 14 项（算法与 API 选择类，与语言无关）

| 优化点 | 实测 | 优化后 | 提升 |
|---|---|---|---|
| 扩展名判定：`Array.IndexOf`（线性 17 项）→ `HashSet` | 43.27 ms / 1M 次 | 6.47 ms | **6.7×** |
| 目录枚举：`GetFiles`+`GetDirectories`（两遍）→ `EnumerateFileSystemInfos`（一遍） | 16.91 ms / 10k | 9.34 ms | **1.81×** |
| `Parallel.For` 内的 `lock (map)` → `ConcurrentDictionary` + `Interlocked` | 未单独测量 | — | 32 并发下锁等待趋近 0 |
| 每文件 `Directory.Exists` + `CreateDirectory` → `HashSet` 缓存已建目录 | 未单独测量 | — | O(文件数) → O(目录数) |
| 日志逐行 `AppendText` + `ScrollToEnd` → 100 ms 合并刷新 | 未单独测量 | — | 帧率个位数 → 60 fps |
| 切页重建整棵视觉树 → 4 页常驻 + 切 `Visibility` | 未单独测量 | — | 50–150 ms → < 5 ms |
| 选窗弹层预构造 N 个 Grid → `ItemTemplate` 虚拟化 | 未单独测量 | — | 200–500 ms → < 50 ms |
| 恢复静音 O(N) 次 COM 初始化 → 1 次枚举批量匹配 | 未单独测量 | — | O(N) → O(1) |
| 后台任务占用线程池阻塞等待 → `async` / `LongRunning` | 未单独测量 | — | 消除线程池饥饿 |
| 进度 JSON 手工字符串解析 → `System.Text.Json` | 未单独测量 | — | 消除隐式协议脆弱性 |
| `DropShadowEffect` 每卡片每 hover 新建实例 | 未单独测量 | — | 消除掉帧风险 |
| Python 探测全递归（`AllDirectories`）→ `TopDirectoryOnly` + 缓存 | 未单独测量 | — | 设置页「指定」1–3 s → < 100 ms |

---

## 3. 目标指标

### 3.1 分场景目标（全部可测量）

| # | 场景 | 当前（实测） | 方案 A/B 目标 | 方案 C 目标（全 Rust 重写） | 测量方法 |
|---|---|---|---|---|---|
| 1 | **单文件媒体探测** | 145.75 ms | **1–3 ms** | 1–3 ms | `probe.ffprobe.perfile.ms` → 改名为 `probe.inproc.perfile.ms` |
| 2 | **10k 视频扫描 · 32 核** | 45.5 s | **5–10 s** | 5–10 s | 端到端计时（真机大素材库） |
| 3 | **10k 视频扫描 · 4 核** | 6.07 min | **25–50 s** | 25–50 s | 同上（可用 CPU 亲和性模拟） |
| 4 | **冷启动到窗口可交互** | 274.58 ms 阻塞（最坏 16 s） | **< 100 ms** | < 100 ms | `startup.ToolLocator.LocateAll.ms` + 手动 `Stopwatch` 打点 |
| 5 | **老板键重绑 · 10 条记录** | 292.66 ms（仅枚举） | **< 40 ms** | < 40 ms | `window.EnumTopLevel.x10records.ms` |
| 6 | **日志 · 5000 行** | 1,507.31 ms | **< 60 ms** | < 60 ms | `log.AppLog.write.5000lines.ms` |
| 7 | **扩展名判定 · 1M 次** | 43.27 ms | **< 10 ms** | < 10 ms | `lookup.ArrayIndexOf.1M.ms` → 替换为 `lookup.HashSet.1M.ms` |
| 8 | **目录枚举 · 10k 文件** | 16.91 ms | **< 10 ms** | < 10 ms | `enum.twoPass.10k.ms` → `enum.onePass.10k.ms` |
| 9 | **设置保存** | 29.62 ms | **< 8 ms** | < 8 ms | `settings.Save.ms` |
| 10 | **切页延迟** | 50–150 ms（推算） | **< 20 ms** | < 20 ms | 新增场景：`ui.Navigate.ms` |
| 11 | **产物体积** | 665,720 B | **≤ 700 KB** | 待定（+ 运行时？） | 文件大小 |
| 12 | **内存占用（空闲 / 扫描 10k）** | 待采集 | **不退化** | 待定 | 新增场景：`mem.Idle.mb` / `mem.Scanning.mb` |

### 3.2 三条「不得退化」的守则

性能优化最容易的失误是「一边优化一边引入新退化」。因此除上表外，三条硬约束：

1. **UI 响应性不得退化**：任何单次 UI 线程阻塞 > 50 ms 的操作必须移出 UI 线程或去抖。验收方式：`DispatcherTimer` 打点 + 手动操作录屏检查掉帧。
2. **正确性不得退化**：探测结果（宽高 / 旋转 / 分类）与 ffprobe 的一致性必须 **≥ 99.5%**。这是热点 1 改造的**硬门槛** —— 换探测实现最大的风险就是「快了但识别错了」。
3. **产物与部署不得退化**：`dist` 内仍只有 `素材工作台.exe` + `scripts\` + 2 个 txt；不引入需要用户额外安装的运行时；`requireAdministrator` 与单文件发布保持不变。

### 3.3 目标指标的达成路径

```
热点 1（96% 收益来源）  → 方案 B（C# + Media Foundation）可拿 80%，方案 A（+ Rust cdylib）拿 100%
热点 2（8.2×）          → 纯 C# 重构，无需换语言
热点 3（275ms → <5ms）  → 纯 C# 异步化，无需换语言
热点 4（25×）           → 纯 C# 缓冲写入，无需换语言
热点 5（4×）            → 纯 C# 去抖 + File.Replace，无需换语言
其余 14 项              → 全部是算法/API 选择，纯 C# 即可
```

**上表里没有任何一项的收益需要「换语言」才能拿到。** 这是 §4 判断的依据。

---

## 4. 关键判断：Rust 重写能解决什么、不能解决什么

### 4.1 逐瓶颈对照

| 瓶颈 | 实测根因 | 换成 Rust 能改善吗 | 为什么 |
|---|---|---|---|
| 单文件探测 145.75 ms | 139.98 ms 是 `CreateProcess` + DLL 加载 | ❌ **不能**（如果仍每文件起进程） | `CreateProcess` 是内核操作，调用方语言无关。Rust 写的 `probe.exe` 启动约 5–15 ms，能把 145.75 → ~20 ms（**7×**），但**远不如进程内调用**（1–3 ms）。 |
| 10k 视频扫描 45.5 s | 同上 × 10,000 / 32 并行 | ❌ 不能 | 同上。**换成 Rust 但保留「每文件一进程」的架构，收益上限只有 7×；改成进程内则无论 C# 还是 Rust 都能拿 48–145×。** |
| 老板键重绑 292.66 ms | 10 次全量 `EnumWindows` + 逐窗口 `SendMessageTimeout` | ❌ 不能 | 成本在 Win32 API 调用次数与 `SendMessageTimeout` 的跨进程等待上，与语言无关。 |
| 启动阻塞 274.58 ms | 2 次 `CreateProcess` 同步等待 | ❌ 不能 | 同上。Rust 版 `--version` 也要起进程（除非改成库调用，那 C# 也能做）。 |
| 日志 1,507 ms / 5000 行 | 每行开/关文件 + `CreateDirectory` + 全局锁 | ❌ 不能 | 文件 IO 与锁，与语言无关。Rust 写同样的代码一样慢。 |
| 设置保存 29.62 ms | 4 次文件操作（tmp→bak→copy→delete） | ❌ 不能 | 文件 IO。`File.Replace` 在 C# 里一样可用。 |
| 扩展名判定 43.27 ms / 1M | `Array.IndexOf` 线性查找 | ❌ 不能 | **纯算法**。换 `HashSet` 在 C# 里立刻拿到 6.7×，Rust 拿到的也是同样的 6.7×（常数因子差异在 1M 次量级下 < 2×，且这里是 O(n)→O(1) 的算法改进）。 |
| 目录枚举 16.91 ms / 10k | 枚举两遍 | ❌ 不能 | **纯 API 选择**。 |
| 切页 50–150 ms | WPF 视觉树重建 | ⚠️ **可能更差** | Rust 自绘 UI 的视觉树更轻，但要自己实现虚拟化、布局缓存 —— 而 C# 只需把 `Child` 赋值改成 `Visibility` 切换，**1 行改动**。 |
| UI 渲染（滚动、动画） | WPF 软件/硬件合成 | ⚠️ 取决于工具箱 | egui/iced 的即时模式渲染在滚动长列表时通常**不如** WPF 的 `VirtualizingStackPanel` 成熟。 |
| 内存占用 | WPF + .NET 运行时（约 80–150 MB） | ✅ **能**（Rust 可到 10–30 MB） | **这是 Rust 唯一确定的优势。** 但本项目是常驻后台的桌面工具，内存不是瓶颈（用户没抱怨过）。 |

**结论：14 个瓶颈里，0 个的根因是「C# 比 Rust 慢」。**

### 4.2 全量重写的真实成本

按「1 名同时熟悉 Rust 与 Win32/WPF 的资深工程师」估算：

| 模块 | 对应现有代码 | 工期 |
|---|---|---|
| `mt-core`（路径/日志/设置/进程） | `MediaTools.Core` 1,590 行 | 1–1.5 周 |
| `mt-platform`（Win32 互操作） | `Win32.cs` 1,172 行 + `TrayIconManager` 374 行 + `AudioSessionManager` 409 行 | 3–4 周 |
| `mt-probe`（媒体探测） | 现在依赖 ffprobe | 1–2 周 |
| `mt-sorter`（素材整理） | `SorterService` 616 行 + `SorterModels` 107 行 | 1 周 |
| `mt-resolve`（剪映→达芬奇） | `DraftDiscovery` 150 + `ResolveConversion` 178 + `ResolveModels` 64 | 1 周 |
| `mt-bosskey`（老板键） | `BossKeyService` 535 + 模型 693 行 | 1.5–2 周 |
| **`mt-ui`（4 个页面 + 设计系统重建）** | **`Themes/*.xaml` 3,025 行 + `Views/*.cs` 1,601 行 + `MainWindow` 440 行** | **8–16 周** |
| 联调 + 回归 | — | 3–4 周 |
| **合计** | 12,313 行 | **4.5–7 个月** |

**其中 UI 层占 60–70% 的工作量。** 而且这部分不是「搬移」而是「重建」—— 因为 Rust 生态里**没有**能对应现有设计系统的工具箱（见 §5.3）。

### 4.3 收益对比

| | 方案 B（3 天，纯 C#） | 方案 C（4.5–7 个月，全 Rust） |
|---|---|---|
| 10k 视频扫描（32 核） | 45.5 s → 8–15 s | 45.5 s → 8–15 s |
| 单文件探测 | 145.75 → 3–8 ms | 145.75 → 1–3 ms |
| 老板键重绑 | 292.66 → < 40 ms | 292.66 → < 40 ms |
| 冷启动 | 274.58 → < 5 ms | 274.58 → < 5 ms |
| 内存占用 | 不变（80–150 MB） | **改善（10–30 MB）** |
| UI 观感 | 不变（保持 Win11 Fluent） | **回退** |
| 测试覆盖 | 可顺手补 15 个纯逻辑单测 | 从 0 开始（重写后同样是 0） |
| 6 处历史 bug 的根因知识 | 保留在注释里 | **丢失** |

**方案 C 相比方案 B 的净收益：内存占用改善 + 单文件探测快 2–5 ms。**
**方案 C 相比方案 B 的净成本：4.5–7 个月工期 + UI 观感回退 + 知识资产丢失。**

### 4.4 Rust 真正适合的位置（这是重点）

**不是「用 Rust 重写这个项目」，而是「用 Rust 替换掉那 3.9% 之外的东西」——具体说，替换「每文件一进程」这个架构。**

Rust 在这里有三个**真实**优势，是 C# 拿不到的：

1. **零运行时、极低进程启动开销**：一个 Rust 静态链接的 `probe.exe` 启动约 5–15 ms，而 ffprobe.exe（Gyan full build）是 139.98 ms。**直接替换 ffprobe 就能拿到 7×**，且顺带**去掉用户安装 100 MB+ ffmpeg 的负担**。
2. **可以编译成 cdylib 被 C# 直接 P/Invoke 调用**：这就消除了进程边界，单文件降到 1–3 ms。Rust 的 C ABI 导出稳定、无 GC、无运行时初始化 —— 比 C# 自己 P/Invoke Media Foundation 更可控（MF 的 COM 接口数量大、`MFCreateSourceReader` 的属性协商代码量不小）。
3. **格式覆盖可控**：`mp4parse`（Mozilla 出品，Firefox 在用）+ `symphonia` + `matroska` 覆盖 MP4/MOV/MKV/WebM/AVI 等主流容器；不支持的疑难格式回落到 ffprobe。**且这两个 crate 是纯 Rust、零 C 依赖**，编译出的是一个自包含 DLL。

**所以推荐方案 A：保留 C#/WPF 主程序，用 Rust 写一个 `mtprobe` cdylib 承担媒体探测内核。**

---

## 5. 基于 Rust 的重写方案（按要求完整给出）

> 本节按你的要求给出完整的 Rust 方案。**但请注意**：§5.1 的「模块范围」与 §5.3 的「关键改造点」中有相当一部分是**无论用不用 Rust 都必须做**的（标记为 ⚪），真正因为「用 Rust」而产生的额外工作标记为 🔴。

### 5.1 需要重写的模块范围

#### 分类 A · 无论是否用 Rust 都必须改造（⚪ 与语言无关）

| 模块 | 现状 | 改造内容 |
|---|---|---|
| `SorterService.Probe` | 每文件一进程调 ffprobe | 抽象 `IMediaProbe`，实现「进程内探测 + ffprobe 兜底」 |
| `BossKeyService.RebindByRule` | O(记录 × 窗口) 次枚举 | 一次枚举 + 内存匹配 |
| `App.OnStartup` / `ToolLocator` | UI 线程同步探测 | 探测异步化 + 超时收紧 + 缓存 |
| `AppLog` | 每行开/关文件 + 全局锁 | 单例缓冲 writer + 异步队列 |
| `SettingsStore` / 视图设置回写 | 每击键写盘 29.62 ms | 去抖 + `File.Replace` |
| `MediaEnumerator`（`SorterService.Enumerate`） | 两遍枚举 + 线性扩展名查找 | `EnumerateFileSystemInfos` + `HashSet` |
| `MainWindow.Navigate` | 切页重建视觉树 | 4 页常驻 + 切 `Visibility` |
| `AudioSessionManager.RestoreMute` | O(N) 次 COM 初始化 | 1 次枚举批量匹配 |

**这 8 项是「性能改造的全部实质内容」，合计约 3 天工作量（方案 B）。**

#### 分类 B · 只有选 Rust 才需要重写（🔴 语言相关）

| 模块 | 现有代码 | 是否建议重写 |
|---|---|---|
| `MediaTools.Core`（10 文件 1,590 行） | AppPaths / AppLog / Platform / Settings / Shell / Theme | ⚠️ 只有在全量重写时才动 |
| `MediaTools.Modules`（14 文件 4,670 行） | Sorter / Resolve / BossKey | ⚠️ 同上 |
| **`MediaTools.App`（14 文件 6,053 行）** | MainWindow / 4 个 View / 6 个资源字典 | ❌ **强烈不建议**（见 §5.3） |
| 3 个 Python 脚本（2,344 行） | 剪映解密 / XML 生成 / 素材分类 | ⚠️ 可单独用 Rust + PyO3 或纯 Rust CLI 替换，但**不是当前瓶颈**（每批调用一次，不是每文件） |

### 5.2 整体架构设计

#### 5.2.1 推荐架构（方案 A）：C# 主程序 + Rust 探测内核

```
┌──────────────────────────────────────────────────────────────────────┐
│  素材工作台.exe（C# / .NET 10 / WPF）  ← 保持不变                     │
│  ├─ App / MainWindow / 4 个 View / Themes/*.xaml                      │
│  │   · Mica / 系统强调色 / PerMonitorV2 / 托盘 / 热键 / 无障碍         │
│  │   · 全部保留，零改动                                                │
│  └─ Modules/Sorter                                                 │
│      └─ IMediaProbe ◄──────── 抽象接口（新增）                        │
│           ├─ RustProbe          ← P/Invoke 调 mtprobe.dll（首选）     │
│           ├─ MediaFoundationProbe ← 纯 C#，零依赖（备选/兜底）         │
│           └─ FfprobeProbe       ← 保留，覆盖疑难格式                   │
└────────────────────┬─────────────────────────────────────────────────┘
                     │  C ABI（extern "C"），无 COM、无 GC
                     ▼
┌──────────────────────────────────────────────────────────────────────┐
│  mtprobe.dll（Rust cdylib，约 1–2 MB，静态链接，零运行时依赖）        │
│  ├─ 导出：mt_probe(path: *const c_char, out: *mut MtProbeResult) -> i32 │
│  │        mt_probe_many(paths, n, out, n_out)  ← 批量，一次调用 N 个文件 │
│  │        mt_probe_free(out)                                           │
│  ├─ 容器解析：mp4parse（MP4/MOV/M4V）· matroska（MKV/WebM）·           │
│  │            symphonia（AVI/WAV/FLAC…）                               │
│  ├─ 旋转元数据：QuickTime matrix / MKV ProjectionPoseRoll /            │
│  │              Display Matrix side data                               │
│  └─ 返回：{ ok, width, height, rotation, duration_ms, container, err } │
└──────────────────────────────────────────────────────────────────────┘
```

**为什么用 C ABI 而不是 COM / C++ 互操作**：`extern "C"` 是唯一跨语言稳定的 ABI；不需要 COM 注册（部署简单，单文件 DLL 拷到 `dist\` 即可）；C# 侧只需 3 个 `[DllImport]`。

**为什么提供批量接口 `mt_probe_many`**：进一步摊薄 P/Invoke 与文件打开的固定成本（虽然进程内单次已是 1–3 ms，但批量可再降 30–50%）。

#### 5.2.2 如果坚持全量重写（方案 C）的架构

```
meditools/                          (cargo workspace)
├─ Cargo.toml                       [workspace] members = [...]
├─ rust-toolchain.toml              固定工具链版本
├─ crates/
│  ├─ mt-core/        ← MediaTools.Core      路径/日志(tracing)/设置(serde+toml)/进程
│  ├─ mt-platform/    ← Win32.cs + 托盘 + 音频   windows-rs
│  ├─ mt-probe/       ← 新增                    mp4parse + symphonia + matroska
│  ├─ mt-sorter/      ← SorterService          扫描/分类/报告
│  ├─ mt-resolve/     ← DraftDiscovery + ResolveConversion
│  ├─ mt-bosskey/     ← BossKeyService         windows-rs + Win32_Media_Audio
│  ├─ mt-ui/          ← Themes/*.xaml + Views/*.cs  ★ 最大风险区
│  └─ mt-app/         ← App.cs + MainWindow      bin 入口
└─ tools/
   └─ perf-baseline/  ← 性能基线（保持 C# 版本，或改成 Rust + criterion）
```

依赖关系（cargo 强制单向，比 MSBuild 更严格）：

```
mt-app → mt-ui → mt-core
       → mt-sorter ─┐
       → mt-resolve ├→ mt-probe → mt-platform → mt-core
       → mt-bosskey ┘
```

### 5.3 关键改造点

#### ⚪ 改造点 1 · 媒体探测进程内化（**唯一真正重要的一项**）

无论选 C# 还是 Rust，这是 96% 收益的来源。

```csharp
// 新增：Modules/Sorter/Probing/IMediaProbe.cs
public interface IMediaProbe
{
    /// <summary>探测单个文件。返回 false 表示该实现不支持，由上层回落下一个实现。</summary>
    bool TryProbe(string path, out MediaProbeResult result);
    string Name { get; }
}

public struct MediaProbeResult
{
    public int Width;
    public int Height;
    public int Rotation;
    public long DurationMs;
    public string Container;
}
```

```csharp
// 新增：Modules/Sorter/Probing/RustProbe.cs —— P/Invoke 到 mtprobe.dll
internal static class RustProbeNative
{
    private const string Dll = "mtprobe";

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Ansi)]
    internal struct MtProbeResult
    {
        public int Ok;
        public int Width;
        public int Height;
        public int Rotation;
        public long DurationMs;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string Container;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string Error;
    }

    // 注意：CA2101 要求显式指定 CharSet/精确封送，这里刻意写全
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Ansi,
        ExactSpelling = true, EntryPoint = "mt_probe")]
    internal static extern int Probe(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string path,
        ref MtProbeResult result);
}
```

```csharp
// SorterService.Probe 改造后（保留 ffprobe 作为兜底）
private static void Probe(MediaFile file, ProbeChain chain)
{
    MediaProbeResult r;
    if (chain.TryProbe(file.Path, out r))
    {
        file.Width = r.Width;
        file.Height = r.Height;
        file.Rotation = r.Rotation;
    }
    else
    {
        // 疑难格式：回落到 ffprobe（原来的实现，一行不改地保留）
        FfprobeFallback(file, chain.FfprobePath);
    }

    int width = file.Width, height = file.Height;
    if (Math.Abs(file.Rotation) % 180 == 90) { int t = width; width = height; height = t; }
    if (width <= 0 || height <= 0) file.Category = MediaOrientation.Unknown;
    else if (width > height) file.Category = MediaOrientation.Horizontal;
    else if (height > width) file.Category = MediaOrientation.Vertical;
    else file.Category = MediaOrientation.Square;
}
```

**验收门槛**：探测结果与 ffprobe 的一致性 **≥ 99.5%**（用同一批素材双跑对比）。这条不达标就不上线 —— 「快了但认错了」比慢更糟。

#### ⚪ 改造点 2 · 老板键重绑一次枚举（8.2×）

```csharp
// BossKeyService.RebindByRule：把「每条记录一次枚举」改成「一次枚举 + 内存匹配」
public void RebindByRule(string reason, out int rebound, out int dropped)
{
    rebound = 0; dropped = 0;
    lock (_sync)
    {
        if (_state.BoundWindows == null || _state.BoundWindows.Count == 0) return;

        // ★ 关键：整个方法只枚举一次窗口（实测 35.82 ms），
        //   而不是每条记录枚举一次（10 条 = 292.66 ms）
        List<WindowSnapshot> candidates =
            Win32.GetTopLevelWindowSnapshots(IntPtr.Zero, includeHidden: true, requireTitle: false);
        // 按 ProcessId 建索引，后续匹配 O(1) 定位候选
        Dictionary<int, List<WindowSnapshot>> byPid = BuildProcessIndex(candidates);
        ...
    }
}
```

#### ⚪ 改造点 3–8 · 其余 6 项（异步化 / 缓冲日志 / 去抖 / HashSet / 一遍枚举 / 页面常驻）

见 `docs/ACTION-PLAN.md` §第 2 批与 §第 3 批，均已有具体补丁。

#### 🔴 改造点 9 · Rust `mtprobe` cdylib（只有选 Rust 才有）

```rust
// crates/mt-probe/src/lib.rs
use std::ffi::{c_char, CStr};
use std::os::raw::c_int;

#[repr(C)]
pub struct MtProbeResult {
    pub ok: c_int,
    pub width: c_int,
    pub height: c_int,
    pub rotation: c_int,
    pub duration_ms: i64,
    pub container: [c_char; 32],
    pub error: [c_char; 256],
}

/// 探测单个媒体文件的宽高与旋转。
/// 返回 0 = 成功；-1 = 不支持该容器（调用方应回落到 ffprobe）；-2 = 文件不可读。
#[no_mangle]
pub unsafe extern "C" fn mt_probe(path: *const c_char, out: *mut MtProbeResult) -> c_int {
    if path.is_null() || out.is_null() { return -2; }
    let path = match CStr::from_ptr(path).to_str() {
        Ok(p) => p,
        Err(_) => return -2,
    };
    // 按扩展名分派到 mp4parse / matroska / symphonia；
    // 全失败则返回 -1，由 C# 侧回落 ffprobe。
    probe_dispatch(path, &mut *out)
}

/// 批量探测：一次 FFI 调用处理 N 个文件，摊薄边界成本。
#[no_mangle]
pub unsafe extern "C" fn mt_probe_many(
    paths: *const *const c_char, n: usize, out: *mut MtProbeResult,
) -> c_int { /* ... */ }
```

`Cargo.toml` 关键配置：

```toml
[package]
name = "mtprobe"
version = "0.1.0"
edition = "2021"

[lib]
crate-type = ["cdylib"]          # 只产出 DLL，供 C# P/Invoke

[profile.release]
opt-level = 3
lto = true                       # 链接时优化，体积与速度双收益
codegen-units = 1
panic = "abort"                  # 不展开 panic，二进制更小、无 unwinding 运行时
strip = true                     # 去掉符号，DLL 约 1–2 MB

[dependencies]
mp4parse = "0.17"                # MP4 / MOV / M4V（Mozilla，Firefox 在用）
matroska = "0.25"                # MKV / WebM
symphonia = { version = "0.5", default-features = false, features = ["avi", "wav"] }
```

**注意**：`panic = "abort"` 是刻意的 —— 跨 FFI 边界展开 panic 是未定义行为；Rust 侧所有可能的 panic 点都要用 `catch_unwind` 或 `Result` 显式处理，绝不能让它穿过 `extern "C"` 边界。

#### 🔴 改造点 10 · UI 层（**这是全量重写的最大风险，必须单独说**）

现有 UI 的构成与 Rust 生态的对应关系：

| 现有能力 | 实现 | Rust 生态对应 | 差距 |
|---|---|---|---|
| Mica 背板 | `DwmSetWindowAttribute(DWMWA_SYSTEMBACKDROP_TYPE=38)` + 窗口背景透明 + 版本守卫 | `windows-rs` 可直接调同一 API | ⚠️ 可做，但要自己写「不支持时回落不透明底色」的逻辑 |
| 深色标题栏 | `DWMWA_USE_IMMERSIVE_DARK_MODE=20` | `windows-rs` | ✅ 可做 |
| Win11 圆角 | `DWMWA_WINDOW_CORNER_PREFERENCE=33` | `windows-rs` | ✅ 可做 |
| **跟随系统强调色** | 读注册表 + ABGR 解析 + 对比度校正 + 派生 7 支画笔 / 3 个渐变 / 1 个阴影 | `windows-rs` 读注册表 + 手写色彩运算 | ⚠️ 可做，但 egui/iced/slint **没有**这套令牌体系，要全部自建 |
| **Fluent 控件模板** | `Controls.xaml` 1,226 行：Button 的 hover/press/focus 三态 + `Segmented` + `ToggleSwitch`(40×20 滑块动画) + `ComboBox` 弹出层 + `ScrollBar` 窄条 + `GridView` 表头 | egui/iced 自带控件外观与 Win11 Fluent **差异很大** | ❌ **这是最大的坑**。要逐控件自绘才能接近现有观感 |
| 布局与样式令牌 | `Tokens.xaml` 208 行（字体/字号/间距/圆角/尺寸/动效）+ `Layout.xaml` 1,194 行 | 自建 | ⚠️ 可移植为 Rust 常量 + 主题结构体 |
| 表格虚拟化 | WPF `VirtualizingStackPanel`（成熟） | 需自己实现或依赖 `egui_extras::TableBuilder` | ⚠️ egui 的表格在万行级需手动调优 |
| **中文输入法（IME）** | WPF 原生支持 | egui 的 IME 支持不完整；iced 尚可 | ❌ 中文环境下是硬伤 |
| **无障碍（UIA）** | `AutomationProperties.Name` → UIA 树 | egui **基本没有** UIA 支持 | ❌ 读屏软件会失效 |
| 高 DPI（PerMonitorV2） | Windows 自动缩放 + `WM_DPICHANGED` | 自绘 UI 要自己按 DPI 缩放 | ⚠️ 需处理 |
| 托盘图标 | WinForms `NotifyIcon` | `tray-icon` crate | ✅ 可做 |
| 全局热键 | `RegisterHotKey` + `WM_HOTKEY` | `global-hotkey` crate | ✅ 可做 |
| 文件夹选择对话框 | WinForms `FolderBrowserDialog` | `rfd` crate | ✅ 可做 |
| WASAPI 会话静音 | COM 互操作 `ISimpleAudioVolume` | `windows` crate 的 `Win32_Media_Audio` feature | ⚠️ 可做，但接口声明要重写 |
| 跨进程托盘图标隐藏 | 读 Explorer 内存 + `TB_HIDEBUTTON` | 同样用 `windows-rs` + `ReadProcessMemory` | ⚠️ 可做 |

**结论**：Win32 那一半 Rust 都能做（`windows-rs` 覆盖完整）；**卡在 Fluent 控件观感、IME、无障碍这三块** —— 它们共同构成「Win11 原生观感」的绝大部分体验，而 Rust 生态目前**没有**能直接替代 WPF + 自建设计系统的方案。可选路径：

- `windows-rs` + WinUI3（COM）→ WinUI3 的 Rust 绑定**不成熟**，社区实践极少，风险极高；
- `egui` / `iced` / `slint` → 跨平台自绘，**没有** Mica / 系统强调色 / Fluent 模板，观感明显回退；
- `tauri` → UI 是 HTML/CSS，等于把 UI 换成 Web，**与「用 Rust 重写」的初衷无关**，且内存占用比 WPF 更高。

### 5.4 工作量与风险（方案 C）

| 项 | 估算 |
|---|---|
| 工期（单人，熟悉 Rust + Win32） | **4.5–7 个月** |
| 其中 UI 层 | 8–16 周（60–70%） |
| 期间主分支 | 功能冻结或双线维护（双线 = 成本 ×1.6） |
| 回归安全网 | 当前 0 测试，重写后同样 0 —— **没有网** |
| 预期收益（相对方案 B） | 内存 80–150 MB → 10–30 MB；单文件探测再快 2–5 ms |
| 预期损失 | UI 观感回退（Mica 回落逻辑、Fluent 控件、IME、无障碍）· 6 处历史 bug 的根因知识丢失 · Python 脚本仍需保留（剪映解密依赖剪映原生 ABI，不在重写范围） |

---

## 6. 推荐方案（三档，含取舍）

### 方案 A（**推荐**）· C# 定向优化 + Rust 探测内核

| 阶段 | 内容 | 工期 | 预期收益 |
|---|---|---|---|
| **阶段 1** | 8 项纯 C# 优化（探测抽象 + 进程内探测先用 Media Foundation + 其余 7 项） | **3 天** | 10k 视频 45.5 s → 8–15 s；冷启动 275 ms → < 5 ms；重绑 293 ms → < 40 ms；日志 1507 ms → < 60 ms |
| **阶段 2** | Rust `mtprobe` cdylib 替换探测内核（仅当阶段 1 的 MF 覆盖率 < 99.5% 时才做） | **1–2 周** | 单文件 3–8 ms → **1–3 ms**；**去掉 ffmpeg 依赖**（用户少装 100 MB+） |
| 阶段 3（可选） | 若团队适应 Rust 且 Python 脚本成为瓶颈，再迁 `sort_selected_folder_by_orientation.py` | 1–2 周 | 准确模式抽帧提速 |

**为什么推荐**：拿到全部性能收益（与方案 C 相同），UI 零风险，工期从 4.5–7 个月降到 3 天 + 1–2 周；且 Rust 只用在其真正有优势的地方（零运行时、可作 cdylib、容器解析 crate 成熟）。

### 方案 B · 纯 C# 定向优化

3 天拿到约 80% 的收益（单文件探测 3–8 ms 而非 1–3 ms），零新工具链、零新依赖。**如果目标只是「把性能问题解决」，这是最划算的。**

### 方案 C · 全部用 Rust 重写

只有在满足以下**全部**条件时才值得：

1. 有明确的**跨平台**或 **headless（无 GUI 服务化）** 需求 —— 这是 WPF 做不到、Rust 能做到的；
2. 内存占用是**硬约束**（如要嵌到别的进程里）；
3. 有 4.5–7 个月的人力，且接受期间功能冻结；
4. 接受 UI 观感回退，或愿意投入额外时间用 `windows-rs` 手搓 Fluent 控件（那工期还要再加 2–3 个月）；
5. 先补齐测试网（否则重写过程无法验证正确性）。

**当前项目不满足其中任何一条**：它是 Windows-only 的桌面工具，内存不是瓶颈，团队规模看起来是 1–2 人，且 UI 观感是本项目的核心资产之一（3,025 行设计系统 + 72×2 主题 Key + 构建时校验脚本）。

---

## 7. 性能对比验证的测试方法

### 7.1 已交付的基线工具

`tools/perf-baseline/` —— **独立于 `MediaTools.sln` 的控制台工程**（不参与主构建，不影响 `build.ps1` 产物）：

```
tools/perf-baseline/
├─ PerfBaseline.csproj     引用 MediaTools.Core + MediaTools.Modules（测真实代码路径）
├─ Program.cs              14 个场景，中位数统计，key=value 输出（可直接 diff）
└─ BASELINE-2026-10-15.md  改造前的对照基准（已采集）
```

**关键设计**：

- **测真实代码路径**而不是等价重写 —— 直接调 `AppLog.Info` / `ToolLocator.LocatePython` / `SettingsStore.Save` / `Win32.GetTopLevelWindows`，所以测的是**项目的实现**而不是我的近似实现；
- **中位数统计**（每个场景预热 1–2 次，采集 3–20 次）—— 抗离群，比平均值更能反映体感；
- **`key=value` 输出** —— 两次运行的输出可以直接 `diff`；
- **自带合成数据生成**（20 个 1080p 测试视频 + 200 目录 × 50 文件目录树），所以换台机器也能跑。

运行：

```powershell
dotnet run --project tools\perf-baseline -c Release
```

### 7.2 采集规程（保证可比性）

性能对比最容易的失误是「两次采集的条件不一样」。规程：

| 要求 | 原因 |
|---|---|
| **同一台机器、同一电源模式**（插电、高性能） | CPU 频率与降频策略直接影响进程启动耗时 |
| **两次采集之间不升级 ffprobe / Python** | 进程类场景的耗时随外部工具版本变化 |
| **关闭其他重负载**（IDE 索引、杀软全盘扫描、Docker） | 进程创建与文件 IO 对干扰极敏感 |
| **每个场景至少 3 次采集，取中位数** | 单次采集会被偶发 IO 抖动污染 |
| **改造前后各跑一次完整基线，保存原始输出** | 便于事后复核，而不是只看结论表 |
| **同时记录 CPU 核数** | 并行场景（探测）的耗时与核数强相关；换机器必须重采 |

### 7.3 分场景验证矩阵

| 场景 | 采集方式 | 改造前 | 验收阈值 | 判定 |
|---|---|---|---|---|
| 单文件探测 | `probe.*.perfile.ms` | 145.75 ms | ≤ 8 ms（方案 B）· ≤ 3 ms（方案 A） | 硬指标 |
| 10k 视频扫描 | 端到端计时（真机大素材库） | 45.5 s（32 核） | ≤ 15 s（方案 B）· ≤ 10 s（方案 A） | 硬指标 |
| 冷启动阻塞 | `startup.ToolLocator.LocateAll.ms` | 274.58 ms | ≤ 10 ms | 硬指标 |
| 老板键重绑 | `window.EnumTopLevel.x10records.ms` | 292.66 ms | ≤ 40 ms | 硬指标 |
| 日志 5000 行 | `log.AppLog.write.5000lines.ms` | 1,507.31 ms | ≤ 60 ms | 硬指标 |
| 扩展名判定 | `lookup.HashSet.1M.ms` | 43.27 ms（Array） | ≤ 10 ms | 硬指标 |
| 目录枚举 | `enum.onePass.10k.ms` | 16.91 ms（两遍） | ≤ 10 ms | 硬指标 |
| 设置保存 | `settings.Save.ms` | 29.62 ms | ≤ 8 ms | 硬指标 |
| 产物体积 | 文件大小 | 665,720 B | ≤ 700 KB | **不得退化** |
| 探测正确性 | 与 ffprobe 双跑对比同一批素材 | 100%（基线） | **≥ 99.5%** | **硬门槛** |
| UI 响应性 | 手动操作 + 录屏，检查有无 > 50 ms 卡顿 | — | 无新增卡顿 | **不得退化** |
| 内存占用 | 新增场景 `mem.Idle.mb` / `mem.Scanning.mb` | 待采集 | 不退化 | 不得退化 |

### 7.4 端到端验证（必做，基线工具测不到）

基线工具测的是**单元级**耗时，但用户感知的是**端到端**。必做的端到端验证：

| 用例 | 素材规模 | 验收 |
|---|---|---|
| 素材整理 · 快速模式 | 10,000 个混合素材（视频 + 图片 + RAW） | 从点「开始整理」到完成 ≤ 90 s（32 核）；进度条连续走动不卡；「需人工确认」统计正确 |
| 素材整理 · 准确模式 | 500 个视频 | 准确模式仍可跑通；缺 OpenCV 时正确回退并写明原因 |
| 时间线转换 | 10 条剪映时间线（含 1 条加密草稿） | 输出 XML 与改造前逐字节一致（**这是最强的正确性证据**） |
| 老板键 | 绑定 10 个窗口，反复隐藏/恢复 20 次 | 单次隐藏 ≤ 200 ms；无窗口泄漏；静音恢复正确 |
| 启动 | 冷启动（清空文件系统缓存） | 出窗口 ≤ 1.5 s；可交互 ≤ 2 s |
| 主题切换 | 深浅色切换 10 次 + 3 个预设强调色 | 无硬编码色残留；无性能退化 |

**最强的一条**：**「时间线转换输出 XML 逐字节一致」** —— 这是比任何计时都可靠的正确性证据。同理，素材整理的 CSV 报告也应该逐字节可比（除了时间戳列）。

### 7.5 怎么识别「假提升」

性能优化常见的四类假象，逐条给出识别方法：

| 假象 | 表现 | 识别方法 |
|---|---|---|
| **测量偏差** | 「提升了 30%」，其实是这次机器更空闲 | 两次采集都记录 CPU 核数 + 采集时刻的负载；差异 < 20% 的指标视为噪声，不算提升 |
| **只优化了被测量的那一段** | 基线指标漂亮，但用户体感没变 | 必做 §7.4 的端到端用例 |
| **把成本转移到别处** | 扫描快了，但内存翻倍 / 首次运行更慢 | 基线增加 `mem.*.mb` 与「首次运行 vs 第二次运行」两组数据 |
| **用正确性换速度** | 探测快了 10×，但识别错误率从 0.1% 升到 5% | §7.3 的「探测正确性 ≥ 99.5%」是硬门槛；用同一批素材双跑对比 |

### 7.6 回归护栏（接进构建链）

建议在 `build.ps1` 之后加一步（不阻断构建，只报告）：

```powershell
# 在 build.ps1 末尾追加（可选，建议先只报告不阻断）
Write-Host "[5/5] 性能基线（仅供参考，不阻断构建）…" -ForegroundColor Cyan
& dotnet run --project (Join-Path $root 'tools\perf-baseline') -c Release |
    Tee-Object -FilePath (Join-Path $dist 'perf-report.txt')
```

配合 `tools/perf-baseline/BASELINE-2026-10-15.md` 的原始输出做 diff。等基线稳定后（连续 3 次采集差异 < 10%），再把「关键 8 项不得退化」升级为阻断式门禁。

---

## 8. 风险与权衡

### 8.1 逐项风险

| # | 风险 | 触发场景 | 缓解 | 权衡 |
|---|---|---|---|---|
| R1 | **换探测实现后识别错误率上升** | Rust/MF 对某些容器（ProRes MOV、AVCHD .mts、.rmvb、部分旋转元数据）支持不如 ffprobe | ① 探测结果与 ffprobe **双跑对比，一致性 ≥ 99.5%** 才上线；② **保留 ffprobe 兜底**（不支持就回落）；③ 报告里输出「本批有多少文件回落了」，让用户看得见 | 放弃了「彻底去掉 ffprobe 依赖」，换正确性保证 |
| R2 | **Rust cdylib 的 panic 穿过 FFI 边界** | Rust 侧未捕获的 panic 在 `extern "C"` 边界展开是 UB，会导致进程崩溃 | `panic = "abort"` + 所有导出函数用 `catch_unwind` 包住 + 返回错误码而非 panic | 放弃「Rust 侧简洁的错误处理」，换崩溃安全 |
| R3 | **Rust 工具链引入维护成本** | 团队不熟 Rust；CI 要加 `rustup` + `cargo build`；Windows 交叉编译配置 | 只在方案 A 的阶段 2 引入，且**只产出一个 DLL**（无 Cargo workspace、无多 crate 依赖）；DLL 提交到 `dist\`，构建链可选（不装 Rust 也能构建，只是没有加速） | 放弃「Rust 全程参与」，换「构建链可降级」 |
| R4 | **`mtprobe.dll` 需要与 exe 一起分发** | 单文件发布（`PublishSingleFile`）无法内嵌原生 DLL | ① 作为独立文件放 `dist\`（产物从 1 个文件变 2 个）；② 或改用 `AssemblyLoadContext` 从嵌入资源解压到临时目录（复杂）；③ 或**把探测退回纯 C# Media Foundation**（零额外文件） | **这是方案 A 阶段 2 的一个真实取舍**：要么接受 dist 多一个 DLL，要么放弃 Rust 只做纯 C# |
| R5 | **Media Foundation 覆盖率不足，阶段 1 目标达不到** | MF 对部分专业格式与 rotation 元数据的支持有限 | 阶段 1 先做「MF + ffprobe 兜底」，用真实素材库测覆盖率；覆盖率 < 99.5% 才启动阶段 2 的 Rust 方案 | 放弃了「一步到位」，换「按实测数据决定是否引入 Rust」 |
| R6 | **全量重写期间的双线维护** | 4.5–7 个月里旧版本还要修 bug（B01/B02/B03 这类缺陷是用户可感知的） | 若坚持方案 C，必须先完成 `docs/ACTION-PLAN.md` 的第 1 批（止血），否则两条线都要改同样的缺陷 | 放弃了「重写期间不动旧代码」，换「用户不会在重写期间骂人」 |
| R7 | **重写后同样没有测试网** | 当前 0 测试；重写从 0 开始，同样 0 | 重写前必须先补测试（15 个纯逻辑目标，报告 §5.6 已列出），作为「行为不变」的判据 | 放弃了「重写顺便重构测试」的幻想，换「先有网再动」 |
| R8 | **UI 观感回退不可逆** | Rust 生态无 Win11 Fluent 原生工具箱；egui/iced 的默认外观差距大 | 若必须重写 UI，只有两条路：`windows-rs` 手搓 Fluent 控件（+2–3 个月）或接受观感回退 | **这是方案 C 最不可接受的代价** |
| R9 | **优化引入新的「静默失败」** | 比如探测回落后没记录、日志缓冲后崩溃丢日志 | ① 回落必须记日志并在报告里计数；② 日志 writer 加 `ProcessExit` flush + 定时 flush（最多丢 1 个周期）；③ 每个优化项补一条单测 | 放弃了「零日志开销」，换「崩溃不丢日志」 |
| R10 | **基线工具本身成为维护负担** | 它引用了 `MediaTools.Core/Modules`，接口变更会连带改它 | 它只调用公开 API，且不加入 `sln`；接口变更时编译失败会立刻暴露，不会静默失效 | 放弃了「基线工具完全独立」，换「测真实代码路径」 |
| R11 | **基线数据的机器相关性** | 进程启动开销（139.98 ms）在不同机器/杀软环境下差异可达 3–5× | 规程要求「同一台机器前后对比」；结论表里明确标注采集环境 | 放弃「跨机器可比的绝对值」，换「同机可比」 |
| R12 | **过度优化非瓶颈项** | 例如花时间优化扩展名查找（43 ms / 1M 次，实际只占扫描总时间的 < 1%） | 用**基线数据排序**决定优先级：热点 1 占扫描总时间 96%，其余全部加起来 < 4%。**先做热点 1，其余顺手做** | 放弃了「全面优化」的满足感，换「投入产出比」 |

### 8.2 三个关键权衡

**权衡 A · 性能收益的 96% 集中在「消除进程边界」这一件事上**

`probe.ffprobe.perfile` 的 96% 是 `CreateProcess`。所以：
- **做这一件事** → 拿到 48–145×（单文件 145.75 ms → 1–3 ms）
- **不做这一件事**，只做其余 13 项 → 扫描总耗时改善有限（其余项加起来占 < 4%），但**冷启动、老板键、日志、设置保存这些用户每天感知的项会明显变好**

结论：**热点 1 优先级最高，但其余项不能不做** —— 它们影响的是「日常手感」而不是「批量吞吐」，用户对前者的敏感度更高。

**权衡 B · 引入 Rust 的收益 vs 构建链复杂度**

| | 纯 C#（MF） | C# + Rust cdylib |
|---|---|---|
| 单文件探测 | 3–8 ms | 1–3 ms |
| 去掉 ffmpeg 依赖 | ❌ 仍需（兜底） | ⚠️ 可减少依赖（兜底仍需要） |
| 新工具链 | 无 | Rust 1.7x + cargo |
| 构建链可降级 | — | ✅ 不装 Rust 也能构建（只是没加速） |
| dist 产物 | 1 个 exe | 1 个 exe + 1 个 DLL |
| 格式覆盖率风险 | 中（MF 对专业格式支持有限） | 低（可自选 crate + 兜底） |

**建议**：先做纯 C#（阶段 1），用**真实素材库**测出 MF 的覆盖率。**覆盖率 ≥ 99.5% 就停在阶段 1，不再引入 Rust。** 这是「用数据决定是否引入新技术」而不是「为了用 Rust 而用 Rust」。

**权衡 C · 全量重写的唯一正当理由**

如果这个项目未来要：跨平台（macOS/Linux）、或做成无 GUI 的批处理服务、或嵌入到别的宿主进程里 —— 那么 Rust 是**正确**的选择，因为 WPF 做不到这些。**这是唯一值得付出 4.5–7 个月的理由。** 单纯为了「性能」，方案 A 用 3 天 + 1–2 周就能拿到同样的数字。

---

## 附：本次新增的文件

| 文件 | 类型 | 说明 |
|---|---|---|
| `tools/perf-baseline/PerfBaseline.csproj` | 新增 | 性能基线工程，引用 Core + Modules 以测真实代码路径；**不加入 sln**，不影响主构建 |
| `tools/perf-baseline/Program.cs` | 新增 | 14 个场景的采集器（进程开销 / 真实代码路径 / 算法对比 / 目录枚举 / 窗口枚举 / 设置 IO），中位数统计，`key=value` 可 diff 输出 |
| `tools/perf-baseline/BASELINE-2026-10-15.md` | 新增 | 改造前的对照基准 + 关键推导（含「96% 是进程启动」这条核心结论） |
| `docs/RUST-REWRITE-ASSESSMENT.md` | 新增 | 本文档 |

**未改动任何产品源码**（`.cs` / `.xaml` / `.csproj`）。主构建仍为 **0 错误 / 60 警告**，`dist` 产物字节数不变。
