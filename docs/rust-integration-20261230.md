# MediaTools v1.0.136 原生后端整合自测

2026-12-30（UTC+8） · Windows x64 · MT-RUST-CTRL-20261230 · v1.0.136 独立验收有条件通过，分支整改待复验和真机验证。

## 整合记录

工作区位于 `%USERPROFILE%/orca/workspaces/MediaTools-debug/`，各目录名对应 `OuO1107/<目录名>-20261230` 分支。`rust-lut` 从 v1.0.135 `7bcbc4205c7ee2dd841ff10590172f428b19b722` 起步，业务代码和自测定在 `f6e75341fd33f7b5716fd76b7c3a66e0362cdbc2`，相对起点 62 文件、+10391/−2614。后续补充本报告和守护进程发布清单，最终提交随 `v1.0.136` 标签定位。主线基点为 v1.0.134 `9a9338d`。

同日 `5da28af` 冻结调用契约，四个工作树由此分出。首轮四路因误选免费供应商遇到用量上限，停止旧会话，保留分支和现场，按派单方指定的 OpenCode Go DeepSeek V4.1 Flash、high 在原工作树续派。三个开发分支先快进至共享实现 `6264469`。接口变更记录为空。[契约原文](native-backend-contract-v2.md)

| 工作树 | 交付提交 | 分支改动（文件，增/删） | 合入 | 整合处理 |
|---|---|---|---|---|
| rust-lut | `6264469`、`fe15294` | 见总差异 | 本分支 | 保留原解码、缩放、三线性采样和编码核心，统一预览事务、回调错误和原生资源生命周期 |
| rust-resolve | `f6e66e6` | 1，98/0 | `7dee26a` | 仅测量 C# 生产入口 |
| rust-sorter | `21858cf` | 10，3016/869 | `259cf35` | `9cecdbd` 补实准确复用测试，`56a8e6b` 提取共享探测器 |
| rust-thumb | `b9d92fe` | 9，3514/68 | `e14024d` | `e99f975` 合并探测实现和水印页可见行请求，补抽帧发布检查 |
| rust-image | `c450b41` | 17，3024/400 | `e18fe0a` | `12340d8` 水印和转换页、MCP 批量派发，修正 JPEG 源解码差异。拼版由现有工作流进批量导出 |

## 复测方法

所有耗时都用合成素材。每种模式由 `D:/muse/perf-test-lib/_perf/runner.py` 执行三个独立进程，使用 Windows Job Object 统计整个进程树。方括号内为三次最小值和最大值，其他各列分别取中位。CPU 为用户态加内核态，平均占核按每轮 CPU 秒除以进程墙钟秒计算。IO 是 Job 的读写字节，含管道及暂存。下文 `P` 指 `D:/muse/perf-test-lib/_perf/`，`E` 指 `P/rust-ctrl-20261230/`。原始 JSON 内有调用参数。

### LUT、准确扫描与本地视频就绪

