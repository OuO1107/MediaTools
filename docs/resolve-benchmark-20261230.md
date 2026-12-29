# Resolve 时间线实测报告（2026-12-30）

## 范围与基线

- 任务：`MT-RUST-CTRL-20261230-resolve`，Resolve 时间线仅实测；无生产代码改动、无 Rust 迁移、无新原生操作。
- 仓库/分支：`C:/Users/Administrator/orca/workspaces/MediaTools-debug/rust-resolve`，`OuO1107/rust-resolve-20261230`，起点/测量基线 `5da28afeb8378307ba4d57d96185c7d572197590`。提交仅新增本报告，默认作者 `OuO1107 <37757672+OuO1107@users.noreply.github.com>`。
- 入口：公开生产 API `ResolveConversionService.Convert(ResolveConversionRequest, Action<ConvertProgress>, Action<string>, Func<bool>)`，不调用内部方法，不经过 Rust/native backend（Resolve 无 Rust 操作）。
- 请求字段：`InputPath`、`OutputDirectory`、`OutputTypes`（全量 `audio_df,audio_comp,video_df`；`normal_default` 不设置，验证默认 `audio_df`）、`Timeline` 默认（草稿 30 fps、1920x1080、`IncludeVideoAudio=true`、`IncludeMarkers=true`）、`FfprobePath=""`（自动 `ToolLocator`）、`JianyingAppsDirectory=""`；回调 `progress`、`log`、`isCancelled` 均接入。
- 返回/校验字段：`Success`、`Message`、`OutputDirectory`、`SummaryPath`、`Summary` 全部字段；每个 XML 的 `expanded/timecodes/clips/video/audio/paths/missing/missing_sample`，以及 XML `xmeml@version=5`、`sequence`、`marker`、`clipitem`、`sourcetrack/mediatype`、`file/pathurl`、`file/media` 过滤、序列与片段 `start/end/in/out`。
- 环境：Windows x64，办公室本机；.NET SDK 10.0.401；隔离模式 `MEDIATOOLS_TEST_ROOT`；系统 PATH 的 `ffprobe` 8.1.1-full_build。测量全程无桌面交互。

## 合成夹具

全部为明文合成草稿与本地合成媒体，位于独立 `TestRoot` 下；未读真实草稿、未用主人素材、未打开剪映组件。

- 媒体：8 个 `clip_0..7.mp4`（64x64、30fps、3 秒、testsrc + AAC 正弦音频）+ 2 个 `tone_0..1.m4a`（3 秒），由 `ffmpeg` 合成；每个转换实际探测 10 个唯一媒体路径（同素材复用）。
- 草稿轨道：视频轨 + 音频轨 + 文本轨；视频片段均带伴随音频（`audio_df/audio_comp` 输出额外增加 `video` 数量音频片段）。变速段以 `source_timerange` 与 `speed=2` + `materials.speeds` 引用表示；转场以 `materials.transitions` 引用表示；按生产逻辑生成“未还原：变速/转场”警告和标记（不实现效果本身）。

| 用例 | 视频段/视频轨 | 独立音频段/音频轨 | 文本标记 | 变速段 | 转场段 | 预期标记 | 全量输出 clipitem（视频/音频） | 纯视频 clipitem |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| `normal` | 60 / 2 | 40 / 2 | 5 | 9 | 12 | 26 | 160（60/100） | 60 |
| `stress500` | 500 / 8 | 300 / 4 | 20 | 72 | 100 | 192 | 1300（500/800） | 500 |
| `stress1000` | 1000 / 12 | 500 / 6 | 40 | 143 | 200 | 383 | 2500（1000/1500） | 1000 |

批量用例为相同参数、各自独立草稿目录的逐张顺序转换（`normal_batch8` = 8 张 normal；`stress1000_batch3` = 3 张 stress1000）。所有场景全量输出每个版本应为 6 个文件（DF XML、偏移补偿 XML、报告、纯视频报告、纯视频 XML、摘要 JSON）；`normal_default` 为 3 个文件（audio_df XML、报告、摘要 JSON）。实际文件集合、命名、内容均校验通过。

## 方法

