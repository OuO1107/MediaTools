# 删原文件开关修复（服务层，2026-12-20 王姐纠偏项）

## 根因

`winui/src/MediaTools.Services/Sorter/SorterService.cs` 的 `DirectionOptions` 中原本硬编码：

```csharp
direction.DeleteOriginalsAfterVerify = false;
```

导致 `SettingsService` 透传下来的 `SorterOptions.DeleteOriginalsAfterVerify=true` 在服务层被强制改回关。单 B 侧 `SettingsService.CreateSorterOptions` 与 `SettingsPage` 的同名强制关归单 B，本单未触碰只读路径。

## 修复

- 去掉 `SorterService.DirectionOptions` 中的强制改关；`OrientationSortOptions.FromSettings` 原样透传 `settings.DeleteOriginalsAfterVerify`。
- 保留安全门：
  - 仅执行阶段（`Run`，非预览/非事前扫描）才触发删除；
  - 校验结果 `MissingOrBad == 0` 才删除；
  - 事前扫描 `Scan`、预览 `Preview` 不删除；
  - 默认值 `SorterOptions.DeleteOriginalsAfterVerify=false` 不变。
- 快速模式原有逻辑保留：开关关闭时仍在同卷归档原素材，不误走删除路径；开关打开时由 `DeleteOriginals` 记录撤销清单并删除原件。

## 自测证据

`bugbatch-a-selftest.log` 中以下检查全部 PASS：

- 删原文件开关默认关闭
- 设置中的删原文件开关原样透传到方向整理选项
- 事前扫描开启删原文件也不删除源码文件
- 预览模式开启删原文件也不删除、不建撤销清单
- 开关打开并校验通过时完成整理
- 开关打开且校验通过后删除视频原件
- 删除原件后分类副本内容一致：horizontal.mp4 / vertical.mp4
- 报告记录校验 2 项通过且删除 2 个原件
- 撤销清单以 JSON 记录两笔已确认删除
- 开关关闭时整理成功
- 开关关闭时报告删除数为 0
- 开关关闭时不执行 Delete，原内容保留在目标位置
- 快速模式关闭开关沿用同卷移动，不误走删除路径
- 存在校验坏项时整理不报成功
- 校验存在缺失/坏项时禁止删除任何原件
- 校验坏项场景两个视频原件均保留
- 校验坏项场景不覆盖冲突目标
