# MediaTools GPUI 预览版全量真机点验报告（含 MCP 直调层）

- **FLEET-TASK-ID**：MT-GPUI-FULLAUDIT-DS-20270101
- **被检版本**：GPUI 预览包 `158341b`（应用自报 `1.0.140-gpui-preview`），被测程序 `C:\Users\Administrator\AppData\Local\Programs\MediaTools\MediaTools.WinUI.exe`
- **点验时间**：2027-01-01 03:50 – 05:00（本机时间）
- **点验方法**：全部经本机 Cua（cua-driver 0.73.3）真实鼠标/滚轮/拖拽/键盘输入逐页点验；窗口物理分辨率 1832×1231（缩放 1.5，逻辑 1221×819）；排版数值按物理像素 ÷1.5 换算后对照 WinUI XAML / UI-DIFF-SPEC-20261231 / compare-*.png（原版侧）。弹出层/报错框用桌面抓屏，系统文件对话框用其独立窗口截图。**只测只记，未改动任何被测代码。**
- **缺陷总数**：**29 条**（功能不可用 5｜行为错误 7｜排版错位 11｜观感差异 6）。全部截图位于同目录 `shots/`（共 108 张，文件名见每条缺陷末列）。
- **MCP 直调层（另章、与界面缺陷分开）**：**本体正常**；`--mcp` 宿主可启动、`initialize` 握手通过、`tools/list` 完整列出 9 项工具；启用 AI 访问后逐项实调无 MCP 协议/执行器层故障（详见文末「MCP 直调结果」）。**界面 29 条缺陷属前端问题；另老板键/时间线调起旧 .NET10 子进程失败属打包/服务层定位问题，不是 MCP 本体坏。**

> 安全红线执行说明：测试素材只用自建目录 `…\Temp\opencode\audit\media`、`…\audit\mcp_test`（自建 jpg/png）与 D:\ADownloads 只读文件；未写入/读取/插入任何相机存储卡（收卡台页头显示 G: 为可移动盘，刷新/开始收卡/打开目录均未点）。不可逆操作只点到确认框/系统对话框后取消，清单见各页「未深入」。

---

## 一、界面点验缺陷清单（按页）

### 首页
| 编号 | 页面 | 控件 | 预期（原版） | 实际 | 严重档 | 截图 |
|---|---|---|---|---|---|---|
| G1 | 全局/首页 | 顶栏选中页胶囊 | 选中页图标+文字在胶囊内水平垂直居中（pad 对称） | 选中页（橙图标+橙文字）在白色胶囊内整体偏左、右侧留白明显大于左侧（批量水印/照片拼版等页同样，属共用模板通病）；快速点到胶囊间隙时曾出现一帧选中/悬停胶囊错位，按位重点击并移鼠后正常 | 观感差异 | 首页-整页.png、批量水印-整页.png、照片拼版-整页.png |
| G2 | 全局 | 动效 | Selection/Hover/Press/Toggle 弹簧曲线（.80/68ms、.72/58ms、.86/26ms 等）；折叠箭头 180ms 旋转；按压缩放 .96/.98；各页 Reveal | 切页/悬停/展开可用但缓动发硬、整体偏快偏直；高级设置/导出选项折叠箭头瞬切无旋转；按钮按压仅平面变色无缩放；M2/M3/M8/M11~M17 等多项过渡仍未落地（对照 UI-DIFF 未做项） | 观感差异 | 素材整理-高级设置展开.png、分离LUT-导出选项展开.png、收卡台-更多选项展开.png |

**首页小结**：整页结构、日期/问候/时钟、5 个工作流按钮、3×3 九卡（模块名徽章/箭头/舞台/标题描述/状态标签）对齐与间距正常，卡片矩形整齐无溢出；九卡悬停循环动画与切页曲线见 G2。首页无独立功能缺陷。

### 收卡台
| 编号 | 页面 | 控件 | 预期（原版） | 实际 | 严重档 | 截图 |
|---|---|---|---|---|---|---|
| — | 收卡台 | — | — | 未发现独立缺陷（左侧宽 344 逻辑≈原版 340；右卡指标/空态/列表均正常） | — | 收卡台-整页.png |

**收卡台小结**：手动选源目录/更改目录（系统文件夹框，ESC 取消）、拷贝后按后缀整理开关、更多收卡选项展开、XML/打开文件夹复选、后缀输入打字与清空、恢复上次清单（载入 44 项并整体下推）、复制目标路径（剪贴板核对一致）、异常筛选空态、列表内滚、去素材整理均**有反应且含义相符**。安全未深入：刷新存储卡/开始收卡/打开目录（涉及真实相机卡与真实素材目录）。

