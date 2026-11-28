# 逻辑交互修复批（tid-xc-winui-fixbatch-1128）

**状态：部分修复交付，第三项两路卡住待真机复现；未真机构建。** 2026-11-28 22:05 +08:00。

源码已实际修改。不是七项全部验收通过。标题栏拖窗口、整理页从Explorer拖文件夹仍未定位到已证根因，不能报修好。其余改动已做下面列出的本地轻量自检，深浅主题实显及Windows交互均未验。

工作树 `/home/hatch/workspace/fish/wt-mediatools-winui`，分支 `feat/winui-1127`。未MSBuild/restore/build/publish、未安装、未推送、未合并。

## 逐条交付

| 编号 | 改法与实际边界 | 自检 |
| --- | --- | --- |
| 一 | 新增界面层阶段进度：快速识别0–40、搬运及既有核验40–95、报告/清单收尾<100；准确模式按预检/内容识别/搬运/核验/清理映射。按真实n/total推进，未知阶段用不定条，不按时间造进度；仅Run含清单收尾成功返回才100。阶段权重不是耗时或字节百分比。 | 同一回放改前62/62识别=100、改后=40；60项Support断言含准确/快速事件、迟到回调、未知阶段、最后收尾。 |
| 二 | 统一等待/运行/成功/失败/停止/撤销显示；新批隐藏旧结果，运行不留“暂无清单”；服务成功优先于晚到取消，收到停止请求则不自动打开。成功不重复拼服务摘要；清单失败后再改选项会补存最新索引。 | 改前“复制167”出现2次、改后1次；终态与分类回归通过。真实页显示仍未验。 |
| 三 | **收卡缺口已补**：原页面无Drop，只落外壳S0假接收；新增单文件夹目的地接线，明确“拖入文件夹设为拷入目的地”，不改来源卡、不自动开工。删除S0“仅验证”假成功。**标题栏与整理页仍卡住**：已有单次SetTitleBar和整理页标准拖放接线，Linux不能复现Windows命中/外部投放；未无证添加区域覆盖、WM_DROPFILES、UIPI绕过或服务改动。 | 定位→源码基线契约红→页面补线后13/13与模拟29组绿；这不是Explorer或标题栏物理复现。两路现场问题需王姐按WINDOWS-CHECKLIST补环境/权限/落点复现，不能结案。 |
| 四 | 整理模式、分组、并发、抽帧、核验后删除原件五个真控件上整理页；撤只读“当前选项”。设置页不拆卡。共用原SettingsService，返回缓存页读取新值，当前任务用启动副本；整数校验/落盘失败回滚。另明确快速模式开删除选项仍不执行删除，这是旧服务语义，不改服务。 | 唯一存储/最新快照源码合同通过；持久化54项及独立写读进程通过；两页真实导航互通未验。 |
| 五 | 复制成功用原生TitleLarge大数字，四类识别比例带+图例计数/比例；Review素材不塞入四类分母，识别数不伪装复制数；跳过/需确认仅>0时警示，其他异常也可见。路径/逐文件原因/报告进入折叠区，一键撤销及原生确认保留。深浅/高对比独立画刷。 | 分类与Review图片回归、主题字典可达性检查通过；配色深浅均PASS，浅色方版对底2.74:1由可见文字/数字明细补充。没有本次渲染截图。 |
| 六 | 仅删除TitleBar.IconSource，标题栏留真汉堡Button及“素材工作台”；exe/任务栏图标资产不动，r4三方法逐字不变。 | 13/13源码合同、图标资产/材料/主题保护哈希通过；实际窗口未验。 |
| 七 | 两页各自默认选中的“完成后打开输出目录”，新宿主顶层独立bool，沿用既有JSON存储；不改业务SorterOptions。整理成功且无取消请求打开本次root；收卡AllVerified且无取消才打开实际Directories，跨日去重、全过程持打开锁。失败显示可见错误，不改文件任务结果。 | 两个开关独立保存及新进程读回通过；收卡29组含未勾选、晚取消、各非Verified状态、跨日与打开失败；真实Explorer启动未验。 |

## 证据与命令

证据根：`winui/evidence/tid-xc-winui-fixbatch-1128/`。

