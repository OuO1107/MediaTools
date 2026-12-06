# UI 打磨实施记录（2026-11-27）

## 范围与交接

- 开始时间：2026-11-27 03:46 +08:00（本机时区）。
- 基线：`fix/admin-drag-1127 @ 8c00e3a`；实施分支：`feat/ui-polish-1127`。
- 初始按 A → B → C → D；最终收口（2026-11-27 04:06 +08:00）改为：**只收尾并提交 C 服务层、服务自测及 WinUI 迁移方案**。A/B/D 停止；已写 WPF 界面改动不回滚、不再施工、不提交、不合并。
- 原调研：`docs/UI-POLISH-AND-FEATURES-2026-11-27.md`。原有 `.deja/` 不纳入本次提交。

## A：分段开关（设计先行）

### 使用说明

用户仍在整理页点「快速 / 准确」、设置页点「系统 / 浅色 / 深色」，方向键行为不变。调用方仍只写：

```csharp
ListBox mode = Fluent.SegmentedListBox(new[] { "快速", "准确" }, 1);
```

工厂自动启用共享指示块；不用新增页面状态，不改设置文件格式。首次显示、尺寸/DPI/主题变更直接定位；只有正常选中变化播放 200ms 平移，减少动效时取消动画直接到位。

### 接口与取舍

- `SegmentedIndicator.Enable`：附加属性，绑定宿主 `ListBox` 生命周期。
- `SegmentedIndicator.MotionEnabled`：资源驱动的附加属性，读取已有 `Motion.Enabled`，Core 不反向引用 App。
- 每个 ListBox 只有一枚模板部件 `PART_SelectionIndicator`，位于 `PART_IndicatorHost`；状态对象测量选中容器后更新位置。
- `Loaded / SizeChanged / LayoutUpdated / ThemeChanged` 负责无动画重定位；延后到布局有效时执行，取消陈旧切换请求。
- 选中动画采用 CubicEase 主行程 + BackEase(0.15) 收尾，共 200ms；连续点击从当前视觉位置续接。
- 修正调研的 Width 动画描述：遵守 A8，宽高只直接设值，**仅动画 TranslateTransform**。本轮选项同字数，宽度一致。
- 复用现有原生 WPF、主题令牌与 ListBox，不引入外部 UI 库。查阅现成实现：dotnet/wpf 的 BackEase 与 Microsoft WPF easing 文档；不复制第三方主题。

### 状态（2026-11-27 03:55 +08:00，主人变更方向后冻结）

- A 已改文案、令牌、共享指示块；`dotnet build -c Release` 实测 0 警告、0 错误。主题键和资源引用检查通过。构建输出在 `docs/evidence-ui-polish-1127/A/build.log`（日志受忽略规则影响，留在本地）。
- A 未完成运行截图/动画验收，只能称「已改，未验」。现有源码改动留在 `feat/ui-polish-1127` 工作区，**不回滚、不提交、不合并**。B 未动产品代码；D 暂停，不出草图。
- 界面层将转向**独立新建 WinUI 3 工程**；最终只继续 C 服务层与自测，不再接 WPF 撤销按钮。已经写入的 `SorterView.cs` / `SorterView.Undo.cs` 保持原样、未提交，不计交付。迁移仅出方案，实施必须等主人和王姐拍板。

## C：整理记录与安全撤销（设计先行）

### 使用说明

整理服务入口不变。每次实际整理先在选中目录的 `_orientation_sort_batches/<本地时间>-<RunId>/manifest.json` 创建本批次记录，再逐项登记源→目标操作。后续调用者通过服务显式传入最近一次记录，不自动退到更早记录；取消、失败也保留已发生操作的记录。**本轮不交付界面入口**，服务供未来 WinUI 页面复用。

撤销先检查全部路径与内容：分类/归置文件不见了、内容改变、原位置被新文件占用、记录损坏或有未确认操作，均停止并说明，绝不覆盖。已有分类副本不是本次创建的，撤销不删除它。默认整理会同时产生分类副本和归置原件，因此不能将两者当作同一次简单移动。

### 接口草图与取舍

