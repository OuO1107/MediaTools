# 本单记忆候选与交接 · 2026-11-29（Asia/Shanghai）

本单不具备写全局状态板/journal/WORKLOG/成员记忆的授权，仅在本轮证据留档，交王姐按需接续。

## 新确认的项目事实

1. **Sorter 预扫描缓存需要同一实例，且源状态须稳定至少两秒。** `SorterService.TryMakeCacheKey` 对 `DateTime.UtcNow - SourceLastWriteUtcTicks < 2s` 明确不建缓存。本轮刚收卡复制后立即扫描的夹具不能证明缓存复用。最终夹具先固定拷贝目标为稳定时间，再由 `Scan → IngestTaskCoordinator.SortAsync(同一实例, ...)` 真实运行，`CacheHit` 为 true；未改生产规则。
2. **协调器不是仅互斥包装。** SortAsync 同时负责清单检查点/持久化、关联、最终候选路径、异常时 Recent/Revision 与 MutateAsync 收尾。r3 新入口保留旧调用、新建后转调；新重载整段原业务体逐字不变，页面不得裸 Run 或只包 MutateAsync 冒充等价。
3. **Settings 两线互保有可重复运行补测。** 合后 WinUiSettings 去掉两收卡属性和两条 Copy 即等于 wt-settings 最终版；14项实际保存/重读/反向写回验证与未知段保留，夹具 `SettingsReconcileSelfTest.cs`。
4. **自测口径不得压扁成全绿。** BossKey317、Settings127+54、Sorter48/60；Timeline原样旧文案断言rc=-6，54为隔离单条适配。Ingest16项/1665断言过，另1 Windows阻项；旧22组17过5失效，不能把总rc=2当成功0。
5. **直接来源字节优先于美化。** MainWindow来源CRLF会被默认git diffcheck标尾空白；patch空上下文、边界测试日志尾空格亦会命中。已保留原字节/原输出并披露；四手工生产源码该检查0。不动忽略配置；对精确审核的本轮日志/备份可显式add -f，不能广泛强加旧脏树。

## 明确未新增的能力

- 预扫描没有新增共享可抢占读租约；沿用源线只读服务。扫描期间共享Revision变化会补同步并作废缓存，Run仍重枚举核验，不把这说成扫描已获得写者取消/等待读流能力。
- 本轮局部csc/服务夹具不等于Windows构建、UI真实运行或截图通过。

## 本单实际结果

- 源码/主要证据提交 `2892249`，分支 `feat/winui-1127`，未推送、未向master合并。
- 30件产品变化，26来源直取＋3手合＋1扩围接缝；图外0，三副本变化0。
- 本单额外14＋18项接缝运行、12/12源码等价检查、265件编译输入/引用复核。
- 三次补测夹具失败和一次部分暂存均留原报告，不清理为“从未失败”；没有为凑断言改生产或各线原测试。
