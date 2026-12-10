# Studio修C3 工作记录

- 任务：studio-repair-1210-r3；会话：01a25e95-48fd-7ae0-8374-f25e74acc506。
- 开工时间：2026-12-10 14:16 +08:00；获批后续工：2026-12-10 14:32 +08:00（Asia/Shanghai）。
- 工作区：D:\muse\MediaTools-studio-ui。
- Git：feat/studio-ui-refactor，HEAD 3376a7e8fa21bc7ac2c7c2a55341b8ded18108ce；开工工作树干净。
- 状态：已获替代口径授权，正在第一段诊断包；阻塞 C 未修复。

## 已核事实

1. 已完整读取第 2 轮 HANDOVER.md、DELIVERY.md，并读取开发侧 vm-diff-dev-updated.json 与 MTQA 侧 vm-diff-mtqa.json。交接中“131055 尚未复验”已被本单附录更新：131055 的第 6 包复验仍为 2.72%，不能继续按旧交接的待验口径行动。
2. Magpie 当前会话路由接口返回 asked=group/gpt、asked_effort=high、group=gpt、status=200。没有开启子窗口或子代理。本线按任务给定的公益站口径，不虚构消费数字。
3. Orca worktree current 返回本项目路径、feat/studio-ui-refactor 和上述 HEAD，注册存在。
4. 差异表仍记录：MTQA 的 dwmcore.dll=10.0.26100.9949、开发更新后=10.0.26100.9278；MTQA 为 4 vCPU/8GB、透明效果=1，开发为 2 vCPU/4GB、透明效果=0；WAR 集合不同。不能仅凭相关性把 DWM 判为根因。
5. 只读检查启动代码：App.OnLaunched → MainWindow 构造 → ShowAtStartup → FirstFramePresenter.AfterShow → CompositionTarget.Rendering。Rendering 回调只证明应用侧事件发生，不能据此证明内容已由 DWM 显示。

## 替代调用链核查

- 主人 2026-12-10 批准：以 rg 全文索引追踪调用链、逐条按源码行号核实；查询原文和命中要点留痕。明确称为**替代口径**，不称 CodeGraph，不称“查图通过”。
- Orca 看门狗登记：王姐确认已登记，会话 `ff261fba-2cc8-406d-849e-d2d3dfb85566`、任务 Studio修C3；`runId=null` 是 chat 会话正常状态，不再视为阻塞。
- 查询原文、每项源码命中与核实要点见同目录 `callgraph-queries.txt`。
- 影响面：只在 `ShellRoot.Loaded` 启动、`Closed` 释放环境变量启用的采样器；独立秒表采样，避免静止窗口没有新 Rendering 回调时漏记。主动提交与离屏探针独立 probe 模式。设计见 DIAGNOSTIC-DESIGN.md。另对出包入口加不覆盖与 safe-mode.ini 禁止门禁。

## 其他未满足的前置项

- 当前 Windows 进程为 medium integrity。`Get-VM` 明确返回“你没有完成此任务所需的权限”，即使令牌中有 Administrators deny-only SID。本会话无法创建/查询复现 VM；没有调用提权或改 VM 配置。
- 本机 `wpr -profiles` 列出 XAMLActivity、DesktopComposition、GPU；`wpr -help start` 支持多个 -start 与 filemode，`wpr -help stop` 支持写 ETL。启动正式 ETW 采集尚未执行，因为目标 MTQA 由王姐独占。

## 恢复后续工

第一段正在执行路线 2：在独立诊断代码里采样 XAML 树与帧回调，附加 MTQA WPR ETW 操作清单。若主机授权可由用户侧恢复，再创建全新 Hyper-V VM 对齐非 DWM 差异；旧开发复现机不覆盖。

诊断须区分：视觉树存活、XAML 渲染回调、合成工作提交/完成、DWM 呈现/屏幕像素。不能把前三级标记称作最后一级证据。将应用日志、PID/HWND、ETW、打印窗口图与屏幕图绑定同一轮运行，并明确每项能证明及不能证明什么；最终清单由王姐在 MTQA 执行。

