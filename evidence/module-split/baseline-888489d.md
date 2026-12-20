# 拆模块基线记录

基线提交为 `888489d67c7cd1bd184c93856304620d4ea20905`，日期为 2026-12-20。对照副本 `evidence/module-split/.tmp-baseline` 由 `git archive HEAD -- winui tools` 创建，与施工源码树隔离。

FFmpeg 8.0.1 官方 shared archive 的五个所需 DLL 已依 `Assets/ffmpeg-shared/SHA256SUMS.txt` 核对。orientation.onnx 已按 `Assets/Models/SHA256SUMS.txt` 核对。这些临时依赖只在基线副本中。

## 通过的现有项目

- `PhotoLayoutEngineSelfTest`，退出码 0，54 项 PASS。
- `PhotoLayoutExportSelfTest`，退出码 0，37 项 PASS。
- `TimelineReworkSelfTest`，退出码 0，67 项 PASS。
- `Stage5BossKeySelfTestRunner/Logic`，退出码 0，51 项 PASS。
- `Stage5BossKeySelfTestRunner/Controller`，退出码 0，21 项 PASS。
- `StudioShellSelfTestRunner/StudioShellSelfTest`，退出码 0，100 项 PASS；内含 SorterPageSupport 50 项 PASS。
- `AssetParserSelfTest`，退出码 0，83 项 PASS。
- `WatermarkLogicSelfTest`，退出码 0，33 项 PASS；合并运行 SettingsPersistence 73 项 PASS。
- `UpdateServiceSelfTest`，退出码 0，135 项 PASS。
- `verify_bosskey_ui_v2.py`，退出码 0，16 项接线检查 PASS。

## HEAD 基线失败或受环境阻塞

- `IngestVerifySelfTest` 在 HEAD 没有独立 csproj。用临时隔离 runner 编译原样测试和生产 Ingest 源，使用 `service` 全通道、输出根与 `MEDIATOOLS_TEST_ROOT` 一致，退出码 1，257 assertions，7 个 case FAIL。预先列出的两项“最后文件发布后的取消”和“跨日自动目的地与显式目的地回归”在失败列表中。另五项原样见对应日志。施工没有改其代码或断言。
- `CardIngestSelfTest` 在 HEAD 没有独立 csproj。以临时隔离 runner 编译，退出码非零，首个失败断言为“默认XML不进入拷贝清单和计数，非XML递归文件仍完整拷入”。该入口不是仓内已登记项目命令。
- `Stage3IngestSelfTest` 在 HEAD 没有独立 csproj。以临时隔离 runner 编译，退出码非零，首个失败断言为“纯拷成功，校验仍未开始”。该入口不是仓内已登记项目命令。
- `LutSplitReworkSelfTest` 补齐真实参数后仍因 HEAD 的源码接线断言“下拉框、复合输入、弹窗和已处理键不触发局部播放”失败，退出码非零。详见堆栈。
- `Stage4TimelineLutSelfTest` 没有仓内 csproj，临时 runner 已运行；时序计算先通过，HEAD 的 `LutSplitPage.xaml.cs` 源码断言“返回重排与离页释放图像”失败，退出码非零。
- `StudioOverhaulSelfTest` 正式 runner 退出码非零，HEAD 最先失败于 `MediaDependencies.FindLocal(tools).Empty`。FFmpeg CLI 和模型均已用隔离临时资产准备。未将这一失败归因于本轮拆分。
- `WatermarkWicSelfTest` 前四项 PNG/JPG 检查完成后，在 HEIF 编码器 FlushAsync 报 `COMException 0x80070520`，退出码非零。此 runner 尚未在 Session 1 重跑，故其桌面会话依赖未证实。

`evidence/module-split/.baseline-quick` 收录逐条命令、退出码、断言输出及堆栈。基线自测期间未更改测试断言。
