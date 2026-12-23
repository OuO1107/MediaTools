# MediaTools 四支线合并前审查修复 + 全仓体检报告（v1.0.102）

- 时间：2026-12-24（Asia/Shanghai）
- 任务单：`mediatools-neon-audit-20261224`
- 基线：`feat/organize-10bit422-20261224@e3a3ac3`（叠加四条支线：`12e87ca` → `2879088` → `c12b830` → `e3a3ac3`）
- 本次分支：`feat/neon-audit-20261224`（不合并 `main`）
- 目标版本：`1.0.102`（plain tag `v1.0.102` prerelease，标准三件套）

---

## 一、四条支线逐行审查结论与修复清单

### 1. `feat/jianying-decrypt-20261224@12e87ca`（剪映解密 + draft_info + 变速/转场/特效/关键帧拆解明细）

总体结论：双解密入口、draft_info 兼容与 4 维度拆解框架完整；发现 **5 处真实缺陷**，已全部修复。

| # | 文件与位置 | 发现问题 | 修复方式 |
|---|---|---|---|
| 1 | `winui/src/MediaTools.Services/Resolve/JianyingDecryptNative.cs:102-135` | 5 参入口 `decrypt(flag)` 返回 `ok=True` 且非空但内容**非 JSON**时直接短路返回成功，不再回退尝试 4 参入口 `decrypt(plain)`；且 `CallDecryptFlag` 抛 `InvalidDataException` 时跳过 4 参回退；原第 110 行 `if (plain.Length > 0) lastNonEmpty = plain;` 因上方已返回或空串而不可达。 | 双入口均校 `Stage4DraftReader.LooksLikeJson(plain)` 才短路返回，非 JSON 或抛 `InvalidDataException` 时记录明细并自动回退尝试 4 参入口。 |
| 2 | `winui/src/MediaTools.Services/Resolve/DraftDecryptionService.cs:195-287` | `OrderCandidates` 排序比较器未先判 `left == right` 且用区分大小写 `==` 对比静态 `_preferred`（未做 Volatile 快照），违反 `IComparer` 反自反性（`Compare(x, x)` 返回 `-1`）；`FindComponents` 未按大小写去重。 | `Volatile.Read/Write` 读写 `_preferred`；排序先判 `OrdinalIgnoreCase` 相等返回 `0` 再判偏好与旧版优先；`FindComponents` 加去重。 |
| 3 | `winui/src/MediaTools.Services/Resolve/DraftTimelineReader.cs:456-486` | `TryReadCurveSpeed` 只要存在 `"curve_speed": {}` 就返回 `true`，当剪映写出空占位 `{ "name": "", "speed_points": [] }` 时会把常速片段误判为“曲线变速”。 | 改为 `return pointCount > 0 || name.Length > 0;`。 |
| 4 | `winui/src/MediaTools.Services/Resolve/DraftTimelineReader.cs:401-410` | `TryCanvasFromFile` 调用 `JsonDocument.Parse` 漏设 `MaxDepth = 1024`（默认 64），深层嵌套父草稿/元信息会抛 `JsonException` 导致画布分辨率回退失败。 | 补齐 `new JsonDocumentOptions { MaxDepth = 1024 }`，与其余 3 处解析入口一致。 |
| 5 | `winui/src/MediaTools.Services/Resolve/ResolveJson.cs:198-212` | `FindDraft` 在 `Directory.Exists(full)` 之前调用 `File.GetAttributes(full)`，不存在目录会抛原始 `FileNotFoundException` 而非预期中文 `DirectoryNotFoundException`。 | 调整顺序先判 `Directory.Exists(full)` 再查 `ReparsePoint`。 |

---

### 2. `feat/timeline-cache-20261224@2879088`（时间线本地持久化缓存 + 原地差量刷新 + 默认剪映路径）

总体结论：缓存先渲染 + 后台原地差量刷新 + 环境变量拼接默认剪映路径方向正确（未写死用户名、配置导出不含缓存）；但发现 **6 处高危/中危缺陷**（含一处二次启动即归零所有未变草稿计数的严重 Bug），已全部修复。