| 场景 | 服务 ms，三次中位 [最小–最大] | Job 墙钟 s | CPU s | 平均占核 | 峰值 MiB | 读 B | 写 B |
|---|---:|---:|---:|---:|---:|---:|---:|
| 旧 LUT 逐张 ×50 | 11994.310 [11698.940–12905.770] | 12.3700 [12.0621–13.3467] | 12.672 | 1.03 | 285.62 | 260451153 | 81868612 |
| 新 LUT 逐张 ×50 | 10395.077 [10176.798–10540.665] | 10.7285 [10.5003–10.8744] | 17.188 | 1.60 | 106.61 | 259444823 | 81865200 |
| 新 LUT 整批 50 张 | 2424.834 [2147.832–3378.631] | 2.7511 [2.4750–3.7769] | 18.656 | 6.78 | 558.79 | 210134653 | 81865015 |
| 旧全库 | 17442.360 [16370.600–21421.220] | 17.5754 [16.5098–21.6211] | 85.203 | 4.71 | 1747.91 | 11730114544 | 132670796 |
| 新全库 | 14260.120 [14205.950–14467.720] | 14.3793 [14.3197–14.5819] | 53.188 | 3.67 | 1895.18 | 7366308781 | 659859367 |
| 旧单图 | 59.390 [55.230–61.580] | 0.1630 [0.1566–0.1704] | 0.156 | 1.00 | 8.30 | 0 | 1580 |
| 新单图 | 102.660 [100.540–105.050] | 0.1808 [0.1794–0.1815] | 0.188 | 1.04 | 8.69 | 0 | 1578 |
| 旧单视频 | 1893.430 [1859.770–2021.930] | 2.0075 [1.9777–2.1429] | 2.281 | 1.12 | 630.96 | 229247451 | 1336396 |
| 新单视频 | 1924.560 [1782.680–2631.330] | 2.0385 [1.9022–2.8329] | 2.750 | 1.33 | 629.53 | 233672969 | 6644767 |
| 旧三大视频 | 2469.630 [2396.450–2557.530] | 2.6043 [2.5195–2.6872] | 3.891 | 1.47 | 864.88 | 581676308 | 3996564 |
| 新三大视频 | 2035.500 [1908.810–2551.360] | 2.1305 [2.0050–2.6465] | 3.672 | 1.72 | 935.61 | 516328505 | 19919699 |
| 旧 ONNX 每帧 | 7.891 [7.643–8.246] | 1.3772 [1.3441–1.4025] | 1.469 | 1.09 | 481.18 | 84719541 | 3001 |
| 新 ONNX 每帧 | 7.760 [7.667–7.834] | 1.9500 [1.4291–2.0446] | 1.547 | 0.80 | 479.36 | 84726293 | 2999 |

- 50 张按 `P/lutroot/images.txt`，使用 `warm-grade.cube`，预热一次，长边上限 900。旧版逐张 `LutSplitService.Run` 总计 11.994 秒。新逐张 10.395 秒，新增生产入口 `RunPreviewBatch` 一次解析、映射并派发 50 张，服务总计 2.425 秒。两种方式均发布原图与预览 PNG。旧版没有同等整批接口。原始记录在 `P/lut/`、`E/lut/{batch,single}{1,2,3}[-runner].json`，批量输出对照 `P/lutroot/out/run1`。
- `BugBatchABackendSelfTest benchmark-scan`，参数 32 1。素材、工具和模型复制到隔离根，校验副本内容。最初硬链接输入被隔离检查拒绝，失败现场在 `E/integrated/rejected-linked-source/`。全库取 `SorterInput` 的 1000 图、100 视频，三条大视频属于子集。三轮分别核对相对路径、字节、分类、Review、帧数及错误，均与旧全库第一轮差异 0。每轮 298 帧，1000 Image、2 Horizontal、61 Vertical、37 Review。37 条错误栏为 24 条冲突和 13 条低置信复核。三大视频共 9 帧、3 条复核。
- 全库服务时间下降 18.2%，读取从 11.73 GB 降到 7.37 GB，归一化帧暂存使写出增加约 527 MB，峰值增加 147 MiB。单项未提速。`img_1080p_0002_0102.jpg` 多 43.27 ms，`clip_000.mp4` 多 31.13 ms。专门的单项旧值为整合时用原 `perf-profile` v1.0.134 程序在相同隔离输入上补测，视频同为三帧复核。
- `benchmark-onnx` 由 C# ORT 在 RTX 3060 上使用 DirectML，每进程 20 次零张量调用，服务列为单帧，Job 列含创建会话。三大视频的就绪耗时按相同扫描路径统计，已计入全库。缩略图独立分支单测三大视频为 2643.56 ms [2525.90–2721.69]，合并共享扫描链路后为 2035.50 ms。
- 旧值在 `P/{scan,parse3out,onnx}/`，整合记录在 `E/integrated/{scan,large,onnx,single_image,single_video,old_single_image,old_single_video}/` 的 `runN.json` 和 `runnerN.json`。汇总见 `E/integrated/{summary,old-singles}.json`。

