# BossKeyAgent 与 DecryptWorker Rust 重写报告（2026-12-31）

## 1. 范围与结论

本次将主程序启动的两个独立 .NET 进程改写为 Rust，并保持外部契约不变：

| 进程 | 旧实现 | 新实现 | 产物 |
|---|---|---|---|
| 老板键代理 | `winui/src/MediaTools.BossKeyAgent` (.NET 10 self-contained) | `desktop/crates/mt-bosskey-agent` | `bosskey/MediaTools.BossKeyAgent.exe` |
| 剪映解密代理 | `winui/src/MediaTools.DecryptWorker` (.NET 10 self-contained) | `desktop/crates/mt-decrypt-worker` | `decrypt-worker/MediaTools.DecryptWorker.exe` |

- 未修改任何 `winui/src` 旧源码，也未修改主程序 `mt-app` 及其 Rust 服务端代码；主程序仍按原路径与协议启动/通信。
- 打包脚本 `scripts/gpui-pack.py` + `scripts/gpui-tools.json` 将两个 .NET 自包含目录整体替换为两个 Rust 可执行文件；不再打包对应的 CLR、host、deps/runtimeconfig 或私有 DLL。
- `cargo xtask ci` 全绿；新瘦身包 201 文件、解压后 160,625,311 字节，ZIP 68,950,023 字节；桌面提取冒烟 49/49、`errors=[]`、`exit_code=0`。
- 两个进程的真实端到端验证均通过（见 §4）；真实 UAC 弹窗与部分真机场景仍需按 §6 人工验收，本报告不将其标为已通过。

## 2. 外部契约对照清单

### 2.1 MediaTools.BossKeyAgent

