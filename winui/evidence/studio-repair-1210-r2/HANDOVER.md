# Studio 修C · 交接单（2026-12-10 13:20）

## 0. 交接原因与用线

- 主人 2026-12-10 拍板：这条修复线改走 **group/gpt**，不再走 group/deepseek。
- 本会话是 deepseek 组起的，换不了组；本单在此收尾交接。新会话请用 **group/gpt**，
  不要继续在 deepseek 组烧。
- 任务：`studio-repair-1210-r2` / 短名 `Studio修C`。
- 分支：`feat/studio-ui-refactor`；本轮功能提交 `27f5053`，已推 origin。
- 基线：第 1 轮 `35c4509`；未合主线、未删分支。

## 1. 当前结论

- 阻塞 C（MTQA 主窗口纯白）**尚未修复**。
- 应用层能做的根级特性已基本排完：Mica、噪点层、Acrylic、自定义标题栏、首显 cloak、
  动效/投影、托盘，五轮 MTQA 实测全部仍是内容区 **2.72%**。
- 当前新对照包 `131055`（去 ThemeShadow/BrushTransition）已出、开发 VM 正常，
  **MTQA 尚未复验**；新会话第一件事就是让王姐验这一包。
- 开发 VM 已尝试用 Windows Update 对齐 MTQA 的 2026-12 补丁，但 `dwmcore.dll` 仍是 9278，
  MTQA 是 9949；更新后开发 VM 仍**复现不出空白**。

## 2. 五轮已排除清单（MTQA 实测，内容区非白全是 2.72%）

| 轮 | 包 | 改动 | MTQA 结果 | 结论 |
| --- | --- | --- | --- | --- |
| 1 | `101707` | 移除 Mica/SystemBackdrop，纯色外壳 | 2.72%；solid + first-frame 都有 | Mica 排除 |
| 2 | `105836` | 移除 NoiseLayer 12 张 256×256 瓦片 | 2.72%；抓图与上一轮 sha256 相同 | 噪点排除 |
| 3 | `112427` | AcrylicBrush → SolidColorBrush，并加窗口状态探针 | 2.72%；`visible=True iconic=False cloaked=0` | Acrylic、cloak/句柄排查排除（`MainWindowHandle=0` 是 WinUI 句柄怪癖） |
| 4 | `114623` | safe-mode 矩阵：`no-titlebar` / `no-cloak` / `no-motion` / 四项全关 | 四个变体全 2.72% | 自定义标题栏、首显守卫、动效/投影、托盘全排除 |
| 5 | `131055` | 移除 ThemeShadow + BrushTransition | 开发 VM 正常（63.99%）；**MTQA 未验** | 当前待验对照 |

第 4 轮 MTQA 证据：`HEAD-07/08/09/10-*.png`，日志 `retest-c5a/b/c/d-run.log`、
`retest-c5a/b/c/d-pixel.log`；四个变体的应用日志分别有 `安全模式：no-titlebar/no-cloak/no-motion/...`
和对应禁用行，老板键正常。

## 3. 两台 VM 差异（vm-diff）

开发 VM 基线：`vm/vm-diff-dev.json`；更新后基线：`vm/vm-diff-dev-updated.json`；
MTQA：`D:\muse\MediaTools-qa-baseline\evidence\vm-diff-mtqa.json`。

相同：26300 / UBR 9974 / 26H2、Hyper-V Video 10.0.26100.1150、浅色主题、DWM 注册表、
无 VC++ 卸载项、无 .NET 桌面运行时（自包含预期内）。

不同：

| 项 | 开发 VM | MTQA | 备注 |
| --- | --- | --- | --- |
| `display/enableTransparency` | 0 | 1 | 开发 VM 早前测试时关过透明 |
| `dwmcore.dll` | 9278 | **9949** | dcomp/d3d11/dxgi 两边都是 9818；这是最硬差异 |
| HotFix | 原有 2026-11 批；本轮补了 KB5135566/KB5135565/KB5137299 | 2026-12-10 装了 KB5135566/KB5135565/KB5137299 | 补丁号已对齐，但开发 VM dwmcore 仍 9278 |
| WAR | 1.6(6000.424.1611.0)、1.8(8000.731.1532.0)、2.5.1.0、2.7.2.0 | 1.7(7000.785.2325.0)、1.8(8000.994.2142.0)、2.5.1.0、2.7.2.0 | 开发无 1.7、有 1.6；1.8 版本不同 |
| 硬件 | 2 vCPU / 4 GB | 4 vCPU / 8 GB | 低优先级 |
| `settings.json` | 有（测试生成） | 无 | 开发 VM 已删过 settings 做 1024×720 测试，仍正常 |
| `bosskey-launch.json` | 138 B | 139 B | 低优先级 |
| Defender 病毒库 | 1.437.1.0 / 更新后变化 | 1.465.23.0 | 大概率无关 |