| # | 文件与位置 | 发现问题 | 修复方式 |
|---|---|---|---|
| 6 | `winui/src/MediaTools.Services/Resolve/TimelineDraftCache.cs:149-154` | **【高危】缓存回写清零计数**：`BuildEntry` 直接读 `timeline.Clips.Count / Flags.Count / Speeds.Count / Transitions.Count / Effects.Count / Keyframes.Count`。热启动命中缓存的条目处于 `IsSummaryOnly = true`，集合本身为空（Count=0），差量刷新或单稿转换后调用 `SaveForRoot` 会把所有未变草稿的 6 项计数**全写成 0**，导致下次启动「含标记」筛选失效、按片段数排序全 0、角标丢失。 | 改为 `DisplayClipCount`、`DisplayFlagCount` 及 `IsSummaryOnly ? Cached*Count : *.Count`；补回归断言验证 `CreateFromCache().ToCacheEntry()` 计数完整保留。 |
| 7 | `winui/src/MediaTools.Services/Resolve/TimelineDraftCache.cs:54-60` | `NormalizeRoot` 遇到多根复合键（含 `|`）时直接返回 `trimmed`，不对分段去尾斜杠与去重，导致带尾斜杠复合键无法命中缓存。 | 含 `|` 时改调 `NormalizeRootsKey(trimmed.Split('|', StringSplitOptions.RemoveEmptyEntries))`。 |
| 8 | `winui/src/MediaTools.WinUI/Pages/TimelinePage.xaml.cs:40-52, 599-640` | **【高危】转换前校验期间未加锁**：`OnConvert` 在 `await MediaToolPrompt.EnsureAsync` 与 `await Task.Run(() => Stage4DraftDisplay.Create(...))` 期间 `IsLocked == false`，双击可触发并发双转换，或在校验途中切选草稿导致转换旧项、UI 错乱。 | 新增 `_verifyingBeforeConvert` 纳入 `IsLocked`（`try/finally` 释放），并在 `await` 后复核关闭态与选中项一致性；保留后台刷新不锁操作。 |
| 9 | `winui/src/MediaTools.WinUI/Pages/Stage4DraftDisplay.cs:28` & `TimelinePage.xaml.cs:625` | `CreateFallback` 失败项错误存在 `_fallbackError` 而 `Timeline.Error` 为空，转换前校验弹框读 `selectedDisplay.Timeline.Error` 显示空白；且超过 64MB 预览上限的草稿文案明示“仍可使用原转换服务”，但转换前校验遇 `HasError` 一刀切拦停。 | 增加 `Stage4DraftDisplay.ErrorMessage` 统一汇总两处错误；仅在真正不可读时拦停，放行含“仍可使用原转换服务”的超限大草稿。 |
| 10 | `winui/src/MediaTools.WinUI/Pages/TimelinePage.Studio.cs:111-125` & `TimelinePage.xaml.cs:280, 365-469` | ① `ReconcileDraftsInPlace` 未把 `HasError / ErrorMessage / Thumbnail` 纳入变动判定，原先解密失败的草稿在补装 11.1 剪映并点「发现草稿」成功后，因文件大小与 mtime 未变被原地丢弃更新；② 选中项错误态转好时右侧预览不重刷；③ `cacheSnapshot` 优先磁盘旧快照而非内存已完整解析项；④ 缓存复用未校 `ThumbnailPath` 磁盘存在性；⑤ 多根组合点击「发现草稿」丢掉默认剪映目录且缓存失配。 | 补全 `HasError/ErrorMessage/Thumbnail` 变动对比、选中项错误态变化联动刷新、内存完整态优先、封面存在性核对，以及 `_activeRoots` 保留多根原地刷新。 |
| 11 | `winui/src/MediaTools.WinUI/Pages/TimelinePage.Studio.cs:364-396` | `LoadSelectedTimelineAsync` 异步调用 `Stage4DraftDisplay.Create` 无非取消异常兜底（fire-and-forget 易触发 `UnobservedTaskException`），且重载过时草稿后未调 `UpdateControls()` 也未回写缓存。 | 补齐异常处理回落 `CreateFallback`、重载后调 `UpdateControls()` 并在过时时写回缓存。 |

---

### 3. `feat/organize-perf-20261224@c12b830`（准确模式 ONNX 提速与持久化结果缓存） & `feat/organize-10bit422-20261224@e3a3ac3`（10bit 4:2:2 抽帧优化）

总体结论：核验确认**准确模式每条视频必走 ONNX**（元数据绝不替代 ONNX；快路径仅复用高置信度且不与元数据冲突的首帧 ONNX 结论，冲突或置信度 `<0.92` 必触发三帧 0.5/0.2/0.8 加权投票 `forceVote: true`）；同盘移动（Fast 模式 `MoveFileEx` rename）未退化；无写死显卡型号；结果缓存含 `SourcePath + SourceLength + SourceMtimeNs + ModelPath + ModelLength + ModelMtimeTicks + PolicyVersion(accurate_v3)`。发现 **5 处真实缺陷**，已全部修复。