未操作 MTQA、baseline-win11-ready、旧包、既有开发 VM 或九项已排除特性；未恢复 Mica，未重测 A/B。初始派单前置求决信已发，后获主人批准替代口径；当前不再处于待决状态。

## 第一段实现与开发侧实测（2026-12-10 14:48—15:00 +08:00）

- 第一笔应用代码前运行 trace-calls.ps1，查询原文及每条命中上下文保存在 calls-before-diagnostics.txt；手工核查要点在 callgraph-queries.txt。已更正前次人工行号抄写错误，补充核实原来遗漏的其他命中；新增诊断后的调用链见 calls-after-diagnostics.txt。全程为替代口径，主人 2026-12-10 批准。
- 已核实实际调用链：App.OnLaunched 创建 MainWindow，经 ShowAtStartup/AfterShow 接 Rendering；MainWindow 的 Loaded 完成表面/布局后才启动诊断，Closed 释放。StartupTrace 先使用显式目录，fallback 不参与正常本次取证。出包入口由 csproj Content 与 publish 后补齐资源组成，移除 safe-mode.ini 的 Content，并在成品门禁禁带该文件；旧包目录现在拒绝覆盖。
- 新诊断独立于 FirstFramePresenter：passive 每秒读取 XAML 根/页面/Frame、内容岛与窗口 appWindowId、visual 祖先状态，30 秒停止；probe 只额外做一次 RequestCommitAsync 和 RenderTargetBitmap。每条带 PID/HWND/QPC，异常逐项隔离。没有改九项已排除特性。
- `dotnet build ... -c Release -r win-x64 -p:Platform=x64 -m:1 -nodeReuse:false -v:minimal`：0 警告、0 错误，22.08 秒，原始 build.log。现有 package_studio_clean.ps1 生成新目录 dist/studio-clean-20261210-145153，原始 package.log；771 文件 / 574,642,328 B，769 项清单哈希逐条重新核实，safe-mode.ini=0。
- 在已核验 VDD（DISPLAY15，Root\\MttVDD，MTT1337，非主屏）独立跑 off/passive/probe 三次，PID 41504/10028/21684；每次采 t4/t8/t18 两种截图、manifest，三次 foregroundBefore=foregroundAfter=1902652。截图均已实际查看，屏幕内容可见；不是 MTQA 的验收结果。主机沿用已有深色老板键页设置，不能拿它的像素百分比对比 MTQA 浅色2.72%。
- passive 记录 connected=True、siteVisible=True、islandVisible=True；probe Commit 在 14:55:34 完成，HRESULT=0；Bitmap 在14:55:39完成，离屏1002×708，图中控件可见；30秒采样后 Stop（31次采样），没有 RenderDiag.*failed。详细 verification.json、原始 diagnostics/startup-*.log、像素 pixels.json 与 PNG 均在本目录。
- 三种模式的应用日志均见托盘 TryCreate failed（0x80131509）；诊断继续输出且窗口显示。这是本次开发主机运行的限制，没有拿它推翻QA已通过的A/B，也没有修或重测托盘；未运行基线包作前后比较，不能称已证明是既有缺陷。
- 系统 WPR 的 profiles 和独立 instance 语法由 help 核实；trace-render.ps1 的未提权门禁实测拒绝启动，见 dev-etw-not-run.txt。因此没有开发侧系统 ETL，不把脚本语法检查/权限门禁当成实采通过。MTQA 要由王姐收同次 ETL 后开发侧再解析，必要时定向补采。
- 自动核验工具 verify-render-evidence.ps1 同时检查包哈希、模式隔离、截图哈希、窗口状态、前台不变、主动标记和30秒停止；不以脚本通过代替截图亲验。主窗口C仍未复现、未修复；第二段等MTQA证据。

## 第一段交接动作

交付内容：新诊断包、MTQA-取证清单.md、应用采集器和独立WPR采集器。诊断改动单独提交并推 feat/studio-ui-refactor；不包含正式修复。发阶段R2信和群播报后等待王姐回传，不再继续猜改。路由仍为 group/gpt / high，无子窗口；按任务公益站 key 口径，不虚报实际账单。
