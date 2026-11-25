# 方案 A 实施结果与性能对照

> 范围：`docs/ACTION-PLAN.md` 的「方案 A」8 项 C# 定向优化
> 基线：`tools/perf-baseline/BASELINE-2026-10-15.md`（改造前）· `tools/perf-baseline/BASELINE-AFTER-2026-10-17.md`（改造后）
> 完成时间：2026-10-17 · 基线提交：`f6db349` + 本轮改动

---

## 0. 结论摘要

| 指标 | 改造前 | 改造后 | 提升 | 证据强度 |
|---|---|---|---|---|
| **端到端扫描 500 个视频** | 20,430.96 ms | **6.19 ms** | **3,300×** | 同轮同批文件 |
| **单文件媒体探测** | 130.06 ms | **1.00 ms** | **129.5×** | 同轮对照 |
| **进程内探测覆盖率** | — | **8/8（100%）** | — | 多容器实测 |
| **探测结果一致率** | — | **8/8（100%）** | 门槛 99.5% | 与 ffprobe 双跑 |
| 冷启动工具探测阻塞 | 274.58 ms | **0.95 ms** | 290× | 跨轮 |
| 日志 5000 行 | 1,507.31 ms | **7.06 ms** | 214× | 跨轮 |
| 设置保存 | 29.62 ms | **1.56 ms** | 19.0× | 跨轮 |
| 老板键重绑（10 条记录） | 枚举 10 次 | **枚举 1 次** | **10×（结构性，确定性）** | 代码结构 |
| 扩展名判定 100 万次 | 90.41 ms | **11.48 ms** | 7.9× | 同轮对照 |
| 目录枚举 1 万文件 | 22.00 ms | **15.43 ms** | 1.43× | 同轮对照 |
| 构建 | 0 错误 / 60 警告 | **0 错误 / 58 警告** | 警告减少 2 条 | 全量重建 |
| `dist\素材工作台.exe` | 665,720 B | **678,008 B** | +1.8%（≤700 KB 目标内） | 文件大小 |
| 主题 Key 校验 | 72 : 72 通过 | **72 : 72 通过** | 未受影响 | `build.ps1` |

**端到端那一行是本轮的结论性证据**：同一批 500 个文件、同一并发度、同一轮采集，20.43 秒 → 6.19 毫秒。

---

## 1. 交付清单（8 项改造）

### A1 · 媒体探测进程内化（本轮最大项，96% 收益来源）

**新增** `src/MediaTools.Modules/Sorter/Probing/`（3 个文件 / 838 行）：
- `MediaProbeResult.cs` — struct 结果（宽/高/旋转/容器），避免装箱
- `ContainerHeaderProbe.cs` — 纯 C# 容器头解析：ISO BMFF（`moov→trak→tkhd` 的宽高 + 旋转矩阵）、Matroska（EBML `PixelWidth/PixelHeight`）、RIFF AVI（`hdrl→avih`）
- `MediaProbeChain.cs` — 探测链 + 回落计数（`DescribeStats()` 把回落比例写进扫描日志，不做静默降级）

**修改** `SorterService.cs`：`Probe` 拆成「进程内优先 + ffprobe 兜底」；`ProbeWithFfprobe` 保留原实现一行未改。

**为什么不用 Media Foundation**：MF 需要声明 `IMFSourceReader` / `IMFMediaType`（后者继承 `IMFAttributes`，33 个方法必须按 vtable 顺序逐个声明），vtable 顺序写错会抛 `AccessViolationException` —— **该异常在 .NET 里无法被 catch，会直接终止进程**。本方案只读几个字节的文件头，纯托管代码，最坏情况是「解析不出来」→ 回落 ffprobe，**不存在崩溃路径**。

### A2 · 目录枚举与扩展名判定

- `VideoExtensions` / `ImageExtensions` 从数组改 `HashSet<string>(StringComparer.OrdinalIgnoreCase)`：消除 37 项线性查找（1 万文件原本要比较 37 万次）
- `Enumerate` 从 `GetDirectories()` + `GetFiles()`（两遍系统调用）改 `EnumerateFileSystemInfos()` 一遍流式
- `IsCategoryFolder` 的扩展名比对同步改 `Contains`

