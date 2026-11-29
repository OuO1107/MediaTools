# 四线对账合并（续）· r3 交付

**状态：源码对账合入和本轮复跑已办完，待王姐验收；不是 Windows 最终验收通过。**

- 任务：`tid-xc-winui-reconcile-1129r3`；日期：2026-11-29（Asia/Shanghai，+08:00）。
- 工作树：`/home/hatch/workspace/fish/wt-mediatools-winui`；分支：`feat/winui-1127`。
- 源码及主要证据提交：`2892249`，`feat(winui): tid-xc-winui-reconcile-1129r3 四线对账合入恢复成果`。只本地提交，未合主线、未推送。
- 本轮产品变化 **30 件＝26 件直取＋3 件手合＋1 件 r3 扩围协调器接缝**。来源逐字节核对，图外生产变化 **0**；三个来源副本变化均 **0**。
- 本轮证据根 `winui/evidence/tid-xc-winui-reconcile-1129r3/`，以下称 `E`。详细清单/来源及前后 SHA-256：`E/file-plan.json`、`E/integration-source.json`、`E/copy-results.json`。
- 状态板仍为启动器登记的「已接活」。本单可写范围不含状态板/journal，由王姐侧推进「待验收」；未越界写板。

## 一、逐件来源

源路径均为以下来源根目录加表内相对路径，目标为主树同路径。`file-plan.json` 逐件记录完整绝对来源及哈希。不是把三个副本整树覆盖。

| 来源根 | 文件（相对项目根） | 动作 |
|---|---|---|
| `wt-bosskey` | `winui/src/MediaTools.WinUI/Pages/BossKeyPage.xaml` | 直取 |
| `wt-bosskey` | `winui/src/MediaTools.WinUI/Pages/BossKeyPage.xaml.cs` | 直取 |
| `wt-bosskey` | `winui/src/MediaTools.Windows/BossKeyController.cs` | 直取 |
| `wt-bosskey` | `winui/src/MediaTools.Windows/BossKeyNative.cs` | 直取 |
| `wt-bosskey` | `winui/src/MediaTools.Windows/BossKeyPreferences.cs` | 直取 |
| `wt-bosskey` | `winui/src/MediaTools.Windows/BossKeyProtocol.cs` | 直取 |
| `wt-bosskey` | `winui/src/MediaTools.Windows/BossKeySession.cs` | 直取 |
| `wt-bosskey` | `winui/src/MediaTools.BossKeyAgent/BossKeyAgentLoop.cs` | Agent 围栏内唯一差异，直取 |
| `wt-settings` | `winui/src/MediaTools.WinUI/AccentResources.cs` | 新增 |
| `wt-settings` | `winui/src/MediaTools.WinUI/Settings/AccentColorSettings.cs` | 新增 |
| `wt-settings` | `winui/src/MediaTools.WinUI/Settings/ShellBehavior.cs` | 新增 |
| `wt-settings` | `winui/src/MediaTools.WinUI/Settings/StartupRegistration.cs` | 新增 |
| `wt-settings` | `winui/src/MediaTools.WinUI/TrayApplicationIcon.cs` | 新增 |
| `wt-settings` | `winui/tests/SettingsRestoreSelfTest.cs` | 新增，含 r5 最终 userId 修正 |
| `wt-settings` | `winui/tools/run_settings_restore_checks.py` | 新增 |
| `wt-settings` | `winui/src/MediaTools.WinUI/App.xaml.cs` | 直取 |
| `wt-settings` | `winui/src/MediaTools.WinUI/MainWindow.xaml.cs` | 直取，保留源 CRLF |
| `wt-settings` | `winui/src/MediaTools.WinUI/MediaTools.WinUI.csproj` | 直取 |
| `wt-settings` | `winui/src/MediaTools.WinUI/Pages/SettingsPage.xaml` | 直取 |
| `wt-settings` | `winui/src/MediaTools.WinUI/Pages/SettingsPage.xaml.cs` | 直取 |
| `wt-settings` | `winui/tools/run_settings_selftest.py` | 直取 |
| `wt-sorttl` | `winui/src/MediaTools.WinUI/Pages/SorterPage.xaml` | 直取 |
| `wt-sorttl` | `winui/src/MediaTools.WinUI/Pages/SorterPageSupport.cs` | 直取 |
| `wt-sorttl` | `winui/src/MediaTools.WinUI/Pages/TimelinePage.xaml` | 直取 |
| `wt-sorttl` | `winui/src/MediaTools.WinUI/Pages/TimelinePage.xaml.cs` | 直取 |
| `wt-sorttl` | `winui/src/MediaTools.WinUI/Pages/TimelinePageSupport.cs` | 直取 |
| 主树＋`wt-settings` | `winui/src/MediaTools.WinUI/Settings/WinUiSettings.cs` | 以主树为底手合 |
| 主树＋`wt-sorttl` | `winui/src/MediaTools.WinUI/Pages/SorterPage.xaml.cs` | 以主树为底手合 |
| 主树＋`wt-sorttl` | `src/MediaTools.Modules/Sorter/SorterService.cs` | 仅 LastReportPath 增量 |
| 主树 r3 扩围 | `winui/src/MediaTools.WinUI/Ingest/IngestTaskCoordinator.cs` | 仅接收本批服务实例的重载及原入口转调 |