### 本地图像缩略图

样本列表见 `E/thumb/samples/`。长边上限 360，逐张和并发均调用 `WicImageProbe.ReadThumbnailAsync`，并发上限 20。另列新接口 `ParserThumbnailCache.EnsureLocalThumbnailsBatchAsync` 一次提交、冷缓存 PNG 落盘。旧接口只返回位图。旧版数据在改代码前采集。新版使用 `f6e7534` 的 Lite 载荷，缩略图测量程序仅引用 Lite 提供的接口。每轮核对张数与宽高汇总。

| 样本 | 方式 | Job 墙钟 s，三次中位 [最小–最大] | CPU s | 峰值 MiB | 读 B | 写 B |
|---|---|---:|---:|---:|---:|---:|
| JPG 1080p ×30 | 旧逐张 | 0.8702 [0.8644–0.8819] | 1.141 | 20.95 | 16488780 | 101 |
| JPG 1080p ×30 | 新逐张 | 0.6040 [0.5920–1.3625] | 0.594 | 16.93 | 41190060 | 8726502 |
| JPG 1080p ×30 | 旧并发 | 0.4045 [0.3972–0.4589] | 1.344 | 43.37 | 16488780 | 102 |
| JPG 1080p ×30 | 新并发 | 0.2584 [0.2559–0.2632] | 1.156 | 40.62 | 41190060 | 8726503 |
| JPG 1080p ×30 | 新批量落盘 | 0.2551 [0.2550–0.2578] | 0.938 | 51.28 | 32710140 | 4109629 |
| JPG 12MP ×20 | 旧逐张 | 2.5956 [2.5422–2.9878] | 3.484 | 42.66 | 61117675 | 101 |
| JPG 12MP ×20 | 新逐张 | 1.4139 [1.3665–2.1041] | 1.516 | 18.45 | 79543595 | 7776102 |
| JPG 12MP ×20 | 旧并发 | 0.6459 [0.6421–0.7318] | 3.797 | 66.05 | 61117675 | 101 |
| JPG 12MP ×20 | 新并发 | 0.3125 [0.3122–0.3133] | 2.594 | 45.69 | 79543595 | 7776102 |
| JPG 12MP ×20 | 新批量落盘 | 0.3205 [0.3076–0.3221] | 2.078 | 42.86 | 71931915 | 3011580 |
| JPG 24MP ×12 | 旧逐张 | 2.7834 [2.7683–3.1190] | 3.797 | 39.11 | 72550191 | 101 |
| JPG 24MP ×12 | 新逐张 | 1.5175 [1.5072–2.0147] | 1.656 | 17.83 | 83087343 | 4147302 |
| JPG 24MP ×12 | 旧并发 | 0.6630 [0.6458–0.6810] | 4.547 | 63.43 | 72550191 | 101 |
| JPG 24MP ×12 | 新并发 | 0.3494 [0.3215–0.3519] | 2.203 | 31.55 | 83087343 | 4147302 |
| JPG 24MP ×12 | 新批量落盘 | 0.3338 [0.3234–0.3387] | 2.094 | 33.21 | 79038735 | 1408021 |
| PNG 1080p ×20 | 旧逐张 | 2.3973 [2.3878–11.1675] | 3.422 | 36.28 | 94336835 | 101 |
| PNG 1080p ×20 | 新逐张 | 1.1249 [0.9610–10.4332] | 1.156 | 15.96 | 94606003 | 5817702 |
| PNG 1080p ×20 | 旧并发 | 0.7625 [0.6195–0.7655] | 3.875 | 64.07 | 94336835 | 101 |
| PNG 1080p ×20 | 新并发 | 0.2881 [0.2745–0.2916] | 1.547 | 38.22 | 94606003 | 5817702 |
| PNG 1080p ×20 | 新批量落盘 | 0.2729 [0.2650–0.2838] | 1.328 | 40.66 | 88952723 | 2819984 |
| PNG 12MP ×12 | 旧逐张 | 7.2338 [6.9754–56.1939] | 10.922 | 53.93 | 327659169 | 101 |
| PNG 12MP ×12 | 新逐张 | 2.6715 [2.6607–51.4836] | 2.938 | 18.26 | 313108177 | 4665702 |
| PNG 12MP ×12 | 旧并发 | 1.9806 [1.9801–2.1389] | 12.469 | 63.32 | 327659169 | 102 |
| PNG 12MP ×12 | 新并发 | 0.4546 [0.4539–0.4623] | 3.578 | 32.98 | 313108177 | 4665702 |
| PNG 12MP ×12 | 新批量落盘 | 0.4416 [0.4346–0.4446] | 3.219 | 37.11 | 308541169 | 1801730 |
| PNG 24MP ×4 | 旧逐张 | 4.9074 [4.8018–23.2808] | 7.563 | 52.39 | 216605265 | 100 |
| PNG 24MP ×4 | 新逐张 | 1.7878 [1.7710–20.4143] | 1.891 | 16.11 | 205290789 | 1382501 |
| PNG 24MP ×4 | 旧并发 | 1.9070 [1.8456–1.9573] | 7.578 | 52.88 | 216605265 | 101 |
| PNG 24MP ×4 | 新并发 | 0.6114 [0.6110–0.6123] | 2.000 | 19.46 | 205290789 | 1382501 |
| PNG 24MP ×4 | 新批量落盘 | 0.5889 [0.5885–0.5974] | 1.875 | 19.11 | 203941253 | 460240 |

