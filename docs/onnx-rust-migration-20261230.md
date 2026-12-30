# ONNX 方向识别迁移自验 · 2026-12-30 16:19（UTC+8）

**自验通过，待王姐复核。** 办公室 RTX 3060 实机上，本单仅替换 ONNX 推理会话的同场净变化为全库 +188.29 ms（+1.30%，极差重叠）、单帧 +0.238 ms（+3.22%）。准确扫描 1,100 个文件的中位数从同期 C# 的 14.464 秒增至 Rust 的 14.653 秒。较旧全链基线 17.442 秒缩短 15.99%，其中包含前置 Rust 抽帧与探测迁移的收益。298 帧、99 次投票、最终逐文件结果均一致。两套 ORT 的生产扫描都由 DirectML 执行。

整合分支 `OuO1107/onnx-rust-20261230`，三轮性能测量使用代码 `8383bf2`。三路均从 `746b2d4` 开出，使用 Orca 的 `opencode`、`opencode-go/deepseek-v4.1-flash`、`high`。本地交付，main 在 `9a9338d`，尝鲜版 v1.0.136 标签在 `9db55c4`，本单未合 main、未发版。

| 分工 | Dispatch | 子单提交 | 整合 |
|---|---|---|---|
| Rust 会话 | `ctx_aceaebce113f` | `6b68ee2` | `e9a7382` |
| C# 接缝 | `ctx_524b49dbecd0` | `e364f2c` | `cbbbab3` |
| 帧接缝验证 | `ctx_01f4334e6693` | `f56fd1b` | `cb0cc39` 取运行期断言，子单静态检查针对迁移前源码 |

## 生产路径和生命周期