### 素材整理
| 编号 | 页面 | 控件 | 预期（原版） | 实际 | 严重档 | 截图 |
|---|---|---|---|---|---|---|
| S1 | 素材整理 | 一键撤销整理 → 确认弹窗 | 弹窗含「确认/取消」按钮，确认后按清单恢复文件并清空目录 | 弹窗只有右上 X；下半区空白，无任何确认/取消按钮；按 Enter 弹窗消失但文件仍在 injpg/inpng 未撤销，功能实际不可用（兼排版错位；疑通用确认弹窗组件通病） | 功能不可用 | 素材整理-一键撤销后.png、素材整理-撤销回车后.png |
| S2 | 素材整理 | 复制报告路径 | 把报告文件路径写入剪贴板 | 剪贴板实际写入整份 Markdown+JSON 报告全文，与按钮文字不符 | 行为错误 | 素材整理-开始整理后.png（剪贴板实测） |
| S3 | 素材整理 | 高级设置·ONNX DirectML GPU 加速开关 | 同类开关统一右对齐 | 该开关位于行首左侧，与外层/相邻开关右对齐风格不一致 | 排版错位 | 素材整理-高级设置展开.png |

**素材整理小结**：分类方式/分组方式两个自绘下拉（浮层三项、勾选居中）、校验后删除开关、高级设置展开、并发数步进器 4→3→5 联动、扫描预览（5 项·分布条·徽章·分组视图/平铺列表切换）、开始整理（5 个测试文件成功移入 injpg/inpng，绿色完成 toast，出现 MD/JSON 报告按钮）均正常；撤销不可用见 S1。未深入：打开 MD 报告/JSON 报告（会调外部程序）；选择素材目录/目标目录对话框正常已取消一次。

### 时间线转换
| 编号 | 页面 | 控件 | 预期（原版） | 实际 | 严重档 | 截图 |
|---|---|---|---|---|---|---|
| T1 | 时间线 | 选择草稿解析 | 选中草稿即解析出时间线、轨道与指标 | 选「12月28日」后一直 PARSING/正在解析草稿…约 5–8 分钟（无进度/无提示），最终 FAILED：红框「解析失败 等待解密小进程握手失败：等待管道 IO 超时」，指标全空、看板空态（根因见下） | 功能不可用 | 时间线-选择草稿后.png、时间线-解析失败.png |
| T2 | 时间线 | 取消转换（解析中） | 解析中点击取消立即中止并恢复可操作 | 解析中按钮禁用/点击无任何反应，只能等超时失败 | 行为错误 | 时间线-点取消转换.png |
| T3 | 时间线 | 底部输出卡 vs 看板底行 | 输出卡位于文档流底部，不遮挡看板 | 输出卡（输出路径预览/状态/错误/按钮）浮盖看板底部「收起详细标记」及「变速 0 · 转场 0 · 特效 0 · 关键帧 0」一行，只露上半截 | 排版错位 | 时间线-整页.png、时间线-解析失败.png |
| T4 | 时间线 | 主转换按钮文案 | 原版 XAML ConvertButton：转换所选时间线（MinHeight 38） | 显示「▷ 开始转换」 | 观感差异 | 时间线-整页.png |
| T5 | 时间线 | 发现草稿（重扫） | 重扫后刷新草稿/状态并给出反馈 | 点击后无可见提示，遗留的 FAILED 红色徽章仍保留在草稿与页头 | 行为错误 | 时间线-发现草稿后.png |
| T6 | 时间线 | 看板画布/空态 | 原版 Canvas 高 210、空态「选择草稿后显示真实时间线」位于画布左上 x16 y78 | 画布占满右侧大部分高度为浅灰大块，空态文字落在画布中下偏左（x≈540,y≈590），比例观感与原版不同 | 排版错位 | 时间线-整页.png |

