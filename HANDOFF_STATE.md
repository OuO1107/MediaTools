# 交接状态

最后更新：2026-12-13 10:18（中国标准时间 UTC+08）

## 当前结论

**当前不能宣布完工或实机验收通过。** 实机 UIA Runner 曾被误覆盖；已无原文件可恢复，现有重建版经过语法解析，但独立静态审计发现其仍有多个阻断，未运行任何产品/UIA。

- 仓库：`D:\muse\MediaTools-debug`
- 分支：`feat/studio-merge-b-1212`
- 本地已提交 5 次：`77edcb5`、`9f6125c`、`3053e83`、`3ca75ae`、`65dc5d1`。未推送、未合并。
- 最近已通过的构建/自检证据：`evidence\20261213-100821`，Release x64 构建为 0 警告/0 错误，项目原有 `tools\check_studio.ps1 -Step all` 全项通过。但后续源码改动仍未再次构建，所以不是最终验证。
- 既有 Release 包：`evidence\ui-package-clean-20261213-0800`，764 文件/547.9 MiB，EXE SHA256 在其 `SHA256SUMS.txt` 中。该包是旧源码，尚未运行，不能用于当前门禁验收。
- 本机无 `MediaTools.WinUI` 或 `BossKeyAgent` 进程。真实卡样本副本哈希与字节数复核一致；没有执行真实卡收卡或改动 G:。

## 严重 Runner 事故

`tools\verify_studio_ui.ps1` 唯一原始未跟踪副本被子代理误写为 `# Placeholder`。本机临时文件、编辑器缓存、可访问历史副本均未找到，卷影副本不可读取。当前文件为重新编写的候选版（约 35 KB）；PowerShell 7 AST 可解析，但独立只读审计结论为**暂不能启动**。主要问题：

1. 页面控件 AutomationId/ControlType 与当前 XAML 不符；`LutPage` 根映射已修，Home 的 `Greeting/ClockText` 无显式 AutomationId 且以空 Name 匹配不可靠，`ToggleSwitch`/Expander UIA 类型不确定或错误，BossKey 静态 Flyout 控件在查找前未正确展开。
2. Runner 只做宽屏浅色基本控件存在性/截图，不是用户要求的逐页全部控件、宽/窄×浅/深矩阵，也没有完整空操作、连点和执行中切页边界检查。当前剩余内容明确标 `NOT_RUN`，不代表完整验收。
3. Runner 的结束计数曾因 PowerShell 变量作用域问题会报告为 0；已补 Script 变量但须再次独立审计。
4. 结果表中的截图保存 PASS 只能证明文件保存，不是布局验收；代码已改为另列 `layout-correctness=NOT_RUN`，仍需审计输出。
5. 发布包/夹具/TestRoot 虽做字符串边界和部分重解析检查，但硬链接以及早期目录创建失败清理/进程关闭验证仍需审计确认。
6. Run 前置准备部分仍在主 try 之外；异常时证据/状态输出的完整性需审计。

**严禁运行当前 Runner。** 不得从旧的会话记忆拼写/伪造完整Runner来跳过独立审计。

## 静态清单

`UI_INVENTORY.md` 已完成一次静态整理、未提交、仍待复核；仅代表源码，不代表行为/运行验收。当前小计：概览 9、收卡台 19、素材整理 24、时间线转换 20、LUT 35、老板键 29、设置 45。清单复核发现并补计了 4 个可关闭 InfoBar；收卡 `IngestLiveRows` 明确 `SelectionMode=None`，不计可交互端点。页面/动态项和Selector子项仍需独立复核。

## 当前未提交源码改动范围

包括 AppPaths 新边界检查、启动/Agent诊断目录隔离、Settings只读模拟状态、Timeline/Sorter/Ingest/LUT/BossKey 的隔离门禁、草稿目录禁跟随重解析点、UIA列表和日志相关修正。最近独立审计仍确认至少以下尚未解除的边界：

- **Timeline 转换仍存在服务级根外素材风险，当前页面代码已改为隔离模式完全禁止 Convert，并在音频波形加载中跳过；不允许测试点击转换。** 草稿内媒体路径可引用 G:，Resolve 服务/ffprobe 会读素材；加密草稿解密会扫描真实剪映组件目录。因此转换保持 `NOT_RUN`。
- `IsPathWithinTestRoot` 使用规范化字符串边界加重解析点检查，未验证硬链接/物理别名。
- Settings `ShowSavedSettings` 的隔离内存快照对某些只读文本/显示仍需静态复核；不得让任何实际保存调用越过 `SettingsService.SaveSettings` 门禁。
- LUT 预览目录路径链需再次核验 `Temp` 下重解析组件；导入和预览仅限 TestRoot 合成 fixture。
- BossKeyAgent 日志已有 diagnostics 环境目录支持，但单独启动且未继承变量时仍有生产目录fallback；测试不得启动 Agent。
- App `OnShellLoaded` 仍调用 Updates coordinator，但 coordinator 隔离模式必须确认不触网络/读 Token。

以上未提交源码近期最近一次全量验证 `evidence\20261213-100821` 通过；其后仍有源码变更，需要再跑 Build/Selftest。**运行 `check_studio.ps1 -Step all` 前先核对其不触 G:：独立代理曾指出 TimelineReworkSelfTest 会遍历本机剪映注册/草稿库并尝试 AppData 日志写入；如用户红线要求本轮一律不碰 G: 或正式草稿，该自检目前不可盲跑，先需在隔离模式/测试替身中修复这些测试副作用并由独立审计确认。**

## 下一步（按序）

1. 当前无Runner恢复副本；重建工作先依成熟现有项目检查和原验收任务要求完成设计、安全检查，再重建 Runner。任何 G: 硬编码路径、源文件 hash/长度/存在性查询代码都不得放入可运行路径。
2. 完成安全 Runner 独立静态审计：限定唯一 Package 根、精确 AutomationId+ControlType（无ID须唯一 Name/父项 locator）、组件扫描/打开外部路径禁用、页面四向矩阵逐项或真实地标NOT_RUN、异常 cleanup/env restore可靠且不得遗漏结果证据。
3. 独立静态门禁审计当前产品改动并修复剩余高风险；验证真实卡副本仅作普通文件复制，最终整理源必须明确到TestRoot copy；转换写入只有完整白名单与可控输出成立时方可测，否则 NOT_RUN。
4. 独立核实项目原有自检的注册表/AppData/剪映访问副作用后，才能决定运行全量原有命令。再运行 Release x64 全量 build/selftest；不得删减/放宽测试。通过后本地阶段提交。
5. 以最终源码重新走 `package_studio_clean.ps1` 生成包；包启动只从新 Runner+新包运行。独立验收代理逐页 UIA 核查并截图（hover/pressed/focus/深浅/宽窄）；另派独立打包前审计人挑刺。
6. 所有副本清理并复核只读来源后更新本文件和 `MORNING_REPORT.md`，仅本地提交，不推送、不合并。

## 最终守则

G:、真实素材、正式配置始终只读。错误状态如实报告；没验过只能说“已改，未验”。独立验收完成前不写“通过/完成”。