| # | 文件与位置 | 发现问题 | 修复方式 |
|---|---|---|---|
| 12 | `winui/src/MediaTools.Services/Sorter/OrientationContentAnalyzer.cs:26-31, 401-434` & `OnnxOrientationClassifier.cs:268` | **【高危】共享 ONNX 会话并发释放竞态**：`AcquireClassifier` 替换静态 `_sharedClassifier` 时立即 `Dispose()` 旧实例，若并发分析器仍在调用 `Predict` 会触发 `ObjectDisposedException` 或原生访问冲突；`OnnxOrientationClassifier.Dispose()` 未加 `_gate` 锁且未置空 `_session`。 | `OnnxOrientationClassifier.Dispose()` 加 `lock (_gate)` 并置空 `_session`；`OrientationContentAnalyzer` 改为引用计数 `SharedSessionHolder`，旧会话标记 Retired 后待最后一个借用方释放时才 `Dispose()`。 |
| 13 | `winui/src/MediaTools.Services/Gpu/OnnxOrientationClassifier.cs:116-140` | `SelectBestDirectMlAdapter` 仅判断 `DedicatedVideoMemory > largestMemory`（初值 0），若 0 号槽是软件渲染器而 1 号槽是显存记为 0 的核显，`0 > 0` 不成立仍退回 0 号软件槽。 | 增加 `foundHardware` 标记，硬件适配器始终优于软件槽，先比 `DedicatedVideoMemory` 再比 `SharedSystemMemory`，并收窄 `catch` 异常类型。 |
| 14 | `winui/src/MediaTools.Services/Sorter/OrientationResultCache.cs:81-150` | ① `Flush()` 先把 `_dirty = false` 再调 `_store.Save()`，落盘失败时脏标记丢失不再重试；② 字典键与模型路径未做 `Path.GetFullPath` 归一化，含相对段路径会误判未命中。 | 落盘失败恢复 `_dirty = true`；增加 `NormalizePath` 统一归一化源路径与模型路径，并补自测。 |
| 15 | `winui/src/MediaTools.Services/Sorter/OrientationSortService.cs:365-373` | 准确模式复用缓存中 `onnx_agrees_metadata_v1` 条目时未校验 `cached.FramesUsed >= 1`，若缓存文件被异常篡改为 0 帧可能绕过 ONNX 核验红线。 | 缓存命中条件增加 `cached.FramesUsed >= 1` 守卫。 |
| 16 | `winui/src/MediaTools.Services/Sorter/OrientationContentAnalyzer.cs:195, 478-580` | ① 实测 FFmpeg 8.1.1 对 1 秒单 GOP 10bit 4:2:2 视频跑 `TryReadTwoFrames` 时，`-noaccurate_seek` 带入负 PTS 经 `concat` 触发 `Application provided invalid, non monotonically increasing dts` 告警；② `TryReadTwoFrames`、`TryReadFrameCore`、`ProbeDuration` 在非零退出或超时早返时未消费 `output`/`errorTask` 异步任务，易在 GC 时触发 `TaskScheduler.UnobservedTaskException` 记录 Fatal 日志。 | `TryReadTwoFrames` 滤镜链为两路输入加 `setpts=PTS-STARTPTS`（实测 1s/5s 10bit 4:2:2 均零告警输出精确 884,736 字节）；新增 `ObserveQuietly` 在早返/超时/取消路径安全观察后台流任务。 |

---

### 4. 体检顺手修复的小毛病（范围克制，不擅自重构）

| # | 文件与位置 | 问题 | 修复方式 |
|---|---|---|---|
| S1 | `winui/src/MediaTools.Services/MediaDependencies.cs:120-129, 316-333` | ① `FindTool` 对 `mpv` 重复遍历了一遍已在第 107 行扫过的 `FixedDirectories()`；② `ExternalTools.json` 中 `mpv.latestVersionUrl` 指向 `releases.atom`（XML），但 `GetLatestVersionAsync` 无条件 `JsonDocument.ParseAsync`，点 MPV「检查更新」必报 JSON 错。 | 移除重复循环；`.atom` 链接改用 `XDocument` 读取首条 `<entry><title>`。 |
| S2 | `winui/src/MediaTools.WinUI/Pages/MediaToolPrompt.cs:37-65` | 各功能页触发缺工具弹窗时未标红（未使用 `StudioErrorBrush`）且未设 `RequestedTheme`，与首页/设置页红字口径不统一。 | 主提示改用 `StudioErrorBrush` 加粗并跟随宿主 `ActualTheme`。 |
| S3 | `winui/src/MediaTools.WinUI/Pages/SettingsPage.Dependencies.cs:173-186` | 设置页工具卡仅看 `ToolInstallations`，未回读 `ReadConfiguredPath`（如导入或旧配置里的 `Tools.FfmpegPath` 失效路径），导致红字「路径已失效」漏标。 | 优先读 `ToolInstallations`，为空时回读 `ReadConfiguredPath` 以统一红字提示。 |
| S4 | `winui/src/MediaTools.WinUI/Pages/TimelinePage.Studio.cs:431` & `DraftDiscoveryService.cs:256,277,311` | ① 时间线页未下载 ffmpeg 时波形提示误写为“部分音频素材不可读”；② `DraftDiscoveryService` 3 处裸 `catch`。 | 缺 ffmpeg 时明确提示“未下载 ffmpeg，暂不生成音频波形（不影响转换）”；收窄 3 处裸 `catch` 为具体 IO/权限异常。 |

---

## 二、全仓体检清单（不含主观报喜）

### 2.1 死代码清单（遵循红线：只列清单，本次不执行删除）