- `SortManifestSession.Create(root)`：创建独立 RunId、持久化 manifest 并持有本次运行锁。
- `CopyFile(source, target)` / `MoveOriginal(source, target)`：先写 Pending 意图，实际操作成功再写 Applied；记录 SHA-256 与长度。
- 原生与 Python 两条既有执行管线保留，使用相同 JSON 协议；Python 接收 `--manifest`，独立 CLI 执行时也创建记录。
- `SortUndoService.Undo(manifestPath, log, isCancelled)`：框架无关服务，先全量预检，再反序恢复；每一步再次核查，持久化撤销状态。
- 操作分为 `Copy`（本次新建副本）、`Archive`（原件归置）、`Delete`（原件已删除、分类件为恢复来源）。删除原件的逆操作先无覆盖复制恢复；只在确认原件安全后清理本轮副本。
- 对比另一方案「统一重写搬运管线」：会改变准确/快速两套已存在语义，范围更大，故不选。采用双端最小接线＋统一记录/撤销协议。
- 崩溃导致 Pending 或 UndoPending 时保守拒绝自动撤销，不根据文件名/大小猜测；原始记录留作人工处理依据。
- 结果模型返回 ManifestPath；设置只保存最近记录索引，manifest 才是事实来源。服务、锁和路径校验不引用 WPF。

### 验收口径

在项目内独立样本目录验证原生/准确链路、默认归置、保留原件、删除后恢复、已有分类副本、跨组、重复撤销、取消/部分完成、缺失目标、同名冲突、内容变化、损坏/不确定记录、不覆盖与失败零搬移。只用合成素材，不碰真实素材。由主代理统一执行标准 Release 构建和服务级真实文件操作，保存命令输出与 JSON 证据；不启动真实应用、不修改用户设置、不做按钮截图验收。

### 界面停工核实（2026-11-27 04:06 +08:00）

- UI 验证代理已回报：未创建 `tools/ui-smoke-test/UndoUiVerification.cs`，未修改 `Program.cs`，未运行、构建或提交；本轮不恢复这项工作。
- 此时仍在 `feat/ui-polish-1127 @ 8c00e3a`；未执行提交、合并或推送。后续只选择服务文件与自测/交接文档提交，排除全部冻结界面文件及原有 `.deja/`。

### 主代理实跑记录（2026-11-27 04:24 +08:00）

- 标准命令 `dotnet build -c Release` 成功，0 错误、5 警告。两条为本轮新代码告警，正在收敛；三条为既有未使用私有方法，不顺手清理。原始输出：`docs/evidence-sorter-undo-2026-11-27/build-release.txt`。
- C# 独立验证工程真跑 **48/48 通过**：包括原生整理、Python CLI 真实 Copy/Archive、ffmpeg 合成视频真实 Copy/Delete 后恢复、两方向内核排他锁、准确 Run 真 CLI、重解析点、内容变更/重名冲突零搬移、部分续做与不确定态拒绝。命令输出：`docs/evidence-sorter-undo-2026-11-27/csharp-run-initial.txt`；完整 JSON：`tools/sorter-undo-test/evidence/20261127-042311-0c57f20d553545c2837f73b49610cb92/results.json`。仅合成素材，未启动真实 App、未修改 AppData 设置。
- Python 验证主代理真跑 **20/20 通过**。输出：`docs/evidence-sorter-undo-2026-11-27/python-run.txt`；完整证据：`.workbuddy-ai/evidence/sorter-undo/20261127-042402-30d27c1e8bf346648d40092404e2b83a/evidence.json`（此目录受忽略，收尾时另存可提交 JSON）。
- 旧 `verify_recognition_static.py --phase all` 因已删除历史 `backups/.../entry-hashes.json` 阻断，未到本次逻辑；失败证据 `docs/evidence-sorter-undo-2026-11-27/legacy-static-blocked.txt`，不恢复旧 backups、不标通过。
- 旧 C2 和 threefix smoke 首跑都在子进程输出解码处失败：CLI 明确 UTF-8，旧验证脚本 `text=True` 按本机 GBK 解码，触发 UnicodeDecodeError 后 stdout 为 None。证据：`legacy-c2-run.txt`、`legacy-threefix-smoke.txt`（均在上述证据目录）。只将两处 subprocess 解码显式设为 UTF-8，不更改断言或配置；等待用原命令重跑。
- WinUI 独立新工程方案已写入 `docs/WINUI-MIGRATION-PLAN-2026-11-27.md`；未创建 WinUI 项目、未安装 SDK、未编写迁移代码，待主人和王姐审批。