### 相同件、忽略项与未搬范围

- BossKeyAgent 围栏逐件核过：`Program.cs`、`MediaTools.BossKeyAgent.csproj`、`app.manifest` 均与主树相同；`winui/tests/BossKeySelfTest.cs` 也相同，均不重复搬、不纳本单新增产品清单。老板键 r3/r5 的证据内 C# 自测按原字节复制至 `E/bosskey317/`，用于本轮 317 项复验，来源见 `runner-provenance.json` 及沿用 r2 准备记录。
- 老板键最终交付采用订正后的 `DELIVERY-xc-winui-bosskeyfix-1129r5.md`，未把 restore 近似文件名当依据。
- 设置副本 `winui/.gitignore` 只有 `.deja` 辅助规则差异，没有设置功能忽略项，未搬。主树该文件不变；根 `.gitignore` 的 r1 三行 `.deja` 规则保留，**未纳本单提交**。
- 副本的图外 Ingest、CardIngestService、收卡测试、SorterService 白名单回退等过期差异一律未搬；没有改过滤逻辑、撤销算法或清单格式，没有改各线旧证据目录。

## 二、三处手合及协调器接缝自证

### 1. WinUiSettings：两线字段互保

主树原有 `IngestCopyXml`、`IngestCopyAndSort` 的默认值及 `Copy()` 保留；补入 `FollowAccentColor`、`CustomAccentColor`、Startup、Tools、未知扩展段以及原设置线 Normalize/Copy 逻辑。

自证：去掉两个收卡字段和两行 Copy，结果与 `wt-settings` 最终文件逐字相同；实际设置补测 **14/14**，覆盖默认、持久化重读、主题写回、反向切换、Startup/Tools 独立副本、未知段保留和 JSON 原生布尔类型。证据：`E/integration-source.json`、`E/seams-20261129-140623-484793/report.json`。

### 2. SorterPage：预扫描/CSV 与共享生命周期并存

