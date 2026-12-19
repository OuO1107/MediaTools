# Bug 批单 A（后端）证据索引

- 分支：`fix/bugbatch-a-backend`（本地，不合并、不 push、不发 Release）
- 版本：`1.0.65`（`winui/Directory.Build.props` 只改 `VersionPrefix` 一行）
- 构建：Release x64，见 `release-x64-build.log`（0 警告 0 错误）
- 后端自测：`bugbatch-a-selftest.log`（87 项全部 PASS）
- 旧收卡自测：`stage3-ingest-selftest.log`（56 项全部 PASS）、`card-ingest-selftest.log`（55 项 PASS）
- 准确模式对比：`accurate-mode-summary.md`，原始 JSON/LOG 为 `accurate-before-workers*-warm.*`、`accurate-after-workers*.*`
- 收卡并行补位对比：`ingest-benchmark-summary.md`，原始 JSON 在 `ingest-bench/`
- 删原文件开关：`delete-originals-summary.md`

## 未验项 / 既有基线问题（如实列明）

1. **真卡读卡器未实测**：本机没有可用母卡夹具，收卡对比为源 C 盘 → 目标 D/F（机械盘）与 C 盘（SSD）的隔离文件基准；真机读卡器吞吐需后续真机验收。
2. **跨页面真实启动未做实机点击验收**：本单只改服务层/收卡后端，页面按钮文案与界面归属单 B；服务层接口签名保持兼容。
3. **`IngestVerifySelfTest service` 有 2 项既有基线失败**，见 `ingest-verify-selftest.log`：
   - “最后文件发布后的取消仍可续验并通过”：断言要求 `VerifyAsync` 通过后仍保留 `session.Cancelled=true`，而当前实现（HEAD 即如此）在 `AllVerified` 后会清除取消标志，属既有断言与实现不一致。
   - “跨日自动目的地与显式目的地回归”：夹具仅 2 个小文件，小文件本就 4 路并发（HEAD 即如此），回调中的时钟推进时机不稳定，属既有测试夹具对并发时序敏感。
   两项都不在本单改动路径内，本单未修改断言以掩盖。
4. **探索期废弃证据未清理，请勿引用**：`accurate-batch-external-workers4.*`、`accurate-shared-external-workers4.log`、`onnx-sessions*.json`、`accurate-before-workers*.json/log`（无 `-warm` 后缀）以及 `ingest-bench/bugbatch-a-check4.json`、`bugbatch-a-diag.json`、`bugbatch-a-ingest-test.json`、`bugbatch-a-t{2,4,8}.json`、`bugbatch-a-w{1,8,16}.json` 为探索期中间产物，结论以本文件引用的正式证据为准。