### 修正后复验（2026-11-27 04:27 +08:00）

- 两处新代码告警已修正：哈希比较显式 OrdinalIgnoreCase；Python 执行的 finally 只做清理/收集，离开后按原始失败优先传播异常。标准 Release 构建复验成功：**0 错误、3 条既有 IDE0051 警告**；输出 `build-release-final.txt`。
- 使用同一验证工程、同一工具参数重跑，**48/48 通过**，包括 Windows 句柄删除与五项真实跨语言场景。输出 `csharp-run-final.txt`，可提交 JSON `csharp-results.json`；完整合成现场保留 `tools/sorter-undo-test/evidence/20261127-042612-cacfc5fcd0024232827d200786988fd2/`，仅该本地生成目录被测试工程 `.gitignore` 排除。
- Python **20/20** 的主代理结果已复制为可提交 `python-results.json`；不是仅引用代理运行结果。
- 旧 C2 与 threefix smoke 在两处显式 UTF-8 解码后用原命令重跑，分别 **15/15、25/25 通过**，未删改断言。输出 `legacy-c2-rerun.txt`、`legacy-threefix-rerun.txt`。旧脚本原始 UTC 时间戳保持原样；此次本机运行时段为 2026-11-27 04:25 +08:00，不混作另一天运行。
- 上述文件均位于 `docs/evidence-sorter-undo-2026-11-27/`，`source-sha256.txt` 记录产品及验证源码指纹。标准构建包含冻结 UI 的现有工作树状态，但服务验证工程不引用 App；冻结 UI 未验收、不会暂存或交付。
- 已知限制：撤销恢复文件路径/内容，不是 ACL、ADS、文件 ID 等完整快照；全量预检拒绝时零素材动作，但执行中发生外部修改或 I/O 失败仍可能部分完成，不宣传为文件系统事务。未知或 Pending 状态不自动重试。
- 本地提交首次被 Git 的 `Author identity unknown` 阻断。采用仅本条命令生效的自动化身份 `ZCode Agent <zcode-agent@localhost>`；不冒用用户或历史作者，不写全局/仓库身份配置，不推送、不合并。

### 服务提交与独立快照（2026-11-27 04:32 +08:00）

- 服务、自测、回归解码修正和上述证据已提交：`1511057`，分支 `feat/ui-polish-1127`。`git diff 8c00e3a...1511057 -- src/MediaTools.App src/MediaTools.Core/Theme` 为空，确认没有夹带冻结 UI 或主题代码。
- 为排除工作区冻结 UI 对构建的影响，从该提交导出独立快照至 `.workbuddy-ai/commit-check/1511057/`，用同一 `dotnet build -c Release` 构建。首轮导出漏含已跟踪 `assets/app.ico`，因此 CS7064 缺图标；补齐同一提交内 `assets` 后构建成功，未改工程配置。两次输出分别为 `committed-tree-build.txt`、`committed-tree-build-rerun.txt`；后一轮为增量构建，不能用其0告警否认全量时的3条既有告警。
- `sha256sum -c source-sha256.txt` 12项全部匹配，确认已验证源码未漂移。原始命令输出保留自身尾空白；源码/工程的 `git diff --check` 通过。
- 规格与规范两路独立只读审阅已启动，固定审阅范围为 `8c00e3a...1511057`；结果见下节，不将测试通过等同于审阅无缺陷。

### 两轴审阅与安全收紧草图（2026-11-27 04:36 +08:00）

#### Standards

独立规范审阅无文档标准违规、无值得单列的判断型 smell。仅审查提交区间，不含未提交冻结 UI；原始 stdout 尾空白不是代码格式缺陷；不建议无关重构。

#### Spec

独立规格审阅报告2项P1，必须先复现再修正，不能把 `1511057` 宣称为最终安全验收版：

1. `sort_manifest.py` 外部 `--manifest` 分支跳过父主锁，没有阻止第二个实际 Python 写者。两个进程可能各持一份旧内存、覆盖 Entries，造成实际动作漏记。
2. Python 删除原件时源哈希句柄已关闭，再读分类件哈希时可能有外部修改，随后路径 unlink 删除了未备份的新内容。归置使用硬链接后按路径删源也需要同类替换竞态用例。