逐张 PNG 的慢样本全部计入范围，12MP 组旧/新最慢分别为 56.19/51.48 秒。三次样本不足以判定长尾原因。旧数据和整合复测见 `E/thumb/baseline/` 和 `E/integrated/thumbnail-lite/` 中的 `<组>_<seq|par|batch>_runN.json`、`summary.json`。子分支原始值另存 `E/thumb/retest/`。

### 水印、拼版、图片转换

清单为 `E/image/baseline/fixtures/selected.json` 和 `stamp.png`。逐张为同一组样本顺序执行的总时间。以下用进程墙钟，含发布和校验，避免拼版批量内部计时先于最终改名结束。

| 样本 | 方式 | Job 墙钟 s，三次中位 [最小–最大] | CPU s | 峰值 MiB | 读 B | 写 B |
|---|---|---:|---:|---:|---:|---:|
| 水印 ×16 | 旧逐张 | 5.9360 [5.8345–6.0394] | 7.531 | 286.85 | 80767627 | 96327800 |
| 水印 ×16 | 新逐张 | 4.6377 [4.6298–4.6457] | 5.125 | 217.07 | 154544396 | 96327831 |
| 水印 ×16 | 旧批量 | 3.6397 [3.5183–3.8331] | 8.234 | 456.54 | 80806144 | 96327454 |
| 水印 ×16 | 新批量 | 1.6655 [1.6613–1.6994] | 5.734 | 922.88 | 154158986 | 96327486 |
| 拼版 ×8 | 旧逐张 | 5.5965 [5.4991–5.7407] | 7.109 | 881.83 | 80699887 | 61203808 |
| 拼版 ×8 | 新逐张 | 4.1246 [4.0693–4.3476] | 4.234 | 264.33 | 153952876 | 61203822 |
| 拼版 ×8 | 旧批量 | 5.9187 [5.6137–5.9951] | 7.578 | 884.29 | 80699887 | 61203630 |
| 拼版 ×8 | 新批量 | 1.5251 [1.5093–1.5901] | 4.969 | 769.82 | 153952876 | 61203646 |
| 图片转换 ×18 | 旧逐张 | 26.6595 [25.8816–27.2850] | 27.594 | 3120.36 | 1357455102 | 161050306 |
| 图片转换 ×18 | 新逐张 | 26.5984 [25.4402–26.7569] | 27.188 | 3118.02 | 1601000440 | 362273922 |
| 图片转换 ×18 | 旧批量 | 27.0117 [25.2933–27.1144] | 27.359 | 3120.56 | 1357455102 | 161049906 |
| 图片转换 ×18 | 新批量 | 14.7783 [14.3695–22.1699] | 28.344 | 3458.08 | 1601000440 | 362273522 |

