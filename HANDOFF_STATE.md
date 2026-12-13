# 交接状态

最后更新：2026-12-13 08:14（中国标准时间 UTC+08）

## 当前成果

- 仓库：`D:\muse\MediaTools-debug`
- 分支：`feat/studio-merge-b-1212`
- 阶段一产品源码提交：`77edcb5`；错误留档修订：`9f6125c`（均为本地提交，未推送）
- 最新 Release x64 构建和项目原有全量自检通过，0 警告、0 错误。证据目录：`evidence\20261213-080752`；执行入口：`tools\check_studio.ps1 -Step all`。
- 项目既有 `package_studio_clean.ps1` 流程已生成隔离包 `evidence\ui-package-clean-20261213-0800`。原料哈希校验全通过，764 个文件、547.9 MiB；EXE SHA256：`739FB2F4E38A53C8334D9E526BF675D059832EE1C91CF5C3D9E2BFE20A5D5DA9`。包尚未启动。
- 两份真实卡测试副本复核 hash/bytes 与清单一致；仍仅有原始副本和哈希清单，尚未用于产品测试。来源原件没有变更。
- `UI_INVENTORY.md` 尚未完成完整重计数；静态代理已核出初步小计，见下方阻塞说明。
- UIA Runner 与隔离夹具脚本未运行；PowerShell 7 AST 解析通过。Prepare 曾因 UIAutomation 类型加载顺序失败；前置 `Add-Type` 已加入 Runner，尚未复试 Prepare。Run/Picker 仍不能用于验收。

## 必须遵守的红线

1. 真实存储卡 G:、本机原始素材、正式应用草稿与配置绝对只读；不改写、不覆盖、不移动、不删除、不格式化。真实素材只可先 Copy 少量代表样本到本项目新建的隔离测试目录，禁止软/硬链接；单次总量不超过 1 GB。任何整理、转换、删除类测试只能操作已核验的隔离副本。
2. 不启动剪映、达芬奇等大型 GUI；不执行 G: 的收卡开始操作。`CardIngestService.StartAsync()` 会递归枚举输入根，不能把 G: 直接作为测试源。
3. 所有自动化设置、日志、草稿发现、排序状态、更新/依赖缓存必须落在本项目独立 `evidence\ui-*` 测试根；绝不污染正式配置。测试副本在验收完成后清理，保留日志、截图、哈希与必要报告证据。
4. 不运行当前 `tools\verify_studio_ui.ps1`。独立静态审计已发现硬编码 PASS、未定义变量/函数、控件映射不一致、布局矩阵未执行、G: 原件读哈希/文件长度/存在性路径以及隔离测试目录缺少清理。先修安全和可靠性，脚本静态检查通过后再由独立验收代理运行。
5. 禁止假 PASS，禁止删减或放宽原有测试；不改 `.csproj` 发布模式/Release x64 配置；不得为测试而打开老板键 UAC/守护/热键、执行真实删除、操作托盘退出或确认系统 Picker 的目标项。
6. 子代理最多同时 4 个。实机 UIA 验收和打包前挑刺复核必须由未参与实现的独立代理执行；施工者只做构建、启动和基本功能轻度自检，不自报验收通过。
7. 只在用户已授权的分支做本地提交，不推送、不合并主线；继续逐阶段封箱并提交。

## 当前未完成/阻塞

