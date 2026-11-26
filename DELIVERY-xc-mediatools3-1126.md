# 素材三修交付

FLEET-TASK-ID: tid-xc-mediatools3-1126  
状态：源码层待验收；正式状态板仍为启动器登记的“已接活”，本单写入边界不含状态板，待王姐同步。  
时间：2026-11-26T11:46:33.019470+00:00（Etc/UTC）。基线及现存 HEAD：`0504434` / `fix/recognition-1125`。

结论：已消除合成夹具中复现的双探测退化；元数据不再给内容方向定案。**采用任务书允许的保守兜底：所有视频均原位人工确认，暂不自动分横竖。** 图片继续自动按后缀归类。这是功能取舍，不能解释成“原有自动识别能力保持不变而加速”。三条同类合成夹具均 Review。172/172 静态断言、25/25 本地 Python 合成冒烟通过。

未构建、未编译 C#、未执行 WPF、未做 UI 截图或办公电脑真机复验。没有主人原片；不宣称三条原片已验证，也不宣称已查明主人原场变慢的唯一主因。

## 故障一：整体变慢

### 定位

已定位一条实际存在的识别段退化。`e6c11d8` 准确链先交 Python；`0504434` 改为先 C# Probe，再把零旋转方形交 Python。`.wmv` 等不受原生容器解析支持的文件先由 C# 启动 ffprobe；若显示为方形且无旋转，再由 Python `build_plan→probe_video` 启动第二次。重复探测发生在识别段，不在枚举或搬运段。

证据：`docs/evidence-xc-mediatools3-1126/e6c11d8-SorterService.cs.txt`、`0504434-vs-e6c11d8.diff`。图预查未命中业务源码，工作树无自身图；已读当前实际源码。该分支是否为主人原批次主因仍待后续三段日志核对；普通非方形 MP4 不会触发这条双探测，不能据此断言它们也因同一原因变慢。

### 复现

命令：`python3 -B tools/verify_sorter_threefix.py --phase regression`，退出 0。16 段新造 128×128／零旋转 WMV，8 并发，5 轮交错运行。C# 分流由原版源码静态核对，真实运行同一条 ffprobe 命令；**以下是识别探测成本，不是执行 C# 或整应用计时**。不注入 sleep，不用模型或视觉替身计时；未计两旧版本共有的 Python 启动、内容检测、复制等成本。

| 同一夹具分流 | 每批 ffprobe 次数 | 中位耗时 ms |
|---|---:|---:|
| 上一版 e6c11d8：一遍探测 | 16 | 1716.88 |
| 修改前 0504434：两遍探测 | 32 | 3328.57 |
| 三修全部生效：安全门 Review | 0 | 10.88 |

逐轮原始值：`double-probe-regression.json`；实跑输出：`regression-run.txt`。三修成本包含实际 Python 规划与 Review 结果检查；两个旧版列只测已定界探测段，不含内容分析。故可证明已移除的冗余成本，不能推出整应用提速倍数。

### 改动

- `src/MediaTools.Modules/Sorter/SorterService.cs:595`：视频不打开源文件、不做元数据或内容探测，直接赋明确 Review。图片保留文件系统长度／mtime保护，未读媒体元数据。
- `src/MediaTools.Modules/Sorter/SorterService.cs:202`：统一走既有原生执行器，避免准确模式为全部待确认的视频再启动一次 Python。Review 日志只展开前5条，全量仍在 CSV。
- `src/MediaTools.Modules/Sorter/SorterService.cs:434`：补齐搬运 Stopwatch；沿用枚举、识别计时。后续真机按这三段日志定位实际瓶颈。
- `src/MediaTools.Modules/Scripts/sort_selected_folder_by_orientation.py:577`：视频规划不调用 ffprobe 或 OpenCV；复制／删除出口另拦旧视频计划。

### 故障二同时生效后的混合批次计时

