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