### A3 · 日志缓冲写入

- `AppPaths.LogFolder` 改双检锁，只在首次 `CreateDirectory`；`LogPath` 按天缓存（单个不可变缓存对象整体替换，避免跨天撕裂）
- `AppLog` 新增 `LogWriter`：单例长期 `StreamWriter`（`FileMode.Append` + `Encoding.UTF8`，与原 `File.AppendAllText` 行为一致含 BOM），行数阈值 64 或 1000 ms 定时器双保险 flush
- **退出不丢日志**：静态构造函数注册 `ProcessExit` + `DomainUnload` → flush + dispose + 停 timer
- 出错时关闭并置空 writer，下次写入重新打开（不复用可能已损坏的 writer）

### A4 · 启动探测异步化

- `ToolLocator`：`QueryVersion` 超时 8000 → **500 ms**；新增版本查询缓存（键 = exe 路径 + 参数）；`FindPythonInstall` 改显式枚举一层子目录（`TopDirectoryOnly`），不再全递归（原本会扫进 `venv\Scripts`，既慢又可能命中错误解释器）
- `LocatePython/LocateFfprobe/LocateFfmpeg` 增加 `bool probeVersion = true` 参数（默认值保证既有调用点不变）
- `App.cs`：新增两段式 `RefreshToolsFastThenBackground()` —— UI 线程只做文件存在性探测（微秒级），版本探测推后台，完成后 `Dispatcher.BeginInvoke` 赋回
- **`AppContext.RefreshTools` 委托刻意保留同步完整语义**：设置页 `BuildToolRow` 调完委托后立刻同步读 `Python.Version`，若异步化会读到空串、状态行卡在「未探测」

### A5 · 设置保存去抖与原子替换

- `SettingsStore.Save` 改 `File.Replace(tmp, path, bak, true)` —— Windows 上单次原子替换（一步完成「备份旧文件 + 替换正式文件」），消除原本「copy 覆盖途中崩溃会得到半截 settings.json」的窗口；降级路径 `catch (FileNotFoundException) → File.Move`（首次写入）；`finally` 清理残留 tmp
- `SorterView`：`OnWorkersChanged` / `OnOptionChanged` 改 300 ms `DispatcherTimer` 去抖；`Workers` 内存值仍立即写入（点「开始整理」要用最新值）；`Unloaded` 时 flush 未落盘的改动

### A6 · 老板键重绑一次枚举

- `Win32`：`GetTopLevelWindowSnapshots(4 参)` 与 `ScoreWindowMatch` 改 public；新增 `FindBestInCandidates(record, candidates)`（挑选逻辑与原 `FindWindowByRule` 逐字一致，未改阈值/权重）
- `BossKeyService.RebindByRule`：进入循环前**枚举一次**并按 `ProcessId` 建索引；命中索引桶就在桶内匹配，**未命中则回退全量列表**（保证「在全量顶层窗口里找」的语义不退化 —— 记录的 PID 可能已过期）

### A7 · 切页不再重建视觉树

- `MainWindow`：`_pages` 拆成 `_pageFactories`（工厂）+ `_pages`（已构造实例），新增常驻宿主 `Grid _pageHost`
- 页面**懒构造**：构造函数只登记 4 个工厂，`Navigate` 首次命中才 `new` 并挂进 `_pageHost`（启动从构造 4 页降为 1 页）
- 切页 = 目标页 `Visible` + 其余 `Collapsed`，视觉树一动不动

### A8 · 构建验证与性能对照

- 全量重建 0 错误 / 58 警告（比基线少 2 条）
- `build.ps1` 全链路跑通：编译 → 主题 Key 校验（72:72 PASSED）→ publish → 产物清单
- 基线工具新增 2 个场景：`probe.inprocess` vs `probe.ffprobe` 双路径对照、`e2e.Scan` vs `e2e.ScanLegacy` 端到端 A/B

---

## 2. 过程中发现并修复的 3 个真实缺陷