沿用探针 `a82939c` 的动态加载方案。`ort 2.0.0-rc.15` 使用 `api-24` 和 DirectML EP，关闭内存模式，顺序执行，固定 `batch_size=1`。Rust 按 DXGI 序号查询设备，拒绝软件适配器。启用 DirectML 时，EP 注册失败、设备无效或要求 CPU 回退均返回错误。显式关闭 DirectML 才创建 CPU 兼容会话。[Rust 会话](../rust/lut-backend/src/operations/sorter/onnx.rs#L146)

- `sorter.onnx.open` 接收 `modelPath`、`runtimePath`、`enableDirectMl`、`directMlDeviceId`，返回 `sessionId`。模型加载、EP 绑定、张量推理、概率、横竖得分与单帧裁决在 Rust 完成。
- `sorter.onnx.batch` 传 `sessionId` 与 `items[{index,offsetBytes,lengthBytes}]`。每帧为 1,769,472 字节的小端 f32 NCHW `[1,3,384,384]`。宿主同步固定单帧数组，多帧才合并。每项返回 logits、概率、得分、方向、置信度、设备与 EP。C# 检查返回顺序、错误、设备与数值，直接读取单帧结果。[接缝](../winui/src/MediaTools.Services/Gpu/OnnxOrientationClassifier.cs#L193)
- 整合时去掉常驻模型缓存。原有共享租约按模型指纹和模式复用分类器。最后一个使用者退出 3 分钟后，或托盘修剪、退出、模型换代时，`Dispose` 调用 `sorter.onnx.close`，Rust 按编号移除会话。其他分类器持有独立编号。自测覆盖无效设备、混批坏帧、显式 CPU、会话释放和旧编号失效。[生命周期测试](../winui/tests/BugBatchABackendSelfTest.Acceptance.cs#L858)

## 准确模式与 DirectML

合成库副本在 `D:/muse/perf-test-lib/_perf/rust-ctrl-20261230/onnx-migration/scan/fixture`，与 `D:/muse/perf-test-lib/` 逐个 SHA-256 核对 1,100 份输入及模型、FFmpeg、ffprobe。模型 `orientation.onnx` 为 `cffe911c1dff47fbfbbd90110aaab9c07134645c460d35b3ae8832079bea91ba`。`benchmark-scan` 顶层 `InputFiles` 只数根目录直属文件，嵌套库显示 0。复核使用 `Runs[0].Files` 及去重后的 `FileDetails`，均为 1,100。

1,000 图、2 横、61 竖、37 待复核。37 条 Error 均与原结果相同，24 条元数据冲突、13 条低置信度。100 条视频全部走内容推理，其中 1 条首帧通过，99 条追加两帧。首帧 50%，置信度低于 0.92 或方向冲突时再取 20% 和 80%，沿用 0.50 / 0.25 / 0.25 权重和 0.70 复核线。全库三轮逐相对路径核 `Bytes`、`Category`、`FramesUsed`、`Review`、`Error`，与旧基线和同期 C# 对照均零差异。

逐帧诊断用独立构建，`trace.py` 在两端同一份 `OrientationContentAnalyzer.cs` 的三处预测后和投票后追加只读取值的记录。按相对路径与位置配对，先核张量 SHA-256，再核方向、4 个 float32 概率、横竖 float32 得分、float64 置信度及 DirectML 状态。全库 298/298 帧、1,192/1,192 个概率、99/99 次投票逐位一致。三大视频子集另跑 9 帧、3 次投票也一致。子集与全库有重叠。

另用正式构建 `benchmark-scan` 单开 `MEDIATOOLS_ONNX_PROFILE=1` 和隔离根采集 ORT 事件。两次实测设备均为 `NVIDIA GeForce RTX 3060`，DXGI 0。每次一个会话，1 帧全零预热加 298 帧实测。每个 `model_run` 对应一个 `DmlFusedNode_0_0`，输入 `[1,3,384,384]`，输出 `[1,4]`。

| 运行库 | 归档子目录 | DmlExecutionProvider | CPU 节点 | 逐文件差异 |
|---|---|---:|---:|---:|
| 基准程序 ORT 1.24（DirectML NuGet 1.24.4） | `profile/` | 299 | 0 | 0 |
| 从 136 完整包复制的 ORT 1.28.3 和 DirectML | `package136/` | 299 | 0 | 0 |

## 性能复测

生产 `BugBatchABackendSelfTest benchmark-scan <SorterInput> <model> <ffmpeg> <ffprobe> 32 1 <json>` 调用 `SorterService.Scan`，准确模式、DirectML 开、新进程、无识别缓存复用。`benchmark-onnx <model> 1 20 <json>` 在构造预热后对零张量连跑 20 次。用 `runner.py` 的 Windows Job Object，每场景每端 3 个独立进程，前后顺序为 C#→Rust、Rust→C#、C#→Rust。计时构建关闭逐帧记录与 ORT 采样。同期对照只替换为 `746b2d4` 的原 C# 分类器，测试入口、Rust 抽帧 DLL、模型、ORT、DirectML 均一致。旧全链基线取历史原始 Job。

| 场景 | 旧基线 ms | 同期 C# ms（最小–最大） | Rust ms（最小–最大） |
|---|---:|---:|---:|
| 全库扫描 | 17442.36 | 14464.33（14238.49–14556.33） | 14652.62（14279.93–14713.32） |
| 三大视频 | 2469.63 | 1886.44（1847.01–2051.87） | 1871.79（1868.31–1876.30） |
| 单视频 clip_000.mp4 | — | 1724.18（1627.35–1777.07） | 1752.50（1628.57–1785.35） |
| 单图 img_1080p_0002_0102.jpg | — | 100.74（98.72–141.65） | 105.45（102.56–118.87） |
| 建会话含预热 | 1018.66 | 1059.70（1051.84–1073.21） | 1096.07（1095.17–1106.20） |
| 单帧推理 | 7.891 | 7.398（7.248–7.753） | 7.636（7.571–7.646） |

Rust 单帧较同期 C# 多 0.238 ms（3.22%）。单视频 3 帧待复核，单图直接识别为 Image。两者的 `IdentifyMs` 中位数分别为 7.99 和 6.11 ms，表中扫描项用包含初始化、探测和抽帧的 `ElapsedMs`。

| Job 中位数 | 墙钟 s | CPU s | 峰值 MiB | 读 B | 写 B |
|---|---:|---:|---:|---:|---:|
| 全库旧基线 | 17.5754 | 85.2031 | 1747.91 | 11730114544 | 132670796 |
| 全库同期 C# | 14.5809 | 52.5469 | 1888.79 | 7368478716 | 659863781 |
| 全库 Rust | 14.7744 | 54.1406 | 1900.05 | 7367144124 | 659863978 |
| 三大视频 Rust | 1.9740 | 3.6406 | 936.20 | 516398819 | 19919909 |
| 单视频 Rust | 1.8620 | 2.8281 | 629.75 | 233545991 | 6644980 |
| 单图 Rust | 0.1828 | 0.1875 | 8.67 | 0 | 1594 |
| 单会话 20 次 Rust | 1.4280 | 1.6094 | 481.31 | 84731817 | 3194 |

全库峰值比同期 C# 高 11.26 MiB，比历史基线高 152.14 MiB。现行两端都将归一化帧暂存，298 帧共 527,302,656 字节。单图 Job 的读计数原值为 0，Job 在进程启动后挂接，短进程资源数字可能漏计启动阶段。

## 构建、自测与复算

首次整合编译漏引 DXGI 类型，补齐后 Rust Release 单测 16/16。最终 `dotnet build winui/MediaTools.WinUI.sln -c Release -p:Platform=x64` 零警告零错误，`pwsh -File scripts/selftest.ps1 -Tier full` 通过，BugBatch 149、整理页 82、StudioShell 701。实际提供模型，准确模式复用、损坏视频、无视频轨、空目录、中途取消、暂存清理和回调异常均通过。另做过轻量版 Services 编译。实机验证范围为合成库及上述两套 ORT，未覆盖 WinUI 交互、独立安装、轻量版运行和其他 GPU。长 GOP 下软件快路可能命中同一关键帧，沿用现有抽帧策略。

离线复核在仓库根执行 `python -X utf8 docs/onnx-rust-migration-20261230/verify.py`。区间数组按中位数、最小值、最大值排列。[复算脚本](onnx-rust-migration-20261230/verify.py) · [结果](onnx-rust-migration-20261230/summary.json) · [原始证据](onnx-rust-migration-20261230/raw.zip)

归档 SHA-256 `b2c1f445daf5f49d45cb98efb68e8dbcdbf5032570b17aafdbc4d4cf21df87ec`。`original/` 为历史基线，`reference/` 与 `rust/` 为计时轮，`diagnostic/{csharp,rust}/` 为逐帧 JSONL，`profile/` 和 `package136/` 保存 ORT 原始事件。根目录含构建与 full 日志、计时和取证脚本。办公室原件在 `D:/muse/perf-test-lib/_perf/rust-ctrl-20261230/onnx-migration/`。

## 12 月 30 日 16:46 整改复测（UTC+8）

环境构建成功后再登记运行库路径。会话关闭时在锁内置位，批内关闭用例验证首帧保留、后续帧拒绝。隔离测试触发 ORT 环境创建失败，确认路径和环境均为空。RTX 3060 实测漏调 `Dispose` 后终结器回收会话，另行模拟显式释放和终结器关闭失败，各产生一条 `AppLog.Warn`。

Rust 16/16，Release x64 零警告零错误，full 通过（BugBatch 150 项）。另用修复后构建做单轮全库回归，1,100 个文件与同期 C# 及前版 Rust 逐项零差异，298 帧加一次预热均为 DirectML，CPU 节点 0。表中三轮计时单独统计。仓库和原件目录的 `summary.json` 字节一致，离线复算通过。复测日志和节点记录在 `D:/muse/perf-test-lib/_perf/rust-ctrl-20261230/onnx-migration/neon-fix/`。
