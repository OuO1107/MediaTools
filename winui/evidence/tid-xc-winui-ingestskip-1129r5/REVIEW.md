# 收卡台跳附带文件 · 最终核对

任务：tid-xc-winui-ingestskip-1129r5。记录：2026-11-29 11:23（Asia/Shanghai）。基线：feat/winui-1127@70614c0。

## 结论与边界

沿用 r4 十件生产源码，逐件 SHA-256 与 r4 source-freeze.json 一致。r5 不改生产实现，只修一个自测夹具文件名、完成复跑和提交审计。未真机构建；不把 Linux 局部 csc、合成素材或 XML 解析当成 Windows 界面验收。

## Standards 沿用核对

- r4 REVIEW.md 的 P1/P2 修复保留；最终两次运行均覆盖手动整理补拷归属、按 StartedAt 取最新/损坏报错、写锁排队取消不误标 SortHandled。
- 原 SortManifestSession.cs、SortUndoService.cs 与 70614c0 字节一致。SorterPage 对 r2 原件的差异仅共用任务互斥、进度/最近批次和撤销接线；SorterService 仅增加白名单并贯通两种整理路径。
- r2 六件原始备份、r4 十件接手备份逐件核哈希。范围外既有工作树文件 402 件与 r5 开工快照一致（其中包括本单十件源码）；没有顺带改根 .gitignore 或其他未跟踪骨架。
- .deja 忽略，不参与任何验证或门禁。状态板、journal、WORKLOG 和成员记忆只读，由王姐推进。

## Spec 最终核对（r4 的阶段留档不回写）

1. 指定 PRIVATE/M4ROOT/THMBNL 内 JPG 在枚举阶段过滤；别处 JPG 和该位置 ARW 保留。
2. XML 页内默认关，勾上照拷；设置跨实例正反切换持久化。
3. 保留清单和拷贝/校验分母排除跳过项；XML、缩略图、系统三类计数持久化并显示汇总。
4. 四处系统路径按位置排除；同后缀、相似名字和其他位置保留。
5. 合成参考卡 195 视频 + 105 照片 = 300 项；源卡路径和哈希未改。显式目的地不改位置。
6. 原文件名平铺；同名及已有目标冲突不覆盖，有独立冲突用例。
7. 纯拷不算哈希不读回；共用设置启动快照 → 本轮白名单整理 → 真实最终位置校验。旧素材位置/哈希不变；分类件和归置件分别篡改均被发现。校验不写整理记录；共用写任务先取消/排空校验流，再调用原撤销服务。完整删除新建分类副本的撤销仍待 Windows。
8. 收卡记录只在 settings.json 同域 Ingest 子目录，素材目录无收卡记录；跨服务实例重开可读；完成屏按源码仅列 Corrupt 坏项，其余为汇总、打开文件夹和去整理。整理原清单/撤销算法不变。

## 自测红绿过程与最终证据

首轮完整自测 15 通过、1 失败、1 Windows 阻项。定向复现同样失败：缩略图夹具里两个 raw.ARW 在平铺后冲突，而该用例要求全部六项成功。实际 SkippedThumbnails=2、Files.Count=6、CopiedCount=5；生产行为符合第六条。

只把 PRIVATE/M4ROOT/THMBNL/raw.ARW 改名为 thumbnail-location-raw.ARW，所有断言不改，独立 FlatConflicts 用例保留。fixture-only-fix.patch、fixture-diagnosis.json 和改前备份保存完整证据。定向复验通过。

- 全套：runs/service-20261129-111738-590922/report.json。
- 独立重复本轮：runs/service-20261129-111742-650109/report.json。
- 两次均为本轮 17 项：16 PASS、0 FAIL、1 BLOCKED_WINDOWS；每次 1665 断言，逐项结果及断言数相同，输入零漂移。
- 类型：runs/ui-types-20261129-111320-444246/report.json，真实 SDK/WinUI 引用 csc，警告视为错误，退出码 0。只补 XAML 命名字段，不执行原生 XAML 编译。
- 静态审计 audit.json：10 项通过。verify_final.py 复核源码、引用、备份、旧证据、暂存/提交内容，不只相信历史结论字符串。

## 未通过不隐去

服务总入口退出码 2，结论 INCOMPLETE_WINDOWS_BLOCKED_OR_LEGACY_OBSOLETE，不是全绿。

1. Windows 阻项：已真实调用原撤销服务并验证取消/排空读流、恢复归置原件；删除本轮新建分类副本依赖 kernel32，Linux 保留 Pending 原证据，未替身删除。
2. 原样旧 22 组：17 PASS，5 项未通过，未修改旧断言，仅三处构造器注入隔离数据域。失败分类沿用 r4 的精确用例名与错误消息：两项要求默认拷 XML；一项要求每个素材目录落收卡清单；一项生成新版 Version=4 后删元数据却仍按旧版3迁移预期；一项把本应用自有可更新记录当外部历史导入、要求后续永不更新。报告保留原 FAIL、错误全文及分类，未把五项记为 PASS。

未运行 MSBuild、restore、全量构建、Windows WinUI/XAML 构建、界面与截图、真实源卡及真实素材解码。方案 A 来源：王姐按主人睡前委托拍板；军师通道两次返回错位、不可用。