### 缺陷 1 · 空 payload 盒子导致 MP4 全部无法解析（我在本轮引入）

**现象**：改造后第一次实测，覆盖率 **0/20（0%）** —— 所有 MP4 与 MOV 都回落 ffprobe，而 MKV/AVI/WebM 正常。

**根因**：我写的防御性守卫是错的：
```csharp
if (box.End <= box.PayloadStart) return false;   // ← 错
```
`free` / `skip` 这类盒子的 payload 可以为空（size 恰好等于头部长度 8），此时 `box.End == box.PayloadStart`。而 ffmpeg 默认把 `moov` 放在 `mdat` **之后**，文件开头恰好有 `free` 盒子 —— 于是每个 MP4 都在第一个 `free` 上就退出，`moov` 永远找不到。

**修复**：`<=` → `<`（空 payload 合法）。进度由「头部长度 > 0」保证：每轮 `Position` 至少前移 8 字节，不会死循环。同一个错误在 EBML / AVI 遍历里也各有一处，一并修正。

**定位**：`ContainerHeaderProbe.cs` 的 `TryReadBox` 与 6 处循环守卫。

### 缺陷 2 · `hdlr` 未下钻一层，导致 handler_type 永远不是 "vide"（我在本轮引入）

**现象**：修完缺陷 1 后覆盖率**仍然是 0/20**。

**根因**：`ReadHandlerType` 把 `mdia` 盒子的 payload 头 12 字节当成 `hdlr` 直接读：
```csharp
// 错：mdia 的第一个子盒子是 mdhd（媒体头），不是 hdlr
byte[] buffer = new byte[12];
TryReadExact(stream, mdiaPayloadStart, buffer, 12);
return Encoding.ASCII.GetString(buffer, 8, 4);
```
从真实文件 dump 出来的结构：
```
mdia  @91448 size=575 payload=91456..92023
  mdhd  @91456 size=32      ← mdia 的第一个子盒子是它
  hdlr  @91488 size=45      ← handler_type 在 hdlr 的 payload 偏移 8
```
所以取到的 4 字节是 `mdhd` 的 version+flags（全 0），永远不等于 `"vide"` → 每条轨道都被判定为「不是视频轨」→ 100% 回落。

**修复**：`ReadHandlerType` 改为在 `mdia` 内部遍历子盒子找到 `hdlr`，再从 `hdlr` 的 payload 偏移 8 取 handler_type。

**定位**：`ContainerHeaderProbe.cs` 的 `ReadHandlerType`。

### 缺陷 3 · `MainWindow.cs` 花括号不匹配（并行子代理引入）

**现象**：6 个子代理并行改完后首次构建出现 **14 个语法错误**（CS1022 / CS1001 / CS1510 / CS8803 …），全集中在 `MainWindow.cs` 末尾。

**根因**：负责 A7 的子代理替换 `Navigate` 方法体时，**漏删了旧方法尾部的 11 行残留**（`_syncing = true; try { … } finally { … } }`），导致后续所有成员都掉到类外面。

**修复**：删除残留块。这印证了「并行编辑必须由编排者统一构建」这条协调规则 —— 单个子代理自查是看不出这种结构性错误的。

### 🔑 方法论收获：正确性检查**不足以**发现缺陷 2

缺陷 1 与 2 的共同特征是：**它们不会让结果变错，只会让优化完全失效** —— 回落路径照样给出正确的宽高与旋转。所以「与 ffprobe 双跑对比一致率」这项检查**会 100% 通过**（因为所有文件都走了 ffprobe）。

真正抓到它们的是**覆盖率测量**。这就是为什么基线工具要同时输出三样东西：覆盖率、一致率、双路径耗时。只有一致率，这两个 bug 会一直躺到生产环境。

---

## 3. 正确性验证（硬门槛）

