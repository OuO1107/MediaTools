# GPUI 前端总单最终报告

工单 MT-GPUI-FRONTEND-20261231。日期 2026-12-31。工作分支 `OuO1107/gpui-frontend-20261231`，代码与预览包基准提交 `31ab4bb74d7624a65da957cb290bb0173f6d5c20`；瘦身重打包提交 `ebd27290a4950413fb32a366631c3fa288c5254d`（基于 `1f14469`，工单 MT-GPUI-REPACK-DS-20261231）。当前只在本地提交，未 push、未合主线、未发布正式版。

## 全阶段交付

- 阶段 0：复测并确定 `gpui-fast 0.1.25` 与窗口移动循环补丁，记录重入/消息循环验证和 D3D11 GPU LUT 播放证据，见 `PHASE0-ENGINE-DECISION.md`。
- 阶段 1：建立 Windows 桌面壳、基础组件与系统接入，完成基础页面、外观、输入与布局自动化及阶段验收记录，见 `PHASE1-FOUNDATION-ACCEPTANCE.md`。
- 阶段 2：补齐契约、平台与服务层，23 组件展示库、格式转换/设置/照片拼版样板页和 D2 加密音乐辅助进程，见 `PHASE2-TEMPLATE-PAGES-ACCEPTANCE.md`。
- 阶段 3：11 页接入主工作树，完成 3a/3b 系统与业务整合。三个子单提交已订正为 sorter `603e856`、ingest `922a643`、batch `a21bbf0`，收口提交为 `7321546`。17 张截图、`isolated-verify.json` 和 winui-coexist 控制器原始日志已归档到 `phase3/`。阶段 3 原提验报告仍保留王姐与 Neon 的有条件通过结论。
- 阶段 4：接入 Rust `--mcp` stdio 宿主与 9 项工具，复用既有工具目录/参数契约、配置位置、AI 访问开关和 presence beacon。入口在单实例、托盘与 GPUI 窗口启动前处理 MCP 并退出。`initialize`、`ping`、`tools/list`、AI 访问关闭拒绝及工具调用进入自动化覆盖。

## 代码与自动化验证

最终 `cargo xtask ci` 退出码为 0。fmt、clippy（`-D warnings`）、Windows MSVC target check、workspace tests、contract 和 rules 均通过。测试汇总为 71 passed、0 failed、17 ignored；contract 为 20 模块 / 481 操作 / 172 个类型化操作 / 0 缺失。原始日志归档在 `phase4/ci/cargo-xtask-ci.log`。

