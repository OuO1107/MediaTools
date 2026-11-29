# tid-xc-winui-ingestskip-1129r5

2026-11-29 11:23（Asia/Shanghai）。收卡台八条要求的最终复跑、审计和提交证据；未真机构建。

## 重复验证（从当前 worktree 执行）

```sh
python3 -I winui/evidence/tid-xc-winui-ingestskip-1129r5/run_checks.py --mode service
python3 -I winui/evidence/tid-xc-winui-ingestskip-1129r5/run_checks.py --mode service --skip-legacy
python3 -I winui/evidence/tid-xc-winui-ingestskip-1129r5/run_checks.py --mode ui-types
python3 -I winui/evidence/tid-xc-winui-ingestskip-1129r5/final_audit.py
python3 -I winui/evidence/tid-xc-winui-ingestskip-1129r5/verify_final.py --phase after-commit
```

不调用 MSBuild/restore/build；使用现有 .tools SDK 和固定 WinUI 引用，仅局部 csc。服务总入口当前退出码 2，含 Windows 阻项/旧断言未通过；不是失败被隐藏或全绿。类型检查退出码 0。

## 最终结果

- 两次完整本轮：每次 16 PASS、0 FAIL、1 BLOCKED_WINDOWS，1665 断言，结果及断言数稳定。
- 原样旧 22 组：17 PASS、5 未通过并分类为旧断言/旧夹具口径冲突，0 额外失败。旧断言未改。
- 十件生产源码从 r4 到 r5 零变化；402 件既有工作树文件哈希不变。源码、引用和备份逐件核对。
- 首次失败与定向红绿结果均保留，不只归档通过的轮次。唯一测试修正见 fixture-only-fix.patch。
- 审查与限制见 REVIEW.md；八条逐项交付见 /home/hatch/workspace/fish/DELIVERY-xc-winui-ingestskip-1129r5.md。

r4 原留档保持不动。r2 六件原始备份、r4 十件半成品备份与 r4 冻结哈希用途不同。Windows 真机、XAML 编译/布局截图、真实卡读数、真实素材解码与新分类副本完整撤销须另验；不以合成文件夹具冒充实卡。

.deja 忽略，不作为任何门禁。既有范围外 .gitignore、骨架和历史未跟踪材料不顺带提交；本次提交范围及哈希见 GIT-RESULT.md。