- 独立测量程序：`src/ResolveBench.csproj` + `src/Program.cs`（仅 `ProjectReference` 到本工作区 `MediaTools.Services.csproj`，不进入生产编译闭包）。每次调用用 `Stopwatch` 计 `elapsed_ms`，并记录进度百分比、日志尾部、摘要路径、输出目录、校验结果。
- 每个场景运行 **3 个独立进程**，经 `D:/muse/perf-test-lib/_perf/runner.py` 放入 Windows Job Object；记录 `wall_s`、`job_cpu_total_s/user/kernel`、`job_peak_mem_mib`、`job_peak_process_mem_mib`、`io_read_bytes`、`io_write_bytes`。取 3 次中位数与最小–最大范围。
- 进程级 `wall_s/CPU/内存/IO` 包含 .NET 启动、转换、XML 结构校验及子进程 `ffprobe`；`elapsed_ms` 仅包裹生产 `Convert` 调用（含该次调用内 JIT/探测/读写，不含外层校验）。进程退出码非 0 或任一校验失败即失败；连续两次失败会停止该场景剩余轮次（本次无失败）。
- 每次转换校验：`Success=true`；版本目录只含预期文件且无子目录；无残留 `.resolve-work-*`；摘要 JSON 与 `SummaryPath` 一致；XML 可解析、结构完整、片段数/视频数/音频数/标记数/独立路径数/媒体存在性/源区间与目标帧跨度/音视频过滤/每片段唯一 file id 正确；统计对象与 XML 一致；报告中的 video/audio/markers 行匹配。所有 `validation_errors` 为空。
- 控制用例每个场景同样 3 次独立进程，执行 5 步：成功基线 → 90% 取消 → 空时间线失败 → 源区间越界回滚 → 再次成功。每一步核对目录集合、基线版本文件 SHA-256、无暂存目录、无新增文件，并校验源草稿字节未变。

## 测量结果（3 独立进程：中位数 [最小–最大]）

| 场景 | 进程 wall_s | Convert 耗时 ms（总/单张均值） | Job CPU total_s | Job 峰值内存 MiB | Job 读字节 | Job 写字节 |
| --- | ---: | ---: | ---: | ---: | ---: | ---: |
| `normal_single`（60 视频+40 音频，全量输出） | 1.1078 [1.1000–1.1776] | 977.426 [971.141–985.117] | 1.2188 [1.1250–1.2812] | 38.80 [38.27–38.83] | 681,899,622 | 1,715,403 [1,715,403–1,715,406] |
| `normal_default`（默认 audio_df） | 1.2051 [1.0744–1.2384] | 1089.646 [977.352–1131.668] | 1.3125 [1.1094–1.3594] | 38.88 [38.58–38.93] | 681,405,610 | 1,347,251 [1,347,248–1,347,251] |
| `normal_batch8`（8 张同参） | 7.5800 [7.1510–8.1209] | 总计 7207.588 [6763.852–7756.729]；均值 900.949 [845.482–969.591] | 9.2500 [9.0000–9.7969] | 60.68 [60.51–61.54] | 5,455,116,684 | 13,716,009 |
| `stress500_single`（500 视频+300 音频） | 1.5343 [1.5280–1.5584] | 1146.715 [1145.788–1168.722] | 1.6719 [1.6250–1.7188] | 40.52 [40.50–40.66] | 687,598,667 | 6,485,408 |
| `stress1000_single`（1000 视频+500 音频） | 1.9624 [1.9070–2.3956] | 1314.581 [1290.708–1669.705] | 2.0312 [2.0000–2.5469] | 42.56 [42.49–42.56] | 693,716,727 | 11,629,728 [11,629,727–11,629,728] |
| `stress1000_batch3`（3 张同参） | 5.5060 [5.4827–5.8152] | 总计 3893.858 [3824.451–4017.292]；均值 1297.953 [1274.817–1339.097] | 6.8438 [6.5000–6.9062] | 70.27 [69.68–71.73] | 2,081,127,299 | 34,887,165 |
| `controls_normal`（5 步控制） | 3.6538 [3.5929–3.7114] | — | 4.5469 [4.3281–4.5469] | 54.89 [54.41–55.00] | 2,728,951,647 | 6,161,061 [6,161,059–6,161,061] |
| `controls_stress1000`（5 步控制） | 6.3778 [5.9881–6.5182] | — | 7.7969 [7.2344–7.8125] | 74.11 [74.04–74.87] | 2,797,050,719 | 35,903,917 [35,903,914–35,903,917] |

### 输出统计抽样（rep1，3 个 rep 均一致校验通过）

| 用例 | 输出 | 字节 | clipitem | 视频 | 音频 | 标记 | 路径 | 序列帧 |
| --- | --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| `normal_single` | DF / 偏移补偿各一份 | 220,002 | 160 | 60 | 100 | 26 | 10 | 450 |
| `normal_single` | 纯视频 | 95,635 | 60 | 60 | 0 | 26 | 8 | 450 |
| `stress500_single` | DF / 偏移补偿各一份 | 1,781,528 | 1300 | 500 | 800 | 192 | 10 | 1125 |
| `stress500_single` | 纯视频 | 786,074 | 500 | 500 | 0 | 192 | 8 | 945 |
| `stress1000_single` | DF / 偏移补偿各一份 | 3,442,158 | 2500 | 1000 | 1500 | 383 | 10 | 1260 |
| `stress1000_single` | 纯视频 | 1,571,754 | 1000 | 1000 | 0 | 383 | 8 | 1260 |

- 全部场景 `expanded == clips`、`missing == 0`、`missing_sample == []`、`timecodes == 0`（合成 mp4 未嵌源时间码）；`audio_df` 与 `audio_comp` 片段/标记/统计一致；纯视频输出的音频数与独立音频路径数按预期减少。
- 进度序列：全量输出 `[5,35,55,70,80,90,95,100]`；默认 `audio_df` 为 `[5,35,55,90,95,100]`。
- 所有转换调用返回 `Success=true`，无失败、无超时、无残留暂存目录。

