# Studio 净机修复第 2 轮 · 交付（2026-12-10）

- 任务：`studio-repair-1210-r2`（短名 `Studio修C`）
- 基线：`feat/studio-ui-refactor @ 35c4509`
- 当前结论：112427（Acrylic 改实色）在 MTQA 仍空白 **2.72%**；窗口状态为
  `visible=True iconic=False cloaked=0`，所以 `MainWindowHandle=0` 是 WinUI 句柄怪癖，
  不是 cloak/隐藏。Mica、噪点、Acrylic 三条线全部排除。
- 下一轮不再只换单个视觉层：出 **safe-mode 矩阵包 114623**，同一包用 `safe-mode.ini`
  切换 `no-titlebar` / `no-cloak` / `no-motion` / `no-tray`，同时采集开发 VM 与 MTQA 的
  系统/驱动/组件差异。

## 一、MTQA 对 112427 的复验（王姐 2026-12-10 11:38）

- 窗口状态原样回传：
  `visible=True iconic=False cloaked=0 style=0x14CF0000 ex=0x100 rect=52,52,1076,772 client=1008x712`；
  `解除cloak=ok DWM_CLOAKED=0`。
- 应用日志有 `窗口表面：纯色`、`窗口装饰：噪点层已禁用`、`窗口装饰：CommandOverlay 改用实色`、
  首帧、老板键握手/热键；StartupDiagnostics 无 timeout/reattach。
- PrintWindow 内容区非白 **2.72%**，抓图与 101707/105836 空白图 sha256 相同；
  截图 `HEAD-06-retestC4-20261210.png`。
- 包 771 文件 / 574,630,911 B、模块归属、环境变量、启动方式均一致。
- 诊断全文：`D:\muse\MediaTools-qa-baseline\guest-diag-r2.log`（11:4x 段）。

## 二、safe-mode 矩阵包 114623

包根带 `safe-mode.ini`，应用启动时读取并写日志 `安全模式：<flags>`：

| 变体 | safe-mode.ini 内容 | 用途 |
| --- | --- | --- |
| 默认 | `no-titlebar` | 去掉 `ExtendsContentIntoTitleBar`/`SetTitleBar`/InputNonClient，查自定义标题栏 |
| 2 | `no-cloak` | 跳过 FirstFramePresenter 的 cloak/uncloak，查首显守卫 |
| 3 | `no-motion` | `StudioMotion.Enabled=false`、Glow 不建 SpriteVisual，查合成动画/投影 |
| 4 | `no-tray` | 跳过托盘图标创建 |
| 5（兜底） | `no-titlebar` + `no-cloak` + `no-motion` + `no-tray` | 全部根级特性关闭 |

开发复现 VM 已验证 1/2/3/5 四个组合都能正常起窗、显示首页（截图在
`vm/guest-evidence/run-114623-titlebar|nocloak|nomotion|safeall/`）。

## 三、开发 VM 与 MTQA 差异采集

新增 `vm/collect-vm-diff.ps1`，采集 OS/UBR、CPU/内存、显卡/驱动、DPI/主题/透明、
DWM 注册表、Windows App Runtime 包、.NET/VC++、HotFix、DWM 模块版本、Defender、
应用设置文件清单。开发 VM 基线已生成：
`winui/evidence/studio-repair-1210-r2/vm/vm-diff-dev.json`。

开发 VM 已知值：26300 / UBR 9974 / Hyper-V Video 10.0.26100.1150 / 1024×768 /
WAR 1.6(6000.424.1611.0)、1.8(8000.731.1532.0)、2.5.1.0、2.7.2.0 /
`enableTransparency=0`、`appsUseLightTheme=1`。
MTQA 已知 WAR 是 1.7(7000.785.2325.0)、1.8(8000.994.2142.0)、2.5.1.0、2.7.2.0；
其它项待采集后对比。

## 四、请王姐在 MTQA 上按顺序复验

1. 默认 `no-titlebar`：整目录启动，应用日志应出现 `安全模式：no-titlebar`、
   `标题栏：使用系统默认（自定义标题栏已禁用）`；看是否正常显示。
2. 若仍空白：把包根 `safe-mode.ini` 改成 `no-cloak`，重跑；日志应出现
   `安全模式：no-cloak`、`首帧守卫：已禁用 cloak`。
3. 若仍空白：改成 `no-motion` 重跑；日志应出现 `安全模式：no-motion`。
4. 若仍空白：改成四行 `no-titlebar` / `no-cloak` / `no-motion` / `no-tray` 全关组合重跑。
5. 每个变体请回传：应用日志 `安全模式：...` 行、PrintWindow ok/像素、截图；哪个变体先出内容，
   就说明那一项是触发点。
6. 另请把 `vm/collect-vm-diff.ps1` 拷到 MTQA 运行，回传 `vm-diff.json`（与
   `vm-diff-dev.json` 对比；重点看 WAR 1.6/1.7/1.8 版本、DWM 模块版本、VC++、透明/主题、
   HotFix、应用 settings.json）。

## 五、构建与包

| 项 | 结果 | 证据 |
| --- | --- | --- |
| Release Rebuild | **0 警告 0 错误** | `build-r2-safe-matrix.log` |
| 新矩阵包 | `dist/studio-clean-20261210-114623`，**772 文件 / 574,632,176 B** | `package-r2-safe-matrix.log`、`build-report.txt` |
| 旧包 | 074446 / 101707 / 105836 / 112427 均保留未覆盖 | dist 目录 |
| VM 差异基线 | `vm/vm-diff-dev.json` | 本单新增 |

## 六、状态

- 应用源码改动只在 `winui/src/MediaTools.WinUI`；矩阵提交 `221138d`，已推
  `origin/feat/studio-ui-refactor`；**未合主线、未删分支**。
- `safe-mode.ini` 是对照包专用开关，定位完成后应删除或清空；不影响正式产品设计。
- MTQA、`baseline-win11-ready`、脏样本原件、旧包均未触碰。
- 开发复现 VM 已打检查点并关机。
- R2 矩阵交付信：已发，key `letters/20261210T035457Z-zcode-home-Studio-C.txt`（HTTP 200）。
