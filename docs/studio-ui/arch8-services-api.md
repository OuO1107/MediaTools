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

## B2 使用说明与实现草图

调用方持有 `using var engine = new GpuLutPreviewEngine(log)`，加载 `CubeLut.Load(path)` 后调用 `await engine.RenderAsync(rgba, width, height, lut, strength)`，得到同尺寸 RGBA 字节数组，alpha 保持原值。`ActiveBackend` 返回实际后端和实际设备名；`LastFallbackReason` 返回最近一次回退原因。诊断或禁用 GPU 时使用 `new GpuLutPreviewEngine(log, enableGpu: false)`。输入、LUT 和参数必须有效；非法调用直接报参数错误，设备故障自动切 CPU 并只记录一次。

方案比较：像素着色器需要额外渲染目标和绘制管线；计算着色器直接处理 RGBA 帧，不创建任何窗口，适合现有异步服务。本微包采用后者：`GpuLutPreviewEngine : IDisposable` 负责参数校验、串行化、回退与 CPU SIMD；内部 `D3D11LutRenderer : IDisposable` 通过 Win32 COM 虚表创建硬件设备、RGBA32F 3D LUT、LinearClamp 采样器、RGBA 输入纹理、uint 输出纹理和 staging 读回纹理。设备、着色器、LUT 与相同尺寸帧资源复用；LUT 数组变化时重传。3D 网格仍为红轴最快、蓝轴最慢，采样坐标为 `(saturate((rgb-domainMin)/span)*(N-1)+0.5)/N`。GPU 内部浮点运算及硬件插值与 CPU 可有舍入差异，最终按字节误差验收；导出仍完全使用现有 Python 公式。

## B2 已完成接口与本机实测

记录时间：2026-12-08T21:17:20+08:00；分支 `tmp/studio-arch8`；基线 `2bfbfdb`。没有新增包依赖，原生接口来自本机 Windows SDK 10.0.26100.0 的 `d3d11.h` / `dxgi.h` / `d3dcompiler.h`。

- `GpuLutPreviewEngine(Action<string>? log = null, bool enableGpu = true)`：默认枚举 DXGI 硬件适配器，选择独立显存最大的设备，以指定适配器创建 D3D11 feature level 11.0 设备，不接受 WARP/软件设备。设备与 cs_5_0 着色器在实例内复用。
- `Task<byte[]> RenderAsync(ReadOnlyMemory<byte> rgba, int width, int height, CubeLut lut, float strength = 1f)`：保持现有调用签名，CPU/GPU 都先裁剪 LUT 采样结果再混合强度；alpha 原样保留，不改输入。非默认定义域、非整线程组帧尺寸、零/部分/完整强度、可变 LUT 数组均实测。无效输入报参数异常；并发请求在实例内串行使用即时上下文。
- `string ActiveBackend`：实际 GPU 成功时为 `D3D11-GPU (NVIDIA GeForce RTX 4080 Laptop GPU)`，回退时为 `CPU-SIMD`。`string? LastFallbackReason`：正常 GPU 为 null，初始化/渲染异常或显式禁用 GPU 时保存原因。一次失败立即释放 GPU、在 CPU 重渲染当前帧，并在后续帧保持 CPU；日志只写一行，日志设施本身抛异常也不会破坏回退。
- `Dispose()`：解除上下文绑定，释放 2D/3D 纹理、视图、常量缓冲、采样器、着色器、上下文及设备；可重复调用，释放后拒绝渲染。
- 既有 `src/MediaTools.Modules/Scripts/lut_split_pipeline.py` 完全未改。新测试 `Arch8LutPythonGolden.py` 调用真实导出入口，并用独立的 float64 NumPy 公式计算金标，覆盖 color/light/original/rebuild 四模式、137% 颜色、163% 光影、29% 保护及 S-Log 保守选项。

证据根目录：`D:\muse\MediaTools-studio-ui\.git\studio-arch8-b2`。真实原始 RGBA、源 33³ CUBE、四份真实分离 CUBE、GPU/CPU 输出和 JSON 读数均位于 `e2e-20261208-211639-bda5b518/`。测试只使用合成素材，没有启动桌面窗口。