## 成功/失败、空损取消与回滚证据

`controls_normal`、`controls_stress1000` 各 3 次独立进程，每次 12/12 项顶层检查通过（rep1 结果同型）：

1. **成功基线**：`Success=true`，发布 1 个版本目录；全量 6 文件结构/XML 校验通过并记录 SHA-256。
2. **取消（90% 进度）**：`Success=false`，消息“已取消，未发布本次转换结果。”；进度 `[5,35,55,70,80,90]`；输出目录目录集合与基线完全相同、无新版本、无 `.resolve-work-*`、基线文件哈希不变、无新增文件。
3. **空时间线**：`Success=false`，消息“转换失败：空时间线：没有可导出的片段或标记。”；无发布、无暂存、基线全部不变。
4. **源区间越界回滚**：`Success=false`，消息指明 `V1 / vseg-0（clip_0.mp4）` 需要 `[0,120)` 帧、视频素材仅 90 帧，未发布；无发布、无暂存、基线全部不变（完成暂存后失败清理）。
5. **再次成功**：发布新版本（目录与基线不同），新版本校验通过；基线哈希仍不变；最终输出目录恰有 2 个完整版本、0 个暂存目录；源草稿字节未变。

rep1 调用耗时参考：`controls_normal` 基线 1007.805 ms / 取消 862.127 ms / 空 45.445 ms / 越界 750.526 ms / 重试 844.622 ms；`controls_stress1000` 基线 1364.162 ms / 取消 1313.244 ms / 空 26.042 ms / 越界 786.632 ms / 重试 1178.114 ms。3 次重复均通过同样断言。

## TimelineReworkSelfTest

- 命令（隔离模式，避免读取真实草稿/剪映组件）：
  `dotnet restore winui/src/MediaTools.DecryptWorker/MediaTools.DecryptWorker.csproj -p:Platform=x64 -p:RuntimeIdentifier=win-x64 -p:MediaToolsLite=true`
  然后 `MEDIATOOLS_TEST_ROOT=<evidence>/selftest/root dotnet run --project winui/tests/TimelineReworkSelfTest.csproj -c Release -- <evidence>/selftest/root/evidence`
- 结果：`TimelineReworkSelfTest: 136 checks PASS at 2026-12-30T04:34:00+08:00`，退出码 0（原始日志 `selftest.log`）。隔离模式下打印 `SKIP 隔离运行不发现本机组件、不访问真实草稿。改验明文限制与隔离转换边界。`，覆盖隔离转换拒绝非明文、空/损坏轨道、取消不发布、源边界、复合片段、解密边界与 UI 接线守卫；真实加密草稿、本机剪映组件、旧组件白名单门槛未在隔离模式执行。
- 注：首次运行因工作区新环境缺少 `MediaTools.DecryptWorker` NuGet 资产报 `NETSDK1004`；先执行上述 restore 后正式运行通过，未改测试断言。

## 证据位置

独立证据目录 `D:/muse/perf-test-lib/_perf/rust-ctrl-20261230/resolve/`（未改旧证据）：

- `manifest.json`：夹具统计与预期片段/标记数；`root/Media/`、`root/Drafts/`：合成媒体与明文草稿；`root/TimelineOutput/`：保留的原始发布版本 XML/报告/摘要（约 180 MB）。
- `src/ResolveBench.csproj`、`src/Program.cs`：独立测量程序；`gen_fixtures.py`、`run_bench.py`：夹具生成与三轮 runner 调度/聚合。
- `runs/<scenario>/rep{1..3}/runner.json`（Job Object 原始计量）、`result.json`（逐次调用耗时/进度/校验/输出统计/控制步骤哈希）、`runner.stdout.log`。
- `summary.json`：全部场景 3 次中位数与范围、失败/检查计数；`build.log`、`selftest.log`、`selftest-restore.log`。

## 未验证项与说明

- 仅合成明文小媒体（10 个唯一路径），非真实剪映草稿库；加密草稿解密、剪映组件加载及非隔离生产模式未测。
- 变速/转场仅按生产当前行为验证为“未还原”警告+标记，未测其效果等价转换；每个转换的 `ffprobe` 探测按唯一素材路径缓存（10 次/转换），因此 Job 读字节约 0.68 GB/单张、随唯一媒体数而非片段数增长；本次只覆盖 10 个唯一路径，未扫描不同媒体文件数量或更大 4K/长媒体的探测成本。
- 合成 mp4 无源时间码，`timecodes` 为 0；`audio_df` 丢帧时间码、非 30fps/NTSC 项目、复杂蒙版/关键帧/贴纸/特效仅未覆盖或按标记处理，未验证真实 Resolve 导入与回链。
- 进度/日志回调已接入但只测了 90% 取消点；其他阶段取消与超时行为未逐点测量；每场景 3 个冷启动独立进程，未拆分 .NET 启动/JIT 与稳态内部耗时。
- 本报告只报测量数据，是否纳入由总控/派单方验收决定。