## 4. 本轮复现测试结果（更新补丁后的开发 VM）

- 在开发 VM 上通过 Windows Update 安装了：KB5135566（26300.10248）、KB5135565、KB5137299；
  `downloadResult=2`、`installResult=2`、`rebootRequired=true`，已重启。
- 重启后 `dwmcore.dll` 仍是 **10.0.26100.9278**；MTQA 仍是 **10.0.26100.9949**。
  Windows Update 没有再提供能把 dwmcore 拉到 9949 的更新。
- 更新后用同款应用、默认 settings、**不钉窗口**、实际窗口 `1024×720`（`52,52` 或系统
  给的等价位置）跑：
  - `run-112427-nopin3`：内容区 **64.0%**，正常渲染；
  - `run-112427-postupdate`：内容区 **64.01%**，正常渲染；
  - `run-131055`：内容区 **63.99%**，正常渲染。
- 结论：更新后开发 VM **仍复现不出空白**；本地复现失败。MTQA 的 dwmcore 9949 仍未在开发
  VM 上对齐。

## 5. 下一步建议（给 group/gpt 新会话）

1. **先让王姐复验 131055**（ThemeShadow/BrushTransition 已移除，safe-mode 无其它开关）：
   - 若正常：说明这两项剩余合成装饰是 DWM 9949 下的触发点；再把 ThemeShadow / BrushTransition
     分开做单变量，决定最终保留哪一项或都去掉。
   - 若仍纯白：应用根级装饰基本排完，转向“应用壳层 XAML / 系统 DWM 9949”两条线。
2. **应用壳层二分**：保持同一 Windows App SDK 2.7 自包含运行时，做一个最小 MainWindow 壳
   （简单 Grid/TextBlock）→ 逐步加 `SplitView`、`Frame`、`XamlControlsResources`、主题字典、
   自定义样式；定位是哪一块 XAML 让内容岛在 MTQA 上不上屏。
3. **系统 DWM 9949 线**：向王姐确认 9949 是哪个 KB/更新带来的（`Get-HotFix` 里
   KB5135566/KB5135565/KB5137299 都在，但开发 VM 同 KB 仍是 9278，可能不是同一 revision）；
   可在 MTQA 上只读采集 `dwmcore.dll` 文件版本/哈希与更新日志，不建议直接替换系统 DLL。
   若确认是 DWM 9949 回归，再考虑 Windows App SDK 版本 A/B（1.4/1.5 在软件渲染下曾可用）
   或等微软修复；不要未经确认降级。
4. WAR 1.7/1.8 与 4 vCPU/8 GB 差异优先级低于 DWM；应用是自包含、模块清单已确认走应用目录。

## 6. 产物与证据路径

- 当前包：`dist/studio-clean-20261210-131055`，**772 文件 / 574,631,776 B**；
  `safe-mode.ini` 为空开关（只留注释），`Studio.CompositionDecorators.disabled`。
- 旧包：`074446` / `101707` / `105836` / `112427` / `114623` 均保留。
- 构建/出包：`build-r2-decorators-off.log`、`package-r2-decorators-off.log`。
- 开发 VM 运行：`vm/guest-evidence/run-112427-nopin3/`、`run-112427-postupdate/`、`run-131055/`。
- 更新实验：`vm/update-search.json`、`vm/update-install.json`、`vm/update-state.json`、
  `vm/run-updates.log`、`vm/vm-diff-dev-updated.json`。
- 复现 VM：`StudioReproR2`，检查点 `pre-dec-update`、`r2-safe-matrix` 等；已装 2026-12 补丁，
  dwmcore 仍 9278。
- 取证脚本：`vm/collect-vm-diff.ps1`、`vm/run-vm-diff.ps1`、`vm/run-updates.ps1`、
  `vm/run-test-in-guest.ps1`、`vm/run-studio-test.ps1`、`vm/analyze_capture.py`。

## 7. 红线与约束

- 新会话全程 group/gpt；不要回 deepseek。
- 不碰 MTQA / `baseline-win11-ready` / 脏样本原件；不合主线、不删分支。
- 旧包不覆盖；新包用新时间戳目录。
- 报完成必须带证据；没在 MTQA 亲手验过的只写“已改，待王姐复验”。
- 密钥/令牌不进代码、不进仓库、不进信。

## 8. Git / 发信

- 功能提交 `27f5053`（去 ThemeShadow/BrushTransition），文档提交 `0c5db1a`，
  均已推 `origin/feat/studio-ui-refactor`；分支未合并。
- 本单 R2 交接信：已发，`letters/20261210T051642Z-zcode-home-Studio-C.txt`（HTTP 200）。