命令：`python3 -B tools/verify_sorter_threefix.py --phase before`、`--phase after`，均退出 0。固定48段合成视频＋20张后缀夹具，8并发，各7轮。执行原版／改版 **Python真实源码**；输入完全相同。枚举使用同一文件列表，图片按原 C# 交接的 image 清单喂入，避免多计旧版图片媒体探测。未调用复制的识别耗时对比单列；另对两版实际复制相同的20张图片，逐件 SHA-256 校验。

| 阶段（中位数，ms） | 改前 | 改后 |
|---|---:|---:|
| 同批次枚举 | 0.75 | 1.04 |
| 规划／识别 | 4927.54 | 16.91 |
| 只读识别合计 | 4928.25 | 21.28 |
| 同量图片实际复制：20张／1576960字节 | 87.59 | 11.28 |

图片复制代码核心沿用旧实现；该数字只记录本次本机墙钟，不把调度/缓存差异归因于代码提速。各段中位数不必相加等于合计中位数。未把视频改为不搬运产生的少写字节计入提速。冷磁盘、大相机编码和 Windows/WPF 性能未验证。详见 `timing-before.json`、`timing-after.json`，两者保存全部7轮值与源 SHA。

## 故障二：元数据与内容矛盾

### 定位

`0504434` 的 `RequiresContentAnalysis`／`requires_content_analysis` 只允许“有效、零旋转、方形”。Python `classify_with_mode` 对其余尺寸先返回 `metadata_final`。因此横尺寸包住横倒人物的文件直接判横，矛盾未被看到。固定48条旧夹具的元数据不能再当内容真值。

### 复现

上述 `--phase before` 同时完成故障复现。用 Pillow 绘人物与向上标记，整体转90度，再由 ffmpeg 编成真实 MP4；ffprobe 返回 320×180、无旋转，内容人物横倒。已解码并目视检查实际视频帧 `decoded-contradiction.png`。**只是主人描述的同类情形，文件名用于对应，不是假称取得原片或其精确元数据。**

| 对应样本名 | 合成矛盾 | 改前结果 | 新逻辑结果 |
|---|---|---|---|
| C20261126_6469.MP4 | 横尺寸、内容需竖向观看 | metadata_final／horizontal | Review，目标=源路径 |
| C20261126_6480.MP4 | 横尺寸、内容需竖向观看 | metadata_final／horizontal | Review，目标=源路径 |
| C20261126_6483.MP4 | 横尺寸、内容需竖向观看 | metadata_final／horizontal | Review，目标=源路径 |

夹具还包括相反矛盾“竖尺寸／横内容”、正常横／竖、20种无法解析媒体头的图片后缀；未只按三个文件名设特例。详见 `fixture-manifest.json`、`reproduction-before.txt`、`reproduction-after.txt`。

### 改动

- `src/MediaTools.Modules/Sorter/SorterService.cs:773`、`src/MediaTools.Modules/Scripts/sort_selected_folder_by_orientation.py:563`：任何视频都不能仅凭尺寸或旋转定案。没有经验证且满足吞吐约束的内容结论，本轮全部给有原因的 Review。
- C# 目标出口，以及 Python 规划、复制、删除出口分别阻断旧 `metadata_final`、正常横竖枚举及伪造 image 标签。Review 不创建归类目录、不复制、不删除。CSV 写出原因。
- `src/MediaTools.App/Views/SorterView.cs:170`：界面明示两种模式下视频均待确认，抽帧设置本轮不生效。保留原有控件、布局和选项存储；未做 UI 动态验收。

**限制：这轮未恢复自动视频分向，也没有内容确认交互。** 不能把全部Review包装成“已判对竖屏”。任务书允许拿不准原位保留，本单采用此路径以同时守住可靠性与吞吐；后续若要求恢复自动定向，需另行明确内容判定验收集与时间预算。

## 两项主人点名变更

