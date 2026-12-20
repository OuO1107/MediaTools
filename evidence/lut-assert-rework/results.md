# MediaTools LUT 断言返工

日期 2026-12-20（UTC+8）  分支 refactor/module-split-165  版本 1.0.65.0

## 自测与证伪

- `dotnet run --project winui/tests/LutSplitReworkSelfTest.csproj -c Release -- <root> <evidence> <ffmpeg>`，旧串复测退出非零并触发目标静态断言。原始输出见 `lut-old.log`。
- 换回现行 `StudioInputFocus.IsEditing` 后，LutSplitReworkSelfTest 退出码 0，106 PASS、0 FAIL。原始输出见 `lut-current-full.log`。
- 证伪记录：临时旧串运行 0 PASS、目标静态断言 FAIL 1 条，程序异常退出码 3762504530。恢复现行写法后 106 PASS、0 FAIL，退出码 0。详见 `lut-old.log` 与 `lut-current-full.log`。

## 全量 runner

- 保持拆模块 Run7 项目集合与执行方式，夹具和构建输出重定向到本证据目录。最终复跑退出码 2，13 项 PASS、3 项 SKIPPED、0 项 FAIL。SKIPPED 与 Run7 相同。
- Run7 文字说明中的 11 项核心 PASS 均维持 PASS；Run7 摘要另列的 PhotoLayoutModuleSelfTest 也维持 PASS。WatermarkWic、Standalone-cs、BugBatchABackend 仍按 Run7 标为 SKIPPED。Lut 从 FAIL 转为 PASS。

- BossKeyUiWiring：PASS，退出码 0，PASS 行 1，FAIL 行 0
- AssetParserSelfTest：PASS，退出码 0，PASS 行 1，FAIL 行 0
- LutSplitReworkSelfTest：PASS，退出码 0，PASS 行 106，FAIL 行 0
- PhotoLayoutEngineSelfTest：PASS，退出码 0，PASS 行 55，FAIL 行 0
- PhotoLayoutExportSelfTest：PASS，退出码 0，PASS 行 92，FAIL 行 0
- Controller：PASS，退出码 0，PASS 行 21，FAIL 行 0
- Logic：PASS，退出码 0，PASS 行 51，FAIL 行 0
- StudioOverhaulSelfTest：PASS，退出码 0，PASS 行 94，FAIL 行 0
- StudioShellSelfTest：PASS，退出码 0，PASS 行 2，FAIL 行 0
- TimelineReworkSelfTest：PASS，退出码 0，PASS 行 67，FAIL 行 0
- UpdateServiceSelfTest：PASS，退出码 0，PASS 行 1，FAIL 行 0
- WatermarkLogicSelfTest：PASS，退出码 0，PASS 行 108，FAIL 行 0
- PhotoLayoutModuleSelfTest：PASS，退出码 0，PASS 行 31，FAIL 行 0

跳过项目如下

- WatermarkWicSelfTest：SKIPPED，原 Run7 runner 规则保持一致
- Standalone-cs：SKIPPED，原 Run7 runner 规则保持一致
- BugBatchABackendSelfTest：SKIPPED，原 Run7 runner 规则保持一致

最终原始 runner 输出见 `full-runner-console.log`，逐项摘要和日志见 `.runs/lut-assert-rework-20261220-3/`。

## Release x64 构建

- 项目现有命令 `dotnet build winui/MediaTools.WinUI.sln -c Release -p:Platform=x64 -m:1 --nologo -v minimal` 加证据目录专用 `--artifacts-path`。退出码 0，0 警告，0 错误。输出见 `.build/release-x64.log`。
- 产物版本为 1.0.65.0。仅在证据目录生成构建输出，未同步固定目录。

## 静态断言核对

- 24 条 `StaticChecks` 已逐条对应当前生产源码。只改第 1 条过期引用，另 23 条不动，未发现生产逻辑缺失。逐条记录见 `assertion-review.txt`。

## 范围

- 修改文件只有 `winui/tests/LutSplitReworkSelfTest.cs`。现行代码和版本 1.0.65 保持在本 worktree。
- 未合并、未推送、未发版、未同步固定目录。