两轴汇总：Standards 0；Spec 2（最严重为P1数据安全），不跨轴抵消。当前仅要求代理先补可重复合成用例，主代理亲跑后才改产品。

#### 调整后的用法与内部接口草图

调用方仍用同一 `Run` / `Undo`、同一JSON schema，公开用法不变。新增私有锁状态是对原草图“父持锁足以覆盖子写者”的纠正，已明确报告，不能静默假定原来就安全。

- 方案A（推荐）：保留原 `.lock` 为父会话/撤销排他锁；增加 `.writer.lock` 约束每一个真正写者。C# Session 创建时拿两锁；原生动作、Reload、Finish 必须持写者锁；准确模式只在子进程存活期间让出写者锁，父主锁不放；Python `--manifest` 持写者锁后再读最新清单；独立 Python CLI 与 Undo 拿两锁。子进程真退出后，父重取写者锁再 Reload；取得失败则禁止旧内存落盘。
- 方案B（不选）：父在启动 Python 前放掉唯一主锁，让子取得。虽少一个锁，却会暴露整理未完时可被 Undo 的间隙，并改变原有会话锁承诺，不采用。
- C# 内部边界拟为 `ReleaseWriterForChild()` / `ReacquireWriterAfterChild()` / `RequireWriter()`，不向公共业务 API 加参数；Python 复用现有 `ManifestFileLock` 实现第二个同目录门闩。所有写者同一协议，不能只给第二个CLI补一处局部锁。
- 删除安全拟复用一个“持有源与备份句柄→哈希校验→按同一源句柄删除”的内部函数，覆盖 Delete 与 Archive 的源路径移除；Windows 句柄共享模式阻止写入/路径替换，硬链接归置额外校验两句柄文件身份。不能再以 `hash(path)` 后 `unlink(path)` 宣传无竞态。
- 扩展验收：真实双写者拒绝且 Entries 不丢；分类件哈希期间写源；硬链接归置后替换源；上述失败不丢新内容，原48+20与旧15+25均需重跑。若实现被迫加类型绕过或多处临时补丁，停止报告，不硬拼。

### P1 主代理复现与实施放行（2026-11-27 04:44 +08:00）

- 04:39:37 主代理在未修产品上运行两个独立 `-I -B` Python 写者，父进程全程持主锁；两个实际 Copy 都成功，最终清单却只有1条 Entries。命令输出：`docs/evidence-sorter-undo-2026-11-27/repro-two-writers.txt`；合成现场：`.workbuddy-ai/evidence/sorter-undo/repro-two-writers-dfe244fbc6dc4648a6073bd59b4a8aa0/`。
- 04:44:27 主代理运行可复用入口 `python -I -B tools/verify_sorter_undo.py --evidence-root D:/muse/MediaTools/.workbuddy-ai/evidence/sorter-undo-p1 --case delete-source-race`，断言真实失败：分类件读取期间源同长度改写并 fsync 成功，CLI 却退出0、删除新内容、标记 Delete Applied，备份仍为旧摘要。输出：`docs/evidence-sorter-undo-2026-11-27/repro-delete-source-race.txt`；详细 `race-result.json` / `hook.json`：`.workbuddy-ai/evidence/sorter-undo-p1/20261127-044426-04de18e62bb347a5894d61f0c12fac6a/delete-source-race/`。
- 两项均仅操作项目内新建合成文件；失败不是测试通过，`1511057` 仍不可作为最终安全版本。复现后放行上述双锁与同句柄删源服务修正；公开业务 API、JSON schema 和冻结 UI 范围不变，修后必须用同一负例与完整回归复验。
- 随后实际查阅 Microsoft Learn 的 `CreateFileW`、`SetFileInformationByHandle`、`FILE_DISPOSITION_INFO` 和 `GetFileInformationByHandle` 官方原文：共享约束持续至关闭句柄，DELETE 权限也约束重命名；FileDispositionInfo 为类4并要求 DELETE 权限；文件卷序列号和文件索引用于硬链接身份核对。此阶段实施结果尚未验证，不将设计当成果。

### Python 安全修正实跑（2026-11-27 04:51 +08:00）

