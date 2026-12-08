# 第八章服务接口与本机实测

记录时间：2026-12-08T20:30:54+08:00；分支 `tmp/studio-arch8`。

## B1 使用说明与实现草图

调用方通过 `new SorterService().Run(new SortRequest { Root = 素材目录, Mode = SortMode.Accurate, ModelPath = 模型路径, DryRun = true, FixWrongRotation = true })` 先预览；确认后将 `DryRun` 改为 `false`，得到五类计数、目标路径、计划/实际旋转修正数和清单路径。原件始终留在原位，低置信素材不复制。`new SortUndoService().Undo(result.ManifestPath, log, isCancelled)` 只删除清单里身份验证通过的副本。

现有代码实际只有 `SorterOptions`、`SortResult`，没有既存 `SortRequest` 或 `SortMode`；本次补充两个纯契约类型。现有 `Run/Scan/Identify/Preview` 签名保留，`OrientationMode = 1` 接入准确模式，默认快速模式保留后缀移动行为。WinUI 服务通过编译符号隔离准确模式接线，旧宿主不加载 ONNX。

实现采用 `AiOrientationSorterEngine.Run(root, files, dryRun, fixWrongRotation, progress, isCancelled)`，复用枚举、抽帧、真模型、无损修正器和撤销器。模型会话每次整理复用；50% 帧权重 0.5，20%/80% 各 0.25。像素比例方版优先，其他视频按轴向概率判定。旋转修正先处理原件的暂存副本，再以不覆盖方式发布；新版清单分别记录原件与修正副本的指纹，避免以相同哈希假设执行撤销。

## B1 已完成接口

- `FastKeyframeExtractor` 保留 FFmpeg.AutoGen 路径，并在 shared DLL 不可用时回退 PATH 中的 ffmpeg.exe。兜底读取时长后以 `-noautorotate -skip_frame nokey` 抽取单帧，输出 384×384 RGB 并应用同一个 256 项 S-Log 查表。
- `SortRequest`：`Root / Mode / DryRun / FixWrongRotation / ModelPath / FfmpegPath / FfprobePath / EnableDirectMl / GroupMode / OnlyFiles`。`OnlyFiles` 为空集合时不处理任何文件。`FixWrongRotation` 默认关闭；模型可用时复制到构建输出的 `Assets/Models`，模型二进制不提交。
- `SortResult`：保留旧字段，新增 `HorizontalCount / VerticalCount / SquareCount / ImageRawCount / ReviewCount / DryRun / RotationFixPlannedCount / RotationFixedCount / RotationFixedFiles`。每个 `MediaFile` 返回 `TargetPath / FramesUsed / AiConfidence / OrientationProbabilities / DesiredRotation / RotationFixPlanned`。
- 50% 首帧达到 0.92 早停，否则补 20%/80% 帧；概率分别以 0.5/0.25/0.25 加权；低于 0.70 留原位待人工确认；像素比例在 0.92～1.08 归方版。照片和 RAW 进入 `图片RAW/扩展名`，其他分类保留原有相对目录。
- 独显按 DXGI 的独立显存选择硬件适配器，并记录实际 DirectML 设备编号。会话创建或运行失败回退 CPU；本次实测显式 CPU 路径，未人为制造驱动故障。
- `FixWrongRotation` 仅处理 MP4 横竖轴向与旋转标签矛盾的情况，保留同轴向的 0/180 或 90/270 标签；不会凭模型对倒置角的猜测修正 180°。原件以只读共享句柄持有，先创建暂存副本，再以 `-noautorotate -display_rotation ... -c copy` 改写副本并无覆盖发布。FFmpeg 8 实测仅写旧式 `rotate=90` 不能构造可靠的错误矩阵，测试改用输入侧 `-display_rotation:v:0 90`。
- 未变换的副本继续生成 SchemaVersion 1 清单；发生旋转修正后采用版本 2，分别保存原件与副本的 SHA-256/长度。旧版 C# 撤销器现在同时兼容两版，撤销前全量预检并通过句柄删除已验证副本。Python 旧撤销器仍只处理版本 1，版本 2 使用 `SortUndoService`。
- DryRun 仅识别/预检，不写分类目录、报告或清单。真实整理报告位于该批 `result.json`；已有同名目标明确报错、拒绝覆盖。未知方向/识别失败不会擅自复制。

## B1 最终实测

证据根目录：`D:\muse\MediaTools-studio-ui\.git\studio-arch8-b1`。全部媒体为测试生成，未读取用户素材，未启动桌面窗口。

