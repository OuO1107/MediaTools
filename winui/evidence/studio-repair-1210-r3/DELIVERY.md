# Studio修C3 第一段交付

日期：2026-12-10，Asia/Shanghai。FLEET-TASK-ID：studio-repair-1210-r3；会话：01a25e95-48fd-7ae0-8374-f25e74acc506。

2026-12-10 R8更正：145153工具旁包的两脚本在MTQA的Windows PowerShell5.1因无BOM解析失败，不能再用该旧ZIP；当前原路径工具已返修，改用 `DELIVERY-r8.md` 的证据和新版工具。主应用145153包未变；MTQA首轮未获得足够渲染证据，C仍未定位。

**第一段走路线2，诊断包已出；C未修复，等待王姐MTQA取证。** 当前会话没有Hyper-V管理权限，没有创建/改动VM；没有操作MTQA或基线快照。

## 包与取证工具

- 新自包含包：`D:\muse\MediaTools-studio-ui\dist\studio-clean-20261210-145153`。
- 实际全目录771文件 / 574,642,328 B；safe-mode.ini=0。包内SHA256SUMS.txt核验769项，另2项为清单自身及build-report.txt。旧包不覆盖。
- `MediaTools.WinUI.dll` SHA256：`7153B80B5CEAAEB1542EF66622F2FD4C1B2D59DCADEC21A30C53F56E2B0E348C`。EXE SHA256：`CDB61FA92642CF1386FAF6A37B303E6A92296EBA537795D6330EB514013E57E7`。
- 随交付工具：本目录collect-render.ps1、trace-render.ps1；操作与回传判定逐项写在 **MTQA-取证清单.md**。便携工具旁包为 `dist/studio-diagnostics-20261210-145153.zip`，SHA256 `788FF724210F98A7F0E7582C54108109AFE132A43C0895329764EC60DD7DEF11`。主应用包没有追加文件改变上述哈希口径。

## 能提供什么证据

普通启动不开诊断。`MEDIATOOLS_RENDER_DIAGNOSTICS=passive` 只采XAML根/页面布局、内容岛连接/可见性、Composition visual祖先状态及Rendering计数。`probe` 另在第5秒请求一次合成提交、第10秒生成一次XAML离屏PNG。每条日志带北京时间、PID/HWND/QPC，与截图manifest及WPR轨迹关联。输出目录由 `MEDIATOOLS_DIAGNOSTICS_DIRECTORY` 指定。

主动提交完成不等于DWM呈现。主动探针可能改变现象，所以MTQA必须先passive后probe，原样保留各自t4/t8/t18 PrintWindow/屏幕图。系统直接证据另采同次XAMLActivity/DesktopComposition/GPU ETL，需按目标PID/窗口/资源核实提交与DWM消费关联；只有ETL文件或全局DWM活跃不能判呈现成功。取证清单列明各类结论和证据不足口径。

## 开发侧亲验

- Release构建：**0警告0错误，22.08秒**，build.log；发布与随包门禁通过，package.log。
- 同一新包在主机VDD分别跑off/passive/probe三次，均抓到可见内容；已亲看三种模式屏幕PNG与probe离屏PNG。每轮3组PrintWindow/屏幕图，PID/HWND/时间/哈希在dev-*/manifest.json；3轮前台句柄均保持1902652。
- passive记录内容岛connected/siteVisible/islandVisible=True；probe提交HRESULT=0，离屏PNG1002×708；采样30秒后解除订阅，未出现RenderDiag.*failed。验证明细verification.json，像素原始读数pixels.json，原始日志dev-*/diagnostics/startup-*.log。
- 主机沿用已有深色老板键页设置，未复现浅色2.72%空白；这些图只证明诊断API及工具在开发侧可运行，**不是干净机通过**。主机日志有托盘TryCreate失败0x80131509，3种模式均见；本单未修改托盘，不以此重判A/B，不声称已证明是基线既有问题。
- WPR ETW没有实采：当前令牌未提权，采集器权限门禁明确拒绝。见dev-etw-not-run.txt。MTQA执行如遇provider/权限/会话问题，按清单回传失败记录，不能拿不完整轨迹结案。

## 定位与改动边界

根因仍未知。新增一个独立RenderPipelineDiagnostics类和Loaded/Closed挂接；没有正式渲染修复，没有改九项已排除特性，没有恢复Mica。仅配套移除safe-mode.ini打包条目，并让出包入口拒绝覆盖及禁带该文件。

替代核查说明：**替代口径，主人 2026-12-10 批准**。第一笔代码前的rg查询原文、每条命中源码上下文在calls-before-diagnostics.txt；要点在callgraph-queries.txt / WORKLOG.md。后续调用链在calls-after-diagnostics.txt。没有使用真正调用图工具，也不把全文搜索称为查图通过。

看门狗已由王姐登记，Orca会话ff261fba-2cc8-406d-849e-d2d3dfb85566；runId=null不是缺登记。初始求决的错误时区与登记判断已在PRECHECK/WORKLOG更正，本交付替代旧待决稿。

## 分支、下一段与报告

成果在 `feat/studio-ui-refactor`，基线3376a7e；独立诊断提交 **5cae5f7** 已于2026-12-10 15:04 +08:00 推到既有origin同名分支，正式修复尚未开始。阶段R2信/群播报回执在本目录stage-notification.txt；以实际回执为准。

阶段信已发：letters/20261210T070547Z-codex-home-Studio-C3.txt（HTTP200）；群播报已发messageId=1892。状态为等待MTQA证据，未报整单完成。

下一步由王姐按清单回传MTQA两轮原始证据，开发侧判内容岛、XAML离屏与系统提交/呈现的最后成功阶段，再依据证据进入第二段。不要求主人重批已通过事项，不再盲猜九项。用线group/gpt / high，无子窗口；费用按本任务gpt公益站key口径，没有虚构账单数字。

还没合并