- 主代理实施统一 writer 锁：独立 CLI 先主锁后 writer，外部 `--manifest` 先 writer 再读取，持有至 CLI 结束；关闭后不能继续写入或补记 Finish。第二写者冲突立即退出，不排队用旧内存覆盖。
- Delete 与 Archive 共用 `verified_remove`：Windows 源 READ|DELETE、share READ；备份只读保护到源删除结束，硬链接备份额外 share DELETE 并核对句柄文件身份；在相同句柄上读 SHA256 并以 FileDispositionInfo 删除。非 Windows 拒绝没有等价保护的删源，不回退路径 unlink。
- 先小范围重跑三个竞态单例均通过，再按原命令运行完整 Python 套件，**23/23 通过**。输出：`docs/evidence-sorter-undo-2026-11-27/python-run-p1-fixed.txt`；完整证据：`.workbuddy-ai/evidence/sorter-undo-p1-fixed/20261127-045042-ade936c4619c4093a65aa6d3f883144e/evidence.json`。
- 已读回竞态 hook：Delete 在真实备份 read 期间的 r+b 改写被 PermissionError 拒绝，未成功写入新内容；Archive 同窗口的替换也被拒绝；两写者用例第二进程被拒且父与第一写者 Entries 保留。不是把新内容删除当通过。
- 系统删除边界从路径 unlink 改为句柄后，原取消/删除失败注入移至真实句柄删除调用前；内容变更和竞态注入仍实际改写/尝试改写文件，全部旧断言保留。无注入会明确失败，不允许空跑假绿。C# 交棒与全套回归尚未验证，服务还不能最终报完成。
- 04:51–04:52 主代理用原命令重跑旧 C2 **15/15**、threefix smoke **25/25** 通过；输出 `legacy-c2-p1-fixed.txt`、`legacy-threefix-p1-fixed.txt`。旧脚本 UTC 时间保持原样，实际本机时段为 2026-11-27 04:51 +08:00。23项 JSON、两份真实竞态 hook 和双写者结果已另存上述 docs 证据目录，避免现场受忽略后失联。未更改构建/测试配置。
- 04:54 独立规格代理仅复审这两份 Python 产品与验证 diff：未发现尚存 P1/P2，认为原两项 P1 在 Python 侧关闭；代理未运行、未写入，且没有审 C# 未完成交棒，因此不是最终跨语言验收。

本次新增 Win32 实施依据（2026-11-27 +08:00 实际查阅）：
- Microsoft Learn，CreateFileW：https://learn.microsoft.com/en-us/windows/win32/api/fileapi/nf-fileapi-createfilew
- Microsoft Learn，SetFileInformationByHandle：https://learn.microsoft.com/en-us/windows/win32/api/fileapi/nf-fileapi-setfileinformationbyhandle
- Microsoft Learn，FILE_DISPOSITION_INFO：https://learn.microsoft.com/en-us/windows/win32/api/winbase/ns-winbase-file_disposition_info
- Microsoft Learn，GetFileInformationByHandle：https://learn.microsoft.com/en-us/windows/win32/api/fileapi/nf-fileapi-getfileinformationbyhandle

### 迁移方案提交（2026-11-27 04:55 +08:00）

- 独立方案已本地提交 `7d124af`，仅 `docs/WINUI-MIGRATION-PLAN-2026-11-27.md` 一个文件。包含源码白名单复用、四页原生重写顺序与截图合同、四个平台关卡、当前短诊断和14–20人日含缓冲估算；仍待主人和王姐拍板。
- 未创建 WinUI 工程、未安装依赖、未写迁移代码、未推送/合并；文末明确首版 `1511057` 必须连同安全修正使用，不能作为独立最终安全基线。C# 服务修正仍在施工，不把文档提交混作服务验收。

### 跨语言安全修正验收（2026-11-27 05:07 +08:00）