- 保留 `_tasks`、共享 Revision/最近清单同步、`_tasks.IsMutating` 锁条件；加入扫描状态/签名失效、报告打开锁及两种 CSV 入口。
- 仅一次性消费 `_scanService`；把该实例传给 `_tasks.SortAsync(sorter, ...)`，没有把源页的裸 `sorter.Run` 搬回来绕协调器。
- 页面日志回调同时写有界显示和完整日志 CSV；成功与异常都只取本批 `sorter.LastReportPath`，不猜最新报告。
- CSV 收尾出错仍在 finally 中同步共享清单、保存最近路径、结束页面操作。
- 撤销方法除新增“作废扫描”一行外与主树原方法逐字相同，保留对话框后 Revision 二次核验、写租约取消/等待读流及 Remember。
- 共享 Revision 变化作废扫描，扫描结束补同步忙时漏过的共享通知。扫描本身沿用源线只读服务入口，**未新增可抢占读租约**，不冒称新增了该能力；Run 仍重枚举/重核源状态。

### 3. SorterService：只加 LastReportPath

只新增 **5 行＝一行注释＋属性＋三处赋值**：Run 开始清空、Run 返回后且 Finish 前保存、准确模式 RESULT 报告到达时立即保存。移除这五行即与主树改前逐字相同。`onlyFiles` 全部白名单链完整保留，空集合仍是零项，不退成全量。

### 4. r3 唯一扩围：IngestTaskCoordinator

原入口仅新建服务后转调；新重载接收页面本批 SorterService。新重载的原业务方法体逐字保留，包括检查点、清单关联/错误检查、最终候选路径、异常时清单关联和 Recent/Revision；MutateAsync、VerifyAsync 原实现逐字未动。没有另建服务、清缓存或复制登记逻辑。

自证合计：**12/12 项逐段源码等价核对**；另有 **18/18 项真实接缝补测**：稳定视频预扫描经新重载真实命中缓存、本批报告/清单在同一实例可读、原入口空白名单零项、收卡清单关联/最终位置、Recent/Revision、报告生成后注入异常仍释放写租约并保留本批路径。此补测不是 UI 运行验收。

## 三、四套合后主树复跑结果

完整聚合：`E/test-summary.json`；原报告、命令、返回码、源/引用哈希及原始输出均在 E。**265 件本轮编译输入/引用在汇总时再次核对无漂移**，不是沿用副本旧通过结论。

| 项目 | 本轮结果 | 原报告相对 E |
|---|---|---|
| 老板键 | **317/317**；原 275＋r5 42，全部正向和既有负控符合预期；平台/UI 局部类型过 | `bosskey317/RUN-ALL-20261129-135401-339763.json` |
| 设置恢复＋持久化 | **127＋54**，入口、独立写/读进程均 rc=0 | `runs-settings/production-20261129-135614-255448/report.json` |
| 整理恢复＋Sorter | **48/48＋60/60**；CSV 同源完整日志 138 行、并发 1000 行、报告副本 SHA 相同 | `check-20261129-135637-444902/report.json` |
| Timeline | 原样旧文案断言 **rc=-6**，如实留证；隔离适配一条后 **54/54**，另18项补测过 | `extra-check-20261129-135747-413491/report.json` |
| 整理转换 review 边界 | 3项真实边界 `failures=0`；7项页面源码合同过，非 UI 运行 | `review-green-20261129-135824-651294/report.json` |
| 收卡本轮 | **16 PASS、1665 断言、0 FAIL、1 BLOCKED_WINDOWS**；总入口 rc=2，不称全绿 | `runs/service-20261129-135835-044961/report.json` |
| 收卡旧22组 | **17 PASS＋5旧失效断言，0额外失败**；旧断言原样未改，不计通过 | 同上及 `legacy-classified.json` |
| 合后 WinUI ui-types | settings 入口及 ingest 入口均 **rc=0**；使用主树全部当前类型及真实 SDK/托盘引用 | `runs-settings/ui-types-20261129-135305-957059/report.json`、`runs/ui-types-20261129-140059-138894/report.json` |
| 本单互保/协调器补测 | **14＋18**，两套编译/运行 rc=0 | `seams-20261129-140623-484793/report.json` |
| 本单证据脚本类型 | 8份新脚本 pyright **0 errors / warnings / informations** | `evidence-drivers-final-pyright.txt` |

