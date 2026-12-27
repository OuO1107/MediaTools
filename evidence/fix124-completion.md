发布被沙箱拦，王姐代发。

# MediaTools v1.0.124 审计 21 条处置完工说明

- 分支：`feat/format-convert-20261224`（未合并 main）
- 提交：`847d2a8`（`847d2a88ed7b2e877d12c5cdefc111360a60355a`）
- tag：`v1.0.124`（纯文本 tag，指向上述提交）
- 版本：`winui/Directory.Build.props` 的 `VersionPrefix` 已升至 `1.0.124`
- git 身份：`OuO1107` / `37757672+OuO1107@users.noreply.github.com`

## 构建与自测

- Release 构建：`dotnet build winui/src/MediaTools.WinUI/MediaTools.WinUI.csproj -c Release -p:Platform=x64 --nologo`
  - 结论原文：`已成功生成。` / `0 个警告` / `0 个错误`
- 全量自测：`powershell -NoProfile -ExecutionPolicy Bypass -File scripts/selftest.ps1 -Tier full`
  - 结论原文：`selftest full ok`，`SELFTEST_EXIT=0`
  - 其中 `TimelineReworkSelfTest` 含新增断言：`PASS 短片末刻度等于精确时长且不短于真实时长`
  - `StudioShellSelfTest`：`PASS_STUDIO_SHELL checks=679`
- `ParseLayoutSelfTest`：`PASS ParseLayoutSelfTest: 72 assertions; 2026-12-27T15:08:37.7752965+08:00`，`PARSE_EXIT=0`

## 发布三件套

本地已打出，未上传 GitHub（`D:\muse\gh-desktop\gh.cmd` 两次均失败：`schtasks /Create failed` / `ERROR: Access is denied.`）。

目录：`dist/installer-1.0.124-20261227-151525/`

| 文件 | 大小 |
| --- | ---: |
| `MediaTools-1.0.124-win-x64.zip` | 25877367 B |
| `MediaTools-Setup-1.0.124-win-x64.exe` | 26211328 B |
| `SHA256SUMS.txt` | 202 B |

SHA256：

```
063424b110a0af6e39595df5c0bdd3c66ef630f460252f27e850f8cf4e0d3ac1  MediaTools-Setup-1.0.124-win-x64.exe
b4125a5116de10d4d5eee992ef2189e51b21fadcf686c8bc5293ae4cb59b4954  MediaTools-1.0.124-win-x64.zip
```

## 21 条逐条处置

| # | 处置 |
| --- | --- |
| D1 | 已接上。整理页打开/选根/扫描时对同一素材根调用一次 `SorterStateMigration.TryMigrate(root)`；返回值非空写 `AppLog`；不弹 UI；外包 try/catch，不让迁移影响主流程。 |
| R1 | 抽出 `ParserAccountManageSupport.ShowAsync`。设置页与解析页仍各自保留原文案、Toast/InfoBar 与日志分支。 |
| R2 | `WinUiSettings` 私有加载规范化迁到 `SortBatchNaming.CoerceFolderName`，规则与原来完全一致（仍不含保留名检查）。保存/执行仍走 `TryNormalizeFolderName`。 |
| R3 | 抽出 `SortBatchNaming.NormalizeOrientationFolderNames`，扫描签名、方向整理校验、设置投影、扫描缓存键改走共用；规范化结果不变。 |
| L1 | 已核，无需改。`winui/src` 无 TODO/FIXME/HACK。 |
| L2 | 保留，门控已核。`TestScreenshotCapture` 需测试隔离且 `MEDIATOOLS_UI_CAPTURE_PAGE`/`PATH` 匹配才写盘；无环境变量时直接 return。 |
| L3 | 保留，门控已核。`PhotoLayoutPage.Verify` 仅在隔离且 `MEDIATOOLS_PHOTO_LAYOUT_VERIFY=1` 时启用故障注入/无操作资源管理器。任务裁定未要求删除。 |
| L4 | 保留，门控已核。十一页 sweep 仅在隔离且 `MEDIATOOLS_UI_SWEEP_ALL_PAGES=1` 时进入。 |
| L5 | 保留，门控已核。`VerifyUpdateBannerCoalescingForTest` 仅由上述 sweep 调用。 |
| L6 | 保留，门控已核。`MEDIATOOLS_PARSER_DEMO*` 仅在测试隔离且对应变量为 `1`/夹具路径时生效。 |
| Doc1 | `UI_INVENTORY.md` 已按现状改为 11 页及当前页序。HANDOFF/MORNING 为历史快照，按裁定不改正文。 |
| Doc2 | `HANDOFF_STATE.md` 顶部加横幅，不改正文。 |
| Doc3 | `MORNING_REPORT.md` 该条目旁加注「已于后续版本修复（2026-12-27 审计核）」。 |
| Doc4 | 由 MORNING 顶部横幅覆盖，不改正文旧 dist 路径。 |
| Doc5 | `UI_INVENTORY.md` 已改 Alt 快捷键现状；帮助浮层同步。 |
| Doc6 | 复核日期改为 2026-12-27，范围改为十一页，并补批量水印/媒体解析/照片拼版/格式转换静态清单。 |
| B1 | 保留 Alt+1~8；新增 Alt+9 媒体解析、Alt+0 照片拼版、Alt+- 格式转换。帮助文案改为 `Alt + 1 ~ 9 / 0 / -`。 |
| B2 | `RulerTime` 末刻度改为精确微秒时长，不再先四舍五入到毫秒。`TimelineReworkSelfTest` 与 `TimelinePageSupportSelfTest` 补断言。 |
| B3 | `CaptureIsolatedShellPageAsync` 空 catch 改为记录异常类型与页面上下文。 |
| B4 | `TestScreenshotCapture` 空 catch 改为记录异常类型与页面上下文。 |
| B5 | `ResolveParserSource` 裸 catch 补 `AppLog`，仍回落 `ParserSource.Default`。 |

## 顺手发现、未动手

- `scripts/selftest.ps1 -Tier full` 不调度 `ParseLayoutSelfTest` / `Batch1RestSelfTest`；本单按任务单独跑了 ParseLayoutSelfTest。
- `TimelinePageSupportSelfTest.cs` 无独立 csproj；针对性断言已同时写入会进全量自测的 `TimelineReworkSelfTest`。
- Windows PowerShell 5.1 直接 `-File tools/package_studio_installer.ps1` 会因脚本编码解析失败；改用 `pwsh` 后出包成功。未改打包脚本。
- `evidence/` 被 `.gitignore` 忽略；本完工说明按任务写在仓库内该路径。
