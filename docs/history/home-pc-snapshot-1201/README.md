# home-pc-snapshot-1201 历史归档

归档时间：2026-12-06T18:18:42+08:00（北京时间）。

来源：快照提交 `22f1e5cb67b9fd7b6bb6b9f5f3eb66f0a2269eea`（简称 `22f1e5c`），原分支 `home-pc-snapshot-1201`。本次按 2026-12-06 批准的清单，从 Git blob 原始字节提取 14 项，完整保留原相对目录、原文件名及文件内容。没有从原锁定 evidence 目录复制或修改文件。

历史用途：**2026-11-29 启动崩溃诊断材料**，包含 Main 前启动钩子、子进程追踪包装、载荷构建、钩子边界夹具、程序集类型检查、历史说明及当时的诊断结果。

**仅供查阅，不接入构建。** 本目录未加入任何 `.csproj`，归档源码不参与生产编译；没有恢复旧实现，也没有修改生产代码。历史报告只反映 2026-11-29 当时的结论，不能当作当前产品状态或本次运行验收。原脚本包含旧目录与环境假设，本次未运行这些历史诊断程序。

## 原件清单

| 序号 | 相对原仓库根目录的路径 | 历史用途 |
| --- | --- | --- |
| 1 | `DELIVERY-xc-winui-reconcile-1129r2.md` | 旧四线对账的阻断交接，记录当时未完成状态，不是最终代码 |
| 2 | `winui/evidence/tid-xc-winui-startcrashfix-1129/build_preapp_payload.py` | 用现有SDK编译钩子载荷并生成SHA清单 |
| 3 | `winui/evidence/tid-xc-winui-startcrashfix-1129/EarlyHookFixture.cs` | 验证ModuleInitializer早于Main故障的红绿夹具 |
| 4 | `winui/evidence/tid-xc-winui-startcrashfix-1129/inspect_startup_types.py` | 驱动类型检查夹具编译与运行 |
| 5 | `winui/evidence/tid-xc-winui-startcrashfix-1129/InspectStartupTypes.cs` | 显式依赖下检查程序集类型与托盘注册链 |
| 6 | `winui/evidence/tid-xc-winui-startcrashfix-1129/Run-WithPreAppTrace.ps1` | 仅为子进程注入启动钩子及宿主追踪的包装器 |
| 7 | `winui/evidence/tid-xc-winui-startcrashfix-1129/StartupEarlyTrace.cs` | Main前.NET启动钩子，观察装载和异常，不改业务结果 |
| 8 | `winui/evidence/tid-xc-winui-startcrashfix-1129/verify_early_hook.py` | 编译并运行启动钩子边界夹具 |
| 9 | `winui/evidence/tid-xc-winui-startcrashfix-1129/README.md` | 解释Main前诊断用法、设计、历史结果与验收边界 |
| 10 | `winui/evidence/tid-xc-winui-startcrashfix-1129/WORK-NOTES.md` | 解释Main前诊断用法、设计、历史结果与验收边界 |
| 11 | `winui/evidence/tid-xc-winui-startcrashfix-1129/hook-check-20261129-184530-573168/report.json` | 钩子夹具结果、类型检查结果或载荷校验读数 |
| 12 | `winui/evidence/tid-xc-winui-startcrashfix-1129/payload/SHA256.json` | 钩子夹具结果、类型检查结果或载荷校验读数 |
| 13 | `winui/evidence/tid-xc-winui-startcrashfix-1129/types-20261129-184545-752362/dependencies.txt` | 钩子夹具结果、类型检查结果或载荷校验读数 |
| 14 | `winui/evidence/tid-xc-winui-startcrashfix-1129/types-20261129-184545-752362/report.json` | 钩子夹具结果、类型检查结果或载荷校验读数 |

## 字节校验

`SHA256SUMS.json` 逐项记录原路径、源 Git blob、原始字节数、SHA256 和历史用途。归档根目录的本说明、该清单、`.gitattributes`、`verify-archive.py` 是本次新增的说明和校验辅助文件，不计入 14 项历史原件。原诊断目录内的 `README.md`、`WORK-NOTES.md` 和 `payload/SHA256.json` 均保留原文；后者是旧载荷清单，不是本次归档校验表。本次没有归档可重建的 `StartupEarlyTrace.dll`。

在仓库中运行以下只读校验，可核对磁盘原件和指定提交中的归档 blob：

```powershell
python docs/history/home-pc-snapshot-1201/verify-archive.py --ref HEAD
```

若本地仍有来源提交对象，可增加 `--source`，重新直接对照快照 blob。新克隆可能没有已删除分支的来源对象；不加该参数时使用已保存的原始 SHA256 和 blob 身份校验。

`.gitattributes` 只作用于此归档目录，保持原件换行、BOM 与编码字节，不改变生产目录的 Git 属性。