| 类型 | 位置 | 说明与证据 | 建议动作（待主人拍板） |
|---|---|---|---|
| 未使用类与文件 | `winui/src/MediaTools.Services/Sorter/Probing/MediaProbeChain.cs` (`MediaProbeChain`) | 全仓（含 `winui/tests`）引用数为 0，`OrientationMetadataProbe` 直接调 `ContainerHeaderProbe.TryProbe`。 | 确认不再统计回落率后删除文件并从 csproj 移除 |
| 未使用私有方法 | `winui/src/MediaTools.WinUI/Pages/SorterPage.xaml.cs:509` (`SaveOptions()`) | 全仓 0 调用（已被 `SavePageOptions` 取代）。 | 确认后删除 |
| 未使用私有方法 | `winui/src/MediaTools.WinUI/Pages/SettingsPage.xaml.cs:692, 699` (`ShowTools`, `ShowTool`) | 全仓 0 调用（已被 `SettingsPage.Dependencies.cs` 工具卡取代）。 | 确认后删除 |
| 永久隐藏旧 UI 与处理函数 | `winui/src/MediaTools.WinUI/Pages/SettingsPage.xaml:109-120` (`ManualTools` Expander `Visibility="Collapsed"` 及 `OnnxModelPathBox/FfprobePathText/FfmpegPathText`) + `SettingsPage.xaml.cs:533-577` | `ManualTools` 无任何代码设为 `Visible`，但 `SettingsPage` 构造/重置仍在写这些隐藏控件文本与事件。 | 确认不再保留旧手动框后连同 XAML 一起清理（注意同步清理测试静态断言） |
| 未使用内部方法 | `winui/src/MediaTools.Services/Resolve/JianyingDecryptNative.cs:79` (`InvokeDecrypt`) | 已被 `InvokeDecryptDetailed` 取代，全仓 0 调用。 | 确认无外部测试调用后删除 |
| 未使用公共方法 | `winui/src/MediaTools.Services/Sorter/OrientationSortService.cs:161-190` (`ReadSourcesJson`, `ReadIdentifiedJson`, `WriteIdentifyJson`) | 早期 CLI/Python 桥接遗留方法，全仓（含 tests）0 调用。 | 确认无外部 CLI 契约后删除 |
| 历史 WPF 设置类 | `winui/src/MediaTools.Shared/Settings/AppSettings.cs` (`AppSettings`, `BossKeyGuardOptions`, `AppearanceOptions`, `WindowStateSettings`) | 仅在本文件内互相引用，WinUI 端已完全使用 `WinUiSettings` + `LegacySettingsMigration`（JSON 直读）。 | 核对是否有旧测试依赖后决定去留 |
| 历史排障探针 | `winui/src/MediaTools.WinUI/App.xaml.cs:515-628` (`StartupTrace`, 前缀 `[DEBUG-tid-xc-winui-startcrash-1129]`) | 注释标明“临时启动探针：定位完成后按此前缀清理”，目前每次启动仍写独立 `startup-*.log` 文件。 | 如不再需要首帧排障，可收敛到 `AppLog` 或按开关启用 |
| Lite 版死编译分支 | `winui/src/MediaTools.Services/Orientation/FastKeyframeExtractor.cs` 及 `#if MEDIATOOLS_BUNDLED_MEDIA` | 标准三件套走 `MediaToolsLite=true`，此分支不编译进发布包；仅完整版自测使用，属于条件编译非严格死代码，但需注意维护漂移。 | 保留并明确文档标注 |

---

### 2.2 异常被吞清单（高/中风险 vs 良性清理）

#### A. 中/高风险静默吞错（建议后续逐项补日志或收窄异常类型）

| 位置 | 代码现状 | 风险 |
|---|---|---|
| `winui/src/MediaTools.WinUI/Pages/MediaToolStatus.cs:67` | `catch { return missing; }`（读取 `MediaDependencies.Catalog` 失败时直接返回空缺失列表） | 若嵌入式 `ExternalTools.json` 异常损坏，首页红字横幅会静默误报“工具齐全”。建议至少记 `AppLog.Error`。 |
| `winui/src/MediaTools.WinUI/Settings/UiFontCatalog.cs:226` | `catch { return Array.Empty<UiFontOption>(); }` | DirectWrite 枚举字体失败完全无日志，用户只看到字体列表空白。建议记 `AppLog.Warn`。 |
| `winui/src/MediaTools.WinUI/Pages/BossKeyPage.xaml.cs:811` | `catch { return null; }`（加载窗口图标） | 裸 `catch` 无异常类型过滤，吞掉意外错误且无调试痕。 |
| `winui/src/MediaTools.WinUI/Pages/AssetParserPage.xaml.cs:265` | `catch (Exception) { }`（`FillFromClipboardAsync`） | 吞掉非剪贴板 COM 异常（如 `ExtractLinks` 逻辑错）。应收窄为 `COMException / UnauthorizedAccessException`。 |
| `winui/src/MediaTools.Services/AssetParser/ParserDownloadManager.cs:573` | `try { Changed?.Invoke(...); } catch { }` | 事件订阅方（UI 回调）抛异常被彻底吞掉，难以定位下载进度不刷新的 Bug。建议记 `AppLog.Warn`。 |
| `winui/src/MediaTools.Services/Sorter/Probing/ContainerHeaderProbe.cs:71` | `catch (Exception) { ... return false; }` | 畸形容器静默回落 ffprobe，虽不出错但掩盖解析器缺陷（无采样日志）。 |
| `winui/src/MediaTools.Shared/Platform/ToolLocator.cs:106` | `catch { } return null;` | 探测版本失败完全无记录。 |
| `winui/src/MediaTools.Shared/AppPaths.cs:46, 192, 350, 369, 382, 392` | 多处裸 `catch { }` | 目录探活/记住回退目录失败全静默，权限排障缺线索。 |
| `winui/src/MediaTools.WinUI/App.xaml.cs:104, 131` | `catch (Exception) { }`（读旧 WinUI 目录与备用目录迁移） | 备用目录配置迁移失败被完全吞掉，用户无感知且日志无痕。 |