1. 图片：C# 仍直接使用已有20种后缀；Python补齐同表。后缀大小写统一小写，一个后缀一个分类文件夹。规划无任何媒体探测、EXIF、画面、尺寸或方向细分；长度／mtime只用于复制安全校验。20份故意无可解析图片头的夹具全部按后缀成功复制。
2. 文件夹命名：`src/MediaTools.Modules/Sorter/SorterService.cs:1419` 与 Python `group_folder.name + category_name` 均拼实际批次名，位置不变。`261126arw` 已实际生成并校验。视频命名表达式同为 `261126横版素材`／`261126竖版素材`；本轮视频为 Review，故不实际建这两个目录。两端补六位日期分组，并精确排除新旧图片产物，避免复跑套娃；普通 `myarw` 文件夹继续扫描。

## 验证与证据

证据目录：`docs/evidence-xc-mediatools3-1126/`。

| 命令／检查 | 实跑结果 |
|---|---|
| `python3 -B tools/verify_recognition_static.py --phase all`（改前） | RC0，130/130；`static-before.txt` |
| 同命令（改后） | RC0，172/172；`static-final.txt` |
| `python3 -B tools/verify_sorter_threefix.py --phase smoke` | RC0，25/25；`functional-smoke.json`、`smoke-final.txt` |
| `--phase regression`／`before`／`after` | RC0；上述分段、对照和矛盾复现数值已落JSON |
| Python三个改动／新增文件内存 `compile()` | 通过，无新增 pycache；`final-audit.json` |
| C#源分隔符、manifest／csproj XML、权限和隐藏启动守卫 | 通过静态检查；不代表 C#编译或应用运行 |
| `git diff --check` | RC0；`diff-check-final.txt` |
| 既有源码改前备份与 SHA-256 | 四份均与 HEAD 对应文件逐字一致；`backup-sha256.json`、`final-audit.json` |
| 固定48＋20个原始夹具 SHA-256 | 68/68 未变化；真复制只写独立夹具输出目录 |

没有删原断言凑过关：原130条检查位置均保留；70条原样，60条按新硬约束改写，新增42条。**逐条编号、旧断言、新断言、理由列于本交付附件 [assertion-changes.md](docs/evidence-xc-mediatools3-1126/assertion-changes.md)**；机器映射 `assertion-mapping.json`。48条旧CSV未改。

25项冒烟覆盖双模式、三条矛盾、逆向矛盾所在全视频集合、20种图片、同量实际复制与SHA、第二次运行不套娃、新旧目录与普通目录边界、删除开关、源变化保护、旧分类/伪装image攻击以及真实CLI的RESULT闭环。运行均限本工作树内合成文件。环境无 dotnet/csc/mcs/pwsh/cv2，未安装软件、未构建、未把缺cv2当作测试通过条件：冒烟将所有媒体/内容探测入口置为报错哨兵，若意外调用立即失败。

## 范围、状态与记忆写回

只修改4个既有文件：`SorterService.cs`、Python整理脚本、`SorterView.cs`文案、静态验证脚本；新增本单夹具验证工具与证据／交付。原备份都在原文件同级 `backups/tid-xc-mediatools3-1126/`。未碰拖放、权限、老板键、Resolve、工程或构建脚本。没有 git add/commit/push、切分支、新分支；HEAD和分支均未变。没有去主目录施工，没有接触主人素材，没有调用付费媒体或其他业务接口。

记忆写回：实际新增0、订正0。正式板和成员记忆均在可写清单之外，未越界写入；3条已核事实与“已接活→待验收”的代同步说明见 `MEMORY-STATUS-HANDOFF.md`。当前正式板不能冒称已被本单更新。

## 花费

花费行：tokens=3625765 input_tokens=3582829 cached_input_tokens=3208255 output_tokens=42936 reasoning_output_tokens=16077（截止时间同下方，缓存与推理不重复相加）。

花费：**token 用量 3,625,765**；input_tokens=3,582,829，其中 cached_input_tokens=3,208,255；output_tokens=42,936（遥测另列 reasoning_output_tokens=16,077，不重复相加）。这是截至 `2026-11-26T11:46:34.070Z` 的本轮会话精确累计读数，包含缓存输入；本交付落盘及最终回复之后的尾部以启动器终账为准，未伪称终账。原始计数见 `token-usage.json`。金额／计费单价未提供，不填估值。