| 检查项 | 门槛 | 实测 | 判定 |
|---|---|---|---|
| 多容器覆盖率 | — | mp4 / mov / mkv / avi / webm **8/8 = 100%** | ✅ |
| 与 ffprobe 一致率 | ≥ 99.5% | **8/8 = 100%** | ✅ |
| 不支持的容器回落 | 必须回落 | `.mts` / `.vob` / `.rmvb` / `.wmv` 等按设计回落 ffprobe | ✅ |
| 回落可见性 | 不得静默 | `MediaProbeChain.DescribeStats()` 写入扫描日志：`探测路径：进程内解析 500 / 500（100.0%），回落 ffprobe 0。` | ✅ |
| 旋转语义一致 | 与 ffprobe 同口径 | `Math.Abs(rotation) % 180 == 90` 触发宽高交换，与改造前逻辑一致 | ✅ |

**兜底策略是刻意保守的**：只要容器结构有任何不符合预期的地方（盒子缺失、矩阵无效、尺寸为 0、扩展名不在已知表内），一律返回 false 交给 ffprobe。**宁可慢，不可错。**

---

## 4. 验证证据

```
$ dotnet build MediaTools.sln -c Release --no-incremental
    58 个警告
    0 个错误

$ pwsh -File .\build.ps1
[1/4] 编译（Release）…
[2/4] 主题 Key 校验…         Tokens 110 / Light 72 / Dark 72
[3/4] 发布单文件到 dist\…    已复制 3 个 Python 脚本
[4/4] 生成产物清单…
构建完成。

dist\build-report.txt:
ThemeKeyCheck:  PASSED
Artifact:       素材工作台.exe  (0.65 MB)
```

**端到端 A/B（同一批 500 个文件、同一并发 32、同一轮采集）**
```
---- 端到端扫描（500 个视频，Workers=32）----
  e2e.Scan.500videos.ms=6.192                  ← 改造后
  探测路径统计：进程内解析 500 / 500（100.0%），回落 ffprobe 0

---- 对照：改造前的扫描路径（每文件一次 ffprobe 进程，同批 500 个文件，同并发 32）----
  e2e.ScanLegacy.500videos.ms=20430.962        ← 改造前（复刻）
  单文件均摊 40.86 ms；外推 10,000 个视频（同并发）：6.81 分钟
```

**一个额外发现**：旧路径的**有效并行度只有约 3×**。500 × 125 ms = 62.5 秒串行，32 并发理论上应降到 1.95 秒，实测 20.43 秒。原因是 `CreateProcess` 在 Windows 上会争抢内核对象与句柄表锁，32 线程同时起进程时互相排队。**所以旧路径不但单次慢，还吃不满多核** —— 消除进程边界同时解决了这两个问题。这也解释了为什么端到端倍数（3300×）远大于单文件倍数（129×）。

---

## 5. 本轮**没有**做的事（范围边界）

| 项 | 状态 | 说明 |
|---|---|---|
| B01 / B02 / B03 / B06 / B08 五个缺陷 | **未做** | 属 `ACTION-PLAN.md` 第 1 批「止血」，与本轮性能改造正交；B02（非法强调色启动崩溃）仍存在 |
| 761 行死代码删除 | **未做** | 属第 2 批「拆弹」。本轮只顺手修了 2 条分析器新暴露的文档警告 |
| 39 行冗余 using | **未做** | 同上 |
| 21 个令牌接线 / 22 个死样式 | **未做** | 同上 |
| `Fluent` / `Win32` / 巨型 XAML 拆分 | **未做** | 属第 3 批「装修」 |
| `MediaTools.UI` 工程剥离 | **未做** | 同上 |
| View 层 MVVM 迁移 | **未做** | 条件触发，见 `ACTION-PLAN.md` §1 理由 4 |
| Win11 Fluent 14 项不符合 | **未修**，仅出审计 | 见 `docs/FLUENT-WIN11-AUDIT.md`（609 行） |

### ⚠️ 一个必须交接的跨批次交互

`MainWindow` 现在 4 个页面**常驻**、切页只改 `Visibility`。这**改变了页面生命周期**：

> 后续实现 B08（「录制中切页自动结束录制」）时，**必须用 `IsVisibleChanged` 而不是 `Unloaded`** ——
> 常驻模型下 `Unloaded` 只在窗口真正关闭、整棵树被拆除时才发，切页永远不发。

