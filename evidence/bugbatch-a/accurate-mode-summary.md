# 准确模式（ONNX/DirectML）耗时对比摘要

- 样本：`D:\muse\mediatools-real-samples\video`，30 个真实视频，共 3,896,853,654 字节
- 模型：`D:\muse\MediaTools-debug\winui\src\MediaTools.WinUI\Assets\Models\orientation.onnx`（80,578,424 字节）
- 运行环境：Windows，20 逻辑核，RTX 3060（DirectML 可用，日志确认 adapter=NVIDIA GeForce RTX 3060），约 3.9GB 样本
- 命令：`BugBatchABackendSelfTest.exe benchmark-scan <root> <model> <ffmpeg> <ffprobe> <workers> 3 <output.json>`
- 修前数据为 `-warm` 文件，每档 3 次运行取平均；修后同类 3 次运行。

## 同批 30 个视频平均耗时（ms）

| workers | 修前平均 | 修后平均 | 降低 |
| ---: | ---: | ---: | ---: |
| 1 | 11147.8 | 7647.2 | 31.4% |
| 4 | 4774.7 | 3312.4 | 30.6% |
| 8 | 4355.1 | 3191.7 | 26.7% |
| 16 | 3852.6 | 2716.5 | 29.5% |
| 32 | 4158.5 | 2657.0 | 36.1% |

其中 workers=4 明细：

- 修前：4743ms / 5006ms / 4575ms
- 修后：3457ms / 3282ms / 3199ms
- 修后日志确认 `mode=single-session-batch; batch_size=4; directml=True; inprocess_extract=True`，`batches=25; max_batch=2`（30 文件）

## 实现要点

- 保留 DirectML 单 `InferenceSession`（同会话并发会触发 DirectML 访问冲突），改由后台线程聚合批次、单会话顺序 `PredictBatch`；批大小上限 `min(Workers, 8)`，聚批窗口 3ms；
- 抽帧：进程内 `FastKeyframeExtractor`（FFmpeg.AutoGen）优先，外部 FFmpeg 回退；按 `Workers` 设置解码线程数与抽帧并发；修复 `AVDISCARD_NONKEY` 导致的长 GOP/非关键帧目标抽不到帧问题；
- 时长/方向元数据优先 `InProcessMediaProbe`，避免每文件起 `ffprobe`；
- 选项 `Workers` 真实生效：并发抽帧数、解码线程数、推理聚批上限均随其变化（见各档日志中的 `workers` 与 `batch_size`）。

原始文件：`accurate-before-workers{1,4,8,16,32}-warm.json/.log`、`accurate-after-workers{1,4,8,16,32}.json/.log`

未验项：本次未在真实 WinUI 页面点击触发耗时测量；最终以页面内“开始整理”为入口的体感耗时需单 B 联调后真机验收。