- 水印使用 `WatermarkOutputPlanner.ExportAsync`（旧批量并发 2）与 `ExportBatchAsync`，同一 PNG 标章、保留元数据、JPEG 质量 95。拼版由 `WicPhotoLayoutExporter.ExportAsync` 升为 `ExportBatchAsync`，16 张两两竖拼，默认 JPEG，暂存后同卷改名。图片转换由 `FormatConversionService.ConvertAsync` 升为 `ConvertImagesBatchAsync`，轮换 PNG、无损 WebP、有损 WebP 和 JPEG。旧拼版和转换批量为按队列遍历，新逐张使用各自的一项批次。
- 新批量水印峰值增加 466 MiB，图片转换增加 338 MiB。逐张图片转换耗时接近旧版。旧数据见 `E/image/baseline/`，整合数据见 `E/integrated/image/`，各有 `raw/<模块>-<batch|single>_runN.json`、`results/` 和 `out/`。

### v1.0.136 独立验收后的分支复测

2026-12-30（UTC+8）在 `9db55c4` 上完成分支修复 `6935b68`，待独立复验。上表“新”指已发布的尝鲜版。下表“修后”指本分支 Release x64 构建，原生 DLL SHA-256 为 `314655a01c106792689e13ac73ea309733bd185faf66d797d4708b9861dc198f`。水印三轮最高 368.68 MiB，低于 500 MiB。转换三轮最高 1045.41 MiB，低于旧基线中位 3120.56 MiB。

沿用上表的生产入口、`imagebench`、18 张合成输入清单与标章。批量一次提交，逐张每次提交一项。水印从清单取 16 张，拼版两两合成 8 张，转换用全 18 张。按 `perItem` 和实际输出计数。每种模式各用 `runner.py` 跑三个独立进程。服务耗时取 `totalMs`，墙钟和峰值取整个 Job。136 和旧基线引用上表的历史记录。

| 场景 | 136 峰值 MiB | 修后峰值 MiB [最小–最大] | 136 墙钟 s | 修后墙钟 s [最小–最大] | 修后服务 ms [最小–最大] | CPU s | 读 B | 写 B |
|---|---:|---:|---:|---:|---:|---:|---:|---:|
| 水印批量 | 922.88 | 368.57 [368.39–368.68] | 1.6655 | 2.5187 [2.4890–2.6920] | 2416.29 [2385.61–2585.44] | 4.7031 | 77254470 | 96327406 |
| 水印逐张 | 217.07 | 215.83 [215.74–216.06] | 4.6377 | 4.7122 [4.5964–5.0342] | 4603.70 [4490.54–4929.59] | 5.2031 | 77508735 | 96327751 |
| 拼版批量 | 769.82 | 769.48 [769.46–769.64] | 1.5251 | 1.4849 [1.4777–1.4965] | 1378.45 [1369.23–1391.64] | 4.7812 | 77057103 | 61203606 |
| 拼版逐张 | 264.33 | 264.15 [264.07–264.20] | 4.1246 | 4.2088 [4.0574–4.4269] | 4101.95 [3956.07–4317.22] | 4.3438 | 77057103 | 61203783 |
| 转换批量 | 3458.08 | 970.92 [970.49–1045.41] | 14.7783 | 13.4982 [13.2572–14.7571] | 13392.16 [13157.05–14641.07] | 24.9375 | 1489806544 | 362273432 |
| 转换逐张 | 3118.02 | 969.86 [969.86–969.87] | 26.5984 | 23.8168 [23.7008–23.8844] | 23718.52 [23600.11–23782.93] | 24.1875 | 1489806544 | 362273834 |

