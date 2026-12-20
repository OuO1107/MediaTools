# 独立验证入口

验证使用本 worktree 的 Release x64 文件，版本应为 1.0.65。所有证据输出到本目录，不启动固定安装目录。故障注入和拼版四模式由 Session 1 的独立桌面脚本启动，不经过 Session 0 的 WinUI 启动路径。

构建使用项目现有命令。

    dotnet build winui/MediaTools.WinUI.sln -c Release -p:Platform=x64 -m:1 --nologo -v minimal

完整自测使用本单入口。每次给一个新的 RunId，脚本按顺序运行 tools/check_studio.ps1 tests 和所有已跟踪自测项目，额外运行新拼版模块自测。硬编码写出到用户配置目录的 runner 和无仓内正式命令的独立 .cs 自测会在摘要中列出，不会伪装成通过。

    ./evidence/module-split/run-self-tests.ps1 -RunId 20261220-<新编号>

新增模块单测可单独复跑。

    dotnet run --project winui/tests/PhotoLayoutModuleSelfTest.csproj -c Release

本轮全量 runner 的前三次证据不能作通过结果：前两次中断于 harness 的目录初始化，第三次记录到相对项目路径及脚本退出码捕获错误。第三次唯一以绝对路径执行的 StudioOverhaulSelfTest 在 27 条 PASS 后遇到 263 字符状态文件路径，抛出 IOException。脚本已改用绝对项目路径、显式子进程退出码和短隔离夹具目录，StudioOverhaul 路径模拟从 263 缩短到 217 字符，并通过 PowerShell AST 与隔离路径模拟。修改后的全量 runner 尚未在本轮运行。不得用 .runs/module-split-final-20261220-1/-2/-3 的摘要宣称项目自测通过。当前可确认的模块自测为上面的独立 PhotoLayoutModuleSelfTest 30 PASS。本地基线 runner 失败见 baseline-888489d.md 与原始日志。

异常注入由拼版页的真实网格按钮事件抛出一次 PHOTO_LAYOUT_FAULT_PROBE。页面边界须记录日志、显示反馈，再导航到首页继续运行。外层脚本在应用退出后检查 marker，以避免和应用仍打开的日志句柄竞争。每次必须使用新的空输出目录。

    python evidence/module-split/verify-desktop.py --exe winui/src/MediaTools.WinUI/bin/x64/Release/net10.0-windows10.0.26100.0/win-x64/MediaTools.WinUI.exe --out evidence/module-split/fault-<新编号>

输出目录中应有 fault-result.txt、fault-prompt.png、after-navigation.png、fault-probe.log、Session 1 的 launcher.json 和隔离 Logs。外层 runner 验证截图有效且不同，并在进程退出后核对应用日志包含异常 marker。

四模式回放沿用仓内桌面脚本，核对八张导出图的尺寸与逐格取样。验证进程明确启用 Explorer 抑制，检查日志中的安全抑制 marker，不把资源管理器转到用户桌面。每次使用新的空输出目录。

    python evidence/module-split/verify-desktop.py --replay-four-modes --exe winui/src/MediaTools.WinUI/bin/x64/Release/net10.0-windows10.0.26100.0/win-x64/MediaTools.WinUI.exe --out evidence/module-split/replay-<新编号> --timeout 360

四模式入口应保留 verify.log 的 PASS_PHOTOLAYOUT_UI、八张 JPG、应用日志和 launcher.json。入口不表示主人真机的物理拖放或 Ctrl 滚轮缩放已验证。

基线失败清单见 baseline-888489d.md。独立窗口按同一命令报告退出码、PASS/FAIL 原始数量和日志，不改基线断言来凑绿。