#### B. 良性清理/释放类吞错（合理，但可按需收窄）
- `LutAudioPreview.cs:297,305,310,334,429,433`、`MpvSoftwarePlayer.cs:286,287,293`、`LutSplitPage.xaml.cs:1073,1074,1095,1162,1225`（音视频播放器 Dispose / 停止清理）
- `AppLog.cs:92,283,284`（日志器自身不得抛异常干扰主流程）
- `BossKeyLaunch.cs:183`、`MediaTools.BossKeyAgent/Program.cs:55`、`ExternalProcessRunner.cs:261,270,297`（进程终止与退出检查）
- `GpuLutPreviewEngine.cs:203`（日志回调保护）
- `LocalJsonCache.cs:108-109`、`MediaDependencies.cs:206,309,405,418,422`（临时文件清理与不可访问子目录跳过）

---

### 2.3 内存闲置约 814MB 根因实证拆解（大改动仅列方案，本次不擅自重构）

#### 实测证据（本机运行中实例 `MediaTools.WinUI.exe` PID `32904`，只读采集，零干扰）
- 进程当前状态（尚未加载 `onnxruntime.dll` 与 `libmpv-2.dll` 时）：
  - `Working Set`：**598.1 MB**
  - `Working Set - Private`：**431.2 MB**
  - `Private Bytes`：**629.6 MB**
  - 加载模块数：**276**（模块映射总计 **869.8 MB**），线程数：**97**，句柄数：**4,304**
- 模块体积构成 Top 分组：
  1. **剪映解密桥 `jianying-bridge`（36 个 DLL）**：模块映射合计 **403.7 MB**！
     - `cccreator.dll` 151.73 MB、`lens.dll` 85.07 MB、`videoeditor.dll` 63.03 MB、`avcodec-61.dll` 25.18 MB、`avutil-59.dll` 20.67 MB、`audioeffect.dll` 13.43 MB、`SvtAv1Enc.dll` 10.46 MB、`sscronet.dll` 8.55 MB 等
  2. **NVIDIA 显卡驱动（6 个 DLL）**：**190.1 MB**（`nvgpucomp64.dll` 94.05 MB、`nvwgf2umx.dll` 85.64 MB 等，由 WinUI/D3D11/Win2D 拉入）
  3. **WinAppSDK / WinUI（34 个 DLL）**：**87.5 MB**
  4. **.NET 10 Runtime（54 个 DLL）**：**46.7 MB**

#### 导致闲置升至 ~814MB 且永不回落的 5 条核心根因链

1. **【头号元凶，占 ~400–550 MB】剪映 `videoeditor.dll` 进程内常驻 + 原生 `std::string` 堆泄漏 + 首页开机即拉起**
   - `HomePage.xaml.cs:175` 打开首页即调 `HomePageSupport.ReadDrafts()`，且**绕过 `TimelineDraftCache`**，启动几秒内就调用 `Stage4DraftReader.Read()` → `JianyingDecryptNative.LoadModule()`，把整套剪映 C++ 视频引擎（36 个 DLL，403.7 MB）及其内部线程池（导致进程高达 97 线程）永久加载进 `MediaTools.WinUI.exe`（`Modules` 字典永不 `FreeLibrary`）。
   - 更致命：`JianyingDecryptNative.CallDecryptFlag/CallDecryptPlain` 为 `videoeditor.dll` 构造的返回 `std::string`（超过 15 字节 SSO 阈值走 C++ CRT 堆分配）只 `Marshal.Copy` 读出、**从未调用 C++ 析构/释放**。每解一份加密草稿就永久泄漏一份明文大小的原生堆内存（冷扫几百份草稿直接累加 100–250 MB 不可回收原生私有内存）。
2. **【二号大户，占 ~150–250 MB】`OrientationContentAnalyzer._sharedSession` 静态 DirectML 会话永不释放**
   - `OrientationContentAnalyzer.cs` 的共享 `OnnxOrientationClassifier`（DirectML `InferenceSession` + 80 MB 模型 + GPU/CPU Arena）是进程级 `static`，跑过一次素材整理准确模式后**闲置永不卸载**；结合上述 ~600 MB 基线，直接把常驻内存推到 **~814 MB 甚至 1 GB+**。
   - 此外 `SettingsPage.Studio.cs:156-163` 每次打开设置页都会临时构造 `new OnnxOrientationClassifier(...)` 做模型校验，也会把 `onnxruntime.dll` + DirectML 运行时拉进进程常驻。