| 验收对象 | 结果 | 证据 |
| --- | --- | --- |
| 全解决方案 Debug x64 构建 | 0 警告、0 错误，29.88 s | `build-final.log` |
| 真实 E2E（2026-12-08T20:30:47～20:30:54+08:00） | 52 项断言全部通过 | `selftest-final.log`；`e2e-20261208-203047-f7bbf3b9/summary.json` |
| GPU 实际选择 | NVIDIA GeForce RTX 4080 Laptop GPU，DXGI device 0，DirectML | 同上日志与 summary |
| 横拍 960×540 有方向画面 | 概率 `[0.035286,0.024233,0.916308,0.024174]`，横轴 0.951593，1 帧早停，推理 9.87 ms，抽帧 214.98 ms | 同上；`dryrun.json` |
| 上述画面顺时针旋转 90° 得到 540×960 | 概率 `[0.026051,0.666565,0.023017,0.284367]`，竖轴 0.950932，1 帧早停，推理 7.52 ms，抽帧 89.47 ms | 同上 |
| 无可判方向的暗场 MP4 | 概率 `[0.151114,0.414700,0.216499,0.217687]`，0.632387；50%/20%/80% 三帧真实推理后进入人工桶；单帧推理 7.00 ms，抽帧 97.26 ms | 同上 |
| CPU 后备路径 | 真模型、非零画面判横，置信度 0.951593；抽帧+推理 132.96 ms | `selftest-final.log` |
| 五类统计 | 横版 2、竖版 1、方版 1、图片RAW 2、待人工确认 1 | `dryrun.json`、`actual.json` |
| DryRun | 计划修正 2，实际修正 0、复制 0；完整目录清单无变化 | 52 项断言及 `dryrun.json` |
| 实际整理 | 复制 6，修正副本 2；待人工确认留原位 | `actual.json` |
| 故意错误 rotation=90 横拍副本 | ffprobe 显示 90→0，原件仍为 90 | `wrong-before.ffprobe.json`、`wrong-copy-after.ffprobe.json` |
| 无重编码证据 | 原始/修正副本编码流 SHA-256 同为 `8869b9da6bb8267aa7ae82fafc177f8338ff8777c61c36226882599e37b2740c` | `selftest-final.log`、`summary.json` |
| 原件绝对不动 | 7/7 原件 SHA-256 在预览、整理、撤销后全部一致 | `originals-before.json`、`originals-after.json` |
| 冲突与撤销 | 已有 6 个目标全部拒绝覆盖；篡改修正副本时撤销全量预检拒绝；恢复后 6 个副本安全删除，重复撤销幂等；版本 1 清单另测通过 | 同上日志；`manifest-before-undo.json` 与批次清单 |
| 快速模式兼容 | 旧公开签名仍按后缀移动、无新撤销清单；快速预览保留原文件；空 OnlyFiles 不退化全量 | 52 项断言 |
| 既有 Python 撤销回归 | 23/23，通过，退出码 0 | `undo.log`；`undo/20261208-201858-7d943f30c230431b8767fb0e77f56a88/evidence.json` |

上表 E2E 文件名除构建与 `undo` 外，均位于证据根目录下 `e2e-20261208-203047-f7bbf3b9/`。测试工具只扩展了证据目录校验，允许本仓 `.git/studio-arch8-b1`，仍拒绝无关目录。

官方模型为 80,578,424 字节；SHA-256：`cffe911c1dff47fbfbbd90110aaab9c07134645c460d35b3ae8832079bea91ba`。模型说明与校验值见 `winui/src/MediaTools.WinUI/Assets/Models/README.md` 和 `SHA256SUMS.txt`。

## 范围与限制

本次使用本机现有 ffmpeg.exe CPU 单关键帧兜底；FFmpeg.AutoGen shared DLL 分支已补齐 384×384 和同一查表，但本轮未走该分支。实测未达到清单里“单视频总耗时 <15ms”的预估值，也没有批量吞吐量或真实素材准确率结论。合成画面的横轴判定正确，但横拍的单角度最大项是 180°，本功能只按横竖轴分类，不宣称四角度精度。

开始工作时已有未提交基础骨架及两份收卡源码改动，与派单所述“完全干净”不符。本次仅编写 B1 与编译所需接线；不修改已有收卡逻辑、LUT 逻辑或禁碰 UI。基础骨架随编译闭包保留，两份已有收卡改动留待 B3，不将其当成 B1 成果。

## 后续微包

- LUT 还没有 D3D11 3D Texture/HLSL 后端和 `.cube` Python 金标比较。
- 收卡两阶段校验的篡改/单项重拷端到端测试尚未执行。