- 主代理用原命令 `dotnet build -c Release` 构建成功：**0 错误、3 条既有 IDE0051 警告**，未改配置。输出 `docs/evidence-sorter-undo-2026-11-27/build-release-p1-fixed.txt`。
- 主代理用同一独立工程真跑 `dotnet run --project tools/sorter-undo-test/SorterUndoTest.csproj -c Release -- --evidence D:/muse/MediaTools/tools/sorter-undo-test/evidence`，05:01:36–05:01:53 **53/53 通过、失败0**。已读回命令末尾和 JSON 的 Passed/Failed，不依赖截断预览。输出 `csharp-run-p1-fixed.txt`；原始 JSON 已逐字节复制并比对为 `csharp-results-p1-fixed.json`（均在上述 docs 证据目录）。完整合成现场为 `tools/sorter-undo-test/evidence/20261127-050136-2525a8cdfd84412491ee58bde409a26f/`。
- 新增5项覆盖：原生整理拒绝第二 Python 写者；Python writer 阻止 C# Undo；Undo 在预检及逆动作间一直持 writer；准确模式真实进程启动失败后重取 writer 并补记 Interrupted；子 CLI 退出后重取 writer 失败时永久封闭，连外层 catch 的 Finish(false) 也不能覆盖。既有准确模式真实 CLI 场景同步确认交棒前两锁持有、完成后释放、撤销恢复快照。
- C# Session、独立 Python CLI、外部 `--manifest` 和 Undo 统一双锁协议。实际内部方法为 `ReleaseWriterForPython` / `ReacquireWriterAfterPython`；主锁全程保留，writer 在调用会同步写 stdin 的 `RunStreaming` **之前**释放；子进程确认退出后先重取 writer 再 Reload，重取失败不等待、不重试、不得用旧内存补记。
- 测试工程运行另有 `EnableGenerateDocumentationFile` 分析器提示（其文档生成原本关闭）；不等于主解决方案新增构建警告，也未为消除提示修改工程。旧静态回归仍因历史 backups 基线缺失阻断，不能以53/53替代该项通过。
- 新建 `source-sha256-p1-fixed.txt`，12项产品/验证源码指纹全部核验匹配；旧 `source-sha256.txt` 保留其1511057历史含义。冻结 UI 未改动、未暂存，真实 App/设置/素材未触碰。安全修正待选择性提交及最终两轴独立复审，不提前宣称最终交付。

### 安全修正提交与最终复审启动（2026-11-27 05:09 +08:00）

- 安全修正已本地提交 **`278c1e4`**（29文件，含完整 C# JSON、Python竞态修前/修后证据、源码指纹和实施记录）；位于 `feat/ui-polish-1127`，未推送、未合并。首版1511057须连同此修正使用，不能单独当最终安全基线。
- 已实际检查 `git diff 8c00e3a...278c1e4 -- src/MediaTools.App src/MediaTools.Core/Theme` 为空；冻结 UI 与其他会话文件均未暂存或提交。服务源码与工程、脚本和本实施文档的限定 `git diff --check` 通过，原始 stdout 不为清理尾空白而改写。
- 最终 Standards / Spec 两路使用新上下文并行只读审阅，固定区间 `8c00e3a...278c1e4`，规格来源为本记录的服务-only范围与安全合同；此前的 Python 限定复审不替代此次全区间复审。结果待返回；同时准备包含同一提交 assets 的干净快照全量构建，不依赖冻结 UI 工作区。

### 已提交快照全量构建（2026-11-27 05:10 +08:00）

- 主代理从 `278c1e4` 用 `git archive` 导出 `.editorconfig`、`Directory.Build.props`、`MediaTools.sln`、`src`、`assets` 至项目内新的空目录 `.workbuddy-ai/commit-check/278c1e4/`，未带入工作区冻结 UI。
- 在该干净快照执行仓库 README 的全量命令 `dotnet build MediaTools.sln -c Release --no-incremental`，**成功，0错误、3条既有 IDE0051 警告**（ReadValue / CountReport / FindLatestReport），用时3.61秒；不是增量跳过分析器。原始命令输出：`docs/evidence-sorter-undo-2026-11-27/committed-tree-build-p1-fixed.txt`。
- 未启动真实 App，未发布/安装，未改工程配置；此项确认最终服务提交不依赖冻结 UI 便能构建，不等于 UI 截图验收或 WinUI 迁移验收。

### 最终两轴独立审阅返回（2026-11-27 05:16 +08:00）

固定审阅 `8c00e3a...278c1e4`，两名新上下文代理互相独立、只读，未运行 App、未改文件，未独立重跑测试；以下是静态审阅而非无缺陷保证。

#### Standards

1项成文规则偏离、2项判断型 smell，均为P3：

