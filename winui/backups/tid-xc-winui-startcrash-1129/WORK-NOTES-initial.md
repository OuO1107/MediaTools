# 启动闪退定位 · 现场接续

- FLEET-TASK-ID：`tid-xc-winui-startcrash-1129`
- 登记时间：2026-11-29 16:23 +08:00（Asia/Shanghai）。
- 工作树：`feat/winui-1127`，起点 `748fa5356a5a5a90eb16aa01e58ca4de7d4de76e`。
- 状态：在办；本单仅允许改本工作树及指定交付文件，外部状态板/成员记忆/WORKLOG 不擅改。板行 1131 目前「已接活」，请王姐侧推进。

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