- **P1** 水印批次共用 2 线程的 Rayon 池。批量峰值中位下降 60.1%，墙钟比 136 增加 0.8532 秒，比旧版 3.6397 秒缩短 30.8%。
- **P2** 两槽限流覆盖读头、WIC 解码、编码和结果检查。写管道线程写完即释放源像素。试调大图或全部无损 WebP 独占两槽，批次最高仍达 3778.71 和 4598.54 MiB。单独对照 12MP JPEG 转 JPEG，FFmpeg 默认编码峰值 1545.52 MiB，单线程 144.20 MiB，输出 SHA-256 相同。最终保留两路并行，仅单帧 JPEG 输出指定 `-threads:v 1`。批量峰值中位下降 71.9%。常规 8 位 PNG 仍走 BGRA 管道，转换批写入比旧基线多 201223526 B。试调记录在 `E/fix-136/` 和 `E/fix-136-final/`，单项对照在后者的 `probe-jpeg-{None,1}.json`。
- **P3** 复用 WIC 帧元数据读取 JPEG APP1 和 TIFF IFD 的方向。水印批量读取从 154158986 B 降至 77254470 B，拼版从 153952876 B 降至 77057103 B。另测 JPEG 与 TIFF 各 8 种方向及一张 EXIF 位于 64 KiB 之后的 JPEG，共 17 例，水印导出方向尺寸正确，字节与 136 相同。
- **P5** `media.keyframe.batch` 每项的 `timeoutMs` 覆盖探测与抽帧。省略时沿用外部探测 15 秒、抽帧 45 秒。4K 视频同批直接调用 ABI，0 和 5 ms 两项超时，取消标记为假，无 RGB 残留。30000 ms 和省略时限两项成功。生产入口 `FastKeyframeExtractor.Extract` 在三段视频 20%、50%、80% 的 9 帧 RGB 均与旧版哈希一致。

最终证据目录为 `E/fix-136-jpeg/`。`measure.py` 校验 4 个构建 DLL、测速程序及输入哈希，详见 `manifest.json`。`raw/`、`results/`、`out/` 对应进程、服务、输出。`summary.json` 记录各指标中位与范围。`quality.json` 核对 18 轮共 252 个输出，均与 136 同模式首轮逐字节一致。与旧基线相比，水印和拼版字节一致，转换 17/18 字节一致，余下一张 PNG 的 RGBA 最大差为 0。方向与关键帧见 `orientation.json`、`keyframe.json`、`timeout.json`。

同目录 `rust.log` 记录 Rust 13/13 通过，`build.log` 记录 Release x64 构建 0 警告、0 错误，`full.log` 记录全量自测通过（`evidence/st-1230142622-e0fe`）。旧缩略图测试程序引用了已移除的本地视频结果类型，`keyframe.py` 提取原程序的关键帧分支并重新引用本次构建。WinUI 真机、真实相机原图和应用内升级仍待验证。

### Resolve 时间线

仅实测 `ResolveConversionService.Convert`。合成 30 fps 明文草稿，10 个唯一媒体，三种 XML 输出。常规 60 视频加 40 音频单稿 977.426 ms [971.141–985.117]，8 稿总计 7207.588 ms [6763.852–7756.729]。1000 视频加 500 音频单稿 1314.581 ms [1290.708–1669.705]，3 稿总计 3893.858 ms [3824.451–4017.292]。两组取消、空时间线和越界回滚各三轮通过。片段、标记与路径按 XML 结构核对，变速和转场按现有提示与标记校验。原始数据在 `E/resolve/runs/<场景>/repN/`。是否迁移由独立验收决定。[分场景耗时、CPU、内存、IO 和限制](resolve-benchmark-20261230.md)

## 质量和失败边界