- 阶段二：修复 UIA 测试脚本中确认的安全/逻辑缺陷；完整核实七页控件 ID 和动态模板 ID；隔离环境端到端实机 UIA 与截图验收尚未执行。
- 独立盘点代理按固定交互定义初步核得：概览 9、收卡台 18、素材整理 22、时间线转换 18、分离 LUT 31、老板键 27、设置 45；这些是静态小计，尚未写回 UI_INVENTORY.md，也未经过独立第二轮核验。代理指出旧统计口径漏掉 AutomationId-only 静态元素，Sorter's `OpenCsvReportButton2` / `OpenRunLogButton2` 已不在当前 XAML；需补入 `LutCancelButton`、老板键候选应用/放弃按钮及动态热键/取消端点，并分清 XAML Flyout/Dialog 子树与后台运行时创建按钮。
- `StudioAutomationIds.Hook` 重复订阅和老板键行/移除按钮 AutomationId 冲突已在 `77edcb5` 修复；`StartupTrace` 测试隔离路径也在该提交改为写 `MEDIATOOLS_TEST_ROOT\StartupDiagnostics`。`UiErrorBlackBox` 最近指针误归因文案及各页面非阻塞错误提示留档改进在 `9f6125c`。均仅源码构建/自检验证，尚未实机验证。
- 启动隔离依赖进程启动前设置 `MEDIATOOLS_TEST_ROOT`：未设置时 `StartupTrace` 可能写 `%LOCALAPPDATA%\MediaTools.WinUI\StartupDiagnostics` / `%TEMP%`，`AppLog` 会写 `%APPDATA%\MediaTools\logs`，且 `AppPaths` 在首次访问时缓存该环境变量。不得使用不带隔离环境的普通 Smoke 脚本启动。
- BossKey Agent 失败日志仍固定写 `%LOCALAPPDATA%\MediaTools.WinUI\StartupDiagnostics`；BossKeyNative 恢复目录固定指向 `%ProgramData%\MediaTools.BossKeyRecovery`。正常测试隔离守卫会跳过自动启动且不启动 Agent，但此边界仍待独立审计确认。
- 阶段三：尚未执行七页逐控件验收、真实主题/宽窄布局截图矩阵、Pickers 隔离验证、完整回归与原 Release x64 打包/冷启动检查。打包前必须另由独立代理审计并复核日志。
- 阶段四：`MORNING_REPORT.md` 尚未建立；最终状态与测试副本清理记录尚未完成。
- 当前构建证据只证明 Release x64 能构建、既有源码/服务自检通过；不代表 UI 验收或发布包通过。

## 下一步（按序）

1. 先读取本文件和 `UI_INVENTORY.md`，核实工作树与进程；不运行当前 Runner。
2. 修复 Runner 假 PASS、错映射、未定义变量/函数，删除所有 G: 源运行时访问，并落实只清理本轮 TestRoot 的异常收尾；真实 G: 收卡操作保持 `NOT_RUN`。若无法保证安全就继续记录阻断，不运行。
3. 完成 UI_INVENTORY.md 七页逐项静态清单和固定控件小计的第二轮核对；静态结果不是运行验收。
4. 重新运行 Release x64 构建及 `tools\check_studio.ps1 -Step all`；确认无残留产品进程，并独立审查 XAML、AutomationId、日志/缓存路径。
5. 独立验收代理仅在全部安全门禁成立后启动获准发布包，逐项记录证据；每页最多 5 轮。每完成一阶段先本地提交，再继续下一阶段。
6. 最终由独立代理进行打包前挑刺；走既有 Release x64 流程，不改发布配置。完成运行证据、清理测试素材副本并复核原件哈希无变化后，生成通俗 `MORNING_REPORT.md` 并提交。

## 最近验证结果

- `2026-12-13 07:45` 左右：首次最终 Release 构建暴露 `ContainerContentChanging` 事件委托签名错误；已修正为 `ListViewBase` 发送者。
- `2026-12-13 07:46:24`：Release x64 构建 0 警告、0 错误；原有全量自检通过，证据见 `evidence\20261213-074624`。
- `2026-12-13 08:00` 左右：既有包流程完成，产物与哈希见 `evidence\ui-package-clean-20261213-0800`。
- `2026-12-13 08:07:52`：最新 Release x64 构建成功，0 警告、0 错误；`tools\check_studio.ps1 -Step all` 各项通过。详细输出见 `evidence\20261213-080752`。
- `2026-12-13 08:09` 左右：两个 UI PowerShell 脚本在 PowerShell 7 AST 解析通过；不是脚本运行或验收证据。
- 当前没有启动 `MediaTools.WinUI` 或 `BossKeyAgent`；Runner 实机未运行。