| 契约项 | 旧实现 | Rust 实现与验证 |
|---|---|---|
| 启动方式 | `--params-file <json>`（`pipeName/mainPid/mainStartTicksUtc/mainHwnd`，snake/camel 按原 `camelCase`）或 4 参数旧格式 | `launch.rs` 保留两种方式、5 秒参数文件超时、仅本地盘符、拒绝目录/重解析点/设备、16 KiB 上限、未知字段拒绝。E2E 走 `--params-file` 实际启动。 |
| 权限与 manifest | `requireAdministrator`、GUI 子系统 | `build.rs` 用 Windows SDK `rc.exe` 编译旧 `app.manifest` 为 RT_MANIFEST 资源并 `/MANIFEST:NO`；从 release exe 提取的 RT_MANIFEST 与旧 exe 逐字节一致（933 字节，含 `requireAdministrator`），PE subsystem=2。非提权直接启动得到 `ERROR_ELEVATION_REQUIRED(740)`。 |
| 退出码 | 0 正常；1 意外；3 握手超时/握手前 EOF；4 非管理员；5 参数无效；10 身份不符 | `main/lib/agent_loop` 映射保留。E2E 实测退出码 0、5（无效参数）、3（握手前关闭管道）及对应诊断文本；10 为身份校验失败路径，单元覆盖；4 代码保留（受 manifest 自动提权影响需真机特殊场景验证）。 |
| 诊断文件 | `MEDIATOOLS_DIAGNOSTICS_DIRECTORY` 或 `%LocalAppData%\MediaTools.WinUI\StartupDiagnostics`；`bosskey-{yyyyMMdd-HHmmss}-p{pid}.log` / `bosskey-task-*.log`；内容 `{ISO 本地时间}\r\n{原因}`；测试隔离变量跳过 | `diagnostics.rs` 保持前缀、命名、时区偏移、换行和跳过逻辑。E2E 实际生成 `bosskey-task-...log`（成功注册计划任务）以及退出码 5、3 的 `bosskey-2...log`。 |
| 命名管道 | 客户端连接 `\\.\pipe\mediatools.bosskey.<32hex>`，15 秒连接；异步双向、SQOS Identification；4 字节 LE 长度 + UTF-8 PascalCase JSON；最大帧 1 MiB | `agent_loop.rs` 使用等价 overlapped 读写、SQOS identification、15 秒连接预算（文件不存在也重试）、2 秒写预算；按页写 status，验证管道服务端 PID=主进程 PID。E2E 实际管道握手与消息往返通过。 |
| 身份与会话 | 校验父进程存在/启动 ticks/当前会话 SID、目标窗口属主；校验管道对端 PID | `native.rs` 实现；E2E 用错误的 ticks 会按身份拒绝退出（10），正确 ticks 正常通过；父进程退出/ExitGuard 结束路径保留。 |
| 协议 JSON | PascalCase、`UnmappedMemberHandling.Disallow`、`Version` 必填且=2；字段校验与中文错误信息；`MoreCandidates` 默认 false 不序列化 | `protocol.rs` 保持命名/拒未知字段/缺失默认值语义，并显式拒绝显式 `null`；保持多数值、枚举排序、绑定/预设/候选/分页上限及 chord 保留键规则，错误文本对齐旧实现。单元测试 16 项通过。 |
| 协议命令与状态机 | hello 前禁止其他命令、禁止重复 hello、请求 id 必增；apply/suspend/resume/toggle/restore/stop/configure/enumerate/foreground/ping；热键 ID 1↔2 事务切换、失败回滚；suspend/resume；退出恢复与恢复账本 | `agent_loop.rs`、`session.rs`、`targets.rs`、`recovery.rs` 移植。E2E 实测 hello、enumerate（32 候选 2 页，每页最多 16）、foreground、toggle、restore、suspend（模拟热键被忽略）、resume、apply 新快捷键、stop、退出码0、管道 EOF；热键 Ctrl+Alt+H 真实隐藏/恢复、切到 Ctrl+Alt+J 后旧键失效新键生效。 |
| 计划任务注册 | hello 后在后台 `schtasks /Create /TN MediaTools-BossKeyAgent /TR "\"exe\" --params-file \"handoff\\bosskey-launch.json\"" /SC ONCE /ST 00:00 /RL HIGHEST /F`，写 `bosskey-task` 诊断 | `launch.rs` 保持命令与诊断。E2E 确认任务被注册到当前测试 exe 与 handoff 目录，并写成功诊断；测试后已把本机任务恢复为原注册（旧安装路径/AppData 参数）。 |
| 隐藏/恢复副作用 | 窗口捕获/隐藏/恢复、托盘、音频暂停、恢复账本、ACL 恢复目录、启动恢复重试 | `native/targets/tray/audio/recovery` 全量移植。E2E 实测可见窗口被隐藏后 `IsWindowVisible=false`、恢复/停止后重新可见，`HiddenCount` 1→0，恢复账本目录在 ProgramData 存在。音频/托盘真实副作用未在 E2E 开启（见 §6）。 |

### 2.2 MediaTools.DecryptWorker