- `LutRustBackendSelfTest` 31 项通过。逐轮全像素比对 50 张，共 24696900 像素/组。原图差 0，预览 166 像素差 1，超过 2 色阶为 0。16-bit、灰度、半透明、EXIF 方向、截断和空文件已覆盖。第 3 项损坏时回报 4 项状态，整批撤回。发布中取消还原旧文件，重复目标被拒，随后重试成功。见 `E/lut/compare{1,2,3}.json`、`E/lut-bounds.log` 与 `E/lut-shortpath.log`。
- 准确模式覆盖坏视频、无视频轨、空目录、真实抽帧推理、关闭 DirectML 的 CPU 批推理、计划复用、取消与临时帧清理、回调异常、识别期间源变化禁缓存。完整包仅有随包 FFmpeg 动态库时使用有日志的 AutoGen 离线入口；工具可用时走 Rust。Lite 的扫描用原生扫描链路，工具和模型按需配置。
- 缩略图 12 张标准参考逐像素一致。27 个边界输入的接受/拒绝和尺寸与旧版一致，20 张可读图中半透明最大差 1、静态 WebP 最大差 2。旧参考生成器把同名 1×1 JPG 和 PNG 都写成一个 PNG，首次比对差 180，单独生成旧 JPG 参考后差 0。见 `E/integrated/thumbnail-lite/{standard,inspect,edge,tiny}.json`。视频 20%、50%、80% 三点共 9 帧 384×384 RGB 与旧版哈希相同。子单生产取消 14 项、发布 0、残留 0，损坏混批 3 成功 1 失败。见 `E/thumb/video-baseline/{old,new}.json`、`cancel_result.json` 和 `batch_prod_mixed.json`。
- 两种执行方式各三轮结果稳定。水印 16/16、拼版 8/8 字节一致。转换子单曾有 JPEG 源解码差异，整合修正后 17/18 字节一致，余下 `shot_1080p_0002_0842.png` 解码 RGBA 最大差 0。见 `E/integrated/image/quality.json`。自测覆盖位置、裁切、Alpha、EXIF 旋转、JPEG/TIFF 的 EXIF 与 GPS 保留和清除、原图保护、同名后缀、单项和整批取消。
- 真机 WinUI 交互、真实相机素材、HEIC/HEIF 旋转、PNG eXIf 方向、非 30 fps 时间线以及应用内升级安装待验证。单项取消恰在首次回调时的竞态未做确定性压力复现。

## 操作与字段

宿主 `MediaTools.Services.Native.NativeBackendHost.Execute<TRequest,TResponse>` 通过 `mt_backend_abi_version`、`mt_backend_execute_json`、`mt_backend_free_buffer` 三个导出调用原生库。按本次范围保留 `rust/lut-backend` 和 `rust_lut_backend.dll`。`build.rs` 从模块目录下的 `OPERATIONS` 生成静态注册表。

请求 `{apiVersion:2,operation,payload}`，响应 `{apiVersion:2,success,cancelled,timedOut,error,payload}`。批量 `payload` 含公共字段和 `items[]`，每项另有连续的 `index`。响应 `payload` 含 `workerThreads` 和等长有序 `items[{index,ok,cancelled,timedOut,error,data}]`。回调 1 取消、2 超时、3 内部错误，宿主保留原异常。下表列出 JSON 字段，问号表示可选。输出路径均为暂存路径，LUT 按整批发布或回滚，其余由各生产服务按任务或组提交。

