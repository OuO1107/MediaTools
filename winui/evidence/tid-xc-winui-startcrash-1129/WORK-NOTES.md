# 启动闪退定位 · 现场接续

- FLEET-TASK-ID：`tid-xc-winui-startcrash-1129`
- 登记时间：2026-11-29 16:23 +08:00（Asia/Shanghai）。
- 工作树：`feat/winui-1127`，起点 `748fa5356a5a5a90eb16aa01e58ca4de7d4de76e`。
- 状态：首轮插桩已完成本地类型/日志器自检，待真机回传；整单卡在②复现坐实，尚无根因修复。只允许改本工作树及指定交付文件，外部状态板/成员记忆/WORKLOG 不擅改。2026-11-29 16:38 +08:00 核板行 1131 仍「已接活」，请王姐侧改「卡住：待真机启动日志」或按首轮交件登记待验收。

## 证据边界

1. 任务书回报：家里 Win11 整包构建 RC=0，但 exe 数秒内退出，`0xC000027B`，主窗口未出现；新设置仍复现。尚无本会话亲测真机证据。
2. VM 副本 `/home/hatch/workspace/fish/build-final-1129.log` 实际第 40–48 行是 `RetryOnStartup` / `AdoptExitPolicy` 两项 CS1061；第 51 行旧退出记录。它是 748fa53 之前的失败日志，不能证明当前构建成功。校验见 `baseline-sha256.txt`。需另回传本次成功日志。
3. 本机为 Linux，无 WinUI 运行环境；不执行整包 build，不把 csc/静态检查当真机修复证据。按任务书明确许可，首轮先交插桩与静态可达性清单，复现/坐实暂由 Windows 回传闭环。
4. 既有 `.gitignore` 改动及大量未跟踪产物保持原样；基线 `git-start.z` / `existing-worktree.patch`。不拿 `.deja` 作门禁。
5. CodeGraph 已有图，查询见 `codegraph-startup.txt`。图有待同步条目，以当前源码为准；不初始化新图。

## 首轮计划

- 只在 App/MainWindow（确有需要时页面构造）加带唯一任务前缀的原始文件标记与异常捕获；不依赖 AppLog，不把异常标为已处理。
- 静态核对 2892249 / 4d9c98b 可达启动差异，区分已证明事实、候选原因、回传判据。
- 用现有真实引用 csc 单文件/局部类型检查，必要的日志器隔离冒烟。验证层级明确标注。
- 本地提交指定文件，不推送、不合并。第一轮不宣称根因或真机已修复。

## 2026-11-29 16:38 +08:00 · 第一轮自检结果

- 生产变更限 App.xaml.cs、MainWindow.xaml.cs、IngestPage.xaml.cs 构造；原始备份三件与 SHA-256 在 `winui/backups/tid-xc-winui-startcrash-1129/`。工作记录初稿也已备份。
- 日志首选 LocalApplicationData、失败退 TEMP；按 PID 独立文件。App 类/字段、App XAML、设置、强调色、主窗、标题栏、老板键宿主、首次导航/默认页构造、托盘、激活、AppLog 分步记录。保留 WinUI/Frame/AppDomain/TaskScheduler 原异常，不设 Handled/Observed。
- `python3 -I winui/evidence/tid-xc-winui-startcrash-1129/verify_startup_probe.py` 首跑 RC=0：四个真实分程序集 csc + 抽取生产日志类 csc 全过；正常两轮、主路径阻断退 TEMP、双路径阻断、故意未处理异常五种夹具过。故意致命夹具 RC=-6 是预期；已禁 core，只证明 .NET 原异常捕获，不是原 Windows 闪退。
- 首跑证据 `verify-first.log` / `verify-20261129-163135-684616/report.json`；随后补齐 MainWindow 标题/Resize 成对标记，交件前仍须最终重跑。
- 默认 `git diff --check` 将 MainWindow 既有 CRLF 当作尾空白；已核备份 210/210 行为 CRLF，未改行尾风格。使用 `git -c core.whitespace=cr-at-eol diff --check` 校验通过（命令级校验规则，不修改 git 配置文件）。
- `STATIC-AUDIT.md` 留有五项候选、启动可达链、降级依据及证伪标记。无静态坐实的必错点，因此不盲改业务。
- 真机统一入口 `Collect-StartupCrash.ps1`：不构建/改设置/杀进程，十秒观察并收该 PID 双目录日志；退出码或无主窗判失败，出现句柄只记“导航待验”。VM 无 PowerShell，脚本未运行；真机首次运行可能仍需纠正采证脚本，不可冒充已验。
- 根因与原症状红/绿回路未建立；不清掉尚待采证的 `[DEBUG-tid-xc-winui-startcrash-1129]` 临时探针，等最终修复轮再清理。
- 无跨项目长期新事实；本单证据属项目记录，不写入长期记忆。成员记忆/WORKLOG/状态板受本单路径围栏限制未动；交付列明供王姐补板。

## 2026-11-29 16:51 +08:00 · 封存前复核

- 日志文件名和内容统一北京时间 +08:00；最终一次自检 `verify-sealed.log` / `verify-20261129-164919-034644/report.json`，总 RC=0，四个分程序集 csc / 日志类 csc / 五种夹具全过。前两轮记录保留，不混作最终源码证据。
- 采证脚本使用 Process.Start 的原进程句柄保存短命进程退出信息；UTF-8 BOM 兼容 Windows PowerShell 中文；仍明确标注 Windows 执行未验。只保存十秒快照，导航后的日志需王姐另取原文件。
- 简化审阅完成：采纳验证脚本重复 SDK 引用只哈希一次、末尾再核对引用一致性；未采纳为精简而减少同步落盘和双目录回退。
- 独立代码审阅两次遇 API 524 中断，未得到完整最终报告。仅有初步源码/报告哈希一致与未设置 Handled 的反馈，不冒称独审通过；执行者已逐项复核生产 diff、原初始化顺序和异常重抛语义。Windows 原生事件/PowerShell 执行仍属未验。
- 新增可复用 `audit_startup_scope.py`，核对三件范围、Ingest 构造外不变、禁改目标、改前备份、既有 .gitignore 改动保留与最终 csc 输入/引用。命令级 CRLF 检查不修改仓库配置。
- 最终交付 `/home/hatch/workspace/fish/DELIVERY-xc-winui-startcrash-1129.md`；其首稿和首次范围报告也已备份并单列 SHA-256。提交时只选择本单三件源码、诊断/证据/备份，不夹带既有未跟踪成果。
- 范围核对器在暂存后首次复跑误把本单 WORK-NOTES 的新记录算作既有工作区变动（核对器只看 unstaged diff）。已改为相对固定 BASELINE 比较，并精确排除本单诊断/备份目录；不排除其他用户变动。该次断言失败时未执行后续 commit，修正后重跑。
- 已精确暂存本单 35 件，未暂存 .gitignore、旧成果或编译二进制。全暂存空白检查仅报 CodeGraph 原始输出中的行号后 tab、git show 原始提交正文空白；保留原始证据不清洗。源码/脚本/交件说明的检查单列排除这两件原始捕获，不更改配置或掩盖源码尾空白。
