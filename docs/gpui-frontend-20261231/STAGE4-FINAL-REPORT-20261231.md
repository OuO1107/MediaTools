# GPUI 前端总单最终报告

工单 MT-GPUI-FRONTEND-20261231。日期 2026-12-31。工作分支 `OuO1107/gpui-frontend-20261231`，代码与预览包基准提交 `31ab4bb74d7624a65da957cb290bb0173f6d5c20`。当前只在本地提交，未 push、未合主线、未发布正式版。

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

## 预览包与解包

本地包为 `desktop/target/gpui-preview-20261231/MediaTools-1.0.140-gpui-preview-win-x64.zip`，打包来源 `desktop/target/release/mt-app.exe`，打包记录的代码提交为 `31ab4bb`。ZIP 大小 443,531,206 字节，SHA-256 `2ccfce1281bdc5818a520c30ace5c82234676d1e17c68d4e6b08d29fdb127c5f`。压缩包含 621 个文件、未压缩 943,190,632 字节，含 `MediaTools.WinUI.exe`、`MediaTools.EncryptedMusicHelper.exe`、`bosskey/MediaTools.BossKeyAgent.exe`、`decrypt-worker/MediaTools.DecryptWorker.exe`、后端 DLL、模型和外部工具。主 exe 为 43,864,064 字节。

打包脚本记录解压前 `app/` 目录 0 个文件，随后从 ZIP 解到该空目录。621 项逐项 SHA-256 对照来源，0 mismatch，退出码 0。原始打包记录、文件哈希清单和 ZIP 校验值分别在 `phase4/packaging/package.jsonl`、`phase4/packaging/files.json`、`phase4/packaging/SHA256SUMS.txt`。ZIP 留在本地 `desktop/target/`，没有将大型发布载荷放进仓库。

解压目录隔离冒烟首轮共 49 项检查，47 通过、2 失败。窗口启动/干净关闭/非空截图、配置备份、D2/DecryptWorker CLI 入口、BossKeyAgent 文件、FFmpeg/ffprobe 8.0.1、MCP 初始化与 9 工具目录、AI 访问开关、FLAC 转换、拼版 JPG、LUT 检查/导出、水印 PNG、时间线发现/转换、无效 URL 拒绝、排序 dry-run 和未知配置字段保留均通过。`sort_media(dryRun=false)` 创建清单失败，随后 `undo_sort` 返回 `NO_SORT_RECORD`。错误解码为隔离模式只允许整理固定 `TestRoot/SorterInput`，首轮夹具把排序输入放在其兄弟目录，触发了现有隔离保护。

随后两次调用都在业务检查开始前退出，分别因冒烟脚本不能复用已有 `logs/` 目录，以及已有隔离配置目录导致 `FileExistsError`。冒烟夹具与日志路径已在本地忽略的 `desktop/target/gpui-preview-smoke.py` 修正，但同一验证已达到 3 次上限，未再运行。首轮原始日志和截图归档在 `phase4/smoke/attempt-1-fixture-location/attempt-1-failed/`。

阶段 4 提交后补验：王姐在真实桌面会话清空隔离目录复跑仍为 47/49，失败仍是 `sort manifest` 与 `undo via shared settings`。根因定位为夹具与程序口径不一致：`rust/lut-backend/src/operations/sortstate/paths.rs` 第 66–75 行要求隔离模式下 `MEDIATOOLS_SORTER_STATE` 必须通过第 26–33 行 `is_valid_override` 校验（绝对路径且末段目录名必须为 `sorter-state`），而 `desktop/target/gpui-preview-smoke.py` 第 11 行把该变量设为 `isolated/sorter`，于是创建整理清单时被隔离护栏拒绝，随后 `undo_sort` 返回 `NO_SORT_RECORD`。仅修正夹具该行指向 `isolated/sorter-state`，未改产品代码；在可交互桌面会话经计划任务重跑解压版冒烟，49 项检查全部通过，`smoke.jsonl` 末行 `errors=[]`、`exit_code=0`，排序落盘 1 项并撤销恢复原件（SHA-256 一致）。通过日志归档在 `phase4/smoke/attempt-2-passed/`。真实服务 `real_sorter_roundtrip` 独立通过作为旁证。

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

代码构建、CI、预览包打包和 621 项干净目录解包哈希验证通过。阶段 3 W1/W3/W4 修复和 Rotate 真实服务回归通过。解压版冒烟补验 49/49 通过，包内排序落盘与撤销链路已实测；物理屏、主观音画和真实提权事项按真机清单交主人后续在办公室验。
