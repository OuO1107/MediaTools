# 时间线转换 · 段 4

任务：`tid-xc-winui-s4-1127`。设计记录：2026-11-27 13:39 +08:00。

## 先写用法

面向把剪映草稿交给达芬奇继续剪辑的用户。导航保持「收卡台 / 素材整理 / 时间线转换 / 老板键 / 设置」，转换是第三项，不另加导航。

1. 打开「时间线转换」，选择草稿目录，或输入目录后点「发现草稿」。也可以拖入一个目录或名为 `draft_content.json` 的文件。只发现，不自动转换。
2. 在单层列表选一条 `DisplayTitle`。子时间线沿用模型的缩进前缀，**不是 TreeView**。下方显示所选草稿完整路径。
3. 首次进入固定选择「音频丢帧（59.94 DF）」，可改为「音频补偿（NDF）」。编辑输出目录；留空使用该草稿的 `resolve_output`。默认勾选完成后打开目录。
4. 点「转换所选时间线」。后台调用旧服务；进度区显示当前草稿和服务阶段，不冒充逐文件完成数。缺 Python 不禁用转换按钮，点击后由服务明确拒绝。
5. 点「取消转换」只发出合作式取消请求，等服务返回。既有服务收到请求会尝试结束进程树；新页不能保证它已完全退出。已写出的部分文件不会回滚或清理，取消后不得直接导入。
6. 结束后看明确的完成、含提示、失败或取消状态及日志。只有服务成功且未请求取消才按勾选自动打开目录。手动「打开输出目录」始终使用本次任务的路径，不会跟随后来编辑的路径；找不到目录或 Explorer 打不开会显示错误。
7. 切到其他页再回来，保留本次选项、进度与结果；本段不扩展全局设置格式、不读旧设置，重启应用不承诺保存本页路径。

## 设计草图

复用既有源码，不复制分叉、不修改旧源码：

```csharp
DraftDiscoveryService.Scan(string root) -> List<ProjectEntry>
ResolveConversionService.Convert(DraftEntry draft, ResolveOptions options,
    ToolStatus python, Action<ConvertProgress> progress,
    Action<string> log, Func<bool> isCancelled) -> ConvertResult
```

新宿主只适配任务快照、线程与反馈：

```csharp
TimelinePageSupport.Flatten(IEnumerable<ProjectEntry> projects) -> List<DraftEntry>
TimelinePageSupport.CreateOptions(string root, int mode, string output, bool openAfter) -> ResolveOptions
TimelinePageSupport.DescribeResult(ConvertResult result, bool cancelled, string output) -> string
TimelineFeedback.ReportProgress(ConvertProgress progress) -> void
TimelineFeedback.TakeProgress() -> ConvertProgress?
TimelineFeedback.Log(string line) -> void
TimelineFeedback.DescribeLog() -> string
```

对比：逐回调 `DispatcherQueue` 投递容易让大量日志堵塞 UI；本段选择整理页已用的限频取样方式。后台只写线程安全反馈，页面的 120ms 原生 `DispatcherTimer` 取最新进度和有界日志。切页停止计时器但不重启或取消后台任务，回来恢复取样。异步入口在首次 `await` 前上锁，`finally` 解锁。一次只转换一条，不增加批处理引擎。

服务与模型以显式 `Compile Include/Link` 加入 `MediaTools.Services.csproj`；同目录 Python 依赖 `jianying_resolve_pipeline.py` 和 `jianying_to_resolve.py` 显式分发。服务程序集不引用 `Microsoft.UI.Xaml`。Python 定位、草稿发现和转换都在 `Task.Run` 内，页面不搬文件、不解析转换报告、不自行解密。

## 界面方向（Operate，沿用段 2–3）

用原生 `ListView`、`TextBox`、`ComboBox`、`CheckBox`、`Button`、`ProgressBar`、`InfoBar`、`Expander`。官方主题资源负责深浅色、焦点、错误与选择态。不新增控件库或自绘动画；活泼感来自原生选择与进度过渡，失败／取消不撒花。纵向组织为草稿发现、所选项与输出、主操作与当前进度、结果和按需展开日志，避免横向并排挤压长路径。

参考已安装版本的 WinUI Gallery 官方样例：
- https://github.com/microsoft/WinUI-Gallery/tree/main/WinUIGallery/Samples/ListView
- https://github.com/microsoft/WinUI-Gallery/tree/main/WinUIGallery/Samples/ProgressBar
- https://github.com/microsoft/WinUI-Gallery/tree/main/WinUIGallery/Samples/InfoBar

## 真实外部边界

