# 阶段5老板键收尾核查

日期：2026-12-08 15:03 +08:00（北京时间）。分支：`tmp/studio-stage5`。

结论：构建与两组逻辑夹具通过；阶段5不能报视觉终验完成。按本次任务要求，未打开桌面窗口、未弹出 UAC、未运行真实老板键代理、未发信或群播报。

## 本轮结果与证据

- 保留并核对上一轮的8个老板键文件改动，没有修改其他页面。
- `dotnet build winui/MediaTools.WinUI.sln --configuration Debug -p:Platform=x64 --verbosity minimal -m:1`：退出码0，0警告、0错误，见 [build-20261208.txt](build-20261208.txt)。
- `BossKeyAutoControllerSelfTest`：43项断言通过，见 [controller-20261208.txt](controller-20261208.txt)。
- `Stage5BossKeyMultiTargetSelfTest`：40项断言通过，见 [multi-target-20261208.txt](multi-target-20261208.txt)。
- 10项源码检查通过，命令、时间戳及生产源码 SHA256 见 [result.json](result.json)。这些源码检查不等同于视觉验收。
- 本轮发现两个测试工程共用 `obj` 和启动器输出，首次指定控制器测试却运行了40项多目标测试；验收脚本因43项计数不符正确拒绝通过。本轮在测试运行器目录新增 `Directory.Build.props`，仅隔离两个测试工程的缓存与输出，保留生产构建配置；重跑后分别正确输出43项和40项。
- 旧的两个 `controller-20261208-*` 证据目录、`tid-xc-winui-s5-1127` 与测试工程的 `fixture`、`controller-fixture` 已检查不含受跟踪文件，移入本工作区忽略目录 `winui/artifacts/stage5-closeout-20261208/previous-fixtures/`；保留原本受跟踪的历史证据。

## 已核对的实现范围

`BossKeyPreferences` 保存版本4的 `TargetWindows` 集合，接受旧 `Binding` 单目标和旧 `Bindings` 集合，并保存场景、选中场景和保护偏好。多目标夹具覆盖迁移、预设增删改切、重载、深拷贝、按进程名找回窗口、路径严格匹配及多实例歧义拒绝。

`BossKeyAgentLoop`、控制器和协议传递多窗口及场景集合；`BossKeyTargets` 批量隐藏、同进程静音去重、恢复原可见性并保留失败恢复快照。夹具使用内存窗口边界，并不代表真实 Win32 隐藏/音频/托盘验收。

热键实现先注册候选键，再释放旧键，释放失败撤回候选注册。多目标夹具覆盖候选热键被占用时原键继续有效。更新前恢复入口仍在 `StudioUpdateCoordinator.RestoreHiddenWindowsAsync`，未确认恢复或 `HiddenCount != 0` 会阻止安装，本轮只核对源码。

老板键页面有 `05 · BOSS KEY` 标题、1.2:1双列、14度键帽投影、80毫秒/6DIP按压、186DIP微缩桌面、400毫秒淡出/缩放/位移、多选弹窗、搜索/清空/勾选计数与场景操作。页面XAML及代码未检出硬编码颜色，使用现有主题资源。

## 明确剩余问题

1. HTML 原型 `.mw.gone` 有 `filter:blur(6px)`；当前 `BossKeyPage.AddDeskWindow` 仅执行透明度、缩放与位移动画，没有对应模糊实现。因此不能确认已满足“隐藏模糊”。
2. 原型把守护按钮放在页头，现有页面仍保留右栏连接/操作、全局热键与权限兼容性卡片；不能报100%布局一致。
3. 本轮禁止启动桌面窗口，未截图，不能确认真实布局、裁切、深浅主题、勾选弹窗和动效与原型100%对齐；也未真实验证窗口隐藏、媒体声音、UAC或计划任务。

## 接手续验

本轮保留上述缺口并如实报告，未用近似动画冒充模糊，也未突破禁止打开界面的限制。需要后续补齐模糊和原型布局差异，并在允许界面验收的任务中做真实截图与行为验收；当前提交不得作为完整视觉验收结论。

复现本轮后台检查：用 PowerShell 7 在工作区根目录执行 `./winui/tests/run_stage5_bosskey_checks.ps1 -EvidenceDirectory 'winui/artifacts/stage5-closeout-20261208-rerun'`。全部夹具数据留在项目内，脚本不启动桌面窗口或提权进程。

未要求发信；本任务明确禁止发信和群播报。