| 契约项 | 旧实现 | Rust 实现与验证 |
|---|---|---|
| 命令行 | `--pipe NAME --parent-pid N`；缺参/空 pipe 退出 2；父进程退出时后台退出 0 | `main.rs` 保持。E2E 实测无参 exit2、坏参 exit2、正常 session 退出0。 |
| 管道协议 | 当前用户/本机名管道；magic `0x5244594A`("JYDR")、LE int32；加密请求 `cmd=1 + dirLen/dir + payloadLen/payload`；quit `cmd=2`；应答 `magic + status u8 + detailLen/detail(≤64KiB) + plainLen/plain`；请求上限 256 MiB | `protocol.rs`/`pipe.rs` 保持。E2E 真实命名管道完成 decrypt + quit；Rust 与旧 .NET 实测输出逐字节一致。 |
| 解密原生桥 | 加载 `videoeditor.dll`，`*.dll_d_*` 变体复制到 `%TEMP%\MediaTools\jianying-bridge\<dir>\<base>.dll`，`AddDllDirectory`/`LoadLibraryExW`，优先 5 参 flag 导出再 4 参 plain 导出，MSVC x64 `std::string` ABI 32 字节布局，JSON 检查含 BOM/空白；失败拼接诊断 | `native.rs` 完整移植。真实夹具 `D:\muse\jianying-tool\test-fixtures\drafts\roundtrip-111-20261225\...\draft_content.json`（400,756 字节加密）用 `vendor-dll\11.1.0.14287-runtime` 解密：Rust/.NET 均 status=0、detail=`decrypt(flag) ok=True len=300515`、明文 300,515 字节、sha256 `8d9fc02601ffd911a4ab5f06ed63f51ab65b91500376d54af8b1c1f66a6869fd`、JSON 对象 18 顶层字段、exit0、stdout152/stderr0。坏目录 status2 `该目录里没有 videoeditor.dll`；tiny 非 JSON payload status1 `decrypt(flag) ok=False len=0，decrypt(plain) len=4 non-json` 且回传4字节。 |
| 失败路径/父进程看护 | 失败带 detail 返回 status 1 或异常 2；父进程退出即退出 | E2E 覆盖坏目录/tiny 失败 detail；父进程看护逻辑代码审查通过（E2E 中父进程保持存活）。 |

## 3. 打包与体积对比

`scripts/gpui-pack.py` 现在读取 `gpui-tools.json` 的 `rustRuntimeDirectories` 与 `rustBinaries`：先从 stage 剔除旧的 `bosskey/`、`decrypt-worker/` 整目录，再叠加 `desktop/target/release/` 下的两个 Rust exe，并断言两个目录下只能各有该 exe。

| 指标 | 上一版瘦身包 | 本版 Rust 进程包 | 变化 |
|---|---:|---:|---:|
| 打包文件数 | 602 | 201 | -401 |
| 解压后字节 | 355,443,083 | 160,625,311 | -194,817,772 |
| ZIP 字节 | 155,968,592 | 68,950,023 | -87,018,569 |
| ZIP SHA256 | `13d15db21ad5c8620f7412e20482e91661e1f61840c2816a9db497c16f1370be` | `0bbcb3fd3ccf09a532ad18e7b50975a19cce7cadab770c73ba2cd4ab8ad3658c` | - |
| `bosskey/` | .NET 自包含目录（多文件） | `MediaTools.BossKeyAgent.exe` 936,448 B | 仅 1 文件 |
| `decrypt-worker/` | .NET 自包含目录（多文件） | `MediaTools.DecryptWorker.exe` 250,368 B | 仅 1 文件 |

本次从 stage 替换掉的旧运行目录共 **409 文件 / 234,369,718 字节**；新两个 Rust 进程合计 **2 文件 / 1,186,816 字节**。根目录 .NET 文件仍保留，因为 `MediaTools.EncryptedMusicHelper.exe` 仍是 .NET 程序；本次未改动该 helper。

产物校验（`phase4/packaging-rust-processes/files.json` 全量 201 文件校验 0 不一致）：

- `bosskey/MediaTools.BossKeyAgent.exe`: 936,448 B，sha256 `a10a0faa19e4fb4205d5807557297310f4cc4e8533e8d42372dd24da829f7744`
- `decrypt-worker/MediaTools.DecryptWorker.exe`: 250,368 B，sha256 `a56c2dd73d8c5629539f2ebb4b4919864c628728014d7f94685e1c43df7e5dc3`
- `MediaTools.WinUI.exe`: 43,874,304 B，sha256 `b2d758caa269c64d274660dacb523c574453ff3410a720294debd280771f5b39`
- `Tools/parse-video.exe`: 23,525,888 B，sha256 `f204d2769bd1e1b66614c15de849117592d211d53580ed06cbadacb262963a2f`
- `rust_lut_backend.dll`: 11,271,168 B，sha256 `9e948f343cac3bd236f57cbc88eecad19ccd8212031e5cdf030693576530b964`
- `MediaTools.EncryptedMusicHelper.exe`: 162,816 B（未改动）