**根因（只记不改）**：`mt-services/src/timeline_service.rs` 的 `locate_decrypt_worker()` 候选顺序 `[base/MediaTools.DecryptWorker.exe, base/decrypt-worker/MediaTools.DecryptWorker.exe]` 优先命中**安装根目录遗留的旧框架依赖文件**（163,328 B，2026/12/31 00:57，runtimeconfig 要求 Microsoft.NETCore.App 10.0.0），而新包自包含版在 `decrypt-worker\`（250,368 B，2027/01/01 03:35，dll 20,992 B，deps/runtimeconfig 12/31 22:31，带 coreclr 等）被遮蔽；spawn 用 CREATE_NO_WINDOW 且管道握手 15s 逐组件目录重试，造成静默卡 PARSING 数分钟。
**时间线小结**：搜索框输入/无结果空态/清空、就绪/有标记/全部筛选、排序下拉 4 项切换、起始时间码输入联动播放头与橙色时间码、NDF/DF 切换、缩放 +/−（100↔150）、展开/收起轨道、选择目录（系统文件夹框 ESC）均正常；开始转换未点（会写真实剪映草稿 resolve_output，且解析未成功）。

### 分离 LUT
| 编号 | 页面 | 控件 | 预期（原版） | 实际 | 严重档 | 截图 |
|---|---|---|---|---|---|---|
| L1 | 分离LUT | 预览画布（滑动分屏） | 预览稳定渲染无闪烁/白屏；画布交互后正常重绘 | 画布滚轮或单击/拖拽后整块预览变纯白/近白且不自行恢复，移鼠/点击/滚轮均无效，须切「仅结果/仅原图」才恢复；滑动分屏有时正常、单击画布必白；左右并排/仅原图/仅结果正常 | 功能不可用 | 分离LUT-仅结果白屏.png、分离LUT-滑动分屏.png、分离LUT-缩放后.png、分离LUT-左右并排.png、分离LUT-仅原图.png |
| L2 | 分离LUT | 画布/右列滚轮 & 缩放 | 画布滚轮缩放预览；右列滚动仅限本列；页头固定不被遮挡 | 画布滚轮不缩放反而整页内容上滚（-38/-165px）；右列滚轮也带动整页上滚；上滚后页头标题滑入玻璃顶栏 dock 下方被遮住截断（此页无有效缩放验证） | 行为错误 | 分离LUT-缩放后.png、分离LUT-右列下滚.png |
| L3 | 分离LUT | 滚动后页头 | 页头始终完整可见，不与顶栏重叠 | 页面内容可滚到浮动顶栏下面，标题/徽章被顶栏遮盖，层级关系错误 | 排版错位 | 分离LUT-右列下滚.png |
| L4 | 分离LUT | 头部工具区（‹ LUT 选择器 › ☆ 打开.cube LUT目录 + 加载参考图/视频） | 工具区位于页头右侧/舞台上方独立行，标题与副标题完整一行，不互相挤压 | 工具条错位悬浮在标题带（x≈689..1640,y≈101..150）与副标题同行；副标题被挤成两行且断在「…回检导 / 出 .cube」；黑色「加载参考图/视频」折到第二行悬空在副标题右侧上方 | 排版错位 | 分离LUT-整页.png |
| L5 | 分离LUT | 收藏星标 ☆ | 点击后星标变填充/橙色选中态（可取消收藏） | 点击后图标仍为空心黑线，截图像素无选中反馈（是否已收藏未验证） | 观感差异 | 分离LUT-收藏星标.png |

**分离LUT小结**：2×2 分离参数卡片（保留色彩/保留明暗/色彩明暗混合/原始效果）已符合原版、选中橙边正确；色彩强度/光影强度滑杆拖拽**跟手且数值实时变**（100→53%、100→147%，画面/ΔY/ΔC/延迟同步）；复位、前置 S-Log3 还原开关、模式切换、精度分段 6/9/15 位、网格 Select 下拉、下一个 LUT、导出保存框（ESC 取消）、全套导出文件夹框、打开 .cube/加载参考图对话框均正常。未深入：播放/暂停/拖进度条、按住看原图、适应画布、步进器逐点、LUT 目录（会开资源管理器）、LUT 选择器抽屉未点开（点击胶囊未见浮层）。

### 批量水印
| 编号 | 页面 | 控件 | 预期（原版） | 实际 | 严重档 | 截图 |
|---|---|---|---|---|---|---|
| W1 | 批量水印 | 预览画布缩放后居中 | 缩放后预览围绕画布中心缩放、居中显示，不溢出画布 | 100%→110% 后图像向左上偏移并溢出：图像 x≈20..1186 而舞台 x≈27..1305（右边距≈119、左侧越界），顶部/底部被裁切；回 100% 才恢复居中 | 排版错位 | 批量水印-整页.png、批量水印-缩放110后.png |
| W2 | 批量水印 | 图片队列缩略图 | 每张已加入图片均显示真实缩略图 | 仅第 1 张 landscape_A.jpg 有真实缩略图；第 2 张起（landscape_B.jpg、portrait_A.jpg、portrait_B.png、square_C.png）全是通用占位图标 | 行为错误 | 批量水印-添加图片后.png、批量水印-队列缩略图缺失.png、批量水印-队列滚动.png |
| W3 | 批量水印 | 队列长列表底部 | 队列/整页可完整滚动查看每行及底部操作 | 5 张时窗口底部只完整显示前 2 行（第 3 行半截），整页下滚最大约 38px 即到底；需在队列内单独滚轮才见后两行，底部内容常驻被窗口裁切 | 排版错位 | 批量水印-队列滚动.png、批量水印-队列滚动2.png、批量水印-队列缩略图缺失.png |

**批量水印小结**：选择图片系统框成功加入 5 张（横版 3/竖版 2）、右栏叠加模式 全画幅贴合/局部小 Logo（附带调节方向、图宽占比、边距、偏移）、全画幅适配 等比居中/铺满裁切、不透明度滑杆拖拽 100%→54% 跟手、横/竖水印预设列表、输出设置展开（原图目录\水印 / 自定义文件夹）均有反应。**与主人反馈差异**：滚轮缩放在本机实测**有响应**（100%→110%→100%，图像确实放大缩小），但放大后不居中/裁切（W1）确现。未深入：导出全部未点（避免写真实输出目录及不可逆覆盖）；清空队列未点；预设 新建/保存预设/重命名/删除、队列行 自动/横版/竖版 未逐一点击（视觉为小分段白块选中正常）。

### 照片拼版
| 编号 | 页面 | 控件 | 预期（原版） | 实际 | 严重档 | 截图 |
|---|---|---|---|---|---|---|
| P1 | 照片拼版 | 整页结构（主人 #9） | 原版（compare-photolayout.png 原版侧）为黑色画布 + 右侧预览面板 | 实测为大面积浅灰背景画布卡（占左约 72%，直接铺照片）+ 右侧 286 逻辑宽设置栏；无黑色画布，画布/预览/设置分区与原版整页不符（注：仓内 WinUI v1.0.134 XAML 也为 CanvasCard+Inspector 286，与 compare 原版截图存在版本差，按主人指定基准记整页不符） | 排版错位 | 照片拼版-整页.png、照片拼版-横排.png |
| P2 | 照片拼版 | 画布缩放控件位置 | 原版 XAML ZoomLabel 容器 HorizontalAlignment=Left（画布左下） | 实测缩放条（− 86% + ⤢）浮在画布**右下**，位置与原版相反 | 排版错位 | 照片拼版-整页.png、照片拼版-横排.png |
| P3 | 照片拼版 | 来源目录切换按钮 | 按钮文字完整显示 | 「默认源目录/拼…」被截断成省略号，文字不完整 | 排版错位 | 照片拼版-整页.png、照片拼版-横排.png |

**照片拼版小结**：横排/竖排/宫格/等高四种模式点击均有效（横排 3 图居中一行 136%、宫格 2×2 自动行列、等高布局正常），宫格模式动态出现宫格行数/列数步进器，JPG→PNG 分段切换（白块正确右移并出现透明背景开关）、缩小按钮 86%→…正常、预计尺寸/英寸实时更新。未深入：导出拼版未点（当前加载主人 E:\1226\DSC06499_导出 真实照片，避免写入/覆盖）；清空/撤销/重做/导入照片/导入目录/水印展开未逐一点击（间距 + 步进器一次点击仅得橙焦点环、数值未确认变化，未计为缺陷）。

### 格式转换
| 编号 | 页面 | 控件 | 预期（原版） | 实际 | 严重档 | 截图 |
|---|---|---|---|---|---|---|
| C1 | 格式转换 | 类型筛选栏（全部/音频/视频/图片/加密音乐） | 原版 FilterBar 为统一分段控件（完整灰轨道+滑动选中块） | 实测为 5 颗彼此分开的独立药丸按钮，选中项仅自身变黑底，无统一轨道（与主人 #3「分段做成散按钮」同类） | 观感差异 | 格式转换-整页.png、格式转换-添加测试图片.png |

**格式转换小结**：选择文件加入 5 张自建测试图（横/竖/方）成功，DropZone 文案变「继续拖入文件或文件夹加入队列」；类型筛选 音频(0) 空态文案正常；批量预设「图片转 PNG」点击后 JPG 行目标由 PNG·无损、PNG 行由 WebP·无损统一变 PNG·无损；取消勾选自动打开输出位置后点开始转换：绿色横幅「转换完成 全部 5 个文件已成功完成转换」，5 行状态变「已完成」，实测输出文件已生成（landscape_A.png/B/portrait_A.png 与 portrait_B_1.png/square_C_1.png，同名自动加后缀）——核心功能**可用**。未深入：选择目录对话框、行内格式下拉、历史记录清空/打开/重试/删除、清空队列未点。

### 媒体解析
| 编号 | 页面 | 控件 | 预期（原版） | 实际 | 严重档 | 截图 |
|---|---|---|---|---|---|---|
| A1 | 媒体解析 | 解析历史「重新解析」（主人 #1） | 点击历史条目的重新解析，自动带入该条原始链接并开始重新解析 | 输入框仍为空占位；点击后页面出现黄色警告条「请先粘贴链接 / 请先粘贴链接或分享文本。」，不带原链接，无法重新解析（33 条历史均同组件） | 功能不可用 | 媒体解析-历史重新解析.png、媒体解析-整页.png |
| A2 | 媒体解析 | 解析历史封面（主人 #2） | 每条历史左侧显示该媒体封面图（固定宽列居中、保比例） | 33 条历史卡片全部只显示灰色通用链接/时钟占位图标，无任何真实封面图 | 行为错误 | 媒体解析-整页.png、媒体解析-历史重新解析.png |
| A3 | 媒体解析 | 解析源/下载模式分段（主人 #3） | 原版 SegmentBar：统一灰凹槽内只有一个居中白色选中块 | 灰轨道内塞两颗白色药丸，白块与轨道/边框对不齐（轨道仅露外圈灰边、块间有白缝）；选中态只用橙色描边（parse-video/先预览 或 flyparse/自动最高画质），未选中项也同为白底，选中白块不唯一、易误读 | 排版错位 | 媒体解析-解析源与下载模式分段.png、媒体解析-选择parse-video.png、媒体解析-选择自动最高画质.png |

**媒体解析小结**：整页三段式（页头/输入卡/结果*+历史 344 逻辑并排）对齐正常；输入框打字/清空正常；点解析源 parse-video 与 flyparse、下载模式先预览/自动最高画质均有状态切换，选自动最高画质会展开音频/视频/图片/文案多选（视频默认橙勾）；「解析链接」「粘贴」「更改」「删除」「重新下载」「清空」等涉及网络/文件/不可逆操作未深入。

### 老板键
| 编号 | 页面 | 控件 | 预期（原版） | 实际 | 严重档 | 截图 |
|---|---|---|---|---|---|---|
| B1 | 老板键 | 启动老板键守护（主人 #10） | 点击后提权拉起包内自包含守护代理并进入运行 | 点击即弹出 `MediaTools.BossKeyAgent.exe` 系统报错框：**“You must install or update .NET to run this application.”**，展开详情：`Required: 'Microsoft.NETCore.App', version '10.0.0' (x64)`；约 25s 后应用内红条「启动守护进程失败 等待管道 IO 超时」 | 功能不可用 | 老板键-守护.NET缺失报错.png、老板键-守护.NET报错详情.png、老板键-启动守护报错.png、老板键-守护启动超时后.png |
| B2 | 老板键 | 启动失败后的状态栏/按钮/左卡 | 失败后保持「未启动」一致状态 | 顶部徽章仍「未启动」+ 黑按钮已变回「启动老板键守护」，粉红报错条仍在；但左卡显示「守护待命 · 按热键瞬间隐藏目标窗口」，顶部一度出现「测试隐身/全部恢复/同步热键与名单/停止守护」按钮，状态自相矛盾 | 行为错误 | 老板键-守护启动超时后.png |
| B3 | 老板键 | 停止守护后报错条 | 停止/复位后错误条清除 | 点「停止守护」回到未启动后，粉红错误横幅「启动守护进程失败 等待管道 IO 超时」仍常驻不消失 | 观感差异 | 老板键-停止守护后报错残留.png |

**根因与安装目录取证（只记）**：`boss_key_service.rs::locate_agent_exe()` 候选顺序 `[base/MediaTools.BossKeyAgent.exe, base/bosskey/MediaTools.BossKeyAgent.exe]`，优先命中**根目录旧框架依赖文件**：`C:\…\Programs\MediaTools\MediaTools.BossKeyAgent.exe` **163,328 B，2026/12/31 00:57:32**（同目录 deps.json 11,725 B、runtimeconfig 399 B、dll 13,312 B，要求 .NET 10.0.0 x64）；而新包自包含代理在 **`…\Programs\MediaTools\bosskey\MediaTools.BossKeyAgent.exe` 936,448 B，2027/01/01 03:35**（dll 12,800 B，deps 41,282 B / runtimeconfig 12/31 22:31）。结论：**调错旧文件**（非包内子目录新 exe 本身不对）；`DecryptWorker` 同型：根目录旧 `MediaTools.DecryptWorker.exe` 163,328 B 12/31 00:57 遮蔽 `decrypt-worker\MediaTools.DecryptWorker.exe` 250,368 B 1/1 03:35；根目录还残留旧 WinUI 资源（Assets/Pages/Controls/Themes/App.xbf/MainWindow.xbf、`MediaTools.Services.dll`、`MediaTools.Shared.dll`、`MediaTools.Windows.dll`、`Microsoft.WinUI.dll` 7.3MB 等，时间 12/31 00:57）。
**老板键小结**：页面两列卡片+5 个保护行为开关布局正常；保护开关切换（点 ON→OFF→ON 橙色滑块跟随）、录制新热键（按钮变「请按下组合键…Esc 取消」提示，ESC 正常退出）、停止守护复位（报错条残留见 B3）有反应。未深入：从运行窗口选择、3 秒捕获前台窗口、存为预设、测试隐身（红线：绑定/隐身会改系统状态，只验拉起；本次拉起失败未产生守护进程，故无需退出守护）。

### 设置
| 编号 | 页面 | 控件 | 预期（原版） | 实际 | 严重档 | 截图 |
|---|---|---|---|---|---|---|
| — | 设置 | — | — | 未发现设置页独立缺陷（顶栏选中胶囊不居中归 G1） | — | 设置-整页.png |

**设置小结**：左跳转栏 7 项（应用更新/外观与常规/外部工具/工作区与命名/配置备份与迁移/AI 与 MCP 接入/关于）逐项点击均切换内容且选中项橙描边；右内容宽实测 1350 物理=900 逻辑，符合 MaxWidth 900 居中。外观与常规：主题 跟随系统（本机为暗）→深色（整页深色主题正确）→浅色均生效；颜色色板点蓝色白块/黑环正确移到蓝色、强调色生效后回橙；跟随 Windows 系统强调色开关切换；字体下拉显示鸿蒙黑体；随 Windows 启动/托盘/GPU 等开关呈正确橙/灰状态（涉及注册表自启的开关未拨动）；外部工具 6/6 已就绪卡（ffmpeg/ffprobe/方向识别模型/MPV/ONNX Runtime/parse-video 路径与按钮）；工作区与命名 5 字段；配置备份（WinUI 原始设置自动备份路径、导出/导入/回滚按钮）；AI 与 MCP 接入（默认已关闭，附复制提示词/MCP JSON/CLI 命令/导出 SKILL.md/刷新状态）；关于（配置/日志目录、快捷键速查、开源组件致谢 14 项）。未深入：检查更新/清理缓存/导出备份/导入/回滚/打开目录等会改状态或开外部程序未点。

---

## 二、严重档汇总

- **功能不可用（5）**：S1 撤销确认弹窗无按钮无法撤销｜T1 草稿解析超时失败｜L1 LUT 预览白屏｜A1 历史重新解析不带链接｜B1 老板键守护 .NET 缺失无法拉起。
- **行为错误（7）**：S2 复制报告路径实为全文｜T2 解析中取消失效｜T5 发现草稿无反馈保留 FAILED｜L2 滚轮不缩放反滚整页｜W2 队列第二张起缩略图缺失｜A2 历史封面全缺失｜B2 守护失败后状态自相矛盾。
- **排版错位（11）**：S3 GPU 开关左对齐不一致｜T3 输出卡遮挡看板底行｜T6 看板画布/空态比例不符｜L3 页头滚入顶栏下被遮｜L4 LUT 头部工具条错位挤压副标题截断｜W1 缩放后预览偏移裁切｜W3 队列底部被窗口裁切｜P1 拼版整页结构不符｜P2 拼版缩放条位置反｜P3 来源按钮文字截断｜A3 解析源/下载模式分段白块错位。
- **观感差异（6）**：G1 顶栏选中胶囊不居中｜G2 动效发硬且多项未做｜T4 主按钮文案不符｜L5 收藏星标无选中反馈｜B3 停止后报错条残留｜C1 格式类型筛选栏做成散药丸。
- **主人 11 项真机问题复现对照**：①A1 复现、②A2 复现、③A3 复现（水印右栏分段正常；格式筛选栏 C1 同类）、④L1 复现、⑤L4 复现、⑥G1 复现、⑦W1 复现（滚轮缩放本机实测有响应，见小结）、⑧W2 复现、⑨P1 复现按整页不符、⑩B1 复现并定因调错根目录旧 exe、⑪G2 复现。

---

## 三、MCP 直调结果（与界面缺陷清单分开）

### 3.1 本体状态
- **启动方式**：`C:\Users\Administrator\AppData\Local\Programs\MediaTools\MediaTools.WinUI.exe --mcp`（cwd=安装目录，stdin/stdout 按行 JSON-RPC 2.0，UTF-8）。
- **进程启动**：成功；宿主正常读入并逐行响应，loose stderr 无崩溃。
- **initialize 握手**：成功。返回 `protocolVersion: "2025-06-18"`、`serverInfo: {name:"mediatools", title:"MediaTools", version:"1.0.140-gpui-preview"}`、`capabilities.tools.listChanged=false`，instructions 声明 9 项工具及「素材整理必须先 dryRun=true…dryRun=false…AI 调用绝不删除原件」等约束；`notifications/initialized` 后正常服务。
- **tools/list 操作目录**：**共 9 项**，全部列出、inputSchema 均为 object + additionalProperties=false。
- **默认配置（沿用主人 Roaming\MediaTools）**：`tools/list` 正常返回 9 项；直接 `tools/call get_ingest_status` 返回 `isError=true, errorCode=AI_ACCESS_DISABLED, message="AI 客户端访问当前已关闭…"`——因设置中「AI 与 MCP 接入」默认关闭，属**访问开关生效**，非协议故障。为实测各操作，使用 `--config-dir …\Temp\opencode\audit\mcp_cfg` 隔离配置（复制真实 settings 仅将 `AiAccess.Enabled` 置 true，未改主人配置、未污染真实数据）重跑。

### 3.2 操作目录全量（9 项，抄自 tools/list）
| # | 工具名 | 标题/用途 | 必填参数 | 主要可选参数（类型/枚举） |
|---|---|---|---|---|
| 1 | `get_ingest_status` | 收卡状态与工具环境（只读） | — | includeToolsStatus:boolean |
| 2 | `convert_format` | 综合格式转换（音视频/图片/加密音乐，无损优先、同名自动加后缀） | inputs:array | outputDirectory:string, target:string |
| 3 | `sort_media` | 素材整理（默认 dryRun=true 仅规划；destructiveHint=true） | — | directory:string, dryRun:boolean, fixWrongRotation:boolean, groupMode:integer(0/1/2), mode:string |
| 4 | `undo_sort` | 撤销上一次整理（destructiveHint=true） | — | manifestPath:string |
| 5 | `parse_media` | 媒体链接解析（parse-video / flyparse） | url:string | download:boolean, downloadDirectory:string, qualityIndex:integer, source:string |
| 6 | `apply_watermark` | 批量水印（用界面透明 PNG 预设自动匹配横竖版） | inputs:array | opacity:number(0.05–1.0), outputDirectory:string, outputFormat:string, presetName:string |
| 7 | `create_photo_layout` | 照片拼版导出成品拼图 | inputs:array | columns:integer(0–2000), format:string, gap:integer(0–1000), maxSizeMb:number(0.1–100), mode:string, outputDirectory:string, outputWidth:integer(0–16000), rows:integer(0–2000), transparentBackground:boolean, useSavedWatermark:boolean |
| 8 | `split_lut` | 分离 LUT（只读 inspect 或导出 .cube；destructiveHint=true） | inputPath:string | action:enum[export,inspect], mode:enum[all,color,light,original,rebuild], colorStrength/lightStrength:integer(0–200), protect:integer(0–100), precision:enum[6,9,15], interpolation:enum[tetrahedral,trilinear], slogConservative:boolean, targetSize:integer(2–256), outputPath:string, overwrite:boolean |
| 9 | `convert_timeline` | 剪映草稿发现（list_drafts）/转换（convert） | — | action:enum[list_drafts,convert], inputPath:string, outputDirectory:string, outputTypes:enum[audio_df,audio_comp,video_df] |

### 3.3 逐操作实调结果（测试素材：自建 `…\audit\mcp_test\src` 的 4 张 jpg/png；输出只写 `…\audit\mcp_test\out_*`）
| 工具 | 实调参数（摘要） | 耗时 | 结果 | 返回/文件核对 |
|---|---|---|---|---|
| get_ingest_status | includeToolsStatus=true | 0.01s | **可用** ok=true | appVersion 1.0.140-gpui-preview；cardCount=1（G:\ 可移动盘，只读元数据：119.05 GiB/104.21 GiB 可用）；destination=F:\小梁素材\视频素材；toolsReady=true、missingTools=[] |
| convert_format | inputs=[landscape_A.jpg] target=png outputDirectory=out_convert | 0.11s | **可用** ok=true | succeededCount=1/failed=0；summary「无损 · PNG」；实测生成 out_convert\landscape_A.png 118,631 B |
| sort_media | directory=src dryRun=true | 0.02s | **可用（仅校验/规划阶段）** | totalFiles=4，counts 图片4/需处理0，copied=0/skipped=0，requiresConfirmation=true，message「已扫描 4 项（横 0 · 竖 0 · 方 0 · 图 4 · 需处理 0）」，nextStep 要求用户确认后才 dryRun=false；**按红线未执行真实移动**。观察项：dryRun 返回的 manifestPath/undoRecordPath 指向既有旧批次 `…\sorter-state\…\batches\20261228-192312-…\manifest.json`（疑似回退到历史撤销记录而非新规划路径），供后端关注 |
| undo_sort | manifestPath=…\mcp_test\does_not_exist.json | 0.00s | **正常校验报错** isError=true | errorCode=NO_SORT_RECORD，message「未找到可撤销的上一批整理记录。请先执行 sort_media（dryRun=false），或显式传入 sort_media 返回的 manifestPath。」（仅校验，不触发对真实记录的撤销） |
| parse_media | url=https://example.com/audit-test download=false | 0.08s | **正常失败返回（平台不支持）** isError=true | errorCode=PARSE_FAILED，原文「媒体解析失败：parse-video 暂不支持该平台链接，可尝试切换解析源为 flyparse。」（未验证抖音/视频号等真实平台解析，未深入以免外网下载） |
| apply_watermark | inputs=[landscape_A.jpg] outputDirectory=out_wm（沿用当前预设「24」） | 0.14s | **可用** ok=true | succeededCount=1/failed=0；message「已完成 1 张图片批量水印导出。」；实测生成 out_wm\landscape_A.jpg 106,906 B |
| create_photo_layout | inputs=[landscape_A.jpg, portrait_A.jpg, square_C.png]，outputWidth=600,gap=8,useSavedWatermark=false, outputDirectory=out_layout | 0.06s | **可用** ok=true | mode=horizontal、photoCount=3、outputCount=2；message「已导出 2 张拼版成品。」；实测 out_layout\拼版01.jpg 15,660 B、拼版02.jpg 35,287 B |
| split_lut（inspect） | inputPath=BuiltIn_Sony_SLog3_SGamut3Cine_To_LC709.cube, action=inspect | 0.04s | **可用** ok=true | title「Sony S-Log3 SGamut3.Cine to LC-709」、sourceSize=33，message「LUT 网格尺寸：33³（35937 个采样点）。」 |
| split_lut（export） | 同上 action=export, mode=color, colorStrength=100, lightStrength=100, precision=6, interpolation=tetrahedral, outputPath=out_lut\color.cube, overwrite=true | 0.11s | **可用** ok=true | message「已导出 1 个 LUT 文件。」outputs=[…\out_lut\color.cube]，outputSize=33；实测 color.cube 970,464 B。另传 mode=bogus 返回 isError=true、INVALID_ARGUMENT（提示可用 all/color/light/original/rebuild），参数校验正确 |
| convert_timeline（list_drafts） | action=list_drafts | 0.00s | **可用** ok=true | projectCount=1、timelineCount=1；发现「12月28日」工程及其 draft_content.json/resolve_output（只读枚举） |
| convert_timeline（convert） | action=convert, inputPath=…\mcp_test\no_such_draft | 0.00s | **正常校验报错** isError=true | FILE_NOT_FOUND：「指定的草稿路径不存在：…」。**未对真实草稿执行 convert**（红线：会写真实剪映目录；且基线与界面点验已证实默认根目录旧 DecryptWorker 导致解密握手失败，实际转换预计同受影响，属打包/服务层定位问题） |

### 3.4 分层结论
- **MCP 本体（协议宿主/握手/目录/执行器）**：**正常，可用率 100%**（启动 OK、initialize OK、tools/list 9/9、JSON-RPC 结果与 structuredContent 规范、错误码清晰：AI_ACCESS_DISABLED / NO_SORT_RECORD / PARSE_FAILED / INVALID_ARGUMENT / FILE_NOT_FOUND）。未发现需要「严重档拉满并标红置顶」的 MCP 本体或执行器故障。
- **MCP 操作可用性**：9 项全部可调用；其中 6 项完成真实执行/产出（get_ingest_status、convert_format、apply_watermark、create_photo_layout、split_lut、convert_timeline 的只读发现），sort_media 仅按红线测到 dryRun 规划，undo_sort / parse_media / convert_timeline convert 测到参数/前置校验报错（均为预期受控错误，非崩溃）。**后端/工具层可用率：9/9 可调用、6/9 完整真实产出 + 1/9 dryRun 规划验证通过**。
- **分层**：**MCP 通、后端多数操作可用；界面点验 29 条缺陷为前端（GPUI 绘制/交互/布局/动效）问题**（撤销弹窗/分段白块/历史封面/白屏/顶栏居中等）；时间线解析与老板键拉起失败定位在**打包残留旧 .NET10 子进程被优先选中（服务层定位逻辑+安装包清理）**，该问题与 MCP 的 convert_timeline 实际转换共用服务，不改变 MCP 本体正常的判定。
