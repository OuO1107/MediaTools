# r9 结单核对留档

- 任务：`tid-xc-winui-ingestfix-1129r9`；2026-11-29，Asia/Shanghai；分支 `feat/winui-1127`。
- 结论：三件继承源码未再改写。r8 最终 service、legacy、ui-types 与当前源码哈希一致，不重跑；定点补跑过期正负控，并生成当前哈希的最终审计。
- 最终选择清单：`selected-evidence.json`。服务为 22 用例、280 断言、六类跨进程重开全过；旧安全回归 46 断言通过；页面局部 Roslyn 类型检查通过。
- r8 的 `audit-20261129-084017-244158.json` 虽记录 572 项通过，但服务 SHA 为 `c6c75a66f60123454e8afc147a450208f3214439086b53a4f27960e8cfee73aa`，不是最终服务 SHA `f7fc2662fe65b413e874ea3de1b901db046fd8f28c2bd97f79d681077b38307e`。旧正负控同样过期，不能据此结单。
- 本轮只补 `run_checks.py --mode controls --control all`。新汇总 `../tid-xc-winui-ingestfix-1129r8/controls-all-20261129-090519-619052.json`：六项正负控均符合预期；不以编译失败或无关失败冒充负控检出。
- 新审计 `../tid-xc-winui-ingestfix-1129r8/audit-20261129-090743-526443.json`：`PASS_NON_WINDOWS_ONLY`，572/572，无失败；30 件非收卡源码未变。
- 坏副本负控：`../tid-xc-winui-ingestfix-1129r8/artifacts/controls-20261129-090519-619052/badfile-negative/report.json`。局部编译和指定用例均 rc=0；strace 观察 Source/Destination/CorruptBackup 读取打开数为 1/1/1，纯拷门禁拒绝。正控为 1/0/0。
- 末项取消负控：同组 `cancel-negative/report.json`。局部编译 rc=0，真实服务 rc=1，精确命中“最后正式文件发布后取消必须仍记录 CopyFinished/AllCopied”；对应正控通过。
- 打开次数证据补强：同组 `opens-positive/report.json` 与 `opens-negative/report.json` 对四个源文件逐一观测 1 次与 2 次，不依赖可合并的 IN_OPEN 事件数。
- 提交前精确核对 177 件候选文件、总计约 3 MB；三件生产源码单独运行 `git diff --cached --check`。不提交约 1.2 GB 的全部 r8 夹具媒体/二进制；`.deja` 忽略且不作门禁。
- 暂存核对曾因 Git 默认转义中文路径触发文件清单断言；已改用 NUL 分隔并核对文件集完全一致。提交核对脚本修改前备份和 SHA 在 `backups/before-nul-fix.json`。原样归档的 CRLF 快照与负控 patch 会触发全目录空白告警；保留原字节，不改配置，不把原始证据当新生产代码规范化。
- 运行日志：`controls-rerun.log`、`final-audit.log`；最终源码/证据文件清单与哈希：`commit-files.json`；提交后三方核对：`check_commit.py` 输出的 `postcommit-*.json`。
- 未验：Windows/WinUI/XAML/MSBuild 构建、Windows 原生界面及截图、真实卡/读卡器/热拔插、真实磁盘与冷盘吞吐、Windows 元数据与文件系统行为；不声称获得原生低 I/O 优先级保证。
- 未做：合并、推送、修改范围外 `.gitignore`、状态板、WORKLOG、全局/成员记忆。本单经验在本文件范围内留档；请王姐推进状态板登记及后续独验。