1. `SortManifestSession.cs`、`SortUndoService.cs`、`tools/sorter-undo-test/Program.cs` 新文件没有 `#nullable enable`，偏离 `docs/REFACTOR-REPORT.md:592` N2 的新文件逐步迁移约定。仅逐文件启用并诚实标注可空值，不改全局配置、不用空值抑制绕过。
2. possible Speculative Generality：`SorterService.cs` 的 `ArchiveClassifiedOriginals` 保留 `session = null` 默认值和直接 `File.Move` 回退，而唯一调用始终传会话；建议去掉无用兼容分支，直接由会话登记归置，避免两套语义。
3. possible Duplicated Code：`python-writer-blocks-csharp-undo` 的内联 Python 锁探测与已有 `ProbePythonLock` 重复；建议复用现有助手，保留真实进程及零动作/清单不变断言。

#### Spec

无有把握的新增问题。未发现确定的缺失/部分实现、范围扩张或实现错误；独立追踪双锁顺序、stdin前交棒、确认退出后重取writer、失败永久封闭与外层Finish(false)拒写、Python同句柄删源及硬链接身份、Undo全量预检和保守记录。提交区间无App/Theme改动，WinUI仅方案。静态定位：Session:148–194；SorterService:568–677；Undo:35–87、183–207；sort_manifest.py:158–169、216–243。

两轴汇总：**Standards 3项（最高P3），Spec 0项**，不相互抵消。已安排仅在上述4份服务/验证文件收敛三个局部规范问题；不改UI、不改协议、锁策略或工程配置。修改后须亲跑原构建和真实验收，再提交补充修正并复核；当前不能把尚未复验的规范修正算交付。范围/指纹留档 `docs/evidence-sorter-undo-2026-11-27/delivery-scope-check.txt`。

### 规范收尾期间的回归留档（2026-11-27 05:23 +08:00）

- 主代理05:21再次用原入口执行 Python 完整23项、旧C2 15项、threefix smoke 25项，分别 **23/23、15/15、25/25 通过**。未改断言/配置。输出 `python-run-standards-final.txt`、`legacy-c2-standards-final.txt`、`legacy-threefix-standards-final.txt`；完整 Python JSON 已复制并逐字节比对为 `python-results-standards-final.json`，均在 `docs/evidence-sorter-undo-2026-11-27/`。
- Python完整合成现场 `.workbuddy-ai/evidence/sorter-undo-final/20261127-052103-5d59afeeee164335885713cd7b7bf4e4/`；旧脚本JSON的UTC时间保持原样，对应本机05:21 +08:00。未触真实素材或运行WPF。
- 实施核对更正：Standards第3项引用的427–431实际属于 `csharp-lock-blocks-python-lock`，不是报告所称 `python-writer-blocks-csharp-undo`；后者已复用助手。消重按实际重复位置执行并保留断言，不为凑修复而动已正确位置。三文件可空标注和上述局部简化尚未编译复验，不能拿本次Python通过替代C#验收。

### 规范收尾亲跑复验（2026-11-27 05:30 +08:00）

- 三个新增C#文件启用 `#nullable enable`；以真实可空注解、JSON必需节点守卫及明确父目录检查处理，不改全局Nullable/工程配置，不引入空值抑制、pragma或强制类型绕过。内部DTO增加空串/集合初始化，原有JSON必要属性、空值、状态和路径验证仍保留。Session交棒直接取得已判空的writer句柄，锁顺序、释放与永久封闭策略不变。
- `ArchiveClassifiedOriginal` 核实仅一个调用点且已传会话，移除无用默认值与直接File.Move回退；`csharp-lock-blocks-python-lock` 改为复用真实Python `ProbePythonLock`，未删除零素材动作、两锁隔离和清单不变断言。基线与修后案例名称、顺序均为53项。
- 主代理05:28执行 `dotnet build MediaTools.sln -c Release --no-incremental`：**0错误、3条既有IDE0051**，无新增可空告警。输出 `build-release-standards-first.txt`。
- 主代理05:29以原 `dotnet run --project tools/sorter-undo-test/SorterUndoTest.csproj -c Release -- --evidence D:/muse/MediaTools/tools/sorter-undo-test/evidence` 真跑，**53/53通过、失败0**，无新增可空告警；仍保留原测试工程 EnableGenerateDocumentationFile 提示，未改配置隐藏。输出 `csharp-run-standards-first.txt`，完整JSON已复制并逐字节比对为 `csharp-results-standards-final.json`。现场 `tools/sorter-undo-test/evidence/20261127-052915-ae14bd616eb9477397519f536a27c9e2/`。
- 最新12项源码指纹 `source-sha256-standards-final.txt` 全部核验匹配，旧指纹保留历史含义；上述输出均在 `docs/evidence-sorter-undo-2026-11-27/`。未触冻结UI、真实App/设置/素材；待补充提交和规范修正复核后交付。

