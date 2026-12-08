# 阶段6合流与回归留档

记录时间：2026-12-08T17:26:00+08:00。工作分支：`feat/studio-ui-refactor`。本文件是阶段留档，最终网页逐张并排终验和 DELIVERY 文档由总管处理；本轮未发信、未群播报。

三路提交已依次整合：`ffa4888 → 1e22881 → e123ea3 → 1cc5fea → 50b5564 → 572ef2e`，分别保留阶段1/2视觉、阶段4、阶段5多选、阶段5模糊以及本轮实机发现的守护启动修复。三个临时 worktree 和 `tmp/studio-*` 分支已按任务删除，仅保留本工作区。未修改 master 或旧 WPF。

合流修整包括 Win2D 重复包引用去重、Sorter 分组方式上下布局及完整文本、紧凑分段器、分组标题的文件夹名/数量/右侧路径、主页工作流遮挡修复、浅色 LUT 模式按钮主题修复。首次显示前定位支持 `MEDIATOOLS_INITIAL_RECT=x,y,w,h`，也支持同义测试参数，严格限定完整位于非主屏工作区；普通未设置时维持原启动行为。启动图标的 WinUI 路径解析和几何双父对象崩溃已实机修复。

老板键首次真实启动失败，异常栈记录在 `.git/studio-phase6/controller-start-exception.log`：普通主进程通过 `Process.SessionId` 查询提权守护时误报已经退出。`572ef2e` 改用原生 `ProcessIdToSessionId`，仍核对启动时间、同一会话和 SID；通过同样 Cua 点击启动、打开真实多选弹窗、完成、停止并恢复的流程验证。守护异常现保存带时间戳诊断，避免只有笼统退出码。未选择、隐藏任何主人窗口。阶段2更新协调器的恢复全部隐藏窗口、确认恢复结果、停止守护并等待退出钩子已核对接通。

## 构建与回归

真实 Debug/x64 构建 **0警告、0错误**，17.01秒。命令为 `dotnet build winui/MediaTools.WinUI.sln --configuration Debug -p:Platform=x64 --verbosity minimal -m:1`，证据 `.git/studio-phase6/build-final.log`。

| 检验 | 最终结果 |
|---|---:|
| BossKeyAutoControllerSelfTest | 43/43 |
| Stage5BossKeyMultiTargetSelfTest | 40/40 |
| SorterPageSupportSelfTest | 60/60 |
| TimelinePageSupportSelfTest | 54/54 |
| Stage4TimelineLutSelfTest | 69/69 |
| StudioShellSelfTest | 28/28 |
| UpdateServiceSelfTest | 133/133 |
| Stage3IngestSelfTest | 51/51 |
| Win2DProjectionSelfTest | 6/6 |
| C# 合计 | **584/584** |
| 主题键、资源引用、Shell 静态检查 | PASS；悬空引用0、固定强调色0 |
| Sorter undo 全部场景、C2 | PASS |
| 19张截图尺寸/虚拟屏/PNG/SHA256审计 | 19/19 PASS |

全量原命令由 `tools/verify_studio_phase6.py` 复用既有脚本执行，未改旧自测。收卡旧测试工作目录及 C2/undo 产物均隔离到 `.git/studio-phase6/`；历史 JSON 无工作区改动。最终汇总 `.git/studio-phase6/regressions-20261208-172313/results.json`，总日志 `.git/studio-phase6/regressions-final.log`。

已找到并沿用阶段4既有 Python 环境，副本 `.git/studio-phase6/python/`，numpy 2.5.5、Pillow 13；没有安装全局包。阶段4真实 FFmpeg、identity 1e-6 和 LUT 检验69项全部执行通过，未伪造额外金标精度结论。

## 全部19张实机图

根目录：`D:\muse\MediaTools-studio-ui\.git\studio-phase6\ui-final\`。清单及逐张物理/逻辑矩形、客户区 DIP、DPI、时间、操控方式和 SHA256：同目录 `manifest.json`。

| 页面或场景 | 深色 | 浅色 |
|---|---|---|
| 概览 | dark-1180-home.png | light-1180-home.png |
| 收卡台 | dark-1180-ingest.png | light-1180-ingest.png |
| 素材整理 | dark-1180-sorter.png | light-1180-sorter.png |
| 时间线转换 | dark-1180-resolve.png | light-1180-resolve.png |
| 分离 LUT | dark-1180-lut.png | light-1180-lut.png |
| 老板键 | dark-1180-boss.png | light-1180-boss.png |
| 设置 | dark-1180-settings.png | light-1180-settings.png |
| 命令面板 | dark-1180-ctrlk.png | — |
| 真实多选弹窗 | dark-1180-boss-picker.png | — |
| 窄屏 | dark-760-home.png、dark-640-home.png、dark-640-settings.png | — |

以上全部原生高清截图已亲看（18张总览分图及修正后 LUT 两张、老板键弹窗原图），确认主布局、深浅色、窄屏重排、工作流四入口和请求的 Sorter 空态细修；LUT 浅色错误黑底已复拍消除。Sorter 分组结果标题已改且回归通过，本轮19图的 Sorter 为无结果状态，分组数据态像素终验仍需补充真实数据后核对，不能据此宣称网页100%像素一致。

## VDD与Cua证据

按友好名称实时枚举到 **VDD by MTT**，当前适配器 `Virtual Display Driver`，实际设备 ID 为 **Root\MttVDD**、监视器 `MONITOR\MTT1337\…\0005`、本轮 `\\.\DISPLAY17`，工作区 `[-2560,0,0,1528]`，DPI144/150%。本机真实枚举值与任务历史设备编号 `ROOT\DISPLAY\0002` 不同，未硬写旧编号，也未仅靠易漂移的 DISPLAY 序号定位。

协调员明确批准最小化启动例外：`Start-Process -WindowStyle Minimized`，第一次显示前以 `MEDIATOOLS_INITIAL_RECT` 定位到 `[-2500,60,1770,1200]`，随后 `SetWindowPlacement` 无激活恢复。Cua launch 曾因 background_unavailable 不可用，未借此改用前台方式。其余切页、主题、快捷键、弹窗、resize、截图、关闭点击全部使用 Cua Driver 后台路由，无 Windows-MCP、无前台输入调用。19图客户区精确为1180×800、760×800、640×800 DIP；PNG含可见边框，Win32窗口外矩形与客户区分别记录，没有混用尺寸。

`.git/studio-phase6/ui-raw/` 保存每步原始 Cua 状态及前台/鼠标快照；工具逐次断言测试窗口未成为前台。主人并发操作会改变桌面快照，因此未将所有外部鼠标变化归因驱动，也未声称每步物理鼠标读数完全不变。首次启动前后读数一致的记录保存在既有启动证据中。`.git/studio-phase6/launch-placement.json` 为最后一次启动定位记录，`ui-boss-picker.log` 和 `960-picker-stop-restore.json` 记录真实弹窗及停止恢复。

最后测试实例 PID712/窗口7801766 已经 Cua 点击关闭。退出记录 `.git/studio-phase6/close-result.json`，17:25:22+08:00 只读复核 `MediaTools.WinUI` 与 `MediaTools.BossKeyAgent` 残留均为0，见 `.git/studio-phase6/processes-final.json`。未按名称批量终止进程。

复用截图工具：`python -X utf8 -B tools/verify_studio_phase6_ui.py --case audit`；审计日志 `.git/studio-phase6/ui-audit.log`。所有截图、夹具、诊断副本和派生总览均位于 `.git/` 内，未污染受版本控制的工作区。