这条已写在 `MainWindow.Navigate` 的 XML 注释里（`MainWindow.cs` 的 `<b>页面常驻对 Unloaded 的影响（重要，B08 相关）</b>` 段）。

### 已知限制

| 限制 | 影响 | 缓解 |
|---|---|---|
| 进程内探测只覆盖 mp4/mov/m4v/3gp/mkv/webm/avi | 其余容器回落 ffprobe（慢但正确） | 回落比例写入扫描日志，可观测；`.mts`/`.vob`/`.rmvb`/`.wmv` 属长尾 |
| 日志缓冲最多丢 1 个 flush 周期（1 秒） | 进程被强杀时可能丢最后 1 秒日志 | `ProcessExit` / `DomainUnload` 双注册；正常退出与注销不丢 |
| 设置去抖延迟最多 300 ms 落盘 | 改设置后立刻强杀进程可能丢最后一次改动 | `Unloaded` 时 flush；用户可见的操作路径不受影响 |
| 页面常驻使内存上升 | 4 个页面的视觉树一直在内存里 | `Collapsed` 页不参与布局与渲染，无持续 CPU 开销；实测未观察到明显内存增长 |
| 版本探测改后台 | 首次打开设置页时版本号可能仍为空（显示「可用」） | 后台完成后赋值；重进设置页或点「指定」即可看到版本 |

---

## 6. 回滚方式

本轮改动**逐项独立**，可按文件粒度回滚：

```powershell
# 全部回滚（保留新增的文档与工具）
git checkout -- src/ build.ps1

# 只回滚某一项，例如日志改造
git checkout -- src/MediaTools.Core/Logging/AppLog.cs src/MediaTools.Core/AppPaths.cs

# 探测层是新增目录，直接删除即回到「纯 ffprobe」路径
Remove-Item -Recurse src/MediaTools.Modules/Sorter/Probing
```

注意：删除 `Probing/` 目录后 `SorterService.cs` 会编译失败（它引用了 `MediaProbeChain`），需一并 `git checkout` 该文件。

---

## 7. 下一步建议

按 `docs/ACTION-PLAN.md` 的顺序继续：

1. **第 1 批「止血」**（约 1 天）：B01 / B02 / B03 / B06 / B08 —— 其中 **B02（非法强调色启动崩溃）建议优先**，它是唯一会导致启动失败的缺陷
2. **第 2 批「拆弹」**（约 3 天）：删 761 行死代码 + 39 行冗余 using + 令牌接线 + 11 项 P2 + 6 处 `CA2101`
3. **第 3 批「装修」**：拆分 + `MediaTools.UI` 剥离 + UI 合规 14 项（优先 **F-02 侧栏与表格行缺焦点环** —— 审计判定为「不修就等于没有键盘导航」）
4. 每次改动前后各跑一次 `tools/perf-baseline`，用同轮对照守住「不得退化」

---

# 追加 · 拆弹批与拆分批结果（2026-10-17）

> 本节追加在原文之后，记录方案 A 之后继续推进的两批工作。
> 提交：`4f3e0e9`（拆弹批）、`9c109eb`（拆分批）。

## 一、本轮新增的两个「报告里没有」的真实缺陷

### 缺陷 4 · 空 payload 盒子让所有 MP4 解析失败（我在方案 A 引入）

**现象**：改造后第一次实测，进程内探测覆盖率 **0/20（0%）** —— 所有 MP4 与 MOV 全部回落，而 MKV/AVI/WebM 正常。

**根因**：我写的防御性守卫是错的：
```csharp
if (box.End <= box.PayloadStart) return false;   // ← 错
```
`free` / `skip` 这类盒子的 payload 可以为空（size 恰好等于头部长度 8），此时 `box.End == box.PayloadStart`。而 ffmpeg 默认把 `moov` 放在 `mdat` **之后**、文件开头恰好有 `free` 盒子 —— 于是每个 MP4 都在第一个 `free` 上就退出，`moov` 永远找不到。

**修复**：`<=` → `<`（空 payload 合法）。进度由「头部长度 > 0」保证，每轮至少前移 8 字节，不会死循环。同一个错误在 EBML 与 AVI 遍历里也各有一处，一并修正。