**Timeline 口径：**仅在 evidence 中把 `PythonLocationHint.Contains("尚无手动指定")` 改为 `Contains("外部工具")`；原 `winui/tests/TimelinePageSupportSelfTest.cs` 字节未改。54 永远指隔离适配版。

**收卡口径：**Windows 阻项为撤销新建分类副本所需 kernel32 删除原语。旧5项分别为 XML 默认照拷两项、各目的地落清单一项、以新版 v4 删元数据冒充 v3 迁移夹具一项、自有记录被要求永不更新一项。原失败信息逐条保留，不改断言凑数。

复跑命令（均从本工作树使用，输入/产物已隔离）：

```sh
E=winui/evidence/tid-xc-winui-reconcile-1129r3
python3 -I "$E/run_suites.py"
python3 -I "$E/run_seams.py"
python3 -I "$E/verify_integration.py"
python3 -I "$E/summarize.py"
python3 -I "$E/reconcile.py" audit --label <新的标签>
```

已封存的运行日志不覆盖；如需重跑聚合入口，使用同级新的本轮目录/运行标签。生产正式 runner 按源字节保留；本轮只适配隔离路径、现成引用/完整事件生成器、合后模型和新围栏，不回写各线历史证据。

## 四、审计、过程失败与未验边界

- r2 29件计划的来源/目标/22件备份核准，7件新增在开工时不存在；复用备份、不重备。新增协调器备份及 SHA 见 `E/preflight.json`。
- 暂存前 `status-pre-stage.txt` 逐件与文件计划核对；`audit-pre-stage.json`、`audit-staged.json`、`audit-before-commit.json` 均为30件产品变化、图外0、三个副本变化0。源码提交197件＝30件产品＋167件本轮可审阅证据；未把素材、DLL、运行HOME/cache和旧未跟踪骨架混入提交。
- 首次暂存因既有规则忽略日志/备份而部分加入。已检查实际158件、缺31件、图外0，再仅对核准证据显式 `git add -f`，未改忽略配置。失败清单 `stage-attempt-01.json`。
- 全暂存 `git diff --cached --check` 返回2：直取 MainWindow 源 CRLF、diff 的空白上下文、色值边界用例原始输出含尾空格。保留来源原字节，不修改配置压掉报错；四处手工源码单独该检查 rc=0。两份完整输出在 E。
- 接缝补测前三次失败均保留：①借用已被原测试整理的源夹具路径不存在；②夹具未预建目的地根，被生产服务正确拒绝；③新拷文件不到两秒，正确不进入会话缓存。只修本单夹具生成/前置目录/稳定源时间，不改生产和原套断言。最终同入口真实运行通过；失败报告、改前备份和哈希均在 E。
- Windows 正式构建/项目还原/XAML 编译 **未跑**。原生 UI/截图、DPI、托盘显形/Explorer 重启、热键/真实 HWND/PID/COM/helper/UAC、计划任务实际注册/登录拉起、真实卡吞吐、Windows 两日期组扫描、CSV Shell 打开、准确模式 Python 真实搬运及剪映/达芬奇导入 **未验**；均归王姐整包验。
- 既有主树本来有大量未跟踪骨架与历史证据；没有声称整个工作树干净。本单只认相对开工快照的30件产品变化及本轮证据。

## 五、记忆写回与交接

长期成员记忆、全局 WORKLOG、状态板/journal 均在写围栏外，**未改**。本单新事实就地写入 `E/CHECK-NOTES.md`：稳定文件两秒缓存边界、协调器同实例重载的原方法体保留、原样/适配版 Timeline 与收卡阻项口径、围栏暂存保留源 CRLF。请王姐在授权侧按需写回长期记忆并更新状态板。

成果在 `feat/winui-1127`，源码提交 `2892249`；提交后核对及双轴评审另归档本轮证据。未向 master 合并、未推送。

还没合并