阶段 3 细审 W1/W3/W4 修复位于 `31ab4bb`。`restore_file` 增加本地盘 `\\?\` 与 UNC `\\?\UNC\` 长路径前缀，并保留已有前缀；CI 中拒绝覆盖同名原件、拒绝篡改备份和长路径用例均通过。`prepare_rotation_undo` 覆盖有效记录、旋转标记变化、无效矩阵/角度、缺指纹字段和指纹不匹配；`verify_file_sha256` 在读取前 seek 到文件起点，游标位于中部/末尾的回归用例通过。

真实 DLL `real_sorter_roundtrip` 本轮复跑 1 passed。Extension 与 OrientationFast 各整理 3 项并恢复 3 项；OrientationAccurate 核验 6 帧、修正 1 项、复核 1 项并恢复 2 项；旧版 `action=rotate` 清单显示 `legacy action=rotate restored=1 SHA256 OK`。原始输出在 `desktop/target/phase4-real-sorter-20261231.log`。UNC 真实写入端到端未跑，长路径覆盖目前是单测证据。

## 预览包与解包（2026-12-31 瘦身重打包）

阶段 4 初版包 `desktop/target/gpui-preview-20261231/MediaTools-1.0.140-gpui-preview-win-x64.zip`（443,531,206 字节、621 文件）把外部工具整包装入，已由本单瘦身包取代。新包为 `desktop/target/gpui-preview-20261231-slim/MediaTools-1.0.140-gpui-preview-win-x64.zip`，打包来源 `desktop/target/release/mt-app.exe`，仓内打包源 `scripts/gpui-pack.py` 与清单 `scripts/gpui-tools.json`，打包记录代码提交 `ebd2729`。ZIP 大小 155,968,592 字节（约 148.7 MiB，较 443,531,206 字节减少 287,562,614 字节 / 64.8%），SHA-256 `13d15db21ad5c8620f7412e20482e91661e1f61840c2816a9db497c16f1370be`。压缩包含 602 个文件、未压缩 355,443,083 字节：主程序 `MediaTools.WinUI.exe` 43,874,304 字节；根目录 198 文件 129.6 MiB（主程序、`rust_lut_backend.dll`、`MediaTools.EncryptedMusicHelper.exe` 及共享 .NET 运行时等）；`bosskey/` 212 文件 110.1 MiB（`MediaTools.BossKeyAgent.exe` 及自包含运行时）；`decrypt-worker/` 191 文件 76.8 MiB（`MediaTools.DecryptWorker.exe` 及自包含运行时）；`Tools/parse-video.exe` 1 文件 22.4 MiB。包内只保留主程序本体、应用自有进程/组件和继续随包分发的 `parse-video.exe`。

打包按 `scripts/gpui-tools.json` 清单剔除 19 个文件 / 587,757,789 字节：`ffmpeg-shared/` 全部 5 个 DLL；`Tools/ffmpeg.exe`、`Tools/ffprobe.exe`、`Tools/libmpv-2.dll`、`Tools/FFmpeg-LICENSE.txt`；`Assets/Models/orientation.onnx`；`Dependencies/onnx-runtime/1.24.4/` 的 `onnxruntime.dll`、`DirectML.dll`、`onnxruntime_providers_shared.dll`；以及 `bosskey/` 自包含发布里重复的 `DirectML.dll`、`DirectML.Debug.dll`、`onnxruntime.dll`、`onnxruntime_providers_shared.dll`、`onnxruntime.lib`、`Microsoft.ML.OnnxRuntime.dll`。这些工具改为按现行 WinUI 口径在运行时外部解析：ffmpeg/ffprobe 走系统 `PATH`（WinGet Gyan.FFmpeg 8.1.1）；libmpv 与方向模型 v2 走 `%LocalAppData%\MediaTools\Dependencies`（依赖缓存候选目录）；ONNX 推理库走系统 `PATH` 中的 `onnxruntime.dll`；parse-video 保留在包内 `Tools/parse-video.exe`。GPUI 侧原先 `ToolsLocateFindRequest` 缺少 WinUI 同款的 `systemFolders`、`pathEnv`、`loadedRuntimeModule`、`xamlModulePath` 且字段名与 Rust 后端不一致，导致干净配置下除主程序外全部外部工具报缺失；本单按王姐裁决修复 `desktop/crates/mt-contract/src/tools.rs`、`desktop/crates/mt-platform/src/host_env.rs`、`desktop/crates/mt-services/src/tools_service.rs`，未改产品功能行为。修复后在隔离干净配置 + 正常机器环境变量下 `get_ingest_status` 返回 `toolsReady=true`、`missingTools=[]`。

打包脚本记录解压前 `app/` 目录 0 个文件，随后从 ZIP 解到该空目录。602 项逐项 SHA-256 对照来源，0 mismatch，退出码 0；重复打包得到相同 ZIP SHA-256。新打包记录、文件哈希清单和 ZIP 校验值归档在 `phase4/packaging-slim/package.jsonl`、`phase4/packaging-slim/files.json`、`phase4/packaging-slim/SHA256SUMS.txt`。ZIP 留在本地 `desktop/target/`，没有将大型发布载荷放进仓库。

解压版冒烟夹具源头已落入仓库 `scripts/gpui-preview-smoke.py`，保留上一单 `MEDIATOOLS_SORTER_STATE` 末段必须为 `sorter-state` 的修正；因外部工具已移出包，不再剥离 `PATH`，ffmpeg/ffprobe 检查改为运行机器外部 WinGet 8.1.1 工具，工具就绪检查改名为 `external tools ready`（仍保持 49 项检查）。在可交互桌面会话经计划任务对解压新包（同一 ZIP SHA-256）重跑：49 项检查全部通过，`smoke.jsonl` 末行 `errors=[]`、`exit_code=0`，排序落盘 1 项并撤销恢复原件（SHA-256 一致）；日志归档在 `phase4/smoke/slim-repack-20261231/`。初版 443MB 包的冒烟历史与修正过程保留在 `phase4/smoke/attempt-1-fixture-location/`、`phase4/smoke/attempt-2-passed/` 及 `phase4/packaging/`；真实服务 `real_sorter_roundtrip` 此前独立通过作为旁证。

## 遗留与未验

### 硬门禁

- 双物理屏跨屏拖动与不同 DPI 切换仍是正式切换前硬门禁，真机验收安排见下节。

### 真机必验

- 双物理屏跨屏拖动及跨屏 DPI 切换。当前办公室测试机只有一块物理屏。
- 主屏 LUT 视频播放的音画同步与主观观感。GPU/帧链自动测试不代表人耳、人眼真机验收。
- `BossKeyAgent.exe` 真实提权与守护流程。包内只核对文件存在，没有启动 UAC 真实流程。

### 外围

- Win11 Snap Layout 悬停层、Narrator/NVDA 实机朗读、100%/200% 物理 DPI 档位以及应用运行中跟随系统主题/高对比/关闭动画变更。
- 真实在线解析账号登录、外部工具下载/应用更新，以及真实 `.ncm`/`.qmc` 加密音频样例还原。本轮 parser 使用无效地址验证输入拒绝，helper 只做无参数 CLI 入口检查。
- 真实 UNC 路径写入端到端；现有前缀逻辑有本地单测。

## 最终状态

代码构建、CI（含外部工具解析契约修复后的 `cargo xtask ci` 全部通过）、瘦身预览包打包和 602 项干净目录解包哈希验证通过。预览包由 443.5MB 降至 156.0MB，包内只剩主程序、应用自有进程/组件与 `parse-video.exe`，外部工具按现行 WinUI 口径解析。阶段 3 W1/W3/W4 修复和 Rotate 真实服务回归通过；新包解压版冒烟 49/49 通过，排序落盘与撤销链路已实测；物理屏、主观音画和真实提权事项按真机清单交主人后续在办公室验。