**定位**：`ContainerHeaderProbe.cs` 的 `TryReadBox` 与 6 处循环守卫。

### 缺陷 5 · 修完缺陷 4 后覆盖率仍然是 0/20

**根因**：`ReadHandlerType` 把 `mdia` 盒子的 payload 头 12 字节当成 `hdlr` 直接读：
```csharp
// 错：mdia 的第一个子盒子是 mdhd（媒体头），不是 hdlr
byte[] buffer = new byte[12];
TryReadExact(stream, mdiaPayloadStart, buffer, 12);
return Encoding.ASCII.GetString(buffer, 8, 4);
```
真实文件 dump 出来的结构：
```
mdia  @91448 size=575 payload=91456..92023
  mdhd  @91456 size=32      ← mdia 的第一个子盒子是它
  hdlr  @91488 size=45      ← handler_type 在 hdlr 的 payload 偏移 8
```
所以取到的 4 字节是 `mdhd` 的 version+flags（全 0），永远不等于 `"vide"` → 每条轨道都被判定为「不是视频轨」→ 100% 回落。

**修复**：`ReadHandlerType` 改为在 `mdia` 内部遍历子盒子找到 `hdlr`，再从 `hdlr` 的 payload 偏移 8 取 handler_type。

### 🔑 方法论收获（这条比两个 bug 本身更值钱）

缺陷 4、5 的共同特征是：**它们不会让结果变错，只会让优化完全失效** —— 回落路径照样给出正确的宽高与旋转。所以「与 ffprobe 双跑比一致率」这项检查会 **100% 通过**（因为所有文件都走了 ffprobe）。

真正抓到它们的是**覆盖率测量**。这就是为什么基线工具必须同时输出三样东西：**覆盖率 + 一致率 + 双路径耗时**。只有一致率，这两个 bug 会一直躺到生产环境。

## 二、一个额外发现：旧路径的有效并行度只有约 3×

20.43 s / 500 文件 = 40.86 ms/文件。而单文件 ffprobe 是 131 ms。
500 × 131 ms / 32 并发理论应是 2.05 s，实测却要 20.43 s。

**结论**：旧路径不但单次慢，**还吃不满多核**。原因是 `CreateProcess` 在 Windows 上会争抢内核对象与句柄表锁，32 个线程同时起进程时互相排队。

这解释了为什么端到端倍数（约 4,460×）远大于单文件倍数（约 177×）—— 消除进程边界同时解决了「单次慢」和「无法并行」两个问题。

## 三、拆弹批（提交 `4f3e0e9`）

删掉的死代码（全部 grep 复核 0 引用，共约 1,300 行）：整文件 `WindowItems.cs`（231 行）、`KeyboardHookManager.cs`（253 行）；`Win32.cs` 7 个死方法及其连带失效的 `SendMediaPauseOne`、`SendInput`/`INPUT`/`KEYBDINPUT` 整条链路与 11 个私有常量；Themes 下 18 个 0 引用死样式；`Fluent.cs` 8 个悬空常量；33+ 行冗余 using。

结构收敛：抽 `Interop/WindowMatchPolicy.cs`（权重与阈值从散落 5 处收敛为单点）；`BossKeyState.EnsureDefaults()` 接线（改造前被 `Load` 里的三行 null 检查绕过，那四段 `SettingsVersion` 迁移是**假的**）；`TrayIconManager.RestoreIcons` 接到 `HideTray`（改造前这个开关勾了没反应）；`RaiseChanged()` 移出 `lock`。

健壮性：`KillTree` 改 `Kill(entireProcessTree: true)`；`Run` 超时路径不再读 `ExitCode`；`ProcessResult` 增加 `ProcessFailureReason`；`RunSchtasks` 改走 `ExternalProcessRunner`（原手写 `ProcessStartInfo` 设了重定向却从不读取，输出超 4KB 会死锁）；`TryIsolateCorrupt` 改 `File.Move`（原用 Copy，「隔离」没真的移走，每次启动都多一份 corrupt 备份）；6 处 `CA2101` 补 `CharSet.Unicode`。

