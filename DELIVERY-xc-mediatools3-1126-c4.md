# 三修构建修复交付

FLEET-TASK-ID：`tid-xc-mediatools3-1126-c4`

状态：**静态修复完成，待办公室电脑真编译验收。** 本单没有声称 `MediaTools.sln` Release 构建已通过。

落盘日期：2026-11-27。工作区 HEAD 仍为 `de9d9df54184ecfebea3baa4899417d206934594`，分支仍为 `fix/recognition-1125`。本单未执行 git 写操作。

## 定位

- 三处报错调用来自 `de9d9df` 引入的管理员 Shell 拖放段：
  - `src/MediaTools.App/MainWindow.cs:531-565` 的 `OnSourceInitialized`，调用原始行 551、560。
  - `src/MediaTools.App/MainWindow.cs:632-680` 的 `HandleShellDrop`，调用原始行 673。
  - `docs/evidence-xc-mediatools3-1126-c4/AppLog-history.txt` 留存 `git show de9d9df` 和 blame 证据。
- 活动解决方案源码已有唯一同名日志设施：`src/MediaTools.Core/Logging/AppLog.cs:6-11` 定义 `namespace MediaTools.Core.Logging` 与 `public static class AppLog`；`Warn` 重载在 `:33-36`、带异常重载在 `:48-51`。`baseline/src/MediaTools.Core/Logging/AppLog.cs` 是历史快照，`MediaTools.sln:5-9` 未引用 baseline，不属于本次编译输入。
- `MediaTools.App` 已通过 `src/MediaTools.App/MediaTools.App.csproj:36-39` 引用 `MediaTools.Core`。
- App 项目现行写法在 `src/MediaTools.App/App.cs:12` 导入 `MediaTools.Core.Logging`，并在 `:164` 使用裸 `AppLog.Info(...)`。`MainWindow.cs` 原有 `:732` 已使用 `Core.Logging.AppLog.Warn(...)`，证明同一日志设施已在该文件采用。

## 静态复现

改动前的 `MainWindow.cs` 证据已保存：

- `docs/evidence-xc-mediatools3-1126-c4/rg-AppLog-before.txt`：全解决方案引用搜索。
- `docs/evidence-xc-mediatools3-1126-c4/locator-before.txt`：相关源码行切片。
- `docs/evidence-xc-mediatools3-1126-c4/static-reproduction-before.json`：记录改前没有 `using MediaTools.Core.Logging;`、没有 global using、没有 `MainWindow` 内 `AppLog` 定义；原始 551、560、673 三处是裸 `AppLog.Warn`，只有原始 732 是限定调用。
- 改前备份：`src/MediaTools.App/backups/tid-xc-mediatools3-1126-c4/MainWindow.cs`，SHA-256：`a8c7271a67eb61624037e02b450d241c6a083fa4feeeeffd711834987dba4391`。

因此，改前三处名称在 `MainWindow.cs` 编译作用域内无 using、无全局导入、无本地定义，不能解析到 `MediaTools.Core.Logging.AppLog`。这是静态复现，不冒充 C# 编译器输出。

## 改动

1. `src/MediaTools.App/MainWindow.cs:15` 新增：

   `using MediaTools.Core.Logging;`

   三处调用保持原参数、日志级别和业务分支不变；加入导入后，调用位移为 `:552`、`:561`、`:674`，均解析到 `MediaTools.Core.Logging.AppLog`。原有限定调用位移为 `:733`。

2. `tools/verify_sorter_threefix.py:235-248` 只修正校验夹具与现行三修策略的冲突：现行链会先做元数据探测，夹具改为传入不存在的 ffprobe，固定验证探测不可用时的人工回退；内容检测仍禁止调用。没有改产品分类逻辑。

   原/后 `check(...)` 调用行均为 18 行、消息相同，未删改断言；证据为 `docs/evidence-xc-mediatools3-1126-c4/assertion-preservation.json`。夹具改动前备份和差异见 `backups/pre-edit/verify_sorter_threefix.py`、`verify-sorter-threefix-harness.diff`。

未修改 `SorterService.cs`、老板键相关文件、Python 分类逻辑或其他产品文件。最终范围证据见 `git-scope-readonly.json`。

## 静态证明修复后的引用链

`docs/evidence-xc-mediatools3-1126-c4/final-static-proof.json` 记录：

`MainWindow.cs:15 using MediaTools.Core.Logging` → `MediaTools.App.csproj:37 ProjectReference` → `MediaTools.Core/Logging/AppLog.cs:11 public static class AppLog`。

修复后裸调用为 `MainWindow.cs:552、561、674`，均在该 using 作用域内可达真实定义。修复后 `MainWindow.cs` SHA-256 为 `1282aaca99d7660b9f21caa8eb8b482e41ce14f707b3453765c3dbaffadc87fc`。

## 四项校验与 smoke

| 校验 | 实际结果 | 证据 |
|---|---:|---|
| `python3 -B tools/verify_recognition_static.py --phase all` | RC0，173/173 | `static-all-final.stdout.log` |
| `python3 -B tools/verify_sorter_c2.py` | RC0，15/15 | `c2-final.stdout.log`、`c2-archive-smoke.json` |
| `python3 -B tools/verify_sorter_c3.py smoke` | RC0，25/25 | `c3-smoke-final.stdout.log`、`c3-functional-smoke.json` |
| `python3 -B tools/verify_sorter_threefix.py --phase smoke` | RC0，25/25 | `threefix-smoke-final.stdout.log`、`threefix-functional-smoke.json` |

另：`python3 -m py_compile -q tools/verify_sorter_threefix.py` 通过；`git diff --check` RC0。三修 smoke 的 25 项数字来自最终 JSON，不是只数 stdout 行。

## 构建边界

本 VM 没有 `dotnet`（证据：`build-boundary.txt`），因此没有运行 `dotnet build MediaTools.sln -c Release`，也没有声称构建通过。办公室电脑上的真实 Release 编译由王姐执行；本单结论仅为静态层面已修复，待真编译复测。

## 残留与未查明项

- 三修 r4 已知的 `synthetic-6483` 准确模式启发式假一致仍未处理；它是既有识别算法残留，与本次 AppLog 构建修复无关，不能据本单宣称方向识别全部正确。
- 任务所述 IDE0051（`SorterService.cs` 的 `ReadValue`、`CountReport`、`FindLatestReport`）未处理，符合本单范围。
- 真正的 C# 编译错误是否全部消失，须以办公室电脑 Release 构建结果为准；本 VM 无法查明。

## 花费

本环境未提供可核验的单次计费读数，未编造数字。

## 记忆写回

本单任务书限定只写工作树与 c4 证据目录，未越界写 `~/workspace/fish/member-memory/codex.md` 或公共状态板。新增交接事实已完整写入本交付和 `docs/evidence-xc-mediatools3-1126-c4/`：`MainWindow.cs` 的日志 using 缺失、AppLog 引用链、threefix 夹具兼容性处理、四项最终校验数字及 dotnet 缺失边界。

## 证据目录

全部本单新增证据位于 `docs/evidence-xc-mediatools3-1126-c4/`，包括改前定位、改前备份哈希、修复后引用链、四项最终校验日志、结果 JSON、范围核对和构建边界说明。