| 验收对象 | 结果 | 证据 |
| --- | --- | --- |
| 全解决方案 Debug x64 构建 | 0 警告、0 错误，18.75 s | `build-attempt1.log` |
| 最终联合回归（2026-12-08T21:16:32～21:16:46+08:00） | B1 原有 52 项 + B2 新增 38 项 = 90 项全部通过，退出码 0 | `selftest-final.log` |
| 实际后端 | D3D11 硬件：NVIDIA GeForce RTX 4080 Laptop GPU；RGBA32F Texture3D + LinearClamp + Compute Shader | 批次 `summary.json`、`selftest.log` |
| 1920×1080 非零渐变/色块帧、真实分离 33³ LUT | 首帧 13.3557 ms；热帧 7.4975 / 5.0076 / 7.2602 / 4.1691 / 3.7686 ms，中位 5.0076 ms | 同上；`input-1920x1080.rgba`、`separated-color.cube` |
| 同帧强制 CPU SIMD | 138.5946 ms；后端和回退原因真实可读 | 同上；`cpu-1920x1080.rgba` |
| GPU/CPU 全帧比较 | 8,294,400 字节逐个比较，最大差 1 字节，即 1/255；alpha 完全一致 | 同上；`gpu-1920x1080.rgba`、`cpu-1920x1080.rgba` |
| 真实设备错误回退 | 16385×1 超过 D3D11 单维纹理上限，原生创建资源失败后，当前帧自动 CPU 重渲染且完全一致；下一帧仍正常，累计仅一条日志 | 38 项断言；`summary.json` 的 `HardwareFailureReason` |
| 资源与边界 | 不整除 16 的 17×19 帧、非默认定义域、不同 LUT 尺寸、同数组值变化、越界 LUT、并发串行化、GPU/CPU 重复释放及释放后拒绝渲染全部通过 | 38 项断言与测试源码 |
| Python 独立金标最大误差 | color 5.817474054148342e-7；light 6.866442676667361e-7；original 5.000000000143778e-7；rebuild 5.738081008122009e-7；全部 ≤1e-6 | `python-golden.json`、`python-golden.log` |
| Python 输出格式与保护 | UTF-8 无 BOM、中文 TITLE 保真、全部数据与 DOMAIN 六位小数、四模式已有同名拒绝覆盖、源文件 SHA-256 不变 | 同上；四份 `separated-*.cube` |

时间包含 Task 调度、输入校验、上传、GPU 运算、staging 同步读回及输出数组复制；热帧复用已有资源，首帧包含首次 LUT 和帧资源创建。CPU 时间是本次单帧测量，未做稳定吞吐量或跨设备结论。这里验收的是服务真实 GPU 路径，未改 UI 接线，也未做界面像素/布局验收。

复跑 B2：`dotnet run --project winui/tests/Arch8NewArchitectureSelfTest.csproj --configuration Debug -- --b2 <已安装NumPy和Pillow的python.exe>`。复跑 B1+B2：设置 `MEDIATOOLS_TEST_PYTHON` 为该解释器后执行 `dotnet run --project winui/tests/Arch8NewArchitectureSelfTest.csproj --configuration Debug`。本机复用 `.git/studio-phase6/python/Scripts/python.exe`（NumPy 2.5.5），未安装或改动依赖。原 B1 的 52 项明细在 `.git/studio-arch8-b1/e2e-20261208-211632-5fdcb25c/`。

收卡两份既有改动仍原样保留且未暂存：`CardIngestService.cs` SHA-256 为 `8C5C272ECAF453F42AC2FD210704D998507763EE808A3CB803D0E6119F1345AA`；`IngestBatchProcessor.cs` 为 `AFB60D359DD5D94B6A3E2A74A48B8282AEB101A37C57DD5C388B211D0B8D6024`，与 B2 开始时相同。未触碰禁改 UI 或旧宿主，未发信或播报。