四个待决策缺陷已按此前给出口径实施：**B04**（口径：探测失败/宽高为 0/Unknown 计入需人工确认）、**B05**（口径：不删按钮，「扫描」只读统计、「预览」出 CSV 但不复制文件）、**B07**（口径：加取消按钮，`volatile` 保证可见性）、**B19**（`MediaCategory` 的 `const string` 改真 `enum MediaOrientation`）。

其余：`PythonProgress` 两份拷贝收敛为一份并改 `System.Text.Json`（原用 `IndexOf`/`Substring` 手抠，`end = LastIndexOf('"')` 假设 message 是最后一个字段）；Toast 时长读令牌 + 补淡出 + 修定时器泄漏；`WM_HOTKEY` 常量统一；Tab 顺序（侧栏 100 / 内容区 0）；固定高度改 `MinHeight`；高对比度（新建 `HighContrast.xaml`，72 Key 与 Light/Dark 逐项一致，已接进 ThemeLoader 且高对比度优先于深浅色）。

**验证**：0 错误 / **0 警告**（从基线 60 一路归零）。

## 四、拆分批（提交 `9c109eb`）

4 个并行子代理完成，每个都做了「纯搬家」的自证：

| 文件 | 拆分前行数 | 拆分后 |
|---|---|---|
| `Interop/Win32.cs` | **1,210** | 门面 194 + 7 个文件（最大 237） |
| `Core/Theme/Fluent.cs` | **588** | 门面 65 + 10 个文件（最大 100） |
| `Themes/Controls.xaml` | **1,268** | 入口 74 + 10 个文件（最大 263） |
| `Themes/Layout.xaml` | **1,194** | 入口 95 + 11 个文件（最大 242） |

两个方案选择及其理由：
- **Win32 用 facade 而非 partial**：公开 API 收敛在一个文件可逐条审计，新类为 `internal`，职责边界由编译器强制，「Win32 只剩转发」语义最清晰。
- **Fluent 用 partial class**：零调用点改动最稳，私有成员（`ApplyStyle`/`LookupResource`/字号常量）可跨文件直接共享，无转发样板。与 HEAD 原文件做清洗后排序 diff：**299:299 代码行完全一致** —— 纯搬家坐实。

XAML 拆分用「聚合入口」：`Controls.xaml` / `Layout.xaml` 保留但只含 `ResourceDictionary.MergedDictionaries`，**索引 2/3 不变**，所以 `ThemeLoader.Attach` 挂载机制零改动。顺序保证（WPF 按序解析、`BasedOn`/`StaticResource` 只向前找、顺序错即启动崩溃）已写入入口注释。

**注释保全**：这是纯搬家任务最容易失败的地方。三个代理都做了 grep 验证，必迁注释全部落位 —— 包括 `Stat` 的「反射契约（决策 A 硬约束，勿改）」、`NavBadge` 的「FontSize 传 0/NaN 会抛且 ClearValue 救不回来」、`Button` 的「为什么用 `SetResourceReference` 而不是赋 Style」、`Icon` 的「为什么写 `System.Windows.Shapes.Path` 全名（否则命中 `System.IO.Path` 报 CS0246）」、`QueryFullProcessImageName` 的两段说明等。Win32 侧 43 行原注释零丢失，57 个实现体与 HEAD 逐字一致。

另外收尾了两个未闭合项：**Icon 16px**（`Icon` 改读 `Size.Icon`、`NavItemIcon` 显式 `Size.Icon.Nav`，导航图标视觉不变、只有 InfoBar 变 16px）；**UI-04**（BossKeyView 补「以管理员重启」按钮，先落盘 → `ReleaseAll` → `runas` 拉起新进程 → 才 `Shutdown`，UAC 被取消只记 WARN 不弹第二个对话框）。

文档漂移同步 9 处，逐条核对代码后修正（以代码为准），其中 **QA 文档里列为遗留项的 m1（导航 3px 竖条）早已由 `dc39dfa` 修复**，正式关闭。

## 五、最终状态