- `python3 -I -B winui/tools/replay_fixbatch_repro.py --baseline`：预期rc1，两个用户症状均红；不带参数rc0。`repro-before-20261128-214711-020058.json`与`repro-after-20261128-220008-419521.json`。回放执行真实Support，不执行WinUI的ShowResult，不能当界面验收。
- `python3 -I -B winui/tools/run_sorter_selftest.py`：**60项PASS**；`support-final.txt`，原入口JSON已复制到本任务证据索引。
- `python3 -I -B winui/tools/run_settings_selftest.py`：**54项PASS＋独立进程读回**；`settings-final.txt`。
- `python3 -I -B winui/tools/run_fixbatch_checks.py --mode ui-types`：**rc0**；`types-final.txt`→`ui-types-20261128-220229-465407.json`。固定真实WinUI 2.7/Windows SDK投影，字段和事件含Checked/Unchecked。属于C#源码闭包局部编译，含未改依赖，不是单TU；不是XAML或产品构建。
- `python3 -I -B winui/tools/tid-xc-winui-fixbatch-1128/drag-and-ingest/verify_drag_and_ingest.py --mode source`：**13/13**；`--mode behavior`：**29组模拟页面边界＋真实设置IO**。主线程亲跑，两份result.json也复制到本任务证据。分项`--mode api`真实引用rc0，错名负控CS1061见`drag-and-ingest.md`。
- 四个新增Python检查工具pyright：**0 errors / 0 warnings**。配色验证日志、机械XAML检测`[]`已保存，不把.deja或检测器作门禁。
- `python3 -I -B winui/tools/package_fixbatch_delta.py`：改前备份76/76校验，**10件改动补丁git apply --check＋夹具应用后SHA256逐件相同**；见`patch-check.json`、`changed-files.json`。首轮CRLF被read_text规范化导致检查失败，确认未应用后改为保留原始字节，失败原因如实留档。

初轮自检曾发现并修复StackPanel不支持IsEnabled（改原生ContentControl）、临时脚本类型错误。施工中途csc失败记录保留，没有删掉伪装全绿。双轴审查及处理见`REVIEW.md`。

## 旧门禁与不动边界

- 旧Sorter静态规则强制OptionsText，与本单撤只读行直接冲突，原样失败已留`legacy-sorter.txt`；没有偷改旧门禁。
- 旧Settings规则要求开工前就已删除的短模式教程，本单SettingsPage两件字节未改，原样失败留`legacy-settings.txt`。
- 11件保护文件SHA一致：设置页、设置存储、时间线、App主题链、收卡服务、exe图标及Directory.Build.props，见`protected-files.json`；旧Core/Sorter/Python源码git diff为空。Mica、r4及LeftHeader真Button无回退。
- 76件改前备份在`winui/backups/tid-xc-winui-fixbatch-1128/baseline/`，校验表另存本任务证据。备份与二进制不进入提交。

## 卡点与验收移交

需要王姐在既有Windows环境按`WINDOWS-CHECKLIST.md`操作：先复现标题栏拖动和整理页Explorer投放，记录进程权限、DPI、具体落点与事件是否到达；再验收收卡投放、两主题/窄窗布局、两页设置互通、真实快/准确任务、失败/取消/撤销、默认打开及重启保存。**目前没有本次真机截图；未真机构建。** 不以静态合同、局部编译或模拟API替代真机证据。

## 状态、留档与记忆写回

板上本单仍为“已接活”。本单可写范围不含STATUS-JOURNAL/TASK-STATUS、全局WORKLOG及成员记忆，未越权修改；请王姐据交件推进“待验收/第三项卡点”。

项目内新增IMPLEMENTATION、SPEC、REVIEW、WINDOWS-CHECKLIST及分项报告留档。记忆写回：全局未写；可供王姐同步的已证事实为“收卡原先仅S0回执无页面Drop”“TitleBar已单次SetTitleBar，不应无证覆盖区域”“Python报告回调在写完之后，删除后无额外verify”“CRLF补丁须保原始字节”。未验的现场原因不写成事实。

## Git成果归属

开工时`git ls-files winui`为0，既有WinUI整树与前单成果全未跟踪。为避免把前单代码冒充本单提交，本次仅提交本单**10件源码/自测增量补丁、可复用验证工具及证据**；实际修改后的10件原生源码仍在上述工作树，未将整棵前单WinUI树擅自纳入版本。增量以本单改前76件备份为基准，已复演哈希一致；不是一份可独立构建的WinUI基线。最终提交号见本任务证据根GIT-RESULT.md及最终回执。

还没合并