打包事件见 `phase4/packaging-rust-processes/package.jsonl`（`code_commit=be3a6fa…`，即改动基线；打包在提交前执行）。ZIP 位于 `desktop/target/gpui-preview-20261231-rust-processes/`。

## 4. 验证证据

| 验证 | 结果 | 证据 |
|---|---|---|
| `cd desktop && cargo xtask ci` | 全绿：fmt、clippy -D warnings、check x64、workspace tests、contract（20 模块/481 操作/172 类型化）、rules | `phase4/ci/cargo-xtask-ci-rust-processes.log` |
| 新 crates 测试 | `mt-bosskey-agent` 16 passed；`mt-decrypt-worker` 20 passed（包含于 xtask ci） | 同上 |
| 打包 | 201 文件、0 哈希不一致、exit_code=0；两个进程目录各仅 1 个 exe | `phase4/packaging-rust-processes/*`；复跑日志 `Temp/opencode/pack-rust.log` |
| 桌面提取冒烟 | **49/49 passed，`errors=[]`，`exit_code=0`**；`agent files` 新断言通过；worker 无参 exit2 | `phase4/smoke/rust-process-rewrite-20261231/smoke.jsonl`、`smoke-report.txt` 及全部 stdout/stderr/截图 |
| Worker 真实端到端 | 见 §2.2；真实加密夹具解密输出与旧 .NET 完全一致；坏目录/tiny 失败路径通过 | `phase4/rust-process-verification/worker-e2e.json` |
| Agent 提权真实端到端 | 最终 936,448 B release exe 在交互式管理员会话（Interactive Highest 任务）运行，`ok=true`、E2E 退出0；覆盖 hello/分页 enumerate/前景窗口/管道 toggle+restore/真实 Ctrl+Alt+H 与 Ctrl+Alt+J 热键/suspend/resume/stop/EOF/计划任务注册/退出码3与5诊断 | `phase4/rust-process-verification/agent-e2e.json`、`agent-e2e-stdout.log`、`agent-e2e-progress.log` |
| 测试环境清理 | Muse-SmokeRerunDS 已停；`D:\muse\stage4-smoke-desktop-ds.sh` 恢复原内容；测试期间覆盖的系统计划任务 `MediaTools-BossKeyAgent` 已恢复回原安装路径与 AppData 参数 | 本机现场；恢复工具 Temp/opencode/restore_bosskey_task.ps1 |

冒烟测试将新包解压到独立目录，主程序使用隔离配置与独立桌面（GPUI smoke），`MEDIA_TOOLS_TEST_NO_BOSSKEY=1`，覆盖窗口启动/关闭、配置备份、helper/worker 无参契约、ffmpeg/ffprobe、MCP 关闭/开启工具调用、照片排版/水印/LUT/音频/时间线/排序撤销等原 49 项，全部通过。

## 5. 变更文件

- 新增 `desktop/crates/mt-bosskey-agent/`：`Cargo.toml`、`build.rs`、`src/{main,lib,agent_loop,audio,diagnostics,error,exit_guard,launch,native,protocol,recovery,session,targets,tray,winutil}.rs`
- 新增 `desktop/crates/mt-decrypt-worker/`：`Cargo.toml`、`build.rs`、`src/{main,native,pipe,protocol}.rs`
- 修改 `desktop/Cargo.lock`（新增工作区 crate 依赖解析）
- 修改 `scripts/gpui-pack.py`（旧 runtime 目录整体替换为 Rust release 二进制 + 断言/记录）
- 修改 `scripts/gpui-tools.json`（`rustRuntimeDirectories`/`rustBinaries`；删除不再有意义的旧 bosskey DirectML/ONNX 排除项）
- 修改 `scripts/gpui-preview-smoke.py`（`agent files` 改为断言两个进程目录各只有一个非空 exe、不携带 .NET 伴生文件；保持 49 项）
- 新增本报告与 `docs/gpui-frontend-20261231/phase4/{ci/cargo-xtask-ci-rust-processes.log, packaging-rust-processes/*, rust-process-verification/*, smoke/rust-process-rewrite-20261231/*}`

