# 拖放修复独验

FLEET-TASK-ID: `tid-xc-mediatools-drag-1127-audit`

**总判定：带残留通过。五项必查在源码及本机合成验证范围内均通过。六项自跑共 309/309；改前备份复现 11/20、RC1。没有发现阻断源码验收的逻辑缺陷。未编译 C#，未运行 Windows/WPF，真机拖放明确未验，不能据此宣称故障已在真机消除。**

交件状态：独验已交件，待王姐验收。写入时间：2026-11-26T18:48:30+00:00（UTC）。本轮套件时间为 2026-11-26 18:44:13—18:44:27 UTC，对应北京 2026-11-27 02:44:13—02:44:27。

被验树：`/home/hatch/workspace/fish/wt-mediatools-fix`，分支 `fix/admin-drag-1127`；HEAD 与指定基线均为 `b836b16817718f306f0479ab460821fe5f499f89`，验的是工作树未提交差异。本轮证据根目录记作 **A/**：`/home/hatch/workspace/fish/evidence-xc-mediatools-drag-1127-audit/`；被验方证据 **E/** 仍指其 `docs/evidence-xc-mediatools-drag-1127/`。

## 1. 套件全量自跑：通过

| 原套件与参数 | 本轮通过数 | RC | 与交付声称核对 | 本轮原始证据（A/） |
|---|---:|---:|---|---|
| `python3 -B tools/verify_recognition_static.py --phase all` | 173/173 | 0 | 一致 | `recognition-all.stdout.log` |
| `python3 -B tools/verify_recognition_static.py --phase c2` | 51/51 | 0 | 一致 | `recognition-c2.stdout.log` |
| `verify_sorter_threefix.py --phase smoke` | 25/25 | 0 | 一致 | `threefix-smoke.stdout.log` |
| `verify_sorter_c3.py smoke` | 25/25 | 0 | 一致 | `c3-smoke.stdout.log`、`suite-output/verify_sorter_c3/functional-smoke.json` |
| `verify_sorter_c2.py` | 15/15 | 0 | 一致 | `c2-archive-smoke.stdout.log` |
| `python3 -B tools/verify_admin_drag.py` | 20/20 | 0 | 一致 | `admin-after.stdout.log` |

以上均为本轮执行结果，七次运行（含下节改前对照）的 stderr 均为 0 字节。原套件内的真实 Python CLI、ffmpeg/ffprobe 与合成文件操作实际执行；不是读取 E/ 的通过数。

只读隔离方式：三个 Sorter 冒烟原入口会写旧证据目录。本轮由 `A/audit.py adapter` 装载原脚本，仅将模块 `OUT` 改指 `A/suite-output/<原脚本名>/`；ROOT、SCRIPT、断言、产品源码均保持原值。threefix/c3 调用原 `main()` 及原参数；c2 调用原 `run()`，等价于其主入口测试主体。C3 沿用原冒烟要求的历史 `reproduction-fast/accurate.json` 作为识别→执行交接输入，及合成矛盾素材；输入哈希见 `A/c3-input-fixtures.json`。本单没有把这些继承输入当成本轮重新完成识别算法评测。执行参数、时间和真实退出码逐项在 `A/results/` 与 `A/suite-results-verified.json`。

收集器留痕：C3 原 stdout 只有 25 行 PASS，不打印 JSON 总数，初版收集器因此记录 `passed=null`。已以本轮新生成 JSON 的 `passed=25`、25 条 checks、stdout 的 25 行 PASS 三方核对，保留初始记录 `A/suite-results.json`，订正结果另存 `A/suite-results-verified.json`。没有改测试或重跑凑数。

复核入口（仅供本轮命令留档；产物用排他创建保留旧证据）：`python3 -B A/audit.py capture`、`python3 -B A/audit.py suites`、`python3 -B A/audit.py references`、`python3 -B A/audit.py summarize`、`python3 -B A/audit.py seal`；实际路径使用上面的 A/ 绝对路径。此工具不适合在同一证据目录覆盖重跑。

## 2. 改前/改后对照：通过

本轮实际执行：

```text
python3 -B tools/verify_admin_drag.py --source /home/hatch/workspace/fish/wt-mediatools-fix/src/MediaTools.App/backups/tid-xc-mediatools-drag-1127/MainWindow.cs.bak
```

得到 **11/20，RC1**，9 项失败，包含有效管理员身份接线、管理员撤销分支、撤销/HDROP 时序、HRESULT 失败及幂等处理、原生声明、异常边界。对当前源码同一脚本得到 **20/20，RC0**。证据：`A/admin-before.stdout.log`、`A/admin-after.stdout.log` 及两项 `A/results/*.json`。这复现的是专项静态断言失败，不是管理员窗口禁止光标的现场复现。

备份实算 SHA-256：`1282aaca99d7660b9f21caa8eb8b482e41ce14f707b3453765c3dbaffadc87fc`。同时等于 `E/backup-mainwindow.json` 的 source/backup 记录，并与 `git show b836b16:src/MediaTools.App/MainWindow.cs` 的原始字节完全相同。当前 MainWindow.cs 为 `e934475a4215d1fbe5efa9ea2262e880c8d36adb7b5862906f441d53a6770663`。证据：`A/scope.json`。

## 3. 改动面及保护文件：通过

亲跑 `GIT_OPTIONAL_LOCKS=0 git diff --name-status b836b16 --`、`git diff --numstat b836b16 --`：已跟踪文件仅 `src/MediaTools.App/MainWindow.cs` 一项，**+26/−2，三个差异块**。证据：`A/baseline.diff`、`A/baseline.numstat.txt`、`A/scope.json`。E/ 的 diff 使用 before/after 表头，git diff 多索引头和函数上下文；表头字节不同，改动行、位置和内容一致，详见 `A/diff-format-check.json`，不构成差异造假。

`E/scope-and-syntax.json` 只记“28 个保护文件”及结果，未逐项列名。本轮扩大核对 `E/entry-hashes.json` 全部 **112 项**：仅主窗口变化，其余 **111 项哈希一致**。另取 manifest、App.cs、csproj、StartupService、BossKeyService、BossKey/Win32、Python 整理引擎、SorterService 共 **8 项**，逐项核对“当前文件 / 入场快照 / git 基线”三方 SHA-256，**8/8 一致**，超出至少 5 项要求。完整哈希见 `A/protected-file-audit.json`；111 项逐项结果见 `A/scope.json`。

老板键模块、Python 引擎、Sorter 服务、app.manifest 未变；WndProc（含老板键分支）、OnWindowClosed、HandleShellDrop、CanAcceptFileDrop、OnFileDragOver、OnFileDrop 六个方法与改前逐字一致，见 `A/preserved-methods.json`。新增 verifier 的 Python AST 可解析；此项不是 C# 编译证明。

## 4. 代码正确性亲读：通过，保留运行风险

- **时机正确。** `MainWindow.cs:347` 挂接 SourceInitialized；`:533–555` 取得当前 HWND、挂 WndProc，再尝试放行三个窗口消息；只有 filterReady 才到 `:559–571` 的身份/撤销/HDROP 接线。撤销位于 SourceInitialized 内、消息筛选之后、DragAcceptFiles 之前。WPF v10.0.0 的 Window.cs:2525 构造 HwndSource，:2597 才发 SourceInitialized；HwndSource.cs:329–335 已先登记 OLE。
- **判定使用有效身份。** `:559–561` 使用 WindowsIdentity.GetCurrent() 及 WindowsPrincipal.IsInRole(Administrator)，using 释放身份对象；没有以启动器、管理员组名字符串或 manifest 代替当前令牌判断。普通权限的角色条件为假，跳过唯一一处 RevokeDragDrop，继续原 DragAcceptFiles 接线；WPF AllowDrop 及事件路由保留。
- **HRESULT 处理正确。** `:565–567` 对负值且不等于 `0x80040100` 抛出异常；DRAGDROP_E_NOTREGISTERED 作为幂等情况继续。`:718–721` 以 PreserveSig=true、int 返回值声明 ole32.dll 原生函数，没有误作 BOOL/void。非负 HRESULT 沿成功路径继续。
- **老板键路径保留。** 新增身份/撤销异常被 `:574–577` 捕获，块内没有 return；`:584–585` 仍按原路径重放外观、执行 BossKey.RegisterHotkey，注册调用位于两层拖放异常边界之外。此结论针对新增拖放异常的控制流，不代表已在 Windows 实测热键注册成功。
- **清理未发现新增硬伤。** 原关闭路径撤销 Shell 接收并清理 hook。外部撤销不会同步 WPF 的内部登记计数，WPF 退出时仍可能再调用撤销；已亲读 WPF DragDrop.cs:467–474、OleServicesContext.cs:123–130，后者返回 HRESULT，前者不检查返回值，静态上未发现“重复撤销必抛”的证据。退出/重开稳定性仍未实测。

逻辑风险与代价：管理员 HWND 主动退出 WPF/OLE 文件接收后，依赖 Shell HDROP；不提供 HDROP 的 OLE 虚拟文件/流拖放不在此次修复能力内。身份查询或撤销发生异常会跳过本次 Shell 注册并提示选择目录；若撤销已成功、随后步骤异常，代码没有恢复 OLE 的回滚分支。这是可见的降级路径，不能据“窗口没有崩溃”推定拖放可用。日志“已切换”写在 DragAcceptFiles 之前，单独该日志也不能作为实际收件成功证据。

## 5. 定位材料与诚实性：通过

本轮按 `E/references/index.json` 的四个官方 GitHub v10.0.0 URL 重新下载完整源码：HTTP **4/4 为 200**，响应 SHA-256 **4/4 与记录一致**；节选共 **320 个带行号条目**逐行匹配，缺行、越界、未声明行均为 **0**。HwndSource 的重复范围也逐条匹配，没有把重叠行当成额外独立依据。证据：`A/reference-results.json`、`A/references/WPF-*.full.cs`；原 URL 原样保存在结果 JSON 中。

源码足以支持“WPF 先自动注册 OLE，应用原实现未撤销；新实现撤销后保留 Shell 接收”的机制判断。它不能独立证明故障现场资源管理器的实际 OLE/UIPI 协商序列，不能证明修复已在真实 Windows 生效；固定 v10.0.0 引用也不等于实装运行时版本已回读。

交付开头明确“未编译 C#，未运行 Windows/WPF，不称真机通过”；第 2 节把主人症状标作输入证据，并把 11/20→20/20 标为源码接线检查；第 5 节真机清单注明全部未验。未发现把静态绿灯写成真机通过。证据：原交付及 `A/delivery-boundary-audit.json`。

## 残留与验收边界

1. **C# 编译未验。** 本机 dotnet、csc、mcs 均不存在；本单没有运行任何构建。需要王姐后续构建验证，不能拿 Python AST/括号检查代替。
2. **真机拖放及回归全部未验。** 管理员桌面/计划任务、普通权限、目录/时间线 JSON、老板键隐藏恢复、托盘、退出重开，以及实际日志/HRESULT/消息序列，均不在本轮能力范围。应由有 Windows 真机的一方验收后再认定故障治愈。
3. **HDROP 兼容面与异常降级未实测。** 上节的 OLE 虚拟数据代价、撤销后失败无回滚、WPF 退出重复撤销，仅完成源码风险判断，不承诺运行结果。未发现足以否决当前源码方案的硬性错误。

上述残留不阻断本单源码及合成验证范围的交件，但阻断“真机已修好”的宣称。

## 写域、自验、记忆写回及花费

只写本报告及 A/ 内本单附件；未改产品文件、未写 VM 主克隆、未执行 git 写操作。`A/readonly-verification.json` 对账被验树 **4,784→4,784 个文件，内容变化 0、新增 0、删除 0**（排除 .git 与凭据/代理配置目录）。全部套件以 `-B`/PYTHONDONTWRITEBYTECODE 禁止生成 pyc。本报告草稿与验收脚本修订前均已在 A/backups/ 备份并记 SHA-256。

公共板当前仍为启动器写入的“已接活”。受“仅限写本单交付文件”约束，本单未改 TASK-STATUS.md、STATUS-JOURNAL.jsonl 或 member-memory/codex.md。供王姐同步的“待验收”进度及记忆候选写入 `A/handoff.json`。

**记忆写回：** 未越界写公共记忆；新增三条已验证交接事实放入 A/handoff.json：改前备份与基线字节相同；只读重跑须重定向冒烟 OUT；C3 统计须核对本轮 JSON 与逐行 PASS。待有权方同步，不称公共记忆已更新。

**花费：** 本环境未暴露可核验的本单计费/token 读数，无法精确报数；未主动调用付费业务接口，不编造金额。