3. **【三号大户，视图片量 50–200 MB】全 10 页 `NavigationCacheMode = Required` 且重资源页离页不释放**
   - 全部 10 个 Page 均为 `NavigationCacheMode.Required`，访问过的页面视觉树与数据永驻内存。
   - 只有 `LutSplitPage.LeaveStudioPage()` 做了规范的离页释放（清帧缓存、清色表、停播放器、释放 GPU 纹理）；
   - **`PhotoLayoutPage`** 在 `Unloaded` 中**从未释放** `_visuals` 里的 1600px 解码 `BitmapImage` 与 `_watermarkBitmap`；
   - **`TimelinePage`** 与 **`SorterPage`** 的 Win2D `CanvasControl`、完整 `_drafts` / `_lastResultFiles` 列表离页后常驻；
   - **`BossKeyPage`** `_iconCache`（最多 128 个图标）与 **`AssetParserPage`** `_history` 封面图离页不释放。
4. **【四号因素，最高可达数十分钟数十–数百 MB】`Stage4DraftReader.Cache` 明文字符串缓存无字节上限**
   - `DraftDecryptionService.cs:48` 仅限条数 `CacheLimit = 32`，但单条上限 `DraftReadLimit = 64 MB`，极端大草稿场景下仅此缓存就可占上百 MB（且永不过期、离页不裁剪）。
5. **【五号基线，~150–200 MB】WinUI 3 + WinAppSDK + D3D11/Win2D 驱动映射基线**
   - 属于桌面 GPU 合成框架固有底座，难以大幅压低，但关闭/最小化到托盘时可通过 `SetProcessWorkingSetSize(-1, -1)` 提示系统回收工作集。

#### 推荐治理路线（供主人拍板立项，本次不擅自重构）
- **P0（立竿见影降 ~450 MB）**：
  1. `HomePageSupport.ReadDrafts` 优先复用 `TimelineDraftCache`，仅对缺缓存或变动草稿解密；
  2. 将剪映解密隔离到**短生命周期独立子进程**（批量解完即退出，OS 一次性回收 403.7 MB 剪映 DLL + 全部 C++ `std::string` 堆泄漏 + 数十个后台线程），主进程永不加载 `videoeditor.dll`。
- **P1（再降 ~150–250 MB）**：
  3. 给 `OrientationContentAnalyzer._sharedSession` 加闲置超时自动释放（如空闲 2–5 分钟自动 `Dispose`）；
  4. `PhotoLayoutPage` 离页清空 `visual.Image.Source`（切回时 `LoadPreviewsAsync` 已支持按需重载）；`Stage4DraftReader.Cache` 加总字节预算上限（如 32 MB）。
- **P2（锦上添花）**：
  5. `SettingsPage` 模型校验改为检查文件与轻量校验（或复用共享会话）避免每次进设置页拉起 DirectML；最小化到托盘后做一次温和内存修剪。

---

### 2.4 全仓 10 页全量扫描与缓存现状矩阵

| 页面 | 扫描动作与位置 | 当前缓存现状 | 风险/结论 |
|---|---|---|---|
| **HomePage（概览）** | `HomePage.xaml.cs:175` → `HomePageSupport.ReadDrafts` → `DraftDiscoveryService.Scan` + 读前 12 条草稿 | **【无持久化缓存】** 仅受 `DraftDiscoveryService` 8 秒内存缓存保护，但首页每 **30 秒**轮询刷新一次，且**完全绕过 `TimelineDraftCache`**，每 30 秒触发一次全目录遍历！ | **待补缓存（高优）**：应复用 `TimelineDraftCache`。 |
| **TimelinePage（时间线）** | `TimelinePage.xaml.cs:324-434` → `DraftDiscoveryService.Scan` + `TimelineDraftCache` | **已有本地持久化缓存**（`timeline-drafts-cache.json`，mtime+size 差量复用，本次已修复计数归零等 6 处 Bug）。 | 已覆盖（仍需注意目录遍历本身在千级草稿下耗数秒）。 |
| **SorterPage（素材整理）** | `SorterService.Scan` / `OrientationSortService.BuildPlans` | 准确模式视频方向识别**已有持久化结果缓存**（`orientation-results-cache.json`）；**快速模式与按后缀模式无持久化缓存**（仅内存 `ScanPlanCache` 供「事前扫描→开始整理」单次复用），每次选目录/重扫均全量递归枚举目录与文件头。 | 中等：快速模式进程内 `ContainerHeaderProbe` 较快，超大目录可按需考虑目录级缓存。 |
| **LutSplitPage（分离 LUT）** | `LutSplitPage.Studio.cs:1203-1248` (`ReadCubeDirectory`) | **【无持久化目录缓存】** 仅网格尺寸有进程内 `LutGridSizeCache`，每次导入/重开 LUT 文件夹库都会 `RecurseSubdirectories = true` 全量递归扫描 `*.cube` 并逐文件解析头。 | **待补缓存（中优）**：大型 LUT 库（数千个 `.cube`）首次打开会全盘扫。 |
| **IngestPage（收卡台）** | `CardIngestService.cs:820`（源卡全量递归枚举）+ `CardIngestService.Batch.cs:25`（读历史记录） | **无缓存**。源卡可能随时热插拔变动，全量枚举属于正确设计（不可缓存源卡文件列表）；历史记录仅列应用目录 JSON，开销小。 | 合理（业务要求实时枚举存储卡）。 |
| **PhotoLayoutPage（照片拼版）** | `PhotoLayoutWorkspace.cs:427`（仅用户主动导入文件夹时 `TopDirectoryOnly` 枚举） | 无持久化目录缓存（单次手动导入后保存在工作区状态），属按需操作非重复全量扫描。 | 合理。 |
| **WatermarkPage（批量水印）** | `WatermarkOutputPlanner.cs:36`（仅用户拖入/选择文件夹时递归枚举） | 无目录缓存（单次手动导入入队），属按需操作。 | 合理。 |
| **AssetParserPage（素材解析）** | 无本地目录扫描，仅读写 `asset-parser/history.json`。 | 已有本地 JSON 持久化历史。 | 合理。 |
| **BossKeyPage（老板键）** | 窗口枚举经守护进程实时查询（窗口列表瞬变不可持久化缓存）。 | 图标有进程内 128 项 LRU `_iconCache`。 | 合理。 |
| **SettingsPage（设置）** | `UiFontCatalog` 枚举系统字体（内存缓存 `_fontsLoaded`）；`MediaDependencies.FindTool` 仅在缺失时探测。 | 进程内已缓存字体列表与工具登记结果。 | 合理。 |