未改 `winui/src/**` 与 `mt-services` 等主程序代码。基线 HEAD `be3a6faf6a34fab1e4ba744c1657ce45515c82f7`，分支 `OuO1107/gpui-frontend-20261231`。

## 6. 必须在真机人工验收的项目（未在本次测试中证明）

以下项目受测试环境/范围限制**不能**标为真机通过：

1. **真实 UAC 交互**：从普通（非提权）主程序启动 `bosskey/MediaTools.BossKeyAgent.exe --params-file ...` 时弹出 Windows UAC，点击“是”后提权连接、点击“否”后主程序正确显示取消提示且无残留。本次是用已提权的交互会话启动 agent（验证了其内部逻辑），没有自动点击真实 UAC 弹窗。
2. **真实热键与多应用绑定**：在真实桌面绑定常见目标应用（含多窗口、管理员权限窗口、UWP/受保护窗口、窗口响应慢/无响应场景），验证藏/恢复、超时保留账本、重启恢复；本次用测试窗口验证了单窗口真实热键和原生隐藏。
3. **托盘/音频/隐藏自身副作用**：旧契约中 `HideTray=true`、`PauseMedia=true`、`HideSelf=true` 涉及的 Explorer 托盘按钮恢复、音频会话静音/恢复在当前 E2E 使用测试选项关闭了这些副作用（`PauseMedia=false`），需真机开启验证；对应 Rust 代码已移植并有单元测试。
4. **启动自动恢复与会话结束保护**：进程崩溃/注销/关机后重启，恢复账本 `pending.json` 的存在、重试、清理；`WM_QUERYENDSESSION`/退出保护隐藏窗口的真实注销重启行为；恢复目录 ACL 在目标机器 ProgramData 权限/多用户下的表现（本次仅验证目录存在与正常 exit 清理）。
5. **计划任务真机首次切换**：真实安装新包后首次 hello 会把 `MediaTools-BossKeyAgent` 计划任务重写为新安装路径/参数；需确认任务下次登录以最高权限成功拉起新 Rust exe（测试环境已将任务恢复旧路径，未验证重启）。
6. **主程序既有客户端契约差异（非本次改动，主程序保持未动）**：只读审计发现现有 Rust `mt-services` 老板键客户端相对旧 WinUI C# 存在既有限制：单次读包超时 6s（旧主端 60s）、连接预算 25s（旧 45s）、未校验服务端管道 ACL/对端身份、分页回复校验较弱，且偏好 JSON 读取不校验配置。正常操作已由本次 E2E/冒烟覆盖；高负载/慢恢复（例如多窗口 + 托盘/音频）下是否会被 6s 读超时提前判失败，需真机验证。本次按“主程序不改”约束未修改这些代码。
7. **完整主程序真实流程**：本次分别验证了主程序打包冒烟与两个子进程的真实端到端，未在真实 UAC 主程序里点开老板键设置/录制快捷键并完整走一遍 UI；也未通过主程序时间线 UI 对真实加密草稿触发一次 worker 解密（worker 本身已用真实加密夹具直接验证）。
8. **退出码 4（非管理员令牌）与部分边界**：因 manifest 会自动请求提权，普通启动表现为系统 740/ UAC，而非直接进入代码的 exit4；需在特殊令牌场景确认。128 候选满额、64 绑定/预设边界与热键被占用回滚已在单元测试覆盖，但未做真机满额压力。

## 7. 结论

在“主程序不动”的边界内，两个 .NET 子进程的 Rust 替代品已完成可打包、可启动、协议兼容与真实数据端到端验证：CI 全绿，新瘦身包 201 文件且两个进程目录仅含单个 Rust exe，桌面冒烟 49/49。真实 UAC 点击与上列真机场景须按 §6 由真机人工验收，不能以本次测试替代。