| operation | 请求公共字段 | 每项输入 | 成功 data |
|---|---|---|---|
| `lut.preview.batch` | cubeSize, domainMin, domainMax, maxLongEdge，额外小端 RGB f32 字节段 | inputPath, originalPngPath, previewPngPath | width, height, originalBytes, previewBytes, decodeResizeMs, originalEncodeMs, lutApplyMs, previewEncodeMs, elapsedMs |
| `sorter.enumerate` | root, imageExtensions, videoExtensions, legacyFolders, skipSuffixes, horizontalFolderName, verticalFolderName | 单次目录请求 | payload 直接返回 files, checkedFiles |
| `sorter.probe.batch` | ffprobePath | path | width, height, rotation, displayWidth, displayHeight, durationSeconds, inProcess, error, container |
| `sorter.duration.batch` | ffprobePath | path | durationSeconds |
| `sorter.frames.batch` | ffmpegPath, hardwareDevice, decodeWorkers | path, durationSeconds, fractions, outputPaths, useHardware, decoderThreads | framesRequested, framesOk, outputPaths（384×384 NCHW f32） |
| `media.probe.batch` | ffprobePath?, timeoutMs? | path | width, height, rotation, displayWidth, displayHeight, durationSeconds, container, source, review, error |
| `media.keyframe.batch` | ffmpegPath, ffprobePath? | videoPath, fraction, rgbPath, decoderThreads?, timeoutMs? | width, height, timestampSeconds, bytes, decoder |
| `media.frame.batch` | ffmpegPath | videoPath, outputPath, mode, seekMilliseconds, maxWidth?, filter, timeoutMs | tail, exitCode, elapsedMs |
| `thumbnail.image.batch` | maxEdge? | inputPath, mode, outputPath?, maxEdge? | width, height, orientedWidth, orientedHeight, bytes |
| `thumbnail.video.batch` | ffmpegPath, ffprobePath? | inputPath, outputPath, maxEdge, seekFraction?, timeoutMs? | width, height, bytes, seekSeconds |
| `watermark.render.batch` | 无 | sourcePath, watermarkPath, outputPath, extension, quality, keepMetadata, opacity, x, y, width, height | index, width, height, bytes |
| `layout.export.batch` | 无 | outputPath, format, maximumFileBytes, ppi, outputWidth, backgroundB, backgroundG, backgroundR, transparentBackground, bounds, pixelsPerUnit, photos, watermark? | index, width, height, bytes, quality |
| `image.convert.batch` | 无 | sourcePath, targetId, outputPath, ffmpegPath? | index, width, height, bytes, targetExtension |

拼版字段为 `bounds{left,top,width,height}`、`photos[{sourcePath,x,y,width,height,imageScale,imageOffsetX,imageOffsetY,rotationDegrees}]` 和 `watermark{sourcePath,splitRatio,topEnabled,bottomEnabled,widthPercent,topXPercent,topYPercent,bottomXPercent,bottomYPercent,opacity}`。

## 构建、自测与出包证据

完整包首轮唯一性检查发现 `bosskey-agent/` 从项目引用继承了另一份同哈希 DLL。守护进程只使用老板键接口，在其发布清单中排除重复后端。三个入口均保留原生库唯一性和匹配本次编译产物的检查。

每次合入后执行 `pwsh -File tools/build_rust_backend.ps1 -ManifestPath rust/lut-backend/Cargo.toml -Test`、`dotnet build winui/MediaTools.WinUI.sln -c Release -p:Platform=x64` 和 `pwsh -File scripts/selftest.ps1 -Tier full`。`E/` 下按表中前缀查 `-rust.log`、`-build.log`、`-full.log`。

| 轮次 | Rust 通过 | 构建警告/错误 | 全量 | rust-lut/evidence/ |
|---|---:|---:|---|---|
| 01-resolve | 5 | 0/0 | 通过，准确复用子项跳过，后补跑 | st-1230045002-8160 |
| 02-sorter | 5 | 0/0 | 通过 | st-1230051246-0bfd |
| 03-thumb | 12 | 0/0 | 通过 | st-1230052351-9c76 |
| 04-image | 12 | 0/0 | 通过 | st-1230053750-5ce8 |
| 05-final | 12 | 0/0 | 升版后首个旧版号断言失败 | st-1230054605-279e |
| 06-final | 12 | 0/0 | 同步五处精确断言后清理重建，full ok | st-1230054859-2a68 |

准确复用专项补跑 106 项通过（`E/01-resolve-reuse.log`）。最终 full 包含 BugBatch 127、SorterPageSupport 82、AssetParser 189、ParseLayout 75、封面持久化双阶段、拼版引擎 54/导出 37/模块 35、水印逻辑 35 和 WIC 实测、格式转换 122、MCP 81、时间线 161、StudioShell 701。三个打包入口均校验载荷根目录唯一原生 DLL 和 Release x64 的 SHA-256。分支差异、派发原始记录及包核对数据在 `E/diff-stat.txt`、`E/dispatch/` 和 `E/` 的打包日志。