---

### 2.5 外部工具未下载红字口径全覆盖核查矩阵

受控外部工具共 5 项（`ExternalTools.json`）：`ffmpeg`、`ffprobe`、`orientation-model`、`mpv`、`onnx-runtime`。

| 入口 / 页面 | 涉及工具 | 红字与提示口径现状 | 覆盖结论 |
|---|---|---|---|
| **HomePage 首页横幅** | 全部 5 项 | `MissingToolsBanner` 用 `StudioErrorBrush` 红字列出全部缺失工具名；点击弹窗逐项红字标工具名、功能影响与失效路径，提供「前往设置下载」直达设置工具区，绝不自动下载。 | **已全覆盖**（但 `MediaToolStatus.GetMissingTools:67` 吞掉 Catalog 异常，见 2.2 节）。 |
| **SettingsPage 外部工具区** | 全部 5 项 | 缺失徽章用 `StudioErrorBrush` 红字「缺失」，失效路径红字标「路径已失效，请重选或重新下载」（**本次 S3 已补齐回读 `ReadConfiguredPath`**）。注：`DependencyStatus` 总览行仍为普通次要文字。 | **已全覆盖**。 |
| **MediaToolPrompt 通用弹窗** | 被 Sorter / Timeline / LutSplit 复用 | **本次 S2 已补齐红字（`StudioErrorBrush`）与主题对齐**，明示功能影响与“不自动联网下载”，主按钮直达「前往设置下载」。 | **已对齐红字口径**。 |
| **SorterPage 素材整理** | 快速：`ffprobe`；准确：`ffprobe` + `ffmpeg` + `orientation-model` + `onnx-runtime` | 点击扫描/开始整理均经 `EnsureSorterToolsAsync` 逐项走 `MediaToolPrompt.EnsureAsync`；缺模型/缺运行库时准确模式保守标“人工确认”不猜方向。 | **已覆盖**。 |
| **TimelinePage 时间线** | 转换：`ffprobe`；音频波形：`ffmpeg` | 转换前走 `MediaToolPrompt.EnsureAsync(..., "ffprobe")`；**本次 S4 已补齐缺 `ffmpeg` 时波形提示栏明确写“未下载 ffmpeg，暂不生成音频波形（不影响转换）”**（不再误报“部分音频素材不可读”）。 | **已覆盖**（波形缺 ffmpeg 属降级提示非阻断，未用红字；转换缺 ffprobe 走红字弹窗）。 |
| **LutSplitPage 分离 LUT** | 视频探测/回退播放：`ffmpeg`；MPV 播放：`mpv` | ① 打开参考视频走 `MediaToolPrompt.EnsureAsync(..., "ffmpeg")`；② 手动切回 MPV 走 `MediaToolPrompt.EnsureAsync(..., "mpv")`；**缺口**：(a) 默认 MPV 不可用时 `PrewarmMpvRuntime` 仅用普通色文字提示“MPV 不可用 · 将自动回退 FFmpeg”，未标红；(b) 手动切换为 FFmpeg 后端时未即时调用 `EnsureAsync(..., "ffmpeg")`（延后到打开视频或播放失败时触发）。 | **基本覆盖，留 2 处小缺口**（列表记录，不改大交互）。 |
| **Ingest / PhotoLayout / Watermark / AssetParser / BossKey** | 无（已全量代码核查，不依赖 5 项外部工具） | 不涉及外部工具下载。 | **不适用（无需覆盖）**。 |