- 发现深度由旧 `DraftDiscoveryService` 的 `MaxDepth = 4` 决定；旧服务会忽略部分无法访问的子目录，发现数量不代表完整可读性证明。
- Resolve 仍是旧 Python 管线；加密草稿的解密查本机剪映安装并调用 `videoeditor.dll`。安装缺失或 ABI／版本不匹配必须报错；本段不下载、不安装依赖。明文草稿不需要走解密分支，不能声称每次转换都调用 DLL。
- 缺 ffprobe 可能造成素材时间码留空；变速、转场、蒙版、滤镜、贴纸、文字样式、模板仍需在达芬奇核对与还原。
- 服务只给退出结果，不给完整的逐文件产物计数；失败／取消只说“可能部分输出，未核验”，不能编造完成数或保证回滚。服务成功也不等于达芬奇真实导入通过。
- 服务日志仍沿用旧 `AppLog` 的目录语义；本段不改旧服务和设置存储。VM 夹具必须隔离配置目录，不写真实用户日志。

## 前段门禁的迁移方式

当前工作树直接运行，不做“旧页替换视图”。段零白名单由 13 条增为 16 条源码链接，脚本由 2 份增为 4 份；所有链接仍按 Git 基线逐字节检查、禁止 UI 反向依赖。转换占位件改交有破坏性负控的段 4 业务合同，老板键仍必须是空页。服务项目只扣除 `timeline_contract.py` 记录的一个固定增补块，剩余字节继续核对原始基线。段 2／3 边界仅增加段 4 固定八个改件，本段再按开工快照独立逐件核对，其余旧文件不豁免。

真实中文草稿夹具暴露了旧范围门禁按行解析 Git 转义路径的问题；改用 `-z` 的 NUL 分隔，另加中文／换行路径内外边界负控，不改 Git 配置。`.deja/live_rules.jsonl` 仍仅按已授权的唯一例外忽略，不忽略 `.deja/` 整个目录。

## 王姐办公电脑复核步骤（本段未执行）

1. 用现有 Windows 构建命令构建 `winui/MediaTools.WinUI.sln`，检查两份转换 Python 脚本是否都随输出和发布落到同一个 `scripts` 目录。不要用本段 csc 片段成功替代 XAML 编译。
2. 只用一次性合成草稿／真实草稿的可丢弃副本，不碰真实素材原件。确认导航仍为五项、转换是第三项；首次 DF，切 NDF 参数确实对应备用补偿 XML。
3. 选择目录、输入路径、拖目录与单个 `draft_content.json`；确认只是发现。重复扫描、空目录、深度 4／5、子时间线长标题、非法／多项拖入都核对。列表是平的，完整标题和路径在所选区可复制。
4. 输出填中文、空格与长路径；留空取所选草稿默认目录。实际转换检查输出确实进入所填路径，忙时参数锁定。切设置页改主题、再回来，当前项／进度／取消与结果仍保留，不能新起第二个任务。
5. 在缺 Python 的隔离会话确认选中草稿后按钮仍可点、错误由旧服务返回。加密草稿分别验剪映安装缺失与 DLL 版本不匹配，必须显示具体错误；明文草稿不走解密分支，不能据此“验证 DLL”。不自动下载安装。
6. 真转换核对 XML、服务报告和达芬奇导入；已知效果与缺 ffprobe 的时间码限制需人工确认。失败／部分输出不能显示全部成功。转换中的合作取消和临近完成的取消分别验，保留残留供人工核对，并确认是否仍有子进程；本段不声称它必定已退。
7. 成功自动打开目录、取消／失败不自动打开。改编辑框后手动打开仍指向本次结果路径。目录被移走、无权限、Explorer 启动失败要显示错误，不能改写转换结果为成功。
8. 深／浅／系统主题、最窄可用窗口、高 DPI 与长文本做截图，检查对齐、首屏命令、滚动、遮挡、焦点、键盘列表选择和取消按钮可达性。本段没有 UI 实拍，不能给视觉通过结论。

## 本段交接事实／记忆写回

授权不含全局 WORKLOG、状态板与成员记忆，均不写；在本文件留下后续工作所需接口口径。`ResolveConversionService` 的取消返回不承诺管道排空或进程树完全退出；本页只承诺发出请求并真实展示服务返回。输出编辑与结果目录必须是两个状态，避免编辑框变化把用户带去非本次结果目录。XML 语法／SDK 元数据类型检查不能证明 Windows XAML 编译或真实界面。

## 验证边界

VM 只跑静态合同、负控、纯宿主反馈／结果单测、草稿发现隔离夹具、缺 Python 拒绝，以及真实 SDK 引用的 C# 片段类型检查。**不构建 WinUI、不启动转换 Python、不调用剪映 DLL、不伪造界面截图。** Windows 完整构建、真实拖放、Explorer、真转换、取消与深浅色截图交王姐办公电脑复核。