### 最终服务提交与干净全量构建（2026-11-27 05:32 +08:00）

- 规范收尾及最新验收证据已本地提交 **`b4cad8e`**，15文件。服务交付基线现在为此提交，包含1511057首版、278c1e4安全修正及本次规范收敛；7d124af仍是独立WinUI方案文档，无迁移代码。
- 从b4cad8e导出含 `.editorconfig`、根构建属性、解决方案、src及assets的全新空目录 `.workbuddy-ai/commit-check/b4cad8e/`，05:31执行同一 `dotnet build MediaTools.sln -c Release --no-incremental`，**0错误、3条既有IDE0051，成功**，3.03秒；不依赖工作区冻结界面。输出 `docs/evidence-sorter-undo-2026-11-27/committed-tree-build-standards-final.txt`。
- 两名原独立审阅者已分别仅对 `278c1e4...b4cad8e` 的小增量复核各自轴，结合此前全区间审阅；本句仅记录启动，结果待返回。未推送、未合并，不提前把复核结果写成通过。

### 最终复核与服务层交接（2026-11-27 05:34 +08:00）

#### Standards

原3项P3均已关闭，本增量新增发现0项：三文件已逐文件启用可空检查，真实判空而非抑制；归置仅通过必传会话登记；实际重复的C#锁用例已复用Python探测助手，退出码/输出及安全断言保留。审阅者确认此前案例名误记，本记录已更正。没有用规范结论抵消规格问题。

#### Spec

小增量无确定规格回归，无需进一步修改：DTO默认值未绕过必需属性/空值/状态/路径校验；RequireWriter返回同一已核验句柄，交棒顺序与永久封闭不变；唯一归置调用本来就传会话；53项用例及真实锁断言未放宽。结合此前 `8c00e3a...278c1e4` 审阅，最终覆盖区间 `8c00e3a...b4cad8e`；独立复核仅静态，不冒称独立重跑或无缺陷保证。

两轴最终汇总：**Standards 尚存0项（原3项P3已关闭），Spec 确定发现0项**。

#### 交付位置、证据与边界

- **仅服务层成果**：`feat/ui-polish-1127` 的服务基线 **`b4cad8e`**；包含持久化manifest、原生/Python统一双锁、同句柄删源保护、反向恢复/清理及真实文件自测。安全修正为278c1e4，1511057首版不可单独使用。最后的文档/证据提交不改变此产品基线。
- 主代理最新亲跑：C# **53/53**、Python **23/23**、旧C2 **15/15**、threefix smoke **25/25**；b4cad8e干净快照全量构建 **0错误、3条既有IDE0051**。测试工程原有文档生成分析器提示仍如实保留。详细文件见本记录05:23、05:30、05:32段；不是仅引用代理测试报告。
- 最终范围与12项源码指纹核验原始输出：`docs/evidence-sorter-undo-2026-11-27/delivery-scope-check-standards-final.txt`；服务源码与已验证提交一致，整个提交区间的App/Theme差异为空。原始输出中的UI脏工作区是明确冻结且排除的已有改动，不是待混入交付的内容。
- **WinUI只交方案**：`7d124af`，`docs/WINUI-MIGRATION-PLAN-2026-11-27.md`。独立新建工程、类级复用边界、四页原生重写与截图验收、四项平台重验、工作量估算均已写明；仍待主人和王姐拍板，未创建工程、未安装SDK、未写迁移代码。
- **不计交付/不假报通过**：冻结WPF界面未验收、未暂存/提交；旧 `verify_recognition_static.py --phase all` 仍因历史 `backups/.../entry-hashes.json` 缺失而阻断，未改测试绕过。没有运行真实App或修改AppData设置，素材全部合成。
- 已完成服务层收尾，旧WPF不再扩展；未推送、未合并，保留其他会话文件及冻结改动，不清理或回滚。合回主线由用户决定。