## B3 已完成接口与 UI 接线

- 收卡调用顺序：`StartAsync(...)` 以只读源流做极速纯拷，不算哈希；随后 UI 的 `CompleteCopyAsync` 接入 `IngestBatchProcessor.CompleteAsync(...)`，依 `CopyAndSort` 选项后台整理（关闭整理时跳过整理），最终调用 `IngestTaskCoordinator.VerifyAsync(...)`。只有 `session.AllVerified` 为真且每项状态、源/副本哈希、长度一致，页面才报成功。失败恢复使用本批 `RetryAsync(session, file, ...)`，然后仍走批次处理和全量复验。取消校验标记 `Incomplete`，其它异常标记 `Failed`。
- `Sha256IngestVerifier.VerifyAsync(FileStream sourceStream, string source, string destination, CancellationToken)` 只接受可读、不可写的源流，从开头流式读取；并在比较 SHA-256 外比较文件长度。`CardIngestService` 对源身份和路径边界校验，为每个最终位置实读哈希；坏项先确认它是本批可修复副本且内容与故障时记录一致，再无覆盖改名为唯一坏件备份，仅重拷坏项，复验逐项重新读取哈希。失败不改变旧的通过结论；完成复验前全批保持未通过。清单版本 6 持久保存校验政策、状态与备份路径，原版本 1–5 继续可读。`IngestFinalLocations` 复用现有整理位置投影，包含整理副本与归档最终位置；未确认或越界投影会拒绝出具通过。

## B3 实测（2026-12-08，UTC+08:00）

证据根目录：`D:\muse\MediaTools-studio-ui\.git\studio-arch8-b3`。全程使用合成的只读源卡，不启动桌面窗口。

| 验收项 | 结果 |
| --- | --- |
| B1 + B2 + B3 联合入口 | 131 项断言全部通过：B1 52、B2 38、B3 41；最新 B3 日志 `b3-final.log`，联合批次日志 `arch8-complete-final2.log` |
| B3 正常四文件及整理模式 | SHA-256 每个最终位置均与源一致；清单重开有效；`e2e-20261208-215532-c051a929/normal.json` |
| 篡改、坏项单拷与复验 | 等长单字节篡改仅标一项、阻断全批；坏件留唯一备份；仅读并重拷一件；复验通过且其他目标 SHA-256/修改时间不变；`tampered.json`、`repaired.json` |
| 未整理模式与原卡只读 | 专门验证关闭整理仍执行 SHA-256；源卡全流程 SHA-256、修改时间、只读属性及文件数都不变；最新摘要位于 B3 `e2e-20261208-224336-a7661e36` |
| 同名冲突与缺失副本 | 两种失败都阻断通过；冲突重试不覆盖，缺失单项可安全恢复；同一 B3 `selftest.log` |
| Debug x64 构建 | 0 警告、0 错误，11.22 秒；`build-final.log` |
| 收卡页 / 时间线 / 老板键 / 更新回归 | 60/60、54/54、43/43、133/133；日志 `regression/run-SorterPageSupportSelfTest.log`、`run-TimelinePageSupportSelfTest.log`、`run-BossKeyAutoControllerSelfTest.log`、`run-UpdateServiceSelfTest.log` |
| Python 撤销全回归 | 23/23，退出码 0；`undo.log` 与 `undo/20261208-215912-efc11fa2d1ef48779234e3677aaf12dc/evidence.json` |

既有独立 C# 回归编译器改用 `MediaTools.Services` 与 `MediaTools.Shared` 正式 Debug x64 输出程序集作元数据引用，并将两程序集复制到独立运行目录；不再重复编译 Services 闭包导致缺少 NuGet 原生/托管依赖，也不改测试断言。页面 code-behind 继续使用现有服务与控件接线：整理开关两种设置都进入批次终态校验，历史坏项先跳过整理而直接复验；成功判定必须 `AllVerified`，后台异常明确记为 `Failed`/`Incomplete`。XAML 和 `MainWindow` 没有改动。