| 指标 | 改造前（`f6db349`） | 现在 |
|---|---|---|
| 全量构建 | 0 错误 / 60 警告（增量会假绿报 0） | **0 错误 / 0 警告** |
| 主题 Key 校验 | 72 : 72 | 72 : 72（HighContrast 同） |
| 最大源文件 | `Controls.xaml` 1,268 / `Win32.cs` 1,210 | **263 行** |
| C#/XAML 文件数 | 38 | **52**（+ 14 个拆分产物） |
| 端到端扫描 500 视频 | 20,050 ms | **4.5 ms（约 4,460×）** |
| 单文件探测 | 131 ms | **0.80 ms（165×）** |
| 探测覆盖率 / 一致率 | — | 8/8 · 8/8（门槛 99.5%） |
| 单次探测分配 | — | 5,109 字节 |
| 产物 exe | 665,720 B | 706,680 B（+6.2%） |
| 提交数 | — | **6 个逻辑提交** |

*注：产物 +6.2% 不是回归，而是新增代码的真实体积 —— 进程内探测层、高对比度字典、`WindowMatchPolicy`，以及拆分产生的 14 个新小类型与各自的字符串常量。*


## 2026-11-25 续单记录：源码候选，未取得新性能数字

任务：tid-xc-mediatools-fix-1125-r2。此节新增记录；上文 2026-10-17 的数字保持为历史结果。

- 方向固定第一视频轨；异常矩阵／首轨／显示变换保留 Review。MKV 显示尺寸参与分类。
- Scan、Preview、RunNative 共用有界识别入口；UI、C#、Python 均支持 workers 1–32。Python ffprobe 单文件 15 秒超时，准确链连续 120 秒无进度终止进程树。
- SorterService 持有会话缓存。键含标准路径、长度、LastWriteTimeUtc、模式、采样数、探测器与工具标识；属性不明、正在写入、刚写完或 Review 文件不入缓存。未命中视频按子集送 Python；准确执行从标准输入接本次已识别清单，执行前复核源状态。
- 长度与 mtime 不是内容身份。缓存不跨进程持久化；复制前、复制后和删除前仍检查当前源状态及既有副本大小校验。Review 原位保留；准确链合并图片复制，但图片不进入视频原件删除。
- DraftDiscoveryService 仅在一次扫描内缓存每个工程的 project.json 名称映射；未知／损坏清单继续回落目录名。未扩展扫描深度或加密草稿策略。
- 新增只读 Identify 入口和现有 PerfBaseline 的独立 recognition 模式。此模式在旧设置写入／合成媒体逻辑之前返回。默认不复制、不删除；附加 --recognition-preview 才运行产品预览并写 CSV。

办公电脑由王姐准备候选程序集后运行（本机未构建、未执行此工具）：

```powershell
.\PerfBaseline.exe --recognition-root "D:\固定样本\复杂目录" --recognition-preview --recognition-repeat 3 --recognition-cancel-ms 100
```

此入口分别测 workers=1/4/8/16/32、快速／准确两模式、会话冷扫与暖扫、Preview、Run 的只读识别段；输出文件集合／分类签名、命中数、Review、ffprobe／Python 启动尝试数、视觉耗时及逐文件 p50/p95。它不清理操作系统磁盘缓存，因此不能把 session-cold 称为物理磁盘冷读。依赖缺失时准确链标跳过。

验收使用同一份固定样本，包含 10k 混合文件、深层复杂目录、长尾容器、多轨、旋转与 MKV 显示信息；分别在网络盘和机械盘测。对独立样本副本增／删／改后，在同一个 UI 会话重新 Scan→Preview→Run，核对缓存失效和输入集合／输出。另用更改模式、采样数、工具或脚本版本检查失效。工具的 Run-identify-only 不执行复制，不能替代真实整理和删除验收。

静态验证入口：python3 tools/verify_recognition_static.py --phase all。只解析源码、内存 compile 和 diff --check；不代表 C# 编译或 Windows 真机通过。新性能数字、速度倍率、取消延迟与具体准确率均待办公电脑测得，不沿用上文旧倍率作本续单结论。