---

## 三、红线逐条核验

| 红线 | 核验结果与代码证据 |
|---|---|
| 准确模式元数据不许替代 ONNX 核验 | **通过**：`OrientationSortService.MakePlan` 对每条未命中缓存的视频必调 `analyzer.Detect`；缓存命中强制 `OrientationRecognitionPolicy.Accepts == "onnx_agrees_metadata_v1"` 且新增 `cached.FramesUsed >= 1`；首帧置信度 `<0.92` 或与元数据冲突强制走三帧加权投票（`forceVote: true`）；落盘前 `CopyPlan` 二次校验策略。 |
| 不写死显卡型号 | **通过**：全仓 grep 确认无显卡型号硬编码；`OnnxOrientationClassifier.SelectBestDirectMlAdapter` 仅按 DXGI 硬件标记、专用显存与共享显存通用排序。 |
| 整理落盘同盘移动不退化 | **通过**：快速模式 `OrientationSortService.CopyPlan` 与后缀模式 `SorterService.MoveToDestination` 均走 Win32 `MoveFileExW`（flags=0）同卷重命名，仅跨卷（Win32 17）才复制核验。 |
| 配置导出不带缓存 | **通过**：`ConfigBackupService.ExportToFile` 仅打包 `settings.json`、`bosskey.json`、`photo-layout-*.json`、`asset-parser` 选项与登录态，排除 `cache/`（`timeline-drafts-cache.json`、`orientation-results-cache.json`）、`logs/`、`Dependencies/`、`sorter-state/`；由 `TimelineReworkSelfTest` 与 `Batch1RestSelfTest` 双重断言验证。 |
| 删除不扩范围，删东西先列清单不执行 | **通过**：所有死代码仅列入 2.1 节清单，本次未删除任何文件或既有接口。 |

---

## 四、构建与全量自测结果

- 解决方案 Release 编译（`dotnet build winui/MediaTools.WinUI.sln -c Release -p:Platform=x64`）：**0 警告、0 错误**（全 5 个工程通过）。
- FFmpeg 8.1.1 双帧合并实测（`TryReadTwoFrames` 加 `setpts=PTS-STARTPTS`）：1s 单 GOP 与 5s 多 GOP 10bit 4:2:2 视频均 `exit=0`，精确输出 `884,736` 字节，零 DTS 告警。
- 全套自测（18 项，全通过，总计 **1,664+ 项断言 PASS**）：
  - `verify_bosskey_ui_v2.py`：PASS（16 actions）
  - `TimelineReworkSelfTest`：PASS（**139** checks，含真实加密草稿自动解密 + 本地缓存摘要回写计数保留 + 空 `curve_speed` 拦截 + 多根复合键归一化）
  - `StudioOverhaulSelfTest`（`-p:MediaToolsLite=true`）：PASS（**112** checks，含 10bit 4:2:2 + 方向结果缓存 + 相对路径归一化 + `forceVote=true` 三帧冲突投票）
  - `Batch1RestSelfTest`：PASS（**70** assertions，含 `1.0.102` 版本号 + 缺失工具红字 + 单 JSON 导出排除缓存）
  - `LutResamplerSelfTest`：PASS（**229** checks，含 `1.0.102`）
  - `LutSplitReworkSelfTest`：PASS（**200** checks）
  - `ParseLayoutSelfTest`：PASS（**58** assertions，含 `1.0.102`）
  - `AssetParserSelfTest`：PASS（**146** assertions，顺手修正过时的 4→5 工具清单计数断言并核对全部 5 项 ID）
  - `UpdateServiceSelfTest`：PASS（**156** assertions）
  - `WatermarkLogicSelfTest`：PASS（**33** checks）
  - `WatermarkWicSelfTest`：PASS
  - `PhotoLayoutEngineSelfTest`：PASS（**54** checks）
  - `PhotoLayoutExportSelfTest`：PASS（**37** checks）
  - `PhotoLayoutModuleSelfTest`：PASS（**35** checks）
  - `Stage5BossKeySelfTestRunner/Logic`：PASS（**60** assertions）
  - `Stage5BossKeySelfTestRunner/Controller`：PASS（**57** assertions）
  - `StudioShellSelfTestRunner/StudioShellSelfTest`：PASS（**179** checks = 129 + 50）
  - `BugBatchABackendSelfTest selftest`：PASS（**83** checks）
  - 注：`CoverPersistenceSelfTest` 为双阶段 `save/load` 隔离集成测试，本次未改动相关逻辑未重复运行。
- 发版目标：`tools/package_studio_installer.ps1` 构建标准三件套（`MediaTools-1.0.102-win-x64.zip`、`MediaTools-Setup-1.0.102-win-x64.exe`、`SHA256SUMS.txt`），发布 plain tag `v1.0.102` prerelease（不合并 `main`）。